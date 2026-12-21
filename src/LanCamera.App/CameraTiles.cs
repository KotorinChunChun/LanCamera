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
internal sealed record TileState(InputListItem Item, int Order, bool OnAir, bool CanUse, bool? Sending, IReadOnlyList<string> SentTo);

/// <summary>One camera: live picture, 使用, 配信 (own cameras) and 調整. The tile itself is not clickable.</summary>
internal sealed class CameraTile : Border
{
    private const double Chrome = 76; // name row and control row
    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 0, 2, 2) };
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _state = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _use = new() { Content = "使用" };
    private readonly CheckBox _send = new() { Content = "配信" };
    private readonly Button _adjust = new() { Content = "調整", Padding = new Thickness(8, 1, 8, 2), Margin = new Thickness(3, 0, 0, 0) };
    private readonly Grid _screen;
    private bool _updating;

    public CameraTile(InputRef input, Dispatcher dispatcher, Action<InputRef, bool> use, Action<InputRef, bool> send, Action<InputRef, string> adjust)
    {
        Input = input;
        Sink = new MonitorSink(_image, dispatcher);
        Margin = new Thickness(3);
        Padding = new Thickness(4);
        CornerRadius = new CornerRadius(5);
        BorderThickness = new Thickness(2);
        Background = Res("Panel2");
        _screen = new Grid { Background = Brushes.Black, Children = { _image, _state } };
        _use.OnTicked(on => { if (!_updating) use(input, on); });
        _send.OnTicked(on => { if (!_updating) send(input, on); });
        _adjust.Click += (_, _) => adjust(input, State?.Item.Name ?? "");
        DockPanel.SetDock(_adjust, Dock.Right);
        var controls = new DockPanel { LastChildFill = false, Height = 32, Margin = new Thickness(0, 4, 0, 0), Children = { _adjust, _use, _send } };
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
        _use.Visibility = _adjust.Visibility = s.CanUse ? Visibility.Visible : Visibility.Collapsed;
        _use.IsChecked = s.Order > 0;
        _send.Visibility = s.Sending is null ? Visibility.Collapsed : Visibility.Visible;
        _send.IsChecked = s.Sending == true;
        _updating = false;
        _send.Content = s.SentTo.Count > 0 ? $"配信（{s.SentTo.Count}台へ）" : "配信";
        _send.ToolTip = s.SentTo.Count > 0 ? string.Join("、", s.SentTo) : null;
        AutomationProperties.SetName(_use, "使用 " + s.Item.Name);
        AutomationProperties.SetName(_send, "配信 " + s.Item.Name);
        AutomationProperties.SetName(_adjust, "調整 " + s.Item.Name);
        BorderBrush = s.OnAir ? Res("Program") : s.Order > 0 ? Res("Preview") : Res("Line");
        ShowState();
    }

    /// <summary>The status text covers the picture only while there is none.</summary>
    public void ShowState()
    {
        var live = Sink.IsFresh;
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
        AutomationProperties.SetName(b, "追加");
        b.Click += (_, _) => open();
        return b;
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

    public bool Active { get => _active.IsSet; set { if (value) _active.Set(); else _active.Reset(); } }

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
                    var (w, h) = PictureSize.Fit(frame.Width, frame.Height, MaxWidth, MaxHeight);
                    frame.CopyToBgra(buffer.AsSpan(0, w * h * 4), w * 4, w, h);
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
