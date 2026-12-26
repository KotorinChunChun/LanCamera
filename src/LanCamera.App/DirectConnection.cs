using System.Windows;
using System.Windows.Controls;
using LanCamera.Core;
using LanCamera.Runtime.Net;
using Windows.Devices.Enumeration;
using Windows.Devices.WiFiDirect;
using Windows.Networking;

namespace LanCamera.App;

/// <summary>Use Windows-paired devices only. Do not initiate OS pairing or switch the default route.</summary>
internal sealed class DirectConnection : IDisposable
{
    private WiFiDirectDevice? _device;
    private readonly CancellationTokenSource _stop = new();
    private bool _busy;

    /// <param name="connected">Gets the address of the other PC.</param>
    internal FrameworkElement Controls(Action<string> connected)
    {
        var group = new StackPanel();
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Ui.Res("Text"), Margin = new Thickness(4) };
        var choices = new WrapPanel();
        var scan = new Button { Content = "Windows 登録済みの相手を表示" };
        var release = new Button { Content = "直接接続を終了", IsEnabled = _device is not null };
        void Refresh()
        {
            release.IsEnabled = _device != null && !_busy;
            scan.IsEnabled = !_busy && _device == null;
            choices.IsEnabled = scan.IsEnabled;
        }
        release.Click += (_, _) =>
        {
            _device?.Dispose();
            _device = null;
            status.Text = "切断しました";
            Refresh();
        };
        scan.Click += async (_, _) =>
        {
            if (_busy) return;
            _busy = true;
            Refresh();
            choices.Children.Clear();
            try
            {
                var interfaces = NetworkInventory.Enumerate();
                if (!interfaces.Any(i => i.Type is LocalLinkType.WiFi or LocalLinkType.WiFiDirect))
                {
                    status.Text = "対応する無線アダプターがありません";
                    return;
                }
                status.Text = "検索中";
                var selector = WiFiDirectDevice.GetDeviceSelector(WiFiDirectDeviceSelectorType.AssociationEndpoint);
                var found = await DeviceInformation.FindAllAsync(selector, Array.Empty<string>(), DeviceInformationKind.AssociationEndpoint)
                    .AsTask(_stop.Token);
                foreach (var item in found.Where(x => x.Pairing.IsPaired))
                {
                    var connect = new Button { Content = item.Name, Margin = new Thickness(3) };
                    choices.Children.Add(connect);
                    connect.Click += async (_, _) =>
                    {
                        if (_busy || _device is not null) return;
                        _busy = true;
                        Refresh();
                        WiFiDirectDevice? next = null;
                        try
                        {
                            if (PathSelector.BreaksMeetingUplink(LocalLinkType.WiFiDirect, NetworkInventory.Enumerate(), DirectCapability.Unknown))
                            {
                                status.Text = "会議用の無線回線を維持できるか確認できないため、接続を保留しました";
                                return;
                            }
                            status.Text = "直接接続中";
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                            timeout.CancelAfter(TimeSpan.FromSeconds(20));
                            next = await WiFiDirectDevice.FromIdAsync(item.Id).AsTask(timeout.Token);
                            var address = next?.GetConnectionEndpointPairs().FirstOrDefault(x =>
                                x.RemoteHostName.Type == HostNameType.Ipv4)?.RemoteHostName.CanonicalName;
                            if (next == null || string.IsNullOrEmpty(address))
                            {
                                status.Text = "直接接続のアドレスを取得できません";
                                return;
                            }
                            _device = next;
                            next = null;
                            status.Text = $"{item.Name}　{address}（端末登録は別途必要）";
                            connected(address);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            status.Text = "直接接続を確立できません。現在の経路を維持します";
                        }
                        finally { next?.Dispose(); _busy = false; Refresh(); }
                    };
                }
                status.Text = choices.Children.Count == 0 ? "登録済みの対応端末がありません" : "接続先";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { status.Text = "無線機能を利用できません"; }
            finally { _busy = false; Refresh(); }
        };
        Refresh();
        group.Children.Add(new WrapPanel { Children = { scan, release } });
        group.Children.Add(status);
        group.Children.Add(choices);
        return group;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _device?.Dispose();
        _stop.Dispose();
    }
}
