using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LanCamera.Core;

namespace LanCamera.App;

/// <summary>
/// Per-camera brightness / colour correction (提案8, review R6). Edits only the layers of this input in the
/// latest shared preview (never program, never a stale local copy); Take puts it on air, Save keeps it in a scene.
/// </summary>
internal sealed class AdjustWindow : Window
{
    private readonly Switcher _switcher;
    private readonly InputRef _input;
    private readonly Slider _brightness;
    private readonly Slider _contrast;
    private readonly Slider _saturation;
    private readonly TextBlock _message;
    private bool _loading;

    public AdjustWindow(Switcher switcher, InputRef input, string name)
    {
        _switcher = switcher;
        _input = input;
        Title = App.Title("明るさ・色調");
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)Application.Current.Resources["Bg"];
        _brightness = NewSlider(-0.5, 0.5);
        _contrast = NewSlider(0.5, 1.5);
        _saturation = NewSlider(0, 2);
        _message = new TextBlock { Foreground = (Brush)Application.Current.Resources["SubText"], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
        var reset = new Button { Content = "元に戻す" };
        reset.Click += (_, _) => Apply(ColorAdjust.None, reload: true);
        var close = new Button { Content = "閉じる", Margin = new Thickness(8, 0, 0, 0) };
        close.Click += (_, _) => Close();
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        AddRow(grid, 0, "明るさ", _brightness);
        AddRow(grid, 1, "コントラスト", _contrast);
        AddRow(grid, 2, "彩度", _saturation);
        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new TextBlock { Text = name, FontSize = 18 },
                new TextBlock { Text = "プレビューに反映します。本番には「本番へ」で出します。", Foreground = (Brush)Application.Current.Resources["SubText"] },
                grid,
                _message,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { reset, close } },
            },
        };
        Load();
    }

    private static Slider NewSlider(double min, double max) =>
        new() { Minimum = min, Maximum = max, SmallChange = 0.01, LargeChange = 0.05, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };

    private void AddRow(Grid grid, int row, string label, Slider slider)
    {
        grid.RowDefinitions.Add(new RowDefinition());
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(text, row);
        Grid.SetRow(slider, row);
        Grid.SetColumn(slider, 1);
        grid.Children.Add(text);
        grid.Children.Add(slider);
        slider.ValueChanged += (_, _) =>
        {
            if (!_loading) Apply(Current() with { Brightness = (float)_brightness.Value, Contrast = (float)_contrast.Value, Saturation = (float)_saturation.Value }, reload: false);
        };
    }

    /// <summary>Correction of this input in the latest preview (first layer that shows it), or neutral.</summary>
    private ColorAdjust Current() =>
        _switcher.Snapshot().Preview.Layers.FirstOrDefault(l => l.Input == _input)?.Adjust ?? ColorAdjust.None;

    private void Load()
    {
        _loading = true;
        var a = Current();
        _brightness.Value = a.Brightness;
        _contrast.Value = a.Contrast;
        _saturation.Value = a.Saturation;
        _loading = false;
    }

    private void Apply(ColorAdjust adjust, bool reload)
    {
        var p = _switcher.Snapshot().Preview;
        if (!p.Layers.Any(l => l.Input == _input))
        {
            _message.Text = "このカメラはプレビューにありません。先にカメラを選んでください。";
            return;
        }
        var r = _switcher.Execute(new SetPreviewCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop,
            p.WithLayers(p.Layers.Select(l => l.Input == _input ? l with { Adjust = adjust } : l).ToList())));
        _message.Text = r.Ok ? "" : r.Message;
        if (reload) Load();
    }
}
