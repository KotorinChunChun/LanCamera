using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LanCamera.Runtime.Media;

namespace LanCamera.App;

/// <summary>Only the program picture, on the whole screen of the main window. Esc, F11 or a double click ends it.</summary>
internal sealed class FullScreenWindow : Window
{
    private const uint Continuous = 0x80000000, DisplayRequired = 0x2;
    private readonly CompositionEngine _composition;
    private readonly MonitorSink _sink;
    private readonly DispatcherTimer _still = new() { Interval = TimeSpan.FromSeconds(2) };
    private Point _pointer;

    public FullScreenWindow(Window owner, CompositionEngine composition)
    {
        _composition = composition;
        Owner = owner;
        Title = App.Title("全画面");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Focusable = true;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // On the screen where the main window is: maximizing keeps the screen of the normal place.
        var place = owner.WindowState == WindowState.Normal || owner.RestoreBounds.IsEmpty ? new Rect(owner.Left, owner.Top, owner.Width, owner.Height) : owner.RestoreBounds;
        (Left, Top, Width, Height) = (place.Left + place.Width / 4, place.Top + place.Height / 4, place.Width / 2, place.Height / 2);
        var image = new Image { Stretch = Stretch.Uniform }.Named("本番の映像");
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Linear);
        Content = new Grid { Background = Brushes.Black, Children = { image } };
        _sink = new MonitorSink(image, Dispatcher);
        MouseDoubleClick += (_, _) => Close();
        _still.Tick += (_, _) => { _still.Stop(); Cursor = Cursors.None; };
        MouseMove += (_, e) =>
        {
            var at = e.GetPosition(this);
            if (at == _pointer) return; // also raised when the picture changes under a pointer that rests
            _pointer = at;
            Cursor = null;
            _still.Stop();
            _still.Start();
        };
        Loaded += (_, _) =>
        {
            WindowState = WindowState.Maximized;
            Activate();
            Focus(); // keys come here, not to the window below
            _composition.LargeMonitor = true;
            _composition.ProgramMonitor += _sink.Push;
            _ = SetThreadExecutionState(Continuous | DisplayRequired); // nobody touches a display: its screen must stay on
            _still.Start();
        };
        Closed += (_, _) =>
        {
            _still.Stop();
            _composition.ProgramMonitor -= _sink.Push;
            _composition.LargeMonitor = false;
            _ = SetThreadExecutionState(Continuous);
        };
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint SetThreadExecutionState(uint flags);
}
