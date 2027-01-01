using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanCamera.Core;
using LanCamera.Remote;
using LanCamera.Runtime;

namespace LanCamera.App;

internal static class Ui
{
    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    public static TextBlock Line(string text, bool sub = false) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Res(sub ? "SubText" : "Text"), Margin = new Thickness(0, 2, 0, 2) };
    public static TextBlock Heading(string text) => new() { Text = text, FontSize = 18, Margin = new Thickness(0, 14, 0, 4), Foreground = Res("Accent") };
    public static TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0), Foreground = Res("SubText") };
    public static T Named<T>(this T element, string name) where T : DependencyObject
    {
        AutomationProperties.SetName(element, name);
        return element;
    }
    /// <summary>Reacts to every way of ticking. Click is not raised by assistive technology (UI Automation).</summary>
    public static CheckBox OnTicked(this CheckBox box, Action<bool> set)
    {
        box.Checked += (_, _) => set(true);
        box.Unchecked += (_, _) => set(false);
        return box;
    }
    public static int SecondsLeft(DateTimeOffset end) => Math.Max(0, (int)Math.Ceiling((end - DateTimeOffset.UtcNow).TotalSeconds));

    public static FrameworkElement WithCopy(FrameworkElement field, string label, Func<string> value)
    {
        var copy = new Button
        {
            Content = "Copy", ToolTip = label + "をコピー", FontSize = 13, Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MinWidth = 52
        }.Named(label + "をコピー");
        var reset = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        reset.Tick += (_, _) => { reset.Stop(); copy.Content = "Copy"; };
        if (field is TextBox box)
        {
            void Sync()
            {
                reset.Stop();
                copy.Content = "Copy";
                copy.IsEnabled = !string.IsNullOrWhiteSpace(value());
            }
            box.TextChanged += (_, _) => Sync();
            Sync();
        }
        copy.Click += (_, _) =>
        {
            reset.Stop();
            var text = value();
            if (string.IsNullOrWhiteSpace(text)) return;
            try
            {
                Clipboard.SetText(text);
                copy.Content = "済み";
            }
            catch (System.Runtime.InteropServices.ExternalException) { copy.Content = "失敗"; }
            reset.Start();
        };
        DockPanel.SetDock(copy, Dock.Right);
        return new DockPanel { Children = { copy, field } };
    }

    /// <summary>「有効」「無効」. The returned action shows a state without setting it.</summary>
    public static (FrameworkElement Element, Action<bool> Show) OnOff(string name, bool on, Action<bool> set)
    {
        var group = Guid.NewGuid().ToString("N");
        var showing = false;
        RadioButton Choice(string text, bool value)
        {
            var choice = new RadioButton { Content = text, GroupName = group, Foreground = Res("Text"), FontSize = 16, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 14, 6), IsChecked = on == value }.Named($"{name} {text}");
            choice.Checked += (_, _) => { if (!showing) set(value); };
            return choice;
        }
        var (yes, no) = (Choice("有効", true), Choice("無効", false));
        return (new WrapPanel { Children = { yes, no } }, state =>
        {
            var wanted = state ? yes : no;
            if (wanted.IsChecked == true) return;
            showing = true;
            wanted.IsChecked = true;
            showing = false;
        });
    }

    /// <summary>「9分58秒」.</summary>
    public static string Left(DateTimeOffset end)
    {
        var s = SecondsLeft(end);
        return s >= 60 ? $"{s / 60}分{s % 60:00}秒" : $"{s}秒";
    }

    /// <summary>A place for a QR code: as wide as its column, up to the size that is easy to read.</summary>
    public static Image QrImage(string name)
    {
        var image = new Image { MaxWidth = 260, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 6) }.Named(name);
        image.SetBinding(FrameworkElement.MaxHeightProperty, new Binding(nameof(ScrollViewer.ActualHeight))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ScrollViewer), 1),
            Converter = new QrHeight(), Mode = BindingMode.OneWay, FallbackValue = 260d
        });
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        return image;
    }

    // Leave enough room for the address and the certificate button even in a 900x600 window.
    private sealed class QrHeight : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is double height ? Math.Clamp(height - 260, 168, 260) : 260d;
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            Binding.DoNothing;
    }

    /// <summary>Black on white with the four-module margin that readers need, whatever the theme.</summary>
    public static BitmapSource Draw(QrCode qr)
    {
        const int quiet = 4;
        var size = qr.Size + quiet * 2;
        var pixels = new byte[size * size];
        Array.Fill(pixels, (byte)255);
        for (var y = 0; y < qr.Size; y++)
            for (var x = 0; x < qr.Size; x++)
                if (qr[x, y]) pixels[(y + quiet) * size + x + quiet] = 0;
        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Gray8, null, pixels, size);
        bmp.Freeze();
        return bmp;
    }
}

/// <summary>
/// 「解除」 and the like: the first press asks 「もう一度押すと解除」 on the button itself, the second one within four
/// seconds does it. A double click is one press.
/// </summary>
internal static class TwoStep
{
    private static Action? _disarm;

    /// <summary>Lists are not rebuilt while a button waits for its second press.</summary>
    public static bool Armed => _disarm is not null;

    public static Button Create(string text, string target, Action act)
    {
        var button = new Button { Content = text }.Named($"{text} {target}");
        var armedAt = 0L;
        button.Click += (_, _) =>
        {
            if (armedAt != 0)
            {
                if (Environment.TickCount64 - armedAt < System.Windows.Forms.SystemInformation.DoubleClickTime) return;
                _disarm?.Invoke();
                act();
                return;
            }
            _disarm?.Invoke(); // another one was waiting
            armedAt = Environment.TickCount64;
            button.Content = $"もう一度押すと{text}";
            button.BorderBrush = Ui.Res("Warn");
            button.Named($"もう一度押すと{text} {target}");
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            void Disarm()
            {
                timer.Stop();
                armedAt = 0;
                button.Content = text;
                button.BorderBrush = Ui.Res("Line");
                button.Named($"{text} {target}");
                _disarm = null;
            }
            _disarm = Disarm;
            timer.Tick += (_, _) => Disarm();
            timer.Start();
        };
        return button;
    }
}

/// <summary>
/// Used or expired codes rotate automatically. Too many wrong guesses stop this registration session.
/// </summary>
internal sealed class BrowserPairingPanel : StackPanel
{
    private static readonly TimeSpan Life = TimeSpan.FromMinutes(10);
    private readonly NodeHost _host;
    private readonly Image _qr = Ui.QrImage("登録用の QR コード");
    private readonly TextBlock _code = new() { FontSize = 28, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _left = Ui.Line("", sub: true);
    private readonly TextBox _address = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _guideAddress = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
    private readonly WrapPanel _addresses = new();
    private readonly StackPanel _shown;
    private readonly TextBlock _status = Ui.Line("");
    private readonly TextBlock _fingerprint = Ui.Line("");
    private RemoteControlHost? _remote;
    private PairingCode? _pairing;
    private string _built = "";
    private Uri? _selected;
    private HashSet<string> _before = [];
    private int _goneTicks;
    private bool _stopped;
    private readonly bool _sample;
    public StackPanel Guide { get; }
    public Button Help { get; } = new() { Content = "証明書の確認手順", HorizontalAlignment = HorizontalAlignment.Left };
    public bool ShowingCode => _shown.Visibility == Visibility.Visible;

    public BrowserPairingPanel(NodeHost host, Action openGuide, bool sample)
    {
        _host = host;
        _sample = sample;
        _address.Named("ブラウザーで開くアドレス");
        _guideAddress.Named("ブラウザーで開くアドレス");
        _fingerprint.FontFamily = new FontFamily("Consolas");
        _fingerprint.FontSize = 20;
        Guide = new StackPanel { Children =
        {
            Ui.Heading("1. 接続先を確認"),
            Ui.Line("ブラウザーに表示された接続先が次のアドレスと一致するか確認します。"),
            Ui.WithCopy(_guideAddress, "LAN URL", () => _guideAddress.Text),
            Ui.Heading("2. 証明書を照合"),
            Ui.Line("ブラウザーで証明書の詳細を開き、SHA-256 の指紋を先頭から64桁すべて照合します。"),
            Ui.Line("このPCの証明書の指紋（SHA-256）", sub: true), _fingerprint,
            Ui.Heading("3. 登録画面に戻る"),
            Ui.Line("両方が一致したら左上の「登録画面に戻る」を押します。"),
            Ui.Line("違う場合や確認できない場合は接続を中止し、管理者に確認してください。")
        } };
        Help.Click += (_, _) => openGuide();
        _shown = new StackPanel { Children =
        {
            _qr, Ui.WithCopy(_code, "登録コード", () => _pairing?.Code ?? ""), _left,
            Ui.WithCopy(_address, "LAN URL", () => _address.Text), _addresses, Help
        } };
        Children.Add(_shown);
        Children.Add(_status);
        Say("", true);
        if (_sample)
        {
            // Documentation image only. No working pairing link, live code or local address.
            _address.Text = _guideAddress.Text = "https://192.0.2.10:47602/";
            _code.Text = "コード 123456";
            _left.Text = "残り 9分42秒";
            _qr.Source = Ui.Draw(QrCode.Encode("LANCAMERA:sample"));
            SetFingerprint("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF");
        }
        else Refresh();
    }

    public async Task SetEnabledAsync(bool on)
    {
        _stopped = false;
        Say("", true);
        try { if (on) await _host.EnableRemoteAsync(); else await _host.DisableRemoteAsync(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or System.Security.Cryptography.CryptographicException) { RuntimeLog.Error("browser page", ex); }
        Refresh();
    }

    public void Close()
    {
        if (_pairing is not null) _remote?.ClosePairing(_pairing);
        (_remote, _pairing) = (null, null);
    }

    private void Say(string text, bool ok)
    {
        _status.Text = text;
        _status.Foreground = Ui.Res(ok ? "Preview" : "Warn");
        _status.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Show(bool code)
    {
        _shown.Visibility = code ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetFingerprint(string hash)
    {
        static string Row(string line) => string.Join(" ", line.Chunk(8).Select(group => new string(group)));
        _fingerprint.Text = hash.Length == 64
            ? Row(hash[..32]) + "\n" + Row(hash[32..])
            : "この接続では証明書を使用していません。";
        _fingerprint.Named(hash.Length == 64 ? hash : _fingerprint.Text);
    }

    private void Issue()
    {
        if (_host.Remote is not { } remote || _host.RemoteAddresses() is not { Count: > 0 } addresses) return;
        _before = [.. remote.Devices.Select(d => d.Id)];
        SetFingerprint(remote.CertificateFingerprint);
        (_remote, _pairing, _goneTicks) = (remote, remote.OpenPairing(Life), 0);
        var built = string.Join(",", addresses);
        if (built != _built)
        {
            _built = built;
            _selected = addresses[0];
            _addresses.Children.Clear();
            if (addresses.Count > 1)
                foreach (var a in addresses)
                {
                    var pick = new Button { Content = a.Host };
                    pick.Click += (_, _) => Select(a);
                    _addresses.Children.Add(pick);
                }
        }
        Select(_selected!);
        Tell();
        Show(code: true);
    }

    private void Select(Uri address)
    {
        _selected = address;
        _address.Text = _guideAddress.Text = address.ToString();
        foreach (Button b in _addresses.Children) b.BorderBrush = Ui.Res((string)b.Content == address.Host ? "Accent" : "Line");
        if (_pairing is { } p) _qr.Source = Ui.Draw(QrCode.Encode(NodeHost.RegistrationLink(address, p.Code)));
    }

    private void Tell()
    {
        if (_pairing is not { } p) return;
        _code.Text = $"コード {p.Code}";
        _left.Text = $"残り {Ui.Left(p.ExpiresAt)}";
    }

    public void Refresh()
    {
        if (_sample) return;
        if (!_host.Node.Profile.RemoteControlEnabled) { Close(); Show(code: false); return; }
        var addresses = _host.RemoteAddresses();
        if (_host.Remote is not { } remote || addresses.Count == 0)
        {
            Close();
            Say(_host.RemoteError ?? "ネットワークに接続されていません", false);
            Show(code: false);
            return;
        }
        if (_stopped) return;
        if (_pairing is not { } p || remote != _remote || string.Join(",", addresses) != _built) { Say("", true); Issue(); return; }
        // Devices of the SharePoint page register without this code.
        if (remote.Devices.FirstOrDefault(d => !d.FromPage && !_before.Contains(d.Id)) is { } added) { Say($"{added.Label} を登録しました", true); Issue(); return; }
        if (Ui.SecondsLeft(p.ExpiresAt) == 0) { Issue(); return; }
        if (remote.IsPairingOpen(p)) { Tell(); return; }
        // Used just now and not in the list yet, or closed after too many wrong codes.
        if (++_goneTicks < 4) return;
        _stopped = true;
        Say("コードの間違いが続いたため、受付を終了しました", false);
        _status.Text += "。再開するには追加画面を開き直してください。";
        Show(code: false);
    }
}
