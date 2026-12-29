using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
        copy.Click += (_, _) =>
        {
            reset.Stop();
            var text = value();
            try
            {
                if (text.Length != 0) Clipboard.SetText(text);
                copy.Content = text.Length == 0 ? "空欄" : "済み";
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
        var image = new Image { MaxWidth = 260, MaxHeight = 260, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 6) }.Named(name);
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        return image;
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

    public BrowserPairingPanel(NodeHost host)
    {
        _host = host;
        _address.Named("ブラウザーで開くアドレス");
        var registration = new StackPanel { Children = { _qr, Ui.WithCopy(_code, "登録コード", () => _pairing?.Code ?? ""),
            _left } };
        var guide = new StackPanel { Visibility = Visibility.Collapsed, Children =
        {
            Ui.Line("1. ブラウザーに表示された接続先が上のアドレスと一致するか確認します。"),
            Ui.Line("2. 接続先の証明書の詳細を開き、SHA-256 の指紋を下の値と照合します。"),
            Ui.Line("このPCの証明書の指紋（SHA-256）", sub: true), _fingerprint,
            Ui.Line("3. 両方が一致したら登録画面に戻ります。違う場合や確認できない場合は接続を中止し、管理者に確認してください。")
        } };
        var help = new Button { Content = "証明書の確認手順", HorizontalAlignment = HorizontalAlignment.Left };
        void ShowGuide(bool open)
        {
            guide.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            registration.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
            help.Content = open ? "登録画面に戻る" : "証明書の確認手順";
        }
        help.Click += (_, _) => ShowGuide(guide.Visibility != Visibility.Visible);
        _shown = new StackPanel { Children = { registration, Ui.WithCopy(_address, "LAN URL", () => _address.Text), _addresses, guide, help } };
        _shown.IsVisibleChanged += (_, _) => { if (!_shown.IsVisible) ShowGuide(false); };
        Children.Add(_shown);
        Children.Add(_status);
        Say("", true);
        Refresh();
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

    private void Issue()
    {
        if (_host.Remote is not { } remote || _host.RemoteAddresses() is not { Count: > 0 } addresses) return;
        _before = [.. remote.Devices.Select(d => d.Id)];
        _fingerprint.Text = string.IsNullOrEmpty(remote.CertificateFingerprint)
            ? "この接続では証明書を使用していません。" : remote.CertificateFingerprint;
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
        _address.Text = address.ToString();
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
