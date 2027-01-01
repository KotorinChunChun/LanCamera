using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;
using LanCamera.Runtime.Media;
using LanCamera.Core;

namespace LanCamera.App;

/// <summary>Builds the settings overlay in four parts (own controls; no OS dialogs).</summary>
internal sealed class SettingsBuilder(MainWindow owner, NodeHost host, StackPanel body, StackPanel tabs)
{
    private readonly LanCameraNode _node = host.Node;
    private readonly TextBlock _permissionError = Ui.Line("");
    private readonly StackPanel _peers = new();
    private readonly StackPanel _cameras = new();
    private readonly StackPanel _paths = new();
    private readonly TextBlock _certificate = Ui.Line("", sub: true);
    private readonly TextBlock _output = Ui.Line("");
    private string _peerSig = "-";
    private string _camSig = "-";
    private StackPanel? _browsers;
    private readonly Dictionary<string, (TextBlock State, TextBlock Detail)> _cameraLines = [];
    private string _browserSig = "-";

    private Brush Sub => (Brush)owner.FindResource("SubText");

    public void Build(out Action refresh)
    {
        var (basic, connect) = (Tab("基本"), Tab("接続"));
        var camera = _node.IsDisplay ? basic : Tab("カメラ");
        var detail = Tab("詳細");

        // ---- 基本
        basic.Children.Add(Ui.Heading("この端末"));
        AddName(basic);
        var autostart = new Autostart(_node.Profile.TestProfile);
        basic.Children.Add(Check("Windows の起動時に自動で開始する", autostart.On, on => autostart.On = on));
        if (host.ReceivesPhones)
        {
            basic.Children.Add(Ui.Heading("本番"));
            basic.Children.Add(Check("スタジオモード（プレビュー画面で確認して「反映」を押したら配信に反映する）", _node.Profile.ConfirmBeforeProgram, _node.SetConfirmBeforeProgram));
            basic.Children.Add(Check("他の端末から届いたカメラを自動で追加する", _node.Profile.AutoUseReceived, on => _node.UpdateProfile(p => p with { AutoUseReceived = on })));
        }
        basic.Children.Add(Ui.Heading("会議アプリへの出力"));
        basic.Children.Add(_output);
        AddInstallations(basic);

        // ---- 接続
        void Back() => owner.ShowSettings("接続");
        connect.Children.Add(Ui.Heading("登録済みの相手"));
        _permissionError.Foreground = (Brush)owner.FindResource("Warn");
        _permissionError.Visibility = Visibility.Collapsed;
        connect.Children.Add(_permissionError);
        connect.Children.Add(_peers);
        if (host.ReceivesPhones) connect.Children.Add(_browsers = new StackPanel());
        connect.Children.Add(Ui.Heading("相手からの接続を受ける"));
        connect.Children.Add(new WrapPanel { Children = { Press(AddPage.ScreenName, () => owner.ShowAdd(Back)) } });
        connect.Children.Add(Ui.Heading("自分から接続する"));
        connect.Children.Add(new WrapPanel { Children = { Press(AddPage.ConnectName, () => owner.ShowConnect(Back)) } });

        // ---- カメラ
        if (!_node.IsDisplay)
        {
            camera.Children.Add(Ui.Heading("この端末のカメラ"));
            camera.Children.Add(_cameras);
        }
        camera.Children.Add(Ui.Heading("画質の上限（回線に合わせて自動で下げます）"));
        camera.Children.Add(Choices("画質の上限", QualityProfile.Ladder.Where(q => q.Height >= 540).Select(q => (q.Name, q.Name)), _node.Profile.DefaultQuality, name =>
        {
            _node.UpdateProfile(p => p with { DefaultQuality = name });
            _node.ReplanQuality();
        }));

        // ---- 詳細
        AddRole(detail);
        AddBroker(detail);
        if (!_node.Profile.TestProfile)
        {
            detail.Children.Add(Ui.Heading("Wi-Fi Direct"));
            detail.Children.Add(owner.Direct.Controls(address => owner.ShowConnect(() => owner.ShowSettings("詳細"), address)));
        }
        detail.Children.Add(Ui.Heading("接続の経路"));
        detail.Children.Add(_paths);
        detail.Children.Add(Ui.Heading("識別情報"));
        detail.Children.Add(Line($"端末ID: {_node.Identity.DeviceId}", sub: true));
        detail.Children.Add(Line($"指紋: {Group(_node.Identity.FingerprintHex)}", sub: true));
        detail.Children.Add(_certificate);
        detail.Children.Add(Line($"この PC の待受アドレス: 制御 {_node.ControlEndPoint}　映像 {_node.MediaEndPoint}{(_node.Profile.TestProfile ? "（試験用: この PC 内のみ）" : "")}", sub: true));

        refresh = Refresh;
        Refresh();
    }

    /// <summary>Changes at once. What is sent or received now would be cut: then only after a yes.</summary>
    private void AddRole(StackPanel panel)
    {
        var current = _node.Profile.Role;
        var running = Line("");
        running.Foreground = Ui.Res("Warn");
        var ask = new StackPanel { Visibility = Visibility.Collapsed };
        var chosen = current;
        WrapPanel choices = null!;
        choices = Choices("役割", Roles.All.Select(r => (r.Role, r.Name)), current, role =>
        {
            chosen = role;
            var now = role == current ? [] : owner.Running();
            running.Text = $"切り替えると、いったん切断されます：{string.Join("　", now)}";
            ask.Visibility = now.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (role != current && now.Count == 0) App.Here.ChangeRole(role);
        });
        ask.Children.Add(running);
        ask.Children.Add(new WrapPanel
        {
            Children =
            {
                Press("切断して切り替える", () => App.Here.ChangeRole(chosen)),
                Press("やめる", () => ((RadioButton)choices.Children[Array.FindIndex(Roles.All, r => r.Role == current)]).IsChecked = true),
            },
        });
        panel.Children.Add(Ui.Heading("役割"));
        panel.Children.Add(choices);
        panel.Children.Add(ask);
    }

    private void AddName(StackPanel panel)
    {
        var name = new TextBox { Text = _node.Profile.Name, MinWidth = 320, MaxLength = 64, VerticalContentAlignment = VerticalAlignment.Center }.Named("端末名");
        var save = Press("変更", () => { if (host.Rename(name.Text)) name.Text = _node.Profile.Name; }).Named("端末名を変更");
        save.IsEnabled = false;
        name.TextChanged += (_, _) => save.IsEnabled = name.Text.Trim() is { Length: > 0 } text && text != _node.Profile.Name;
        name.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter && save.IsEnabled) { e.Handled = true; if (host.Rename(name.Text)) name.Text = _node.Profile.Name; save.IsEnabled = false; } };
        save.Click += (_, _) => save.IsEnabled = false;
        panel.Children.Add(new WrapPanel { Children = { name, save } });
    }

    private StackPanel Tab(string name)
    {
        var first = tabs.Children.Count == 0;
        var panel = new StackPanel { Visibility = first ? Visibility.Visible : Visibility.Collapsed };
        var button = new Button { Content = name, BorderBrush = Ui.Res(first ? "Accent" : "Line") };
        button.Click += (_, _) =>
        {
            foreach (FrameworkElement p in body.Children) p.Visibility = ReferenceEquals(p, panel) ? Visibility.Visible : Visibility.Collapsed;
            foreach (Button b in tabs.Children) b.BorderBrush = Ui.Res(ReferenceEquals(b, button) ? "Accent" : "Line");
            (body.Parent as ScrollViewer)?.ScrollToTop();
        };
        tabs.Children.Add(button);
        body.Children.Add(panel);
        return panel;
    }

    private static WrapPanel Choices<T>(string group, IEnumerable<(T Value, string Name)> options, T current, Action<T> set)
    {
        var panel = new WrapPanel();
        foreach (var (value, name) in options)
        {
            var choice = new RadioButton { Content = name, GroupName = group, Foreground = Ui.Res("Text"), FontSize = 16, VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6), IsChecked = EqualityComparer<T>.Default.Equals(value, current) };
            choice.Checked += (_, _) => set(value);
            panel.Children.Add(choice);
        }
        return panel;
    }

    private void AddBroker(StackPanel panel)
    {
        var broker = new CheckBox { Content = "仲介サーバーを使う", IsChecked = _node.Profile.Broker.Enabled };
        var url = new TextBox { Text = _node.Profile.Broker.Url ?? "", MinWidth = 260, MaxLength = 512 }.Named("仲介サーバーのアドレス");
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
        panel.Children.Add(Ui.Heading("仲介サーバーへの接続（次回起動時）"));
        panel.Children.Add(Line("別のネットワークの PC を見つけるときに使います。通常は不要です。", sub: true));
        broker.VerticalAlignment = VerticalAlignment.Center;
        panel.Children.Add(new WrapPanel { Children = { broker, Ui.Label("接続先のアドレス"), url, save } });
        panel.Children.Add(result);
    }
    private static void AddInstallations(StackPanel panel)
    {
        var info = InstallationStatus.Read();
        if (!info.Multiple && !info.CameraFileMissing && !info.Incomplete) return;
        panel.Children.Add(Ui.Line($"起動中　{App.Version}（{info.RunningFrom}）"));
        if (info.Multiple)
            panel.Children.Add(Ui.Line($"インストール済み　KotorinToys管理版 {info.ManagedVersion}　／　MSI版 {info.MsiVersion}"));
        if (info.CameraPath is not null) panel.Children.Add(Ui.Line($"仮想カメラの登録先　{info.CameraPath}", sub: true));
        var warning = info.CameraFileMissing ? "仮想カメラの登録先にファイルがありません。会議の前にインストール状態を確認してください。"
            : info.Incomplete ? "一部の起動先や仮想カメラの登録先を確認できませんでした。"
            : info.CameraInMsiFolder ? "仮想カメラはMSI版のファイルを使います。MSI版を残し、管理版はKotorinToysから開いてください。"
            : "管理版はKotorinToysから開いてください。2つの版を同時に起動しないでください。";
        var notice = Ui.Line(warning);
        notice.Foreground = Ui.Res("Warn");
        panel.Children.Add(notice);
    }

    private string VirtualCameraText()
    {
        if (_node.Profile.TestProfile) return "試験用のため会議アプリには出力しません";
        var stats = _node.Composition?.Stats();
        if (stats?.OutputOwnerBusy == true) return "別の端末が出力を使用中です";
        return _node.VirtualCameraStatus switch
        {
            "active" => $"仮想カメラ「LanCamera」{(stats?.ConsumerActive == true ? "使用中" : "利用可能")}（{stats?.OutputWidth}×{stats?.OutputHeight}）",
            "not-registered" => "仮想カメラが未登録です",
            "error" => "仮想カメラを開始できませんでした",
            _ => "出力しない",
        };
    }

    private static Button Press(string text, Action act)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => act();
        return button;
    }

    private static CheckBox Check(string text, bool on, Action<bool> set)
    {
        return new CheckBox { Content = text, IsChecked = on }.OnTicked(set);
    }

    private void ChangePermission(Action change)
    {
        _permissionError.Visibility = Visibility.Collapsed;
        try { change(); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            RuntimeLog.Warn($"permission save failed: {ex.GetType().Name}");
            _permissionError.Text = "変更を保存できませんでした。配信を停止し、空き容量と書き込み権限を確認してからやり直してください。";
            _permissionError.Visibility = Visibility.Visible;
            _peerSig = _browserSig = "-";
        }
        Refresh();
    }

    private void Refresh()
    {
        _output.Text = VirtualCameraText();
        var peers = _node.Peers();
        // Rows are not rebuilt while a 解除 waits for its second press.
        var sig = string.Join("|", peers.Select(p => p.DeviceId + p.Connected + p.Endpoint + p.PathReason + p.Receiving + InputText.Error(p.LastError) + MainWindow.OffersNothing(p) + p.Role + _node.IsProgramPeer(p.DeviceId) + _node.DisplaySource));
        if (sig != _peerSig && !TwoStep.Armed)
        {
            _peerSig = sig;
            _peers.Children.Clear();
            _paths.Children.Clear();
            if (peers.Count == 0) _peers.Children.Add(Line("登録済みの PC はありません", sub: true));
            if (peers.Count == 0) _paths.Children.Add(Line("まだありません", sub: true));
            foreach (var p in peers)
            {
                var id = p.DeviceId;
                var revoke = TwoStep.Create("解除", p.Name, () => ChangePermission(() => _node.RevokePeer(id)));
                var receive = Check("映像を受信", p.Receiving, on => ChangePermission(() => _node.SetReceiving(id, on))).Named($"映像を受信 {p.Name}");
                receive.Visibility = !host.ReceivesPhones ? Visibility.Collapsed : Visibility.Visible;
                receive.VerticalAlignment = VerticalAlignment.Center;
                var ptz = Check("配信中の物理操作", _node.Profile.PtzPeers.Contains(id), on => ChangePermission(() => _node.UpdateProfile(cfg => cfg with
                {
                    PtzPeers = on ? [.. cfg.PtzPeers.Append(id).Distinct()] : [.. cfg.PtzPeers.Where(x => x != id)],
                })));
                ptz.Visibility = _node.IsDisplay ? Visibility.Collapsed : Visibility.Visible;
                // For a display PC on this side; and on a display, which receiver it shows.
                var program = Check("本番の映像を送る", _node.IsProgramPeer(id), on => ChangePermission(() => _node.SetProgramPeer(id, on))).Named($"本番の映像を送る {p.Name}");
                program.Visibility = host.ReceivesPhones && (_node.IsProgramPeer(id) || p.Role == nameof(NodeRole.Display)) ? Visibility.Visible : Visibility.Collapsed;
                program.VerticalAlignment = VerticalAlignment.Center;
                var source = new RadioButton { Content = "この受信機を映す", GroupName = "映す受信機", IsChecked = _node.DisplaySource == id, Foreground = Ui.Res("Text"), FontSize = 16,
                    VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6) }.Named($"この受信機を映す {p.Name}");
                source.Visibility = _node.IsDisplay && (_node.DisplaySource == id || p.Role is nameof(NodeRole.Both) or nameof(NodeRole.Receiver)) ? Visibility.Visible : Visibility.Collapsed;
                source.Checked += (_, _) => ChangePermission(() => _node.SetDisplaySource(id));
                var state = !p.Connected ? $"未接続{(p.LastError is null ? "" : "（" + InputText.Error(p.LastError) + "）")}" : host.ReceivesPhones && MainWindow.OffersNothing(p) ? "接続中（相手の配信がオフです）" : "接続中";
                _paths.Children.Add(Line($"{p.Name}　{p.Endpoint}{(p.RttMs is { } r ? $"　往復 {r:0.0}ms" : "")}　{p.PathReason}", sub: true));
                _peers.Children.Add(new DockPanel
                {
                    Margin = new Thickness(0, 2, 0, 2),
                    Children = { revoke, receive, ptz, program, source, new TextBlock { Text = $"{p.Name}　{state}", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) } },
                });
            }
        }

        if (_browsers is not null && !TwoStep.Armed)
        {
            var devs = host.Remote?.Devices ?? [];
            var bsig = $"{host.Remote?.Url}{host.RemoteError}" + string.Join("|", devs.Select(d => d.Id + d.Roles));
            if (bsig != _browserSig)
            {
                _browserSig = bsig;
                _browsers.Children.Clear();
                _certificate.Text = "";
                if (host.Remote is { } remote)
                {
                    if (!string.IsNullOrWhiteSpace(remote.CertificateFingerprint))
                        _certificate.Text = $"ブラウザー用の証明書の指紋: {Group(remote.CertificateFingerprint)}";
                    foreach (var d in devs) _browsers.Children.Add(BrowserRow(remote, d));
                }
            }
        }

        var cams = _node.Sources.Sources.Where(s => s.Descriptor.Origin != InputOrigin.ScreenCapture).ToList();
        // Rows stay while the numbers change: a tick must not be lost between press and release.
        var csig = string.Join("|", cams.Select(c => c.Key + c.Enabled));
        if (csig != _camSig)
        {
            _camSig = csig;
            _cameras.Children.Clear();
            _cameraLines.Clear();
            if (cams.Count == 0) _cameras.Children.Add(Line("カメラがありません", sub: true));
            foreach (var c in cams)
            {
                var key = c.Key;
                var on = Check("有効", c.Enabled, v => { _node.SetCameraEnabled(key, v); Refresh(); }).Named($"有効 {c.DisplayName}");
                on.VerticalAlignment = VerticalAlignment.Center;
                var lines = (State: Line(""), Detail: Line("", sub: true));
                _cameraLines[key] = lines;
                _cameras.Children.Add(new DockPanel { Margin = new Thickness(0, 2, 0, 2), Children = { on, new StackPanel { Margin = new Thickness(8, 0, 0, 0), Children = { lines.State, lines.Detail } } } });
            }
        }
        foreach (var c in cams)
        {
            var (state, detail) = _cameraLines[c.Key];
            state.Text = $"{c.DisplayName}{(c.Present ? "" : "（取り外し）")}　{(c.Enabled ? LocalSourceStatusText.Ja(c.Status) : "無効（ほかのアプリで使えます）")}";
            detail.Text = c.CaptureStats is { } cap ? $"{cap.Width}×{cap.Height} {cap.MeasuredFps:0.0}fps　{cap.ReasonText}　{cap.Candidates}" : "";
            detail.Visibility = detail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private DockPanel BrowserRow(LanCamera.Remote.RemoteControlHost remote, LanCamera.Remote.RegisteredBrowser d)
    {
        var revoke = TwoStep.Create("解除", d.Label, () => ChangePermission(() => remote.Revoke(d.Id)));
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2), Children = { revoke } };
        foreach (var (role, text) in new[] { (LanCamera.Remote.BrowserRoles.Camera, "カメラ"), (LanCamera.Remote.BrowserRoles.Control, "コントローラー") })
        {
            var box = Check(text, d.Roles.HasFlag(role), on =>
            {
                var now = remote.Devices.FirstOrDefault(x => x.Id == d.Id)?.Roles ?? d.Roles;
                ChangePermission(() => remote.SetRoles(d.Id, on ? now | role : now & ~role));
            });
            box.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(box.Named($"{text} {d.Label}"));
        }
        row.Children.Add(new TextBlock { Text = $"{d.Label}{(d.FromPage ? "（SharePoint）" : "")}　登録 {d.RegisteredAt.LocalDateTime:M/d HH:mm}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        return row;
    }

    private TextBlock Line(string text, bool sub = false) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = sub ? Sub : (Brush)owner.FindResource("Text"), Margin = new Thickness(0, 2, 0, 2) };

    private static string Group(string hex) => string.Join(" ", Enumerable.Range(0, Math.Min(hex.Length, 32) / 4).Select(i => hex.Substring(i * 4, 4))) + (hex.Length > 32 ? " …" : "");
}
