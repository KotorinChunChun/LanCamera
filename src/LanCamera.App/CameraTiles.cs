using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LanCamera.Core;
using LanCamera.Runtime;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Net;

namespace LanCamera.App;

/// <summary>What one tile shows besides its video.</summary>
internal sealed record TileState(InputListItem Item, int Order, bool OnAir, bool CanUse, bool? Sending, bool Stopped, IReadOnlyList<string> SentTo, bool NotReceiving = false, bool Alone = false, int Place = 0);

/// <summary>One camera: live picture, 単一, 追加／除外 (named as on the browser page), 配信 (own cameras) and 調整. The tile itself can be dragged (<see cref="TileDrag"/>).</summary>
internal sealed class CameraTile : Border
{
    private const double Chrome = 76; // name row and control row
    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 0, 2, 2) };
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _state = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly TextBlock _badge = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Padding = new Thickness(6, 1, 6, 1) };
    private readonly Button _use = new() { Content = "追加", Padding = new Thickness(7, 1, 7, 2), Margin = new Thickness(4, 0, 0, 0) };
    private readonly CheckBox _send = new() { Content = "配信" };
    private readonly Button _pick = new() { Content = "単一", Padding = new Thickness(7, 1, 7, 2), Margin = new Thickness(0) };
    private readonly Button _adjust = new() { Content = "調整", Padding = new Thickness(7, 0, 7, 1), Margin = new Thickness(3), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Button _receive = new() { Content = "受信する", HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly Grid _screen;
    private bool _updating;
    private bool _dropTarget;

    public CameraTile(InputRef input, Dispatcher dispatcher, Action<InputRef, bool> use, Action<InputRef, bool> send, Action<InputRef, string> adjust, Action<InputRef> pick, Action<InputRef> receive)
    {
        Input = input;
        Sink = new MonitorSink(_image, dispatcher);
        Margin = new Thickness(3);
        Padding = new Thickness(4);
        CornerRadius = new CornerRadius(5);
        BorderThickness = new Thickness(2);
        Background = Res("Panel2");
        _screen = new Grid { Background = Brushes.Black, Children = { _image, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _state, _receive } }, _badge, _adjust } };
        _receive.Click += (_, _) => receive(input);
        _use.Click += (_, _) => use(input, State?.Order is not > 0);
        _send.OnTicked(on => { if (!_updating) send(input, on); });
        _adjust.Click += (_, _) => adjust(input, State?.Item.Name ?? "");
        _pick.Click += (_, _) => pick(input);
        DockPanel.SetDock(_send, Dock.Right);
        var controls = new DockPanel { LastChildFill = false, Height = 32, Margin = new Thickness(0, 4, 0, 0), Children = { _pick, _use, _send } };
        DockPanel.SetDock(_name, Dock.Top);
        DockPanel.SetDock(controls, Dock.Bottom);
        Child = new DockPanel { Children = { _name, controls, _screen } };
    }

    public InputRef Input { get; }
    public MonitorSink Sink { get; }
    public TileState? State { get; private set; }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    public static double HeightOf(double width) => (width - 18) * 9 / 16 + Chrome;

    public void SetWidth(double width)
    {
        if (Width == width) return;
        Width = width;
        _screen.Height = (width - 18) * 9 / 16;
    }

    public void Update(TileState s)
    {
        State = s;
        _updating = true;
        _name.Text = (s.Order > 0 ? $"[{s.Order}] " : "") + s.Item.Name;
        _name.ToolTip = s.Item.Name;
        _adjust.Visibility = _pick.Visibility = s.CanUse && !s.NotReceiving ? Visibility.Visible : Visibility.Collapsed;
        _use.Visibility = s.CanUse && (!s.NotReceiving || s.Order > 0) ? Visibility.Visible : Visibility.Collapsed; // a recalled scene may use it: it can be taken out
        _receive.Visibility = s.NotReceiving ? Visibility.Visible : Visibility.Collapsed;
        _use.Content = s.Order > 0 ? "除外" : "追加";
        _pick.ToolTip = $"このカメラだけにする{(s.Place is > 0 and <= 9 ? $"（キー {s.Place}）" : "")}";
        _pick.BorderBrush = Res(s.Alone ? "Accent" : "Line");
        _send.Visibility = s.Sending is null ? Visibility.Collapsed : Visibility.Visible;
        _send.IsChecked = s.Sending == true;
        _updating = false;
        _send.IsEnabled = !s.Stopped;
        // Over the picture: what really happens now. Red only while somebody receives it.
        var sending = s.Sending == true && !s.Stopped && s.SentTo.Count > 0;
        _badge.Text = s.Sending != true ? "" : s.Stopped ? "配信停止中" : sending ? $"配信中 {s.SentTo.Count}台" : "配信オン（受信なし）";
        _badge.Background = sending ? Res("Program") : Res("Panel2");
        _badge.Visibility = s.Sending == true ? Visibility.Visible : Visibility.Collapsed;
        _badge.ToolTip = sending ? string.Join("、", s.SentTo) : null;
        AutomationProperties.SetName(_use, (s.Order > 0 ? "除外 " : "追加 ") + s.Item.Name);
        AutomationProperties.SetName(_send, "配信 " + s.Item.Name);
        AutomationProperties.SetName(_adjust, "調整 " + s.Item.Name);
        AutomationProperties.SetName(_receive, "受信する " + s.Item.Name);
        AutomationProperties.SetName(_pick, "単一 " + s.Item.Name);
        ShowBorder();
        ShowState();
    }

    /// <summary>Another tile is held over this one.</summary>
    public void SetDropTarget(bool on)
    {
        _dropTarget = on;
        ShowBorder();
    }

    private void ShowBorder() => BorderBrush = Res(_dropTarget ? "Accent" : State?.OnAir == true ? "Program" : State?.Order > 0 ? "Preview" : "Line");

    /// <summary>The status text covers the picture only while there is none.</summary>
    public void ShowState()
    {
        var live = Sink.IsFresh && State?.NotReceiving != true;
        _image.Visibility = live ? Visibility.Visible : Visibility.Hidden;
        _state.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        _state.Text = State?.Item.State ?? "";
    }
}

/// <summary>「＋」 at the end of the list.</summary>
internal static class AddTile
{
    public static Button Create(Action open)
    {
        var b = new Button { Content = new TextBlock { Text = "＋", FontSize = 40 }, MinWidth = 90, ToolTip = "カメラや端末を追加" };
        AutomationProperties.SetName(b, "カメラや端末を追加");
        b.Click += (_, _) => open();
        return b;
    }

    /// <summary>Below 「＋」: the code that leads a phone to this PC, and below it by which way.</summary>
    public static void ShowQr(Button b, string? link, string way)
    {
        var plus = new TextBlock { Text = "＋", FontSize = link is null ? 40 : 18, HorizontalAlignment = HorizontalAlignment.Center };
        if (link is null) { b.Content = plus; return; }
        var qr = new Image { Source = Ui.Draw(QrCode.Encode(link)), Width = 132, Height = 132 }.Named("スマホで読み取る QR コード");
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        b.Padding = new Thickness(4);
        b.Content = new StackPanel { Children = { plus, qr, new TextBlock { Text = way, HorizontalAlignment = HorizontalAlignment.Center } } };
    }
}

/// <summary>
/// Feeds the tiles from the latest frame of each input on its own thread: 10 pictures a second, fewer when the
/// computer is saturated, so the program output always comes first.
/// </summary>
internal sealed class TileVideo : IDisposable
{
    private const int MaxWidth = 480, MaxHeight = 270;
    private readonly LanCameraNode _node;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _active = new(false);
    private volatile (InputRef Input, MonitorSink Sink)[] _tiles = [];
    private volatile bool _stop;

    public TileVideo(LanCameraNode node)
    {
        _node = node;
        _thread = new Thread(Run) { IsBackground = true, Name = "tile-video", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public void SetTiles(IEnumerable<CameraTile> tiles) => _tiles = [.. tiles.Select(t => (t.Input, t.Sink))];

    public bool Active { get => _active.IsSet; set { if (_stop) return; if (value) _active.Set(); else _active.Reset(); } }

    private void Run()
    {
        var seen = new Dictionary<InputRef, long>();
        var buffer = new byte[MaxWidth * MaxHeight * 4];
        while (!_stop)
        {
            _active.Wait();
            if (_stop) return;
            foreach (var (input, sink) in _tiles)
            {
                try
                {
                    using var frame = _node.AcquireView(input, seen.GetValueOrDefault(input), out var count);
                    if (frame is null) continue;
                    seen[input] = count;
                    var part = _node.ShownPart(input);
                    var (w, h) = PictureSize.Fit(frame.Width, frame.Height, part, MaxWidth, MaxHeight);
                    frame.CopyToBgra(part, buffer.AsSpan(0, w * h * 4), w * 4, w, h);
                    sink.Push(buffer, w, h);
                }
                catch (Exception ex) when (ex is Runtime.Native.NativeMediaException or ObjectDisposedException)
                {
                    RuntimeLog.Warn($"tile picture: {ex.GetType().Name}"); // the source is closing; the next one is tried
                }
            }
            if (seen.Count > 64) seen.Clear();
            Thread.Sleep(_node.Composition?.IsCpuSaturated == true ? 330 : 100);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _active.Set();
        _thread.Join(2000);
        _active.Dispose();
    }
}
