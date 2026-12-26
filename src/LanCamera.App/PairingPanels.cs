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

/// <summary>Shows the QR code, the six digits and the address for a browser. Switches the page on when needed.</summary>
internal sealed class BrowserPairingPanel : StackPanel
{
    private readonly NodeHost _host;
    private readonly Button _show = new() { Content = "QR コードを表示（2分）", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _status = Ui.Line("");
    private readonly Image _qr = new() { Width = 260, Height = 260, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 16, 4) };
    private readonly TextBlock _code = new() { FontSize = 28 };
    private readonly WrapPanel _addresses = new();
    private readonly TextBox _address = new() { IsReadOnly = true, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly WrapPanel _panel;
    private PairingCode? _pairing;
    private Uri? _selected;
    private HashSet<string> _before = [];

    public BrowserPairingPanel(NodeHost host)
    {
        _host = host;
        RenderOptions.SetBitmapScalingMode(_qr, BitmapScalingMode.NearestNeighbor);
        _qr.Named("登録用の QR コード");
        _address.Named("ブラウザーで開くアドレス");
        _panel = new WrapPanel
        {
            Visibility = Visibility.Collapsed,
            Children = { _qr, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _code, Ui.Line("読み取れないときは、次のアドレスを開いてコードを入力します", sub: true), _address, _addresses, Ui.Line("証明書の警告が出たら、詳細から接続を続けてください", sub: true) } } },
        };
        _show.Click += async (_, _) => await ShowAsync();
        Children.Add(_show);
        Children.Add(_status);
        Children.Add(_panel);
        _status.Visibility = Visibility.Collapsed;
    }

    public async Task ShowAsync()
    {
        _show.IsEnabled = false;
        try
        {
            if (!await _host.EnableRemoteAsync() || _host.Remote is not { } remote) { Say(_host.RemoteError ?? "ブラウザー用のページを開始できませんでした", false); return; }
            var addresses = _host.RemoteAddresses();
            if (addresses.Count == 0) { Say("ネットワークに接続されていません", false); return; }
            _before = [.. remote.Devices.Select(d => d.Id)];
            _pairing = remote.OpenPairing(TimeSpan.FromMinutes(2));
            _addresses.Children.Clear();
            if (addresses.Count > 1)
                foreach (var a in addresses)
                {
                    var pick = new Button { Content = a.Host };
                    pick.Click += (_, _) => Select(a);
                    _addresses.Children.Add(pick);
                }
            _status.Visibility = Visibility.Collapsed;
            _panel.Visibility = Visibility.Visible;
            Select(addresses[0]);
            Refresh();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or System.Security.Cryptography.CryptographicException)
        {
            RuntimeLog.Error("browser page", ex);
            Say("ブラウザー用のページを開始できませんでした", false);
        }
        finally
        {
            _show.IsEnabled = true;
        }
    }

    private void Say(string text, bool ok)
    {
        _status.Text = text;
        _status.Foreground = Ui.Res(ok ? "Preview" : "Warn");
        _status.Visibility = Visibility.Visible;
        _panel.Visibility = Visibility.Collapsed;
        _pairing = null;
        _qr.Source = null;
    }

    private void Select(Uri address)
    {
        _selected = address;
        _address.Text = address.ToString();
        foreach (Button b in _addresses.Children) b.BorderBrush = Ui.Res((string)b.Content == address.Host ? "Accent" : "Line");
        if (_pairing is { } p) _qr.Source = Ui.Draw(QrCode.Encode(NodeHost.RegistrationLink(address, p.Code)));
    }

    public void Refresh()
    {
        if (_pairing is not { } p || _selected is null) return;
        if (_host.Remote?.Devices.FirstOrDefault(d => !_before.Contains(d.Id)) is { } added) { Say($"{added.Label} を登録しました", true); return; }
        var left = Ui.SecondsLeft(p.ExpiresAt);
        if (left == 0) { Say("時間切れです。もう一度表示してください", false); return; }
        _code.Text = $"コード {p.Code}　残り {left} 秒";
    }
}
