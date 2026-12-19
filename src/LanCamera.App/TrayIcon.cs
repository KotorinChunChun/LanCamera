using System.Drawing;
using System.Drawing.Drawing2D;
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

    public TrayIcon(LanCameraNode node, Action show, Action stop, Action quit)
    {
        _node = node;
        _idle = Make(Color.FromArgb(0x60, 0x66, 0x70));
        _live = Make(Color.FromArgb(0xE5, 0x48, 0x4D));
        var menu = new ContextMenuStrip();
        menu.Items.Add("表示", null, (_, _) => show());
        menu.Items.Add("配信を今すぐ停止", null, (_, _) => stop());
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
        var live = capturing.Count > 0;
        if (live != _wasLive) _icon.Icon = live ? _live : _idle;
        _wasLive = live;
        var peers = subs.Select(s => s.SubscriberDeviceId).Distinct().Count();
        var text = live ? $"LanCamera 撮影中 {capturing.Count}台 / 配信先 {peers}" : "LanCamera 待機中";
        _icon.Text = text.Length > 63 ? text[..63] : text;
    }

    private static Icon Make(Color c)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var body = new SolidBrush(Color.FromArgb(0xE8, 0xEA, 0xED));
            g.FillRectangle(body, 3, 9, 20, 15);
            g.FillPolygon(body, [new PointF(23, 13), new PointF(30, 9), new PointF(30, 24), new PointF(23, 20)]);
            using var dot = new SolidBrush(c);
            g.FillEllipse(dot, 6, 12, 9, 9);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
    }
}
