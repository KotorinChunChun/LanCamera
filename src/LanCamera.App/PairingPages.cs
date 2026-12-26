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

    protected static Button Choice(string text, Action act)
    {
        var button = new Button { Content = text, MinWidth = 360, FontSize = 20, Padding = new Thickness(20, 14, 20, 14), HorizontalAlignment = HorizontalAlignment.Left };
        button.Click += (_, _) => act();
        return button;
    }

    protected static Button Small(string text, Action act)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        button.Click += (_, _) => act();
        return button;
    }

    /// <summary>Said after a registration: it only allows the connection. Receiving is a choice of its own, off at first.</summary>
    protected static UIElement ReceiveChoice(LanCameraNode node, TrustedPeer peer) => node.Switcher is null ? new Border()
        : new CheckBox { Content = $"{peer.DisplayName} の映像を受信する", IsChecked = node.IsReceiving(peer.DeviceId), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 8) }
            .OnTicked(on => node.SetReceiving(peer.DeviceId, on));
}

/// <summary>The three ways to add something.</summary>
internal sealed class AddMenu : PairingPage
{
    public const string ConnectName = "デスクトップアプリへ接続する";
    public const string WaitName = "デスクトップアプリからの接続を待つ";
    public const string BrowserName = "ブラウザーからの接続を待つ";

    public AddMenu(Action connect, Action wait, Action? browser)
    {
        Head("追加");
        Children.Add(Ui.Heading("自分から接続する"));
        Children.Add(Choice(ConnectName, connect));
        Children.Add(Ui.Heading("相手からの接続を受ける"));
        Children.Add(Choice(WaitName, wait));
        if (browser is not null) Children.Add(Choice(BrowserName, browser));
    }
}

internal sealed class BrowserPage : PairingPage
{
    private readonly BrowserPairingPanel _panel;

    public BrowserPage(NodeHost host)
    {
        Head(AddMenu.BrowserName);
        _panel = new BrowserPairingPanel(host);
        if (host.Node.JoinLink is not { } link)
        {
            Children.Add(_panel);
            _ = _panel.ShowAsync();
            return;
        }
        var qr = new Image { Source = Ui.Draw(QrCode.Encode(link)), Width = 280, Height = 280, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8) }.Named("SharePoint の QR コード");
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        Children.Add(Ui.Heading("SharePoint のページから"));
        Children.Add(qr);
        Children.Add(Ui.Line("スマホで読み取り、会社のアカウントでサインインします", sub: true));
        Children.Add(Ui.Heading("この PC に直接"));
        Children.Add(_panel);
    }

    public override void Refresh() => _panel.Refresh();
}

/// <summary>A PIN and a QR code for another PC. The waiting lasts as long as this screen.</summary>
internal sealed class WaitPage : PairingPage
{
    private readonly LanCameraNode _node;
    private readonly Func<IReadOnlyList<(string Pin, DateTimeOffset End)>>? _sample;
    private readonly TextBlock _pin = new() { FontSize = 48, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _left = Ui.Line("", sub: true);
    private readonly TextBlock _oldPin = new() { FontSize = 22, Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBlock _oldLeft = Ui.Line("", sub: true);
    private readonly TextBlock _here = Ui.Line("");
    private readonly Image _qr = new() { Width = 280, Height = 280, Margin = new Thickness(0, 0, 24, 8) };
    private readonly DockPanel _open;
    private readonly StackPanel _ended = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _result = new() { FontSize = 22, TextWrapping = TextWrapping.Wrap };
    private readonly ContentControl _receive = new() { Focusable = false };
    private readonly Button _again;
    private PairingWindow? _window;
    private string? _drawn;

    /// <param name="sample">Verification aid: made-up PINs instead of a real window.</param>
    public WaitPage(LanCameraNode node, Func<IReadOnlyList<(string, DateTimeOffset)>>? sample = null)
    {
        _node = node;
        _sample = sample;
        RenderOptions.SetBitmapScalingMode(_qr, BitmapScalingMode.NearestNeighbor);
        _qr.Named("接続用の QR コード");
        DockPanel.SetDock(_qr, Dock.Left);
        _open = new DockPanel // the text wraps beside the code, so that both PINs are seen in the smallest window
        {
            Children = { _qr, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Ui.Line($"相手の PC の「{AddMenu.ConnectName}」で、QR コードを読み取るか PIN を入力します", sub: true), _pin, _left, _oldPin, _oldLeft } } },
        };
        _again = Small("もう 1 台登録する", Begin);
        _ended.Children.Add(_result);
        _ended.Children.Add(_receive);
        _ended.Children.Add(_again);
        Children.Add(_open);
        Children.Add(_ended);
        Children.Add(_here);
        Begin();
    }

    private void Begin()
    {
        Head("デスクトップアプリからの接続を待っています");
        if (_sample is null) _window = _node.WaitForPairing();
        _drawn = null;
        _open.Visibility = Visibility.Visible;
        _ended.Visibility = Visibility.Collapsed;
        Refresh();
    }

    public override void Refresh()
    {
        var pins = _sample?.Invoke() ?? [.. _window!.Pins.Select(p => (p.Pin, p.ExpiresAt))];
        if (pins.Count == 0) { End(); return; }
        _pin.Text = Group(pins[0].Pin);
        _pin.Named($"PIN {pins[0].Pin}");
        _left.Text = "残り " + Left(pins[0].End);
        var old = pins.Count > 1;
        _oldPin.Visibility = _oldLeft.Visibility = old ? Visibility.Visible : Visibility.Collapsed;
        if (old)
        {
            _oldPin.Text = $"前の PIN {Group(pins[1].Pin)}";
            _oldPin.Named($"前の PIN {pins[1].Pin}");
            _oldLeft.Text = "残り " + Left(pins[1].End);
        }
        var port = _node.ControlEndPoint?.Port;
        var addresses = NodeHost.LanAddresses(_node.Profile);
        _here.Text = addresses.Count == 0 ? "ネットワークに接続されていません"
            : $"この PC：{_node.Profile.Name}　{string.Join("　", addresses)}{(port is null or 47600 ? "" : $"　ポート {port}")}";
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
        _drawn = null;
        _qr.Source = null;
        _here.Text = "";
        if (peer is not null) Head("登録が終わりました");
        else Head("受付を終了しました");
        _result.Text = peer is not null ? $"{peer.DisplayName} を登録しました" : _window.ClosedReason == "attempts-exhausted" ? $"PIN の間違いが {PairingWindow.MaxAttempts} 回になったため、受付を終了しました" : "受付を終了しました";
        _result.Foreground = Ui.Res(peer is not null ? "Preview" : "Warn");
        _receive.Content = peer is null ? null : ReceiveChoice(_node, peer);
        _again.Content = peer is not null ? "もう 1 台登録する" : "もう一度待つ";
    }

    public override void Leave()
    {
        if (_window is { IsOpen: true }) _node.ClosePairing();
    }

    private static string Group(string pin) => $"{pin[..3]} {pin[3..]}";

    private static string Left(DateTimeOffset end)
    {
        var s = Ui.SecondsLeft(end);
        return s >= 60 ? $"{s / 60}分{s % 60:00}秒" : $"{s}秒";
    }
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
                Children.Add(Ui.Line($"相手の PC で「{AddMenu.WaitName}」を開いておきます", sub: true));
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
        _ => $"相手の PC で「{AddMenu.WaitName}」を開いてから、もう一度押してください",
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
