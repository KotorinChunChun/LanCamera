using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LanCamera.Core;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;

namespace LanCamera.App;

/// <summary>
/// Per-camera brightness / colour correction and crop (提案8). The values belong to the camera: they apply wherever
/// it is placed now (at once, or with 本番に反映 in the confirm mode) and are remembered for later.
/// </summary>
internal sealed class AdjustWindow : Window
{
    private readonly Switcher _switcher;
    private readonly InputRef _input;
    private readonly Slider _brightness;
    private readonly Slider _contrast;
    private readonly Slider _saturation;
    private readonly Slider _hue = NewSlider(-180, 180);
    private readonly Slider _gamma = NewSlider(0.2, 5);
    private readonly Slider _zoom = NewSlider(1, 8);
    private readonly Slider _horizontal = NewSlider(0, 1);
    private readonly Slider _vertical = NewSlider(0, 1);
    private InputLook _shown = new(default, RectF.Full, ColorAdjust.None);
    private readonly System.Windows.Threading.DispatcherTimer _follow;
    private readonly TextBlock _message;
    private bool _loading;
    private readonly NodeHost _host;
    private readonly WrapPanel _lenses = new() { Margin = new Thickness(0, 5, 0, 4) };
    private readonly StackPanel _lensPart = new() { Visibility = Visibility.Collapsed };
    private IReadOnlyList<LanCamera.Remote.RemoteLens> _shownLenses = [];
    private string? _askedLens;

    public AdjustWindow(NodeHost host, Switcher switcher, InputRef input, string name)
    {
        _host = host;
        _switcher = switcher;
        _input = input;
        Title = App.Title("カメラ調整");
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
        reset.Click += (_, _) => Apply(null);
        var close = new Button { Content = "閉じる", Margin = new Thickness(8, 0, 0, 0) };
        close.Click += (_, _) => Close();
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        AddRow(grid, 0, "明るさ", _brightness);
        AddRow(grid, 1, "コントラスト", _contrast);
        AddRow(grid, 2, "彩度", _saturation);
        AddRow(grid, 3, "色相", _hue);
        AddRow(grid, 4, "ガンマ", _gamma);
        AddRow(grid, 5, "拡大", _zoom);
        AddRow(grid, 6, "左右位置", _horizontal);
        AddRow(grid, 7, "上下位置", _vertical);
        // A phone has lenses to choose from; moving by motor is for cameras connected to a PC.
        var physical = new StackPanel();
        if (LanCameraNode.IsBrowser(input))
        {
            _lensPart.Children.Add(new TextBlock { Text = "レンズ（本番に即時反映）", Foreground = Brushes.Orange });
            _lensPart.Children.Add(_lenses);
            physical.Children.Add(_lensPart);
        }
        else
        {
            physical.Children.Add(new TextBlock { Text = "物理カメラ操作（本番と全配信先に即時反映）", Foreground = Brushes.Orange });
            physical.Children.Add(MotionButtons(host.Node));
        }
        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new TextBlock { Text = name, FontSize = 18 },
                new TextBlock { Text = "色調と切り出し", Foreground = (Brush)Application.Current.Resources["SubText"] },
                grid,
                physical,
                _message,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { reset, close } },
            },
        };
        Load();
        ShowLenses();
        // A phone or another window may change the same camera.
        _follow = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _follow.Tick += (_, _) => { if (_switcher.LookOf(_input) != _shown) Load(); ShowLenses(); };
        _follow.Start();
        Closed += (_, _) => _follow.Stop();
    }

    private void ShowLenses()
    {
        if (!LanCameraNode.IsBrowser(_input)) return;
        var now = _host.Remote?.LensesOf(_input.ToString());
        var lenses = now?.Lenses ?? [];
        _lensPart.Visibility = lenses.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (!lenses.SequenceEqual(_shownLenses))
        {
            _shownLenses = lenses;
            _lenses.Children.Clear();
            foreach (var lens in lenses)
            {
                var choose = new Button { Content = new TextBlock { Text = lens.Name }, Tag = lens.Id, Margin = new Thickness(0, 0, 4, 4) };
                System.Windows.Automation.AutomationProperties.SetName(choose, lens.Name);
                choose.Click += (_, _) =>
                {
                    _askedLens = lens.Id;
                    _message.Text = _host.Remote?.ChooseLens(_input.ToString(), lens.Id) == true ? "" : "スマホと接続していません";
                    ShowLenses();
                };
                _lenses.Children.Add(choose);
            }
        }
        foreach (var b in _lenses.Children.OfType<Button>())
        {
            var on = (string)b.Tag == now?.Lens;
            b.Background = (Brush)Application.Current.Resources[on ? "Accent" : "Panel2"];
            System.Windows.Automation.AutomationProperties.SetItemStatus(b, on ? "使用中" : "");
        }
        if (_askedLens is not null && now?.LensFailed == _askedLens)
        {
            _askedLens = null;
            _message.Text = "レンズを切り替えられませんでした";
        }
    }

    private WrapPanel MotionButtons(LanCameraNode node)
    {
        var controls = new WrapPanel { Margin = new Thickness(0, 5, 0, 4) };
        foreach (var (text, axis, step) in new[] { ("左", "pan", -1), ("右", "pan", 1), ("上", "tilt", 1), ("下", "tilt", -1), ("広角", "zoom", -1), ("望遠", "zoom", 1) })
        {
            var move = new Button { Content = text, Margin = new Thickness(0, 0, 4, 0), MinWidth = 62 };
            move.Click += async (_, _) =>
            {
                controls.IsEnabled = false;
                try { _message.Text = (await node.MoveCameraAsync(_input, axis, step)).Reason; }
                catch (OperationCanceledException) { _message.Text = "操作を取り消しました"; }
                finally { controls.IsEnabled = true; }
            };
            controls.Children.Add(move);
        }
        return controls;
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
            if (!_loading) Apply(slider);
        };
    }

    private void Load()
    {
        _loading = true;
        _shown = _switcher.LookOf(_input);
        var (a, crop) = (_shown.Adjust, _shown.Source);
        _zoom.Value = 1 / Math.Max(0.125, crop.W);
        _horizontal.Value = crop.W >= 1 ? 0.5 : crop.X / (1 - crop.W);
        _vertical.Value = crop.H >= 1 ? 0.5 : crop.Y / (1 - crop.H);
        _hue.Value = a.Hue;
        _gamma.Value = a.Gamma;
        _brightness.Value = a.Brightness;
        _contrast.Value = a.Contrast;
        _saturation.Value = a.Saturation;
        _loading = false;
    }

    private void Apply(Slider? slider)
    {
        var size = (float)(1 / _zoom.Value);
        RectF? crop = slider is null ? RectF.Full : slider == _zoom || slider == _horizontal || slider == _vertical
            ? new RectF((float)_horizontal.Value * (1 - size), (float)_vertical.Value * (1 - size), size, size) : null;
        ColorAdjust? adjust = slider is null ? ColorAdjust.None : crop is null
            ? new ColorAdjust((float)_brightness.Value, (float)_contrast.Value, (float)_saturation.Value, (float)_hue.Value, (float)_gamma.Value) : null;
        var r = _switcher.Execute(new AdjustInputCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop, _input, crop, adjust));
        _message.Text = r.Ok ? "" : r.Message;
        if (!r.Ok || slider is null) Load();
        else _shown = _switcher.LookOf(_input);
    }
}
