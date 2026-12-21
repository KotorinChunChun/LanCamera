using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;
using LanCamera.Runtime.Media;
using LanCamera.Core;

namespace LanCamera.App;

/// <summary>Builds the settings overlay (own controls; no OS dialogs).</summary>
internal sealed class SettingsBuilder(MainWindow owner, NodeHost host, StackPanel body)
{
    private readonly LanCameraNode _node = host.Node;
    private PcPairingPanel? _pairing;
    private BrowserPairingPanel? _browserPairing;
    private StackPanel? _peers;
    private StackPanel? _cameras;
    private string _peerSig = "";
    private string _camSig = "";
    private StackPanel? _browsers;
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
        body.Children.Add(Line($"待受: 制御 {_node.ControlEndPoint}　映像 {_node.MediaEndPoint}{(_node.Profile.TestProfile ? "（試験プロファイル: この PC 内のみ）" : "")}", sub: true));

        if (_node.Switcher is not null)
        {
            body.Children.Add(owner.Section("本番"));
            body.Children.Add(Check("本番前に確認する（「本番に反映」を押すまで切り替えない）", _node.Profile.ConfirmBeforeProgram, _node.SetConfirmBeforeProgram));
            body.Children.Add(Check("他の端末から届いたカメラを自動で使用にする", _node.Profile.AutoUseReceived, on => _node.UpdateProfile(p => p with { AutoUseReceived = on })));
        }

        // Pairing
        body.Children.Add(owner.Section("PC アプリの登録"));
        _pairing = new PcPairingPanel(_node);
        body.Children.Add(_pairing);

        if (!_node.Profile.TestProfile)
        {
            body.Children.Add(owner.Section("Wi-Fi Direct"));
            body.Children.Add(owner.Direct.Controls(_pairing.HostBox));
        }

        // Peers
        body.Children.Add(owner.Section("登録済みの端末"));
        _peers = new StackPanel();
        body.Children.Add(_peers);

        // Local cameras
        body.Children.Add(owner.Section("この端末のカメラ"));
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

        // Browsers
        if (_node.Switcher is not null)
        {
            body.Children.Add(owner.Section("ブラウザー（スマホ・PC）"));
            body.Children.Add(Check("ブラウザーからの接続を使う", _node.Profile.RemoteControlEnabled, async on =>
            {
                try { if (on) await host.EnableRemoteAsync(); else await host.DisableRemoteAsync(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or System.Security.Cryptography.CryptographicException) { RuntimeLog.Error("browser page", ex); }
                _browserSig = "";
                Refresh();
            }));
            _browserPairing = new BrowserPairingPanel(host);
            body.Children.Add(_browserPairing);
            _browsers = new StackPanel();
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

    private static CheckBox Check(string text, bool on, Action<bool> set)
    {
        var box = new CheckBox { Content = text, IsChecked = on };
        box.Click += (_, _) => set(box.IsChecked == true);
        return box;
    }

    private void Refresh()
    {
        _pairing!.Refresh();
        _browserPairing?.Refresh();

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

        if (_browsers is not null)
        {
            var devs = host.Remote?.Devices ?? [];
            var bsig = $"{host.Remote?.Url}{host.RemoteError}" + string.Join("|", devs.Select(d => d.Id + d.Roles));
            if (bsig != _browserSig)
            {
                _browserSig = bsig;
                _browsers.Children.Clear();
                if (host.RemoteError is { } error) _browsers.Children.Add(Line(error));
                if (host.Remote is { } remote)
                {
                    _browsers.Children.Add(Line("アドレス: " + string.Join("　", host.RemoteAddresses()), sub: true));
                    if (!string.IsNullOrWhiteSpace(remote.CertificateFingerprint))
                        _browsers.Children.Add(Line($"証明書の指紋: {Group(remote.CertificateFingerprint)}", sub: true));
                    foreach (var d in devs) _browsers.Children.Add(BrowserRow(remote, d));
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
                _cameras.Children.Add(Line($"{c.DisplayName}{(c.Present ? "" : "（取り外し）")}　{LocalSourceStatusText.Ja(c.Status)}"));
                if (c.CaptureStats is { } cap)
                    _cameras.Children.Add(Line($"{cap.Width}×{cap.Height} {cap.MeasuredFps:0.0}fps　{cap.ReasonText}　{cap.Candidates}", sub: true));
            }
        }
    }

    private DockPanel BrowserRow(LanCamera.Remote.RemoteControlHost remote, LanCamera.Remote.RegisteredBrowser d)
    {
        var revoke = new Button { Content = "解除" }.Named("解除 " + d.Label);
        revoke.Click += (_, _) => { remote.Revoke(d.Id); _browserSig = ""; Refresh(); };
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2), Children = { revoke } };
        foreach (var (role, text) in new[] { (LanCamera.Remote.BrowserRoles.Camera, "カメラ"), (LanCamera.Remote.BrowserRoles.Control, "コントローラー") })
        {
            var box = Check(text, d.Roles.HasFlag(role), on =>
            {
                var now = remote.Devices.FirstOrDefault(x => x.Id == d.Id)?.Roles ?? d.Roles;
                remote.SetRoles(d.Id, on ? now | role : now & ~role);
            });
            box.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(box.Named($"{text} {d.Label}"));
        }
        row.Children.Add(new TextBlock { Text = $"{d.Label}　登録 {d.RegisteredAt.LocalDateTime:M/d HH:mm}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        return row;
    }

    private TextBlock Line(string text, bool sub = false) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = sub ? Sub : (Brush)owner.FindResource("Text"), Margin = new Thickness(0, 2, 0, 2) };

    private TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0), Foreground = Sub };

    private static string Group(string hex) => string.Join(" ", Enumerable.Range(0, Math.Min(hex.Length, 32) / 4).Select(i => hex.Substring(i * 4, 4))) + (hex.Length > 32 ? " …" : "");
}
