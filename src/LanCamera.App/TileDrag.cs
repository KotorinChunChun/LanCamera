using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LanCamera.Core;

namespace LanCamera.App;

/// <summary>Dragging a tile onto another one puts it there. The buttons on a tile keep working as buttons.</summary>
internal sealed class TileDrag
{
    private readonly Panel _panel;
    private readonly Action<InputRef, InputRef?> _move;
    private CameraTile? _tile;
    private CameraTile? _over;
    private Point _start;
    private bool _dragging;

    public TileDrag(Panel panel, Action<InputRef, InputRef?> move)
    {
        _panel = panel;
        _move = move;
        panel.PreviewMouseLeftButtonDown += OnDown;
        panel.PreviewMouseMove += OnMove;
        panel.PreviewMouseLeftButtonUp += OnUp;
        panel.LostMouseCapture += (_, _) => End();
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        End();
        for (var d = e.OriginalSource as DependencyObject; d is not null && d != _panel; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
        {
            if (d is ButtonBase) return;
            if (d is not CameraTile tile) continue;
            (_tile, _start) = (tile, e.GetPosition(_panel));
            return;
        }
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (_tile is null) return;
        if (e.LeftButton != MouseButtonState.Pressed || !_panel.Children.Contains(_tile)) { End(); return; }
        var at = e.GetPosition(_panel);
        var way = at - _start;
        if (!_dragging)
        {
            if (Math.Abs(way.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(way.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            if (!_panel.CaptureMouse()) { End(); return; }
            _dragging = true;
            _tile.Opacity = 0.75;
            Panel.SetZIndex(_tile, 1);
        }
        _tile.RenderTransform = new TranslateTransform(way.X, way.Y);
        var over = _panel.Children.OfType<CameraTile>().FirstOrDefault(t => t != _tile && LayoutInformation.GetLayoutSlot(t).Contains(at));
        if (over == _over) return;
        Mark(over);
        over?.BringIntoView();
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) { End(); return; }
        e.Handled = true;
        var (tile, over) = (_tile!, _over);
        End();
        if (over is null) return;
        var tiles = _panel.Children.OfType<CameraTile>().ToList();
        var to = tiles.IndexOf(over);
        if (to < 0) return;
        // It takes the place of the other one, which makes room towards where it came from.
        var before = tiles.IndexOf(tile) < to ? tiles.ElementAtOrDefault(to + 1) : over;
        _move(tile.Input, before?.Input);
    }

    private void Mark(CameraTile? over)
    {
        _over?.SetDropTarget(false);
        _over = over;
        over?.SetDropTarget(true);
    }

    private void End()
    {
        if (_tile is not { } tile) return;
        _tile = null;
        var captured = _dragging;
        _dragging = false;
        Mark(null);
        tile.RenderTransform = Transform.Identity;
        tile.Opacity = 1;
        Panel.SetZIndex(tile, 0);
        if (captured && _panel.IsMouseCaptured) _panel.ReleaseMouseCapture();
    }
}
