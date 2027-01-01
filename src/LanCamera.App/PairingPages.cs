using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LanCamera.Core;
using LanCamera.Runtime;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Net;
using LanCamera.Transport;

namespace LanCamera.App;

/// <summary>One screen of 「追加」. Only one is open at a time; leaving it ends what it started.</summary>
internal abstract class PairingPage : StackPanel
{
    public string Title { get; private set; } = "";
    public virtual string? BackLabel => null;
    public event Action? TitleChanged;

    protected void Head(string title)
    {
        Title = title;
        TitleChanged?.Invoke();
    }

    /// <summary>「戻る」 inside the screen; false when it leaves the screen.</summary>
    public virtual bool GoBack() => false;
    public virtual void Refresh() { }
    public virtual void Leave() { }

    protected static Button Small(string text, Action act)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        button.Click += (_, _) => act();
        return button;
    }

    /// <summary>Said after a registration: it only allows the connection. Receiving is a choice of its own, off at first.</summary>
    internal static UIElement ReceiveChoice(LanCameraNode node, TrustedPeer peer) => node.Switcher is null ? new Border()
        : new CheckBox { Content = $"{peer.DisplayName} の映像を受信する", IsChecked = node.IsReceiving(peer.DeviceId), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 8) }
            .OnTicked(on => node.SetReceiving(peer.DeviceId, on));
}

/// <summary>
/// 「別端末のカメラを追加する」, the same screen from 「＋」 and from the settings: everything that waits for others, side by side,
/// with its own 有効 / 無効. It accepts registrations as long as it is open.
/// </summary>
internal sealed class AddPage : PairingPage
{
    public const string ScreenName = "別端末のカメラを追加する";
    public const string ConnectName = "デスクトップアプリへ接続する";
    private readonly BrowserPairingPanel? _browser;
    private readonly WaitPanel _wait;
    private readonly SharePointPanel? _page;
    private readonly List<Action> _states = [];
    private readonly Grid _columns = new();
    private bool _inGuide;
    public override string? BackLabel => _inGuide ? "登録画面に戻る" : null;

    /// <param name="sample">Verification aid: made-up PINs instead of a real window.</param>
    public AddPage(NodeHost host, SharePointPage? page, Func<IReadOnlyList<(string, DateTimeOffset)>>? sample = null)
    {
        Head(ScreenName);
        var node = host.Node;
        var columns = _columns;
        // Titles, 有効 / 無効 and the codes stand in rows, so that the codes are level. Shown is what the settings say.
        for (var row = 0; row < 4; row++) columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void Column(string title, UIElement content, JoinQr? way, Func<bool> on, Action<bool> set)
        {
            var at = columns.ColumnDefinitions.Count;
            columns.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 460 });
            void Put(UIElement element, int row)
            {
                var cell = new Border { Padding = new Thickness(at == 0 ? 0 : 20, 0, 0, 0), Child = element };
                Grid.SetColumn(cell, at);
                Grid.SetRow(cell, row);
                columns.Children.Add(cell);
            }
            Put(Ui.Heading(title), 0);
            Put(content, 2);
            var use = Ui.OnOff(title, on(), set);
            Put(use.Element, 1);
            _states.Add(() => use.Show(on()));
            if (way is null) return;
            // One code at most: the other one goes when this one comes.
            var below = Ui.OnOff($"「＋」に出すQRコード {(way == JoinQr.Lan ? "LAN" : "SharePoint")}", node.Profile.ShownJoinQr == way,
                show => node.UpdateProfile(p => show ? p with { JoinQr = way, JoinQrOff = false } : p with { JoinQrOff = true }));
            Put(new StackPanel { Children = { Ui.Heading("「＋」に出すQRコード"), below.Element } }, 3);
            _states.Add(() =>
            {
                below.Element.IsEnabled = on();
                below.Show(on() && node.Profile.ShownJoinQr == way);
            });
        }
        if (host.ReceivesPhones && page is not null)
        {
            _page = new SharePointPanel(host, page);
            Column("SharePointのページから", _page, JoinQr.SharePoint, () => node.Profile.SharePointEnabled, async show => { await _page.SetAsync(show); Refresh(); });
        }
        if (host.ReceivesPhones)
        {
            _browser = new BrowserPairingPanel(host, () => ShowGuide(true), sample is not null && node.Profile.TestProfile);
            Column("このPCにLAN経由で直接", _browser, JoinQr.Lan, () => node.Profile.RemoteControlEnabled, async show => { await _browser.SetEnabledAsync(show); Refresh(); });
        }
        _wait = new WaitPanel(node, sample);
        Column("デスクトップアプリから", _wait, null, () => node.Profile.DesktopPairingEnabled, enabled =>
        {
            node.UpdateProfile(p => p with { DesktopPairingEnabled = enabled });
            Refresh();
        });
        Children.Add(columns);
        Refresh();
    }

    // Only the view changes. Both registration sessions keep their original lifetime and attempt limits.
    private void ShowGuide(bool open)
    {
        if (_browser is null || _inGuide == open) return;
        _inGuide = open;
        Children.Clear();
        Children.Add(open ? _browser.Guide : _columns);
        Head(open ? "証明書の確認手順" : ScreenName);
        if (!open) _browser.Help.Focus();
    }

    public override bool GoBack()
    {
        if (!_inGuide) return false;
        ShowGuide(false);
        return true;
    }

    public override void Refresh()
    {
        _page?.Refresh();
        _browser?.Refresh();
        if (_inGuide && _browser?.ShowingCode != true) ShowGuide(false);
        _wait.Refresh();
        foreach (var show in _states) show();
    }

    public override void Leave()
    {
        _browser?.Close();
        _wait.Close();
    }
}

/// <summary>The page in SharePoint where this PC waits: its QR code, its state and its address.</summary>
internal sealed class SharePointPanel : StackPanel
{
    private readonly NodeHost _host;
    private readonly SharePointPage _page;
    private readonly Image _qr = Ui.QrImage("SharePoint の QR コード");
    private readonly TextBlock _state = Ui.Line("", sub: true);
    private readonly Button _signIn = new() { Content = "サインインの画面を開く", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox _url;
    private readonly TextBlock _problem = Ui.Line("");
    private string? _drawn;

    public SharePointPanel(NodeHost host, SharePointPage page)
    {
        (_host, _page) = (host, page);
        _url = new TextBox { Text = host.Node.Profile.SharePointUrl ?? "", MaxLength = 1024 }.Named("SharePoint のページのアドレス");
        _url.LostKeyboardFocus += async (_, _) => { if (_url.Text.Trim() != (host.Node.Profile.SharePointUrl ?? "")) await SetAsync(host.Node.Profile.SharePointEnabled); };
        _signIn.Click += (_, _) => page.ShowWindow();
        _problem.Foreground = Ui.Res("Warn");
        Children.Add(_qr);
        Children.Add(_state);
        Children.Add(_signIn);
        Children.Add(Ui.Line("ページのアドレス", sub: true));
        Children.Add(Ui.WithCopy(_url, "SharePoint URL", () => _url.Text.Trim()));
        Children.Add(_problem);
        Refresh();
    }

    /// <summary>Without a usable address nothing changes and the reason is shown.</summary>
    public async Task SetAsync(bool on)
    {
        var text = _url.Text.Trim();
        var address = SharePointLink.PageAddress(text, _host.Node.Profile.TestProfile);
        var missing = address is null && (on || text.Length > 0);
        _problem.Text = missing ? "SpLanCamera のページのアドレス（https://…sharepoint.com/…/….aspx）を入れてください" : "";
        if (missing && on) return;
        // Switched off in spite of a wrong address: the last good one stays.
        var kept = missing ? _host.Node.Profile.SharePointUrl : address?.ToString();
        if (!missing) _url.Text = kept ?? "";
        try { await _host.SetSharePointAsync(on, kept); }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or System.Security.Cryptography.CryptographicException) { RuntimeLog.Error("sharepoint", ex); }
        _page.Apply();
        Refresh();
    }

    public void Refresh()
    {
        var link = _host.Node.Profile.SharePointEnabled ? _host.Node.JoinLink : null; // also null until the page is open
        var (text, signIn) = _page.Status;
        _state.Text = text;
        _state.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _signIn.Visibility = signIn ? Visibility.Visible : Visibility.Collapsed;
        _problem.Visibility = _problem.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (link == _drawn) return;
        _drawn = link;
        _qr.Source = link is null ? null : Ui.Draw(QrCode.Encode(link));
    }
}

/// <summary>A QR code and a PIN for another PC. The waiting lasts until it is closed.</summary>
internal sealed class WaitPanel : StackPanel
{
    private readonly LanCameraNode _node;
    private readonly Func<IReadOnlyList<(string Pin, DateTimeOffset End)>>? _sample;
    private readonly TextBlock _pin = new() { FontSize = 28, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _left = Ui.Line("", sub: true);
    private readonly TextBlock _oldPin = Ui.Line("");
    private readonly FrameworkElement _oldRow;
    private string _currentDigits = "", _previousDigits = "";
    private bool _enabled;
    private readonly TextBlock _here = Ui.Line("", sub: true);
    private readonly Image _qr = Ui.QrImage("接続用の QR コード");
    private readonly StackPanel _open;
    private readonly StackPanel _ended = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _result = new() { FontSize = 20, TextWrapping = TextWrapping.Wrap };
    private readonly ContentControl _receive = new() { Focusable = false };
    private readonly Button _again = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private PairingWindow? _window;
    private string? _drawn;

    public WaitPanel(LanCameraNode node, Func<IReadOnlyList<(string, DateTimeOffset)>>? sample)
    {
        _node = node;
        _sample = sample;
        _oldRow = Ui.WithCopy(_oldPin, "前の PIN", () => _previousDigits);
        _open = new StackPanel { Children = { _qr, Ui.WithCopy(_pin, "PIN", () => _currentDigits), _left, _oldRow, _here } };
        _again.Click += (_, _) => { Begin(); Refresh(); };
        _ended.Children.Add(_result);
        _ended.Children.Add(_receive);
        _ended.Children.Add(_again);
        Children.Add(_open);
        Children.Add(_ended);
        _open.Visibility = Visibility.Collapsed;
        Refresh();
    }

    private void Begin()
    {
        if (_sample is null) _window = _node.WaitForPairing();
        _drawn = null;
        _open.Visibility = Visibility.Visible;
        _ended.Visibility = Visibility.Collapsed;
    }

    public void Refresh()
    {
        if (_enabled != _node.Profile.DesktopPairingEnabled)
        {
            _enabled = _node.Profile.DesktopPairingEnabled;
            if (_enabled) Begin();
            else Close();
        }
        if (!_enabled) return;
        if (_open.Visibility != Visibility.Visible) return;
        var pins = _sample?.Invoke() ?? [.. _window!.Pins.Select(p => (p.Pin, p.ExpiresAt))];
        if (pins.Count == 0) { End(); return; }
        _currentDigits = pins[0].Pin;
        _pin.Text = "PIN " + Group(_currentDigits);
        _pin.Named($"PIN {pins[0].Pin}");
        _left.Text = "残り " + Ui.Left(pins[0].End);
        var old = pins.Count > 1;
        _previousDigits = old ? pins[1].Pin : "";
        _oldRow.Visibility = old ? Visibility.Visible : Visibility.Collapsed;
        if (old)
        {
            _oldPin.Text = $"前の PIN {Group(pins[1].Pin)}　残り {Ui.Left(pins[1].End)}";
            _oldPin.Named($"前の PIN {pins[1].Pin}");
        }
        var port = _node.ControlEndPoint?.Port;
        var addresses = NodeHost.LanAddresses(_node.Profile);
        _here.Text = _sample is not null ? "会議室PC　192.0.2.10" : addresses.Count == 0 ? "ネットワークに接続されていません"
            : $"{_node.Profile.Name}　{string.Join("　", addresses)}{(port is null or 47600 ? "" : $"　ポート {port}")}";
        var link = _window is null ? "LANCAMERA:sample" : _node.PairingLinkText(_window);
        if (link == _drawn) return;
        _drawn = link;
        _qr.Source = link is null ? null : Ui.Draw(QrCode.Encode(link));
        _qr.Visibility = link is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void End()
    {
        var peer = _window!.PairedPeer;
        _open.Visibility = Visibility.Collapsed;
        _ended.Visibility = Visibility.Visible;
        _qr.Source = null;
        _result.Text = peer is not null ? $"{peer.DisplayName} を登録しました" : _window.ClosedReason == "attempts-exhausted" ? $"PIN の間違いが {PairingWindow.MaxAttempts} 回になったため、受付を終了しました" : "受付を終了しました";
        _result.Foreground = Ui.Res(peer is not null ? "Preview" : "Warn");
        _receive.Content = peer is null ? null : PairingPage.ReceiveChoice(_node, peer);
        _again.Content = peer is not null ? "もう 1 台登録する" : "もう一度待つ";
    }

    public void Close()
    {
        if (_window is { IsOpen: true }) _node.ClosePairing();
        _window = null;
        _open.Visibility = _ended.Visibility = Visibility.Collapsed;
        _qr.Source = null;
        _currentDigits = _previousDigits = "";
        _receive.Content = null;
    }

    private static string Group(string pin) => $"{pin[..3]} {pin[3..]}";
}

/// <summary>Connects to a waiting PC: chosen from the list, by its address, or by the QR code on its screen.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Leave() ends both.")]
internal sealed class ConnectPage : PairingPage
{
    private enum Step { Choose, Pin, Address, Camera, Scan, Done }

    private static readonly TimeSpan ScanLimit = TimeSpan.FromSeconds(60);
    private readonly LanCameraNode _node;
    private readonly Func<IReadOnlyList<DiscoveredDevice>> _found;
    private readonly bool _searches;
    private readonly WrapPanel _list = new();
    private readonly TextBlock _searching = Ui.Line("", sub: true);
    private readonly Button _scanButton;
    private readonly TextBlock _noCamera = Ui.Line("この PC に使えるカメラがないため、QR コードは読み取れません", sub: true);
    private readonly TextBox _host;
    private readonly TextBox _port = new TextBox { Width = 90, Text = "47600" }.Named("ポート");
    private readonly TextBox _pin = new TextBox { Width = 180, MaxLength = 12, FontSize = 24 }.Named("PIN");
    private readonly Button _pair = new() { Content = "登録する" };
    private readonly TextBlock _result = Ui.Line("");
    private readonly Image _picture = new() { Width = 640, Height = 360, Stretch = Stretch.Uniform };
    private readonly TextBlock _seen = Ui.Line("");
    private readonly Button _scanAgain;
    private CancellationTokenSource? _connecting;
    private Step _step;
    private DiscoveredDevice? _selected;
    private string _listed = "-";
    private QrScanner? _scanner;
    private LocalSource? _camera;
    private DateTime _scanEnds;
    private TrustedPeer? _paired;
    private bool _left;

    /// <param name="address">Known address (Wi-Fi Direct): only the PIN is missing.</param>
    public ConnectPage(LanCameraNode node, Func<IReadOnlyList<DiscoveredDevice>>? found = null, string? address = null)
    {
        _node = node;
        _found = found ?? node.PairingCandidates;
        _searches = found is not null || node.Profile is { DiscoveryEnabled: true, TestProfile: false };
        _host = new TextBox { Width = 220, Text = address ?? (node.Profile.TestProfile ? "127.0.0.1" : "") }.Named("相手のアドレス");
        _scanButton = Small("カメラで QR コードを読み取る", ChooseCamera);
        _scanAgain = Small("もう一度読み取る", () => { if (_camera is { } c) Scan(c); });
        _picture.Named("読み取り用のカメラの映像");
        _pair.Click += async (_, _) => await PairByPinAsync();
        _pin.KeyDown += async (_, e) => { if (e.Key == Key.Enter && _pair.IsEnabled) await PairByPinAsync(); };
        Go(address is null ? Step.Choose : Step.Address);
    }

    private void Go(Step step)
    {
        StopScan();
        _connecting?.Cancel();
        _connecting = null;
        _pair.IsEnabled = true;
        _step = step;
        Children.Clear();
        (_pin.Parent as Panel)?.Children.Clear();
        (_host.Parent as Panel)?.Children.Clear();
        Say("", true);
        switch (step)
        {
            case Step.Choose:
                Head("接続する PC を選ぶ");
                _selected = null;
                _listed = "-";
                Children.Add(Ui.Line($"相手の PC で「{AddPage.ScreenName}」を開いておきます", sub: true));
                if (_searches) Children.Add(_searching);
                Children.Add(_list);
                Children.Add(new Border { Height = 12 });
                Children.Add(_scanButton);
                Children.Add(_noCamera);
                Children.Add(Small("見つからないとき", () => Go(Step.Address)));
                break;
            case Step.Pin:
                Head($"{_selected!.Name} に接続する");
                AddPin();
                break;
            case Step.Address:
                Head("アドレスで接続する");
                Children.Add(new WrapPanel { Children = { Ui.Label("相手のアドレス"), _host, Ui.Label("ポート"), _port } });
                AddPin();
                break;
            case Step.Camera:
                Head("読み取りに使うカメラを選ぶ");
                foreach (var c in Cameras()) Children.Add(Small(c.DisplayName, () => Scan(c)));
                break;
            case Step.Scan:
                Head("相手の PC の QR コードを映す");
                Children.Add(new Border { Background = Brushes.Black, HorizontalAlignment = HorizontalAlignment.Left, Child = Free(_picture) });
                Children.Add(_seen);
                break;
            case Step.Done:
                Head("登録が終わりました");
                Children.Add(ReceiveChoice(_node, _paired!));
                Children.Add(Small("もう 1 台登録する", () => Go(Step.Choose)));
                break;
        }
        // The answer stands above what can be done next.
        Children.Insert(step == Step.Done ? 0 : Children.Count, _result);
        if (step == Step.Scan) Children.Add(_scanAgain);
        Refresh();
        if (step == Step.Pin) _pin.Focus();
    }

    private static T Free<T>(T element) where T : FrameworkElement
    {
        if (element.Parent is Border b) b.Child = null;
        return element;
    }

    private void AddPin()
    {
        _pin.Text = "";
        Children.Add(Ui.Line("相手の PC に出ている PIN を入力します", sub: true));
        (_pair.Parent as Panel)?.Children.Clear();
        Children.Add(new WrapPanel { Children = { _pin, _pair } });
    }

    public override bool GoBack()
    {
        if (_step is Step.Choose or Step.Done) return false;
        Go(Step.Choose);
        return true;
    }

    public override void Leave()
    {
        _left = true;
        StopScan();
        _connecting?.Cancel();
    }

    private void Say(string text, bool ok)
    {
        _result.Text = text;
        _result.Foreground = Ui.Res(ok ? "Preview" : "Warn");
        _result.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------------------------------------------------------------- PIN

    private async Task PairByPinAsync()
    {
        var (host, number) = (_host.Text.Trim(), 0);
        if (_step == Step.Pin && _selected is { } device) (host, number) = (device.ControlEndPoint.Address.ToString(), device.ControlEndPoint.Port);
        else if (!int.TryParse(_port.Text, out number) || number is < 1 or > 65535) { Say("ポート番号を確認してください", false); return; }
        if (host.Length == 0) { Say("相手のアドレスを入力してください", false); return; }
        var pin = new string([.. _pin.Text.Normalize(System.Text.NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c))]);
        if (pin.Length != 6 || !pin.All(char.IsAsciiDigit)) { Say("相手の PC に表示された 6桁の PIN を入力してください", false); return; }
        await PairAsync(ct => _node.PairWithAsync(host, number, pin, ct), byCode: false);
    }

    private async Task PairAsync(Func<CancellationToken, Task<TrustedPeer>> pair, bool byCode)
    {
        _pair.IsEnabled = false;
        Say("接続中…", true);
        var mine = _connecting = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        bool Gone() => _left || !ReferenceEquals(mine, _connecting);
        try
        {
            var peer = await pair(mine.Token);
            if (Gone()) return;
            _paired = peer;
            Go(Step.Done);
            Say($"{peer.DisplayName} を登録しました", true);
        }
        catch (PairingFailedException ex)
        {
            if (!Gone()) Say(Explain(ex, byCode), false);
        }
        catch (Exception ex) when (ex is TransportAuthenticationException or TransportProtocolException or System.Net.Sockets.SocketException or System.IO.IOException or OperationCanceledException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            if (Gone()) return;
            RuntimeLog.Warn($"pairing: {ex.GetType().Name}");
            Say(ex is OperationCanceledException or TimeoutException ? "応答がありません。相手の PC で LanCamera が動いているか確認してください" : "接続できませんでした。相手の PC とアドレスを確認してください", false);
        }
        finally
        {
            if (!Gone())
            {
                _connecting = null;
                _pair.IsEnabled = true;
                _scanAgain.Visibility = _step == Step.Scan ? Visibility.Visible : Visibility.Collapsed;
            }
            mine.Dispose();
        }
    }

    private static string Explain(PairingFailedException ex, bool byCode) => ex.Reason switch
    {
        "channel-binding" => "通信が中継されている可能性があるため中止しました",
        "same-device" => "この PC の QR コードです。相手の PC の QR コードを読み取ってください",
        "different-device" => "QR コードと違う PC が応答しました。相手の PC で QR コードを表示し直してください",
        "no-address" => "QR コードに接続先がありません",
        _ when byCode => "QR コードの期限が切れています。相手の PC の画面で新しい QR コードを読み取ってください",
        "wrong-pin" => $"PIN が違います（残り {ex.RemainingAttempts} 回）",
        _ => $"相手の PC で「{AddPage.ScreenName}」を開いてから、もう一度押してください",
    };

    // ---------------------------------------------------------------- QR code

    /// <summary>Only cameras of this PC: a code seen by another PC or a phone is not read.</summary>
    private List<LocalSource> Cameras() => [.. _node.Sources.Sources.Where(s => s.Usable)];

    private void ChooseCamera()
    {
        var cameras = Cameras();
        if (cameras.Count == 1) Scan(cameras[0]);
        else if (cameras.Count > 1) Go(Step.Camera);
    }

    private void Scan(LocalSource camera)
    {
        Go(Step.Scan);
        _camera = camera;
        _picture.Source = null;
        _scanAgain.Visibility = Visibility.Collapsed;
        _scanEnds = DateTime.UtcNow + ScanLimit;
        var sink = new MonitorSink(_picture, Dispatcher);
        var scanner = _scanner = new QrScanner(camera);
        scanner.Picture += sink.Push;
        scanner.Found += text => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(scanner, _scanner)) OnCode(text); });
        scanner.Failed += () => Dispatcher.BeginInvoke(() => { if (ReferenceEquals(scanner, _scanner)) EndScan("カメラを開けませんでした。他のアプリが使っていないか確認してください"); });
        scanner.Start();
        Refresh();
    }

    private void OnCode(string text)
    {
        if (PairingLink.Parse(text) is not { } link) { Say("LanCamera の QR コードではありません", false); return; }
        StopScan();
        _ = PairAsync(ct => _node.PairWithAsync(link, ct), byCode: true);
    }

    private void EndScan(string why)
    {
        StopScan();
        Say(why, false);
        _scanAgain.Visibility = Visibility.Visible;
    }

    private void StopScan()
    {
        _scanner?.Dispose();
        _scanner = null;
        _seen.Text = "";
    }

    // ---------------------------------------------------------------- refresh

    public override void Refresh()
    {
        switch (_step)
        {
            case Step.Choose:
                var any = Cameras().Count > 0;
                _scanButton.IsEnabled = any;
                _noCamera.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
                if (_searches) RefreshList();
                break;
            case Step.Scan when _scanner is not null && _camera is { } camera:
                if (DateTime.UtcNow > _scanEnds) { EndScan("QR コードを読み取れませんでした。PIN でも接続できます"); break; }
                var onAir = _node.Switcher?.Snapshot().Program.Inputs.Contains(_node.LocalInput(camera.Key)) == true;
                var sent = _node.Subscriptions.Snapshot().Any(s => s.CameraKey == camera.Key);
                _seen.Text = sent ? "このカメラの映像は配信中です。QR コードも相手に映ります" : onAir ? "このカメラは本番に使用中です。QR コードも本番に映ります" : "";
                _seen.Foreground = Ui.Res("Warn");
                break;
        }
    }

    private void RefreshList()
    {
        var found = _found().OrderBy(d => d.Name, StringComparer.CurrentCulture).ThenBy(d => d.DeviceId, StringComparer.Ordinal).ToList();
        _searching.Text = found.Count == 0 ? "同じ LAN の PC を探しています…" : "";
        _searching.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var sig = string.Join("|", found.Select(d => $"{d.DeviceId}{d.Name}{d.ControlEndPoint}"));
        if (sig == _listed) return;
        _listed = sig;
        _list.Children.Clear();
        foreach (var d in found)
        {
            var b = new Button { Content = $"{d.Name}　{d.ControlEndPoint.Address}" };
            b.Click += (_, _) => { _selected = d; Go(Step.Pin); };
            _list.Children.Add(b);
        }
    }

    /// <summary>Verification aid: the first button of the list is pressed.</summary>
    internal void ChooseFirst() => _list.Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    /// <summary>Verification aid.</summary>
    internal void ScanFirst() => Scan(Cameras()[0]);
}
