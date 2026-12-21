using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LanCamera.Core;
using LanCamera.Runtime;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Net;
using Forms = System.Windows.Forms;
using KeyGesture = LanCamera.Core.KeyGesture;

namespace LanCamera.App;

public partial class MainWindow : Window
{
    private readonly NodeHost _host;
    private readonly LanCameraNode _node;
    private readonly string _placementPath;
    private readonly string _trayNoticePath;
    private TrayNoticeWindow? _trayNotice;
    private readonly DispatcherTimer _timer;
    private readonly MonitorSink _preview;
    private readonly MonitorSink _program;
    private readonly List<InputRef> _selection = [];
    private readonly HotkeyMap _hotkeys;
    private static readonly (LayoutKind Kind, string Label)[] LayoutOptions =
    [
        (LayoutKind.Single, "単一"), (LayoutKind.SplitLeftRight, "左右"), (LayoutKind.SplitTopBottom, "上下"),
        (LayoutKind.Grid2x2, "2×2"), (LayoutKind.PictureInPicture, "小窓"), (LayoutKind.MainPlusSub, "メイン＋サブ")
    ];
    private LayoutKind _layout = LayoutKind.Single;
    private int _fadeMs = 500;
    private bool _allowClose;
    private string _inputsSignature = "";
    private string _scenesSignature = "";
    private Action? _overlayRefresh;

    public MainWindow(NodeHost host, string dataDirectory)
    {
        InitializeComponent();
        _host = host;
        _node = host.Node;
        Title = App.Title("メイン");
        _placementPath = Path.Combine(dataDirectory, "window.json");
        _trayNoticePath = Path.Combine(dataDirectory, "tray-notice-shown");
        _preview = new MonitorSink(PreviewImage, Dispatcher);
        _program = new MonitorSink(ProgramImage, Dispatcher);
        if (_node.Composition is not null)
        {
            _node.Composition.PreviewMonitor += _preview.Push;
            _node.Composition.ProgramMonitor += _program.Push;
        }
        _hotkeys = HotkeyMap.CreateDefault(_node.Scenes.Scenes.Select(s => s.Id).ToList());
        foreach (var (kind, label) in LayoutOptions)
        {
            var b = new Button { Content = label, Tag = kind };
            b.Click += (_, _) => { _layout = kind; RebuildPreview(); UpdateLayoutButtons(); };
            LayoutButtons.Children.Add(b);
        }
        UpdateLayoutButtons();
        FadeButton.Content = FadeLabel();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();
        SourceInitialized += (_, _) => ApplyPlacement();
        Closing += OnClosingWindow;
        PreviewKeyDown += OnKey;
        _node.Changed += () => Dispatcher.BeginInvoke(RefreshStatus);
        RefreshStatus();
    }

    // ---------------------------------------------------------------- window placement

    private void ApplyPlacement()
    {
        var screens = Forms.Screen.AllScreens.Select(s => new ScreenInfo(s.DeviceName, s.Primary, new ScreenRect(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height))).ToList();
        var dpi = VisualTreeHelper.GetDpi(this);
        var saved = WindowPlacementStore.Load(_placementPath);
        // Placement is stored in device pixels so it survives DPI differences between monitors.
        var p = WindowPlacementStore.Resolve(saved, screens, 1280 * dpi.DpiScaleX, 820 * dpi.DpiScaleY);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = p.Left / dpi.DpiScaleX;
        Top = p.Top / dpi.DpiScaleY;
        Width = p.Width / dpi.DpiScaleX;
        Height = p.Height / dpi.DpiScaleY;
        if (p.Maximized) Loaded += (_, _) => WindowState = WindowState.Maximized;
    }

    public void SavePlacement()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (r.IsEmpty) return;
        WindowPlacementStore.Save(_placementPath, new WindowPlacementData(r.Left * dpi.DpiScaleX, r.Top * dpi.DpiScaleY, r.Width * dpi.DpiScaleX, r.Height * dpi.DpiScaleY, WindowState == WindowState.Maximized, null));
    }

    internal DirectConnection Direct { get; } = new();
    public void AllowClose()
    {
        _allowClose = true;
        Direct.Dispose();
    }

    private void OnClosingWindow(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SavePlacement();
        if (_allowClose) return;
        // Closing the window keeps the app in the tray; "終了" in the tray quits.
        e.Cancel = true;
        Hide();
        ShowTrayNoticeOnce();
    }

    /// <summary>The first time the window is closed, explains that the app keeps running and how to quit.</summary>
    private void ShowTrayNoticeOnce()
    {
        var app = (App)Application.Current;
        if (app.IsSessionEnding || File.Exists(_trayNoticePath)) return;
        try
        {
            File.WriteAllText(_trayNoticePath, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RuntimeLog.Warn($"tray notice mark: {ex.GetType().Name}"); // shown again next time
        }
        var area = WindowState == WindowState.Normal || RestoreBounds.IsEmpty ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        _trayNotice = new TrayNoticeWindow(area, app.Quit);
        _trayNotice.Closed += (_, _) => _trayNotice = null;
        _trayNotice.Show();
    }

    public void CloseTrayNotice() => _trayNotice?.Close();

    // ---------------------------------------------------------------- status

    private void RefreshStatus()
    {
        var snap = _node.Switcher?.Snapshot();
        NodeTitle.Text = $"{_node.Profile.Name}（{RoleText(_node.Profile.Role)}）";
        var peers = _node.Peers();
        PeerSummary.Text = peers.Count == 0 ? "接続先なし（設定からペアリング）" : string.Join("　", peers.Select(p => $"{(p.Connected ? "●" : "○")} {p.Name}"));
        var capturing = _node.Sources.Sources.Count(s => s.Users > 0);
        var sending = _node.Subscriptions.Count;
        CaptureState.Text = capturing > 0
            ? $"● 撮影中 {capturing}台・" + (_node.SendingStopped ? "配信停止中" : $"配信 {sending}")
            : _node.SendingStopped ? "配信停止中" : "待機中";
        CaptureState.Foreground = (Brush)FindResource(capturing > 0 ? "Program" : "SubText");
        StopButton.Content = _node.SendingStopped ? "配信を再開" : "配信を停止";
        if (snap is not null)
        {
            SyncFromPreview(snap);
            PreviewName.Text = DisplayName(snap.Preview);
            ProgramName.Text = snap.TransitionTarget is null ? DisplayName(snap.Program) : $"{DisplayName(snap.Program)} → {DisplayName(snap.TransitionTarget)}";
            var st = _node.Composition?.Stats();
            if (st is not null && st.OutputOwnerBusy)
                ProgramStats.Text = "別の LanCamera が同じ出力に書き込み中のため、この端末からは出力していません";
            else if (st is not null)
                ProgramStats.Text = st.ProgramUpdates == 0 ? $"出力 {st.OutputWidth}×{st.OutputHeight}" : $"出力 {st.OutputWidth}×{st.OutputHeight}　遅延 {st.LatencyP50:0}ms（p95 {st.LatencyP95:0}）{(st.ConsumerActive ? "　会議アプリ使用中" : "")}";
        }
        RefreshInputs(snap);
        RefreshScenes();
        _overlayRefresh?.Invoke();
    }

    private string DisplayName(Scene scene)
    {
        if (scene.Id.StartsWith("camera:", StringComparison.Ordinal) && scene.Layers.Count == 1)
        {
            var input = scene.Layers[0].Input;
            return AllInputs().FirstOrDefault(i => i.Ref == input)?.Name ?? input.CameraKey;
        }
        return scene.Name;
    }

    private long _syncedPreviewVersion = -1;

    /// <summary>
    /// The shared switcher is the single source of truth (review R6): when the phone, a hotkey or the API changed
    /// the preview, the desktop's selection, layout and fade follow it before the next desktop edit.
    /// </summary>
    private void SyncFromPreview(SwitcherSnapshot snap)
    {
        if (snap.PreviewVersion == _syncedPreviewVersion) return;
        _syncedPreviewVersion = snap.PreviewVersion;
        var p = snap.Preview;
        _selection.Clear();
        _selection.AddRange(p.Inputs);
        if (p.Layers.Count > 0 && _layout != p.Layout)
        {
            _layout = p.Layout;
            UpdateLayoutButtons();
        }
        var fade = p.Transition.Kind == TransitionKind.Fade ? p.Transition.DurationMs : 0;
        if (fade != _fadeMs)
        {
            _fadeMs = fade;
            FadeButton.Content = FadeLabel();
        }
        _inputsSignature = "";
    }

    private static string RoleText(NodeRole r) => r switch { NodeRole.Sender => "送信", NodeRole.Receiver => "受信", _ => "送受信" };

    private sealed record InputEntry(InputRef Ref, string Name, string State, bool Wanted, bool Local);

    private List<InputEntry> AllInputs()
    {
        var wanted = _node.Wanted.ToHashSet();
        var list = new List<InputEntry>();
        foreach (var s in _node.Sources.Sources.Where(s => s.Present))
        {
            var r = _node.LocalInput(s.Key);
            list.Add(new InputEntry(r, $"{s.DisplayName}（この端末）", StatusText(s.Status), wanted.Contains(r), true));
        }
        var remote = _node.RemoteInputs().ToDictionary(v => v.Input);
        foreach (var p in _node.Peers())
        {
            foreach (var a in p.Inputs)
            {
                var r = new InputRef(p.DeviceId, a.Key);
                var st = remote.TryGetValue(r, out var v) ? v.State : p.Connected ? "未使用" : "接続待ち";
                list.Add(new InputEntry(r, $"{a.Name}（{p.Name}）", st, wanted.Contains(r), false));
            }
        }
        // Wanted inputs whose peer is offline stay visible.
        foreach (var w in wanted.Where(w => list.All(e => e.Ref != w)))
            list.Add(new InputEntry(w, remote.TryGetValue(w, out var v) ? v.Name : w.CameraKey, "接続待ち", true, w.DeviceId == _node.Identity.DeviceId));
        return list;
    }

    private static string StatusText(LocalSourceStatus s) => LocalSourceStatusText.Ja(s);

    private void RefreshInputs(SwitcherSnapshot? snap)
    {
        var inputs = AllInputs();
        var programSet = snap?.Program.Inputs.ToHashSet() ?? [];
        var previewSet = snap?.Preview.Inputs.ToHashSet() ?? [];
        var sig = string.Join("|", inputs.Select(i => $"{i.Ref}{i.State}{i.Wanted}{programSet.Contains(i.Ref)}{previewSet.Contains(i.Ref)}")) + string.Join(",", _selection);
        if (sig == _inputsSignature) return;
        _inputsSignature = sig;
        InputTiles.Children.Clear();
        foreach (var i in inputs)
        {
            var border = new Border
            {
                Width = 230,
                Margin = new Thickness(3),
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(5),
                Background = (Brush)FindResource("Panel2"),
                BorderThickness = new Thickness(2),
                BorderBrush = programSet.Contains(i.Ref) ? (Brush)FindResource("Program") : previewSet.Contains(i.Ref) ? (Brush)FindResource("Preview") : (Brush)FindResource("Line"),
                Cursor = Cursors.Hand,
            };
            var order = _selection.IndexOf(i.Ref);
            var use = new CheckBox { Content = "使用", IsChecked = i.Wanted };
            var input = i.Ref;
            use.Click += (_, _) => SetWanted(input, use.IsChecked == true);
            border.Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = (order >= 0 ? $"[{order + 1}] " : "") + i.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                    new DockPanel { Children = { use, new TextBlock { Text = i.State, Foreground = (Brush)FindResource("SubText"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) } } },
                },
            };
            var adjust = new MenuItem { Header = "色調・切り出し・カメラ操作…" };
            var inputName = i.Name;
            adjust.Click += (_, _) =>
            {
                if (_node.Switcher is not { } sw) return;
                if (!_selection.Contains(input)) ToggleSelection(input); // correction is edited on the preview
                new AdjustWindow(_node, sw, input, inputName) { Owner = this }.Show();
            };
            border.ContextMenu = new ContextMenu { Items = { adjust } };
            border.MouseLeftButtonUp += (_, e) =>
            {
                if (e.OriginalSource is DependencyObject d && FindParent<CheckBox>(d) is not null) return;
                ToggleSelection(input);
            };
            InputTiles.Children.Add(border);
        }
    }

    private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T t) return t;
            d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private void SetWanted(InputRef input, bool wanted)
    {
        var set = _node.Wanted.ToHashSet();
        var rebuild = false;
        if (wanted) set.Add(input);
        else
        {
            set.Remove(input);
            rebuild = _selection.Remove(input);
        }
        _node.SetWanted(set);
        if (rebuild) RebuildPreview();
        if (!wanted && _node.IsOnAir(input))
        {
            // Program is never cut by unticking (review R1): the input stays received until it leaves program.
            Message.Text = "本番で使用中のため、本番から外れるまで受信を続けます";
            Message.Foreground = (Brush)FindResource("Warn");
        }
        _inputsSignature = "";
    }

    private void ToggleSelection(InputRef input)
    {
        if (!_node.Wanted.Contains(input)) SetWanted(input, true);
        if (!_selection.Remove(input))
        {
            _selection.Add(input);
            var cap = Layouts.Capacity(_layout);
            while (_selection.Count > cap) _selection.RemoveAt(0);
        }
        RebuildPreview();
    }

    private void RebuildPreview()
    {
        var sw = _node.Switcher;
        if (sw is null) return;
        var snap = sw.Snapshot();
        if (_syncedPreviewVersion != snap.PreviewVersion)
        {
            SyncFromPreview(snap);
            Message.Text = "別の操作でプレビューが変わりました。現在の選択を確認してください。";
            return;
        }
        var current = snap.Preview;
        var layers = Layouts.Build(_layout, _selection, current.Layers);
        var inputs = AllInputs();
        var name = layers.Count == 0 ? "なし" : string.Join("＋", layers.Select(l => inputs.FirstOrDefault(i => i.Ref == l.Input)?.Name.Split('（')[0] ?? l.Input.CameraKey));
        if (_layout != LayoutKind.Single && layers.Count > 0 && LayoutOptions.FirstOrDefault(o => o.Kind == _layout).Label is { } label)
            name = $"{label}　{name}";
        var scene = new Scene("preview", name, _layout, layers, _fadeMs > 0 ? new Transition(TransitionKind.Fade, _fadeMs) : Transition.Cut);
        Report(sw.Execute(new SetPreviewCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop, scene)
            { ExpectedStateVersion = snap.StateVersion }));
        SyncFromPreview(sw.Snapshot());
        _inputsSignature = "";
    }

    private void UpdateLayoutButtons()
    {
        foreach (Button b in LayoutButtons.Children)
            b.BorderBrush = (LayoutKind)b.Tag == _layout ? (Brush)FindResource("Accent") : (Brush)FindResource("Line");
    }

    private void RefreshScenes()
    {
        var scenes = _node.Scenes.Scenes;
        var sig = string.Join("|", scenes.Select(s => s.Id + s.Name));
        if (sig == _scenesSignature) return;
        _scenesSignature = sig;
        SceneButtons.Children.Clear();
        var index = 1;
        foreach (var s in scenes)
        {
            var b = new Button { Content = index <= 9 ? $"{s.Name}（Ctrl+{index}）" : s.Name };
            var id = s.Id;
            b.Click += (_, _) => Recall(id);
            var del = new MenuItem { Header = "削除" };
            del.Click += (_, _) => _node.Scenes.Remove(id);
            b.ContextMenu = new ContextMenu { Items = { del } };
            SceneButtons.Children.Add(b);
            index++;
        }
        _hotkeysDirty = true;
    }

    private bool _hotkeysDirty;

    private void Recall(string sceneId)
    {
        var sw = _node.Switcher;
        if (sw is null) return;
        var r = sw.Execute(new RecallSceneCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop, sceneId));
        Report(r);
        if (r.Ok)
        {
            var p = sw.Snapshot().Preview;
            _layout = p.Layout;
            _selection.Clear();
            _selection.AddRange(p.Layers.Select(l => l.Input).Distinct());
            UpdateLayoutButtons();
            _inputsSignature = "";
        }
    }

    private void Report(CommandResult r)
    {
        Message.Text = r.Status switch
        {
            CommandStatus.Done or CommandStatus.Duplicate => r.Message,
            CommandStatus.NotReady => "映像待ち: " + string.Join("、", r.MissingInputs.Select(m => AllInputs().FirstOrDefault(i => i.Ref == m)?.Name ?? m.CameraKey)) + "（本番は維持）",
            _ => r.Message,
        };
        Message.Foreground = (Brush)FindResource(r.Ok ? "SubText" : "Warn");
    }

    // ---------------------------------------------------------------- switching

    private void OnTake(object sender, RoutedEventArgs e) => Take(null);
    private void OnCut(object sender, RoutedEventArgs e) => Take(Transition.Cut);

    private void Take(Transition? t)
    {
        var sw = _node.Switcher;
        if (sw is null) return;
        var snap = sw.Snapshot();
        if (_syncedPreviewVersion != snap.PreviewVersion)
        {
            SyncFromPreview(snap);
            Message.Text = "プレビューが更新されました。確認後にもう一度操作してください。";
            return;
        }
        Report(sw.Execute(new TakeCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop, t)
            { ExpectedStateVersion = snap.StateVersion }));
    }

    private string FadeLabel() => _fadeMs == 0 ? "フェードなし" : $"フェード {_fadeMs / 1000.0:0.0}秒";

    private void OnFadeDuration(object sender, RoutedEventArgs e)
    {
        int[] steps = [0, 300, 500, 1000, 2000];
        _fadeMs = steps[(Array.IndexOf(steps, _fadeMs) + 1) % steps.Length];
        FadeButton.Content = FadeLabel();
        var sw = _node.Switcher;
        if (sw is null) return;
        // Change only the transition of the latest preview: never rebuild it from a stale local selection.
        var snap = sw.Snapshot();
        var p = snap.Preview;
        Report(sw.Execute(new SetPreviewCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop,
            p with { Transition = _fadeMs > 0 ? new Transition(TransitionKind.Fade, _fadeMs) : Transition.Cut })
            { ExpectedStateVersion = snap.StateVersion }));
        SyncFromPreview(sw.Snapshot());
    }

    private void OnSaveScene(object sender, RoutedEventArgs e)
    {
        var sw = _node.Switcher;
        if (sw is null) return;
        var snap = sw.Snapshot();
        Report(sw.Execute(new SavePreviewCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop, null, DisplayName(snap.Preview))
            { ExpectedStateVersion = snap.StateVersion }));
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        if (_hotkeysDirty)
        {
            var fresh = HotkeyMap.CreateDefault(_node.Scenes.Scenes.Select(s => s.Id).ToList());
            _hotkeys.Bindings.ToList().ForEach(b => _hotkeys.Unbind(b.Gesture));
            foreach (var b in fresh.Bindings) _hotkeys.TryBind(b.Gesture, b.Action);
            _hotkeysDirty = false;
        }
        var mods = KeyModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= KeyModifiers.Ctrl;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= KeyModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= KeyModifiers.Shift;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var vk = KeyInterop.VirtualKeyFromKey(key);
        var action = _hotkeys.Resolve(new KeyGesture(mods, vk), e.IsRepeat);
        if (action is null) return;
        e.Handled = true;
        if (action.Kind == HotkeyActionKind.RecallScene && action.SceneId is not null) { Recall(action.SceneId); return; }
        if (HotkeyMap.ToCommand(action) is { } cmd && _node.Switcher is { } sw) Report(sw.Execute(cmd));
    }

    private void OnStopSending(object sender, RoutedEventArgs e)
    {
        if (_node.SendingStopped) _node.ResumeSending(); else _node.StopAllSending();
        RefreshStatus();
    }

    // ---------------------------------------------------------------- settings overlay

    private void OnCloseOverlay(object sender, RoutedEventArgs e)
    {
        Overlay.Visibility = Visibility.Collapsed;
        _overlayRefresh = null;
    }

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        OverlayTitle.Text = "設定";
        OverlayBody.Children.Clear();
        Overlay.Visibility = Visibility.Visible;
        new SettingsBuilder(this, _host, OverlayBody).Build(out _overlayRefresh);
    }

    /// <summary>
    /// Verification aid (--ui-snapshot DIR): renders this window's own visual tree to PNG files. Nothing outside
    /// the window is captured (no screen capture), so other applications can never appear in the images.
    /// </summary>
    public async Task SnapshotAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        // Only a dedicated synthetic UI verification run may populate the preview automatically.
        if (_node.Profile.TestProfile && !_node.Profile.PhysicalCamerasEnabled &&
            _node.Profile.TestSources.Count >= 2 && _node.Switcher != null)
        {
            var inputs = _node.Profile.TestSources.Take(2).Select(s => _node.LocalInput($"test-{s.Index}")).ToArray();
            _layout = LayoutKind.SplitLeftRight;
            foreach (var input in inputs) ToggleSelection(input);
            await Task.Delay(TimeSpan.FromSeconds(2));
            Take(Transition.Cut);
            OnSaveScene(this, new RoutedEventArgs());
            RefreshStatus();
            _layout = LayoutKind.PictureInPicture;
            RebuildPreview();
            OnSaveScene(this, new RoutedEventArgs());
            RefreshStatus();
        }
        await Task.Delay(TimeSpan.FromSeconds(6));
        SaveVisual(Path.Combine(dir, "main.png"));
        OnSettings(this, new RoutedEventArgs());
        await Task.Delay(TimeSpan.FromSeconds(2));
        SaveVisual(Path.Combine(dir, "settings.png"));
        OnCloseOverlay(this, new RoutedEventArgs());
        File.WriteAllText(Path.Combine(dir, "placement.txt"), $"Left={Left} Top={Top} Width={Width} Height={Height} State={WindowState}");
    }

    private void SaveVisual(string path)
    {
        if (Content is not FrameworkElement root) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var size = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
            dc.DrawRectangle(Background, null, size);
            dc.DrawRectangle(new VisualBrush(root), null, size);
        }
        bmp.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    internal TextBlock Section(string title) => new() { Text = title, FontSize = 18, Margin = new Thickness(0, 14, 0, 4), Foreground = (Brush)FindResource("Accent") };
}

/// <summary>Copies monitor frames to a WriteableBitmap, coalescing so the UI thread never queues frames.</summary>
internal sealed class MonitorSink
{
    private readonly Image _image;
    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();
    private byte[]? _pending;
    private int _w, _h;
    private bool _scheduled;
    private WriteableBitmap? _bitmap;

    public MonitorSink(Image image, Dispatcher dispatcher)
    {
        _image = image;
        _dispatcher = dispatcher;
    }

    public void Push(MonitorImage img)
    {
        lock (_gate)
        {
            if (_pending is null || _pending.Length != img.Bgra.Length) _pending = new byte[img.Bgra.Length];
            Buffer.BlockCopy(img.Bgra, 0, _pending, 0, img.Bgra.Length);
            _w = img.Width;
            _h = img.Height;
            if (_scheduled) return;
            _scheduled = true;
        }
        _dispatcher.BeginInvoke(DispatcherPriority.Render, Present);
    }

    private void Present()
    {
        lock (_gate)
        {
            _scheduled = false;
            if (_pending is null) return;
            if (_bitmap is null || _bitmap.PixelWidth != _w || _bitmap.PixelHeight != _h)
            {
                _bitmap = new WriteableBitmap(_w, _h, 96, 96, PixelFormats.Bgr32, null);
                _image.Source = _bitmap;
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, _w, _h), _pending, _w * 4, 0);
        }
    }
}
