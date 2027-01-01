using System.Drawing;
using System.Windows.Forms;
using LanCamera.Runtime.Net;

namespace LanCamera.App;

/// <summary>Tray icon: shows capture/sending state, opens the window, immediate stop (prioritised over reconnect), quit.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly LanCameraNode _node;
    private readonly System.Windows.Threading.DispatcherTimer _timer;
    private readonly Icon _idle;
    private readonly Icon _live;
    private bool _wasLive;

    public TrayIcon(LanCameraNode node, Action show, Action stop, Action quit, Action stopScreen)
    {
        _node = node;
        _idle = LoadIcon("LanCamera.ico");
        _live = LoadIcon("LanCameraLive.ico");
        var menu = new ContextMenuStrip();
        menu.Items.Add("表示", null, (_, _) => show());
        var screen = menu.Items.Add("画面共有を停止", null, (_, _) => stopScreen());
        menu.Opening += (_, _) => screen.Visible = node.Sources.Sources.Any(s => s.Descriptor.Origin == Core.InputOrigin.ScreenCapture);
        if (!node.IsDisplay) menu.Items.Add("端末向け配信を今すぐ停止", null, (_, _) => stop());
        menu.Items.Add("終了", null, (_, _) => quit());
        _icon = new NotifyIcon { Icon = _idle, Visible = true, Text = "LanCamera", ContextMenuStrip = menu };
        _icon.DoubleClick += (_, _) => show();
        _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    private void Refresh()
    {
        var capturing = _node.Sources.Sources.Where(s => s.Users > 0).ToList();
        var subs = _node.Subscriptions.Snapshot();
        // Red only while the picture leaves this app: to another PC or to a meeting.
        var meeting = _node.Composition?.Stats().ConsumerActive == true;
        var browser = _node.SendingBrowserVideo;
        var live = subs.Any() || browser || meeting;
        if (live != _wasLive) _icon.Icon = live ? _live : _idle;
        _wasLive = live;
        var peers = subs.Select(s => s.SubscriberDeviceId).Distinct().Count();
        var parts = new List<string>();
        if (capturing.Any(s => s.Descriptor.Origin == Core.InputOrigin.ScreenCapture)) parts.Add("画面共有中");
        if (peers > 0) parts.Add($"配信中 {peers}台へ");
        if (browser) parts.Add("ブラウザーに配信中");
        if (!_node.IsDisplay && _node.SendingStopped) parts.Add("端末向け配信を停止中");
        if (meeting) parts.Add("会議アプリ使用中");
        if (capturing.Count > 0) parts.Add($"撮影中 {capturing.Count}台");
        var text = "LanCamera " + (parts.Count > 0 ? string.Join(" / ", parts) : "待機中");
        _icon.Text = text.Length > 63 ? text[..63] : text;
    }

    private static Icon LoadIcon(string name)
    {
        using var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException(name);
        using var icon = new Icon(stream, SystemInformation.SmallIconSize);
        return (Icon)icon.Clone();
    }

    public void Dispose()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        _idle.Dispose();
        _live.Dispose();
    }
}
