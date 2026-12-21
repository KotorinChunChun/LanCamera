using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanCamera.Core;
using LanCamera.Remote;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;
using LanCamera.Transport;

namespace LanCamera.App;

internal static class Ui
{
    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];
    public static TextBlock Line(string text, bool sub = false) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Res(sub ? "SubText" : "Text"), Margin = new Thickness(0, 2, 0, 2) };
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
}

/// <summary>Registers another PC with the app: shows a PIN here, or enters the PIN shown there. Used by 「＋」 and the settings.</summary>
internal sealed class PcPairingPanel : StackPanel
{
    private readonly LanCameraNode _node;
    private readonly TextBlock _pin = new() { FontSize = 28, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _result = new() { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _address;
    private PairingWindow? _window;

    public PcPairingPanel(LanCameraNode node)
    {
        _node = node;
        HostBox = new TextBox { Width = 200, Text = node.Profile.TestProfile ? "127.0.0.1" : "" }.Named("相手のアドレス");
        var open = new Button { Content = "この PC の PIN を表示（2分）", HorizontalAlignment = HorizontalAlignment.Left };
        open.Click += (_, _) => { _window = _node.OpenPairing(TimeSpan.FromMinutes(2)); Refresh(); };
        _address = Ui.Line("", sub: true);
        Children.Add(new WrapPanel { Children = { open, _pin } });
        Children.Add(_address);

        var port = new TextBox { Width = 90, Text = "47600" }.Named("ポート");
        var pin = new TextBox { Width = 120, MaxLength = 12 }.Named("PIN");
        var pair = new Button { Content = "登録する" };
        pair.Click += async (_, _) =>
        {
            if (!int.TryParse(port.Text, out var number) || number is < 1 or > 65535) { Show("ポート番号を確認してください", false); return; }
            if (HostBox.Text.Trim().Length == 0) { Show("相手のアドレスを入力してください", false); return; }
            pair.IsEnabled = false;
            Show("接続中…", true);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var p = await _node.PairWithAsync(HostBox.Text.Trim(), number, pin.Text.Trim(), cts.Token);
                Show($"{p.DisplayName} を登録しました", true);
                pin.Text = "";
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
        Children.Add(new WrapPanel { Children = { Ui.Label("相手のアドレス"), HostBox, Ui.Label("ポート"), port, Ui.Label("PIN"), pin, pair, _result } });
        Refresh();
    }

    public TextBox HostBox { get; }

    private void Show(string text, bool ok)
    {
        _result.Text = text;
        _result.Foreground = Ui.Res(ok ? "Preview" : "Warn");
    }

    public void Refresh()
    {
        if (_window is { IsOpen: true } w)
        {
            _pin.Text = $"PIN {w.Pin}　残り {Ui.SecondsLeft(w.ExpiresAt)} 秒";
            var port = _node.ControlEndPoint?.Port;
            _address.Text = "この PC のアドレス: " + string.Join("　", NodeHost.LanAddresses(_node.Profile).Select(a => a.ToString()).DefaultIfEmpty("なし")) + (port is null or 47600 ? "" : $"　ポート {port}");
        }
        else
        {
            _pin.Text = _window is null ? "" : _window.ClosedReason == "paired" ? "登録されました" : "受付を終了しました";
            _address.Text = "";
        }
        _address.Visibility = _address.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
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
        if (_pairing is { } p) _qr.Source = Draw(QrCode.Encode(NodeHost.RegistrationLink(address, p.Code)));
    }

    /// <summary>Black on white with the four-module margin that readers need, whatever the theme.</summary>
    private static BitmapSource Draw(QrCode qr)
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

    public void Refresh()
    {
        if (_pairing is not { } p || _selected is null) return;
        if (_host.Remote?.Devices.FirstOrDefault(d => !_before.Contains(d.Id)) is { } added) { Say($"{added.Label} を登録しました", true); return; }
        var left = Ui.SecondsLeft(p.ExpiresAt);
        if (left == 0) { Say("時間切れです。もう一度表示してください", false); return; }
        _code.Text = $"コード {p.Code}　残り {left} 秒";
    }
}
