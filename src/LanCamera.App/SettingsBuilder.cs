using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;
using LanCamera.Transport;
using LanCamera.Core;

namespace LanCamera.App;

/// <summary>Builds the settings overlay (own controls; no OS dialogs).</summary>
internal sealed class SettingsBuilder(MainWindow owner, NodeHost host, StackPanel body)
{
    private readonly LanCameraNode _node = host.Node;
    private TextBlock? _pinText;
    private TextBlock? _pairResult;
    private StackPanel? _peers;
    private StackPanel? _cameras;
    private string _peerSig = "";
    private string _camSig = "";
    private PairingWindow? _window;
    private StackPanel? _browsers;
    private LanCamera.Remote.RemoteControlHost? _remote;
    private string _browserSig = "";

    private Brush Sub => (Brush)owner.FindResource("SubText");

    public void Build(out Action refresh)
    {
        // This device
        body.Children.Add(owner.Section("この端末"));
        body.Children.Add(Line(_node.Profile.Name));
        var roles = new WrapPanel();
        roles.Children.Add(Label("次回起動時"));
        foreach (var (role, name) in new[] { (NodeRole.Both, "送受信"), (NodeRole.Sender, "送信"), (NodeRole.Receiver, "受信") })
        {
            var choice = new RadioButton { Content = name, Foreground = (Brush)owner.FindResource("Text"), Margin = new Thickness(6),
                IsChecked = (_node.Profile.RoleOnRestart ?? _node.Profile.Role) == role };
            choice.Checked += (_, _) => _node.UpdateProfile(p => p with { RoleOnRestart = role });
            roles.Children.Add(choice);
        }
        body.Children.Add(roles);
        var quality = new WrapPanel();
        quality.Children.Add(Label("自動調整の上限"));
        foreach (var level in QualityProfile.Ladder.Where(q => q.Height >= 540))
        {
            var choice = new RadioButton { Content = level.Name, Foreground = (Brush)owner.FindResource("Text"),
                Margin = new Thickness(6), IsChecked = _node.Profile.DefaultQuality == level.Name };
            choice.Checked += (_, _) =>
            {
                _node.UpdateProfile(p => p with { DefaultQuality = level.Name });
                _node.ReplanQuality();
            };
            quality.Children.Add(choice);
        }
        body.Children.Add(quality);
        body.Children.Add(Line($"端末ID: {_node.Identity.DeviceId}", sub: true));
        body.Children.Add(Line($"指紋: {Group(_node.Identity.FingerprintHex)}", sub: true));
        var dedicated = new CheckBox
        {
            Content = "専用 PC（起動時に前回の入力を準備する。外すと使うときだけ撮影）",
            IsChecked = _node.Profile.Mode == OperatingMode.Dedicated,
        };
        dedicated.Click += (_, _) => _node.UpdateProfile(p => p with { Mode = dedicated.IsChecked == true ? OperatingMode.Dedicated : OperatingMode.Shared });
        body.Children.Add(dedicated);
        body.Children.Add(Line($"待受: 制御 {_node.ControlEndPoint}　映像 {_node.MediaEndPoint}{(_node.Profile.TestProfile ? "（試験プロファイル: この PC 内のみ）" : "")}", sub: true));

        // Pairing: accept
        body.Children.Add(owner.Section("ペアリング"));
        var open = new Button { Content = "この端末への登録を受け付ける（2分）", HorizontalAlignment = HorizontalAlignment.Left };
        _pinText = new TextBlock { FontSize = 28, Margin = new Thickness(8, 4, 0, 4) };
        open.Click += (_, _) =>
        {
            _window = _node.OpenPairing(TimeSpan.FromMinutes(2));
            Refresh();
        };
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { open, _pinText } });

        // Pairing: connect to another device
        var hostBox = new TextBox { Width = 200, Text = "127.0.0.1" };
        var portBox = new TextBox { Width = 90, Text = "47600" };
        var pinBox = new TextBox { Width = 120 };
        var pair = new Button { Content = "登録する" };
        _pairResult = new TextBlock { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        pair.Click += async (_, _) =>
        {
            if (!int.TryParse(portBox.Text, out var port)) { Show("ポート番号を確認してください", false); return; }
            pair.IsEnabled = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var p = await _node.PairWithAsync(hostBox.Text.Trim(), port, pinBox.Text.Trim(), cts.Token);
                Show($"{p.DisplayName} を登録しました", true);
                pinBox.Text = "";
            }
            catch (PairingFailedException ex)
            {
                Show(ex.Reason switch { "wrong-pin" => $"PIN が違います（残り {ex.RemainingAttempts} 回）", "channel-binding" => "通信が中継されている可能性があるため中止しました", _ => "相手側で受付が終了しています" }, false);
            }
            catch (Exception ex) when (ex is TransportAuthenticationException or TransportProtocolException or System.Net.Sockets.SocketException or System.IO.IOException or OperationCanceledException or TimeoutException)
            {
                Show("接続できませんでした: " + ex.Message, false);
            }
            finally
            {
                pair.IsEnabled = true;
            }
        };
        body.Children.Add(new WrapPanel
        {
            Children =
            {
                Label("相手のアドレス"), hostBox, Label("ポート"), portBox, Label("PIN"), pinBox, pair, _pairResult,
            },
        });

        if (!_node.Profile.TestProfile)
        {
            body.Children.Add(owner.Section("Wi-Fi Direct"));
            body.Children.Add(owner.Direct.Controls(hostBox));
        }

        // Peers
        body.Children.Add(owner.Section("登録済みの端末"));
        _peers = new StackPanel();
        body.Children.Add(_peers);

        // Local cameras
        body.Children.Add(owner.Section("この端末のカメラ（送信の許可）"));
        body.Children.Add(Line("許可したカメラだけを他の端末へ送ります。受信・合成した映像や仮想カメラは送りません。", sub: true));
        _cameras = new StackPanel();
        body.Children.Add(_cameras);
        body.Children.Add(owner.Section("接続仲介（次回起動時）"));
        var broker = new CheckBox { Content = "仲介サーバーを使う", IsChecked = _node.Profile.Broker.Enabled };
        var url = new TextBox { Text = _node.Profile.Broker.Url ?? "", MinWidth = 260, MaxLength = 512 };
        var save = new Button { Content = "保存" };
        var result = Line("", sub: true);
        save.Click += (_, _) =>
        {
            var enabled = broker.IsChecked == true;
            var address = url.Text.Trim();
            if (enabled && (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("https" or "wss") || uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length != 0 ||
                (_node.Profile.TestProfile && uri.Host is not ("localhost" or "127.0.0.1" or "[::1]"))))
            {
                result.Text = "HTTPS または WSS の接続先を確認してください。試験時は自PCのみです。";
                return;
            }
            _node.UpdateProfile(p => p with { Broker = p.Broker with { Enabled = enabled, Url = enabled ? address : null } });
            result.Text = "保存しました。次回起動時に反映されます。";
        };
        body.Children.Add(new WrapPanel { Children = { broker, url, save } });
        body.Children.Add(result);

        // Phone
        body.Children.Add(owner.Section("スマホ操作"));
        var enable = new CheckBox { Content = "スマホからの切替を使う（再起動後に反映）", IsChecked = _node.Profile.RemoteControlEnabled };
        enable.Click += (_, _) => _node.UpdateProfile(p => p with { RemoteControlEnabled = enable.IsChecked == true });
        body.Children.Add(enable);
        if (host.RemoteError is { } remoteError) body.Children.Add(Line(remoteError));
        if (host.Remote is { } remote)
        {
            body.Children.Add(Line(_node.Profile.TestProfile ? $"このPC専用　{remote.Url}" : $"アドレス: https://<この PC の IP>:{remote.Url?.Port}/　（この PC: {remote.Url}）"));
            if (!string.IsNullOrWhiteSpace(remote.CertificateFingerprint))
                body.Children.Add(Line($"証明書の指紋: {Group(remote.CertificateFingerprint)}", sub: true));
            var code = new TextBlock { FontSize = 28, Margin = new Thickness(8, 4, 0, 4) };
            var issue = new Button { Content = "スマホを登録（コードを表示・2分）", HorizontalAlignment = HorizontalAlignment.Left };
            issue.Click += (_, _) =>
            {
                var c = remote.OpenPairing(TimeSpan.FromMinutes(2));
                code.Text = $"コード {c.Code}";
            };
            body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { issue, code } });
            _browsers = new StackPanel();
            _remote = remote;
            body.Children.Add(_browsers);
        }

        // Output
        body.Children.Add(owner.Section("会議アプリへの出力"));
        body.Children.Add(Line(VirtualCameraText()));

        refresh = Refresh;
        Refresh();
    }

    private string VirtualCameraText()
    {
        if (_node.Profile.TestProfile) return "試験用のため会議アプリには出力しません";
        var stats = _node.Composition?.Stats();
        if (stats?.OutputOwnerBusy == true) return "別の端末が出力を使用中です";
        return _node.VirtualCameraStatus switch
        {
            "active" => $"仮想カメラ「LanCamera」稼働中（{stats?.OutputWidth}×{stats?.OutputHeight}）",
            "not-registered" => "仮想カメラが未登録です",
            "error" => "仮想カメラを開始できませんでした",
            _ => "出力しない",
        };
    }

    private void Show(string text, bool ok)
    {
        _pairResult!.Text = text;
        _pairResult.Foreground = (Brush)owner.FindResource(ok ? "Preview" : "Warn");
    }

    private void Refresh()
    {
        if (_window is { IsOpen: true } w)
            _pinText!.Text = $"PIN {w.Pin}　残り {Math.Max(0, (int)(w.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds)} 秒";
        else
            _pinText!.Text = _window is null ? "" : _window.ClosedReason == "paired" ? "登録されました" : "受付を終了しました";

        var peers = _node.Peers();
        var sig = string.Join("|", peers.Select(p => p.DeviceId + p.Connected + p.Endpoint + p.LastError));
        if (sig != _peerSig)
        {
            _peerSig = sig;
            _peers!.Children.Clear();
            if (peers.Count == 0) _peers.Children.Add(Line("まだありません", sub: true));
            foreach (var p in peers)
            {
                var revoke = new Button { Content = "解除" };
                var id = p.DeviceId;
                var ptz = new CheckBox { Content = "配信中の物理操作", IsChecked = _node.Profile.PtzPeers.Contains(id) };
                ptz.Click += (_, _) => _node.UpdateProfile(cfg => cfg with
                {
                    PtzPeers = ptz.IsChecked == true ? [.. cfg.PtzPeers.Append(id).Distinct()] : [.. cfg.PtzPeers.Where(x => x != id)],
                });
                revoke.Click += (_, _) => { _node.RevokePeer(id); _peerSig = ""; };
                var state = p.Connected ? $"接続中 {p.Endpoint}{(p.RttMs is { } r ? $"　往復 {r:0.0}ms" : "")}" : $"未接続{(p.LastError is null ? "" : "（" + p.LastError + "）")}";
                _peers.Children.Add(new DockPanel
                {
                    Margin = new Thickness(0, 2, 0, 2),
                    Children = { revoke, ptz, new TextBlock { Text = $"{p.Name}　{state}　{p.PathReason}", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) } },
                });
            }
        }

        if (_remote is not null && _browsers is not null)
        {
            var devs = _remote.Devices;
            var bsig = string.Join("|", devs.Select(d => d.Id));
            if (bsig != _browserSig)
            {
                _browserSig = bsig;
                _browsers.Children.Clear();
                foreach (var d in devs)
                {
                    var revoke = new Button { Content = "解除" };
                    var id = d.Id;
                    revoke.Click += (_, _) => { _remote.Revoke(id); _browserSig = ""; };
                    _browsers.Children.Add(new DockPanel { Children = { revoke, new TextBlock { Text = $"{d.Label}　登録 {d.RegisteredAt.LocalDateTime:M/d HH:mm}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) } } });
                }
            }
        }

        var cams = _node.Sources.Sources;
        var csig = string.Join("|", cams.Select(c => c.Key + c.Descriptor.ExplicitlyAllowed + c.Present + c.Status + c.CaptureStats?.MeasuredFps.ToString("0.0")));
        if (csig != _camSig)
        {
            _camSig = csig;
            _cameras!.Children.Clear();
            if (cams.Count == 0) _cameras.Children.Add(Line("カメラがありません", sub: true));
            foreach (var c in cams)
            {
                var cb = new CheckBox { Content = $"{c.DisplayName}{(c.Present ? "" : "（取り外し）")}", IsChecked = c.Descriptor.ExplicitlyAllowed };
                var key = c.Key;
                cb.Click += (_, _) => { _node.SetCameraAllowed(key, cb.IsChecked == true); _camSig = ""; };
                _cameras.Children.Add(cb);
                if (c.CaptureStats is { } cap)
                    _cameras.Children.Add(Line($"{cap.Width}×{cap.Height} {cap.MeasuredFps:0.0}fps　{cap.ReasonText}　{cap.Candidates}", sub: true));
            }
        }
    }

    private TextBlock Line(string text, bool sub = false) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = sub ? Sub : (Brush)owner.FindResource("Text"), Margin = new Thickness(0, 2, 0, 2) };

    private TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0), Foreground = Sub };

    private static string Group(string hex) => string.Join(" ", Enumerable.Range(0, Math.Min(hex.Length, 32) / 4).Select(i => hex.Substring(i * 4, 4))) + (hex.Length > 32 ? " …" : "");
}
