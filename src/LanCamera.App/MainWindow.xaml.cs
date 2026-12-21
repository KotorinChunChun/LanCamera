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
    private TileVideo TilePictures { get; }
    private readonly Dictionary<InputRef, CameraTile> _tiles = [];
    private readonly Button _addButton;
    private IDisposable? _viewing;
    private bool _previewAttached;
    private readonly HotkeyMap _hotkeys;
    private static readonly (LayoutKind Kind, string Label)[] LayoutOptions =
    [
        (LayoutKind.Single, "単一"), (LayoutKind.SplitLeftRight, "左右"), (LayoutKind.SplitTopBottom, "上下"),
        (LayoutKind.Grid2x2, "2×2"), (LayoutKind.PictureInPicture, "小窓"), (LayoutKind.MainPlusSub, "メイン＋サブ")
    ];
    private int _fadeMs = 500;
    private bool _allowClose;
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
        TilePictures = new TileVideo(_node);
        _addButton = AddTile.Create(OnAdd);
        InputTiles.Children.Add(_addButton);
        IsVisibleChanged += (_, _) => UpdateViewing();
        StateChanged += (_, _) => UpdateViewing();
        _hotkeys = HotkeyMap.CreateDefault(_node.Scenes.Scenes.Select(s => s.Id).ToList());
        AddLayoutButton("自動", null);
        foreach (var (kind, label) in LayoutOptions) AddLayoutButton(label, kind);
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

    private void AddLayoutButton(string label, LayoutKind? kind)
    {
        var b = new Button { Content = label, Tag = kind, Padding = new Thickness(11, 7, 11, 7) };
        b.Click += (_, _) => Run(new SetLayoutCommand(NewId(), CommandSource.Desktop, kind));
        LayoutButtons.Children.Add(b);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>All cameras are captured and shown while the window can be seen; closed to the tray, only what is
    /// used or sent keeps running.</summary>
    private void UpdateViewing()
    {
        var seen = IsVisible && WindowState != WindowState.Minimized;
        if (seen == _viewing is not null) return;
        if (seen)
        {
            _viewing = _node.BeginViewing();
            if (_node.Composition is { } c) c.ProgramMonitor += _program.Push;
        }
        else
        {
            _viewing!.Dispose();
            _viewing = null;
            if (_node.Composition is { } c) c.ProgramMonitor -= _program.Push;
        }
        TilePictures.Active = seen;
        AttachPreview(seen && _node.Switcher is { Instant: false });
    }

    private void AttachPreview(bool on)
    {
        if (on == _previewAttached || _node.Composition is not { } c) return;
        _previewAttached = on;
        if (on) c.PreviewMonitor += _preview.Push; else c.PreviewMonitor -= _preview.Push;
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
        _timer.Stop();
        TilePictures.Dispose();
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
        PeerSummary.Text = string.Join("　", peers.Select(p => $"{(p.Connected ? "●" : "○")} {p.Name}"));
        var names = peers.ToDictionary(p => p.DeviceId, p => p.Name);
        var receivers = _node.Subscriptions.Snapshot().ToLookup(s => s.CameraKey, s => names.GetValueOrDefault(s.SubscriberDeviceId, "不明な端末"));
        var capturing = _node.Sources.Sources.Count(s => s.Users > 0);
        var sentTo = receivers.SelectMany(r => r).Distinct().Order(StringComparer.CurrentCulture).ToList();
        CaptureState.Text = (capturing > 0 ? $"● 撮影中 {capturing}台　" : "") +
            (_node.SendingStopped ? "配信停止中" : sentTo.Count > 0 ? $"配信中：{string.Join("、", sentTo)} へ" : "");
        CaptureState.Foreground = (Brush)FindResource(capturing > 0 ? "Program" : "SubText");
        StopButton.Content = _node.SendingStopped ? "配信を再開" : "配信を停止";
        StopButton.Visibility = _node.SendingStopped || sentTo.Count > 0 || _node.Sources.Sources.Any(s => s.Present && s.Descriptor.ExplicitlyAllowed) ? Visibility.Visible : Visibility.Collapsed;
        if (Message.Text.Length > 0 && DateTime.UtcNow - _messageAt > TimeSpan.FromSeconds(6)) Message.Text = "";
        var inputs = _node.Inputs();
        if (snap is not null)
        {
            SyncFade(snap);
            PreviewName.Text = DisplayName(snap.Preview, inputs);
            ProgramName.Text = snap.TransitionTarget is null ? DisplayName(snap.Program, inputs) : $"{DisplayName(snap.Program, inputs)} → {DisplayName(snap.TransitionTarget, inputs)}";
            var st = _node.Composition?.Stats();
            if (st is not null && st.OutputOwnerBusy)
                ProgramStats.Text = "別の LanCamera が同じ出力に書き込み中のため、この端末からは出力していません";
            else if (st is not null)
                ProgramStats.Text = st.ProgramUpdates == 0 ? $"出力 {st.OutputWidth}×{st.OutputHeight}" : $"出力 {st.OutputWidth}×{st.OutputHeight}　遅延 {st.LatencyP50:0}ms（p95 {st.LatencyP95:0}）{(st.ConsumerActive ? "　会議アプリ使用中" : "")}";
            foreach (Button b in LayoutButtons.Children)
                b.BorderBrush = (Brush)FindResource((snap.AutoLayout ? b.Tag is null : b.Tag is LayoutKind k && k == snap.Preview.Layout) ? "Accent" : "Line");
        }
        RefreshScenes();
        RefreshTiles(snap, inputs, receivers);
        ShowNeeded(snap);
        _overlayRefresh?.Invoke();
    }

    /// <summary>Nothing used: only the cameras, as large as possible. Used: 本番. 本番前に確認する: also プレビュー and 反映.</summary>
    private void ShowNeeded(SwitcherSnapshot? snap)
    {
        var used = snap is not null && (snap.Preview.Layers.Count > 0 || snap.Program.Layers.Count > 0 || snap.TransitionTarget is not null);
        var confirm = used && !snap!.Instant;
        static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        Monitors.Visibility = SwitchBar.Visibility = Show(used);
        PreviewPane.Visibility = CutButton.Visibility = TakeButton.Visibility = Show(confirm);
        PreviewColumn.Width = confirm ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        MonitorRow.Height = used ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        TileRow.Height = used ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        SceneBar.Visibility = Show(SceneButtons.Children.Count > 0 || Message.Text.Length > 0);
        AttachPreview(_viewing is not null && confirm);
        if (_tilesLarge != !used)
        {
            _tilesLarge = !used;
            ArrangeTiles();
        }
    }

    private static string DisplayName(Scene scene, IReadOnlyList<InputListItem> inputs)
    {
        // Placed by hand: name the cameras. A saved scene keeps its own name.
        if (scene.Id != Switcher.PlacedId && !scene.Id.StartsWith("camera:", StringComparison.Ordinal)) return scene.Name;
        return scene.Layers.Count == 0 ? "なし" : string.Join("＋", scene.Inputs.Select(i => NameOf(i, inputs).Split('（')[0]));
    }

    private static string NameOf(InputRef input, IReadOnlyList<InputListItem> inputs) => inputs.FirstOrDefault(i => i.Input == input)?.Name ?? "カメラ";

    private void SyncFade(SwitcherSnapshot snap)
    {
        var fade = snap.Preview.Transition.Kind == TransitionKind.Fade ? snap.Preview.Transition.DurationMs : 0;
        if (fade == _fadeMs && FadeButton.Content is not null) return;
        _fadeMs = fade;
        FadeButton.Content = FadeLabel();
    }

    private static string RoleText(NodeRole r) => r switch { NodeRole.Sender => "送信", NodeRole.Receiver => "受信", _ => "送受信" };

    // ---------------------------------------------------------------- camera tiles

    private bool _tilesLarge;

    private void RefreshTiles(SwitcherSnapshot? snap, IReadOnlyList<InputListItem> inputs, ILookup<string, string> receivers)
    {
        var order = snap?.Preview.Inputs.ToList() ?? [];
        var onAir = snap?.Program.Inputs.ToHashSet() ?? [];
        var changed = false;
        foreach (var gone in _tiles.Keys.Except(inputs.Select(i => i.Input)).ToList())
        {
            InputTiles.Children.Remove(_tiles[gone]);
            _tiles.Remove(gone);
            changed = true;
        }
        for (var n = 0; n < inputs.Count; n++)
        {
            var i = inputs[n];
            if (!_tiles.TryGetValue(i.Input, out var tile))
            {
                _tiles[i.Input] = tile = new CameraTile(i.Input, Dispatcher, SetUsed, SetSending, OpenAdjust);
                changed = true;
            }
            var at = InputTiles.Children.IndexOf(tile);
            if (at != n)
            {
                if (at >= 0) InputTiles.Children.RemoveAt(at);
                InputTiles.Children.Insert(n, tile);
            }
            bool? sending = i.Kind == InputKind.Own && _node.Profile.Role != NodeRole.Receiver && _node.Sources.Find(i.Input.CameraKey) is { } source &&
                SendPolicy.Evaluate(source.Descriptor with { ExplicitlyAllowed = true }, _node.Sources.TestGeneratorsAllowed).Allowed ? source.Descriptor.ExplicitlyAllowed : null;
            tile.Update(new TileState(i, order.IndexOf(i.Input) + 1, onAir.Contains(i.Input), snap is not null, sending, [.. receivers[i.Input.CameraKey].Where(_ => i.Kind == InputKind.Own)]));
        }
        if (!changed) return;
        TilePictures.SetTiles(_tiles.Values);
        ArrangeTiles();
    }

    private void OnTileAreaChanged(object sender, SizeChangedEventArgs e) => ArrangeTiles();

    /// <summary>Large: the biggest width at which all tiles fit. Otherwise one strip below 本番, two rows at most.</summary>
    private void ArrangeTiles()
    {
        const double gap = 6, small = 208;
        var width = TileScroll.ActualWidth;
        if (width < 100) return;
        var tile = small;
        var count = _tiles.Count + 1; // with 「＋」
        if (_tilesLarge)
        {
            for (var columns = 1; columns <= count; columns++)
            {
                var rows = (count + columns - 1) / columns;
                var w = Math.Floor(width / columns) - gap;
                while (w > small && rows * (CameraTile.HeightOf(w) + gap) > TileScroll.ActualHeight) w -= 4;
                tile = Math.Max(tile, Math.Min(w, 900));
            }
        }
        else if (count * (small + gap) > width && (count - 1) * (small + gap) + 100 > width)
        {
            tile = Math.Max(170, Math.Floor((width - 110) / Math.Max(1, _tiles.Count)) - gap); // slightly smaller before a second row
        }
        foreach (var t in _tiles.Values) t.SetWidth(tile);
        _addButton.Height = CameraTile.HeightOf(tile) + 2;
        _addButton.Width = _tilesLarge && _tiles.Count == 0 ? 220 : 90;
        TileScroll.MaxHeight = _tilesLarge ? double.PositiveInfinity : 2 * (CameraTile.HeightOf(tile) + gap) + 4;
    }

    private void SetUsed(InputRef input, bool use) => Run(new UseInputCommand(NewId(), CommandSource.Desktop, input, use));

    private void SetSending(InputRef input, bool send)
    {
        _node.SetCameraAllowed(input.CameraKey, send);
        RefreshStatus();
    }

    private void OpenAdjust(InputRef input, string name)
    {
        if (_node.Switcher is { } sw) new AdjustWindow(_node, sw, input, name) { Owner = this }.Show();
    }

    private void Run(SwitcherCommand command)
    {
        if (_node.Switcher is not { } sw) return;
        Report(sw.Execute(command));
        RefreshStatus();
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

    private void Recall(string sceneId) => Run(new RecallSceneCommand(NewId(), CommandSource.Desktop, sceneId));

    private void Report(CommandResult r)
    {
        Message.Text = r.Status switch
        {
            CommandStatus.Done or CommandStatus.Duplicate => r.Message,
            CommandStatus.NotReady => "映像待ち: " + string.Join("、", r.MissingInputs.Select(m => NameOf(m, _node.Inputs()))) + "（本番は維持）",
            _ => r.Message,
        };
        Message.Foreground = (Brush)FindResource(r.Ok ? "SubText" : "Warn");
        _messageAt = DateTime.UtcNow;
    }

    private DateTime _messageAt;

    // ---------------------------------------------------------------- switching

    private void OnTake(object sender, RoutedEventArgs e) => Take(null);
    private void OnCut(object sender, RoutedEventArgs e) => Take(Transition.Cut);

    private void Take(Transition? t)
    {
        // The state shown here is at most half a second old; a change by another device since then is refused.
        if (_node.Switcher is { } sw) Run(new TakeCommand(NewId(), CommandSource.Desktop, t) { ExpectedStateVersion = sw.Snapshot().StateVersion });
    }

    private string FadeLabel() => _fadeMs == 0 ? "フェードなし" : $"フェード {_fadeMs / 1000.0:0.0}秒";

    private void OnFadeDuration(object sender, RoutedEventArgs e)
    {
        int[] steps = [0, 300, 500, 1000, 2000];
        _fadeMs = steps[(Array.IndexOf(steps, _fadeMs) + 1) % steps.Length];
        if (_node.Switcher is not { } sw) return;
        var snap = sw.Snapshot();
        Run(new SetPreviewCommand(NewId(), CommandSource.Desktop,
            snap.Preview with { Transition = _fadeMs > 0 ? new Transition(TransitionKind.Fade, _fadeMs) : Transition.Cut }) { ExpectedStateVersion = snap.StateVersion });
        FadeButton.Content = FadeLabel();
    }

    private void OnSaveScene(object sender, RoutedEventArgs e)
    {
        if (_node.Switcher is not { } sw) return;
        var snap = sw.Snapshot();
        var label = LayoutOptions.First(o => o.Kind == snap.Preview.Layout).Label;
        var name = DisplayName(snap.Preview, _node.Inputs());
        Run(new SavePreviewCommand(NewId(), CommandSource.Desktop, null, snap.Preview.Layout == LayoutKind.Single ? name : $"{label}　{name}") { ExpectedStateVersion = snap.StateVersion });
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
        // 本番 follows by itself in the instant mode: there is nothing to confirm.
        if (HotkeyMap.ToCommand(action) is { } cmd && _node.Switcher is { Instant: false }) Run(cmd);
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

    /// <summary>「＋」: another PC with the app, or a browser of a phone or PC.</summary>
    private void OnAdd() => ShowAdd(browserAtOnce: false);

    internal void ShowAdd(bool browserAtOnce)
    {
        OpenOverlay("追加");
        var pc = new PcPairingPanel(_node);
        OverlayBody.Children.Add(Section("PC アプリを追加"));
        OverlayBody.Children.Add(pc);
        BrowserPairingPanel? browser = null;
        if (_node.Switcher is not null)
        {
            browser = new BrowserPairingPanel(_host);
            OverlayBody.Children.Add(Section("ブラウザーを追加（スマホ・PC）"));
            OverlayBody.Children.Add(browser);
            if (browserAtOnce) _ = browser.ShowAsync();
        }
        _overlayRefresh = () => { pc.Refresh(); browser?.Refresh(); };
    }

    private void OpenOverlay(string title)
    {
        OverlayTitle.Text = title;
        OverlayBody.Children.Clear();
        _overlayRefresh = null;
        Overlay.Visibility = Visibility.Visible;
    }

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        OpenOverlay("設定");
        new SettingsBuilder(this, _host, OverlayBody).Build(out _overlayRefresh);
    }

    /// <summary>
    /// Verification aid (--ui-snapshot DIR): renders this window's own visual tree to PNG files. Nothing outside
    /// the window is captured (no screen capture), so other applications can never appear in the images.
    /// </summary>
    public async Task SnapshotAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        async Task Shot(string name, double seconds = 1.5)
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            SaveVisual(Path.Combine(dir, name + ".png"));
        }
        await Shot("start", 3);
        // Only a dedicated synthetic UI verification run changes the output automatically.
        if (_node.Profile.TestProfile && !_node.Profile.PhysicalCamerasEnabled &&
            _node.Profile.TestSources.Count >= 2 && _node.Switcher is not null)
        {
            var inputs = _node.Profile.TestSources.Take(2).Select(s => _node.LocalInput($"test-{s.Index}")).ToArray();
            foreach (var input in _node.Switcher.Snapshot().Preview.Inputs.ToList()) SetUsed(input, false);
            await Shot("unused");
            foreach (var input in inputs) SetUsed(input, true);
            OnSaveScene(this, new RoutedEventArgs());
            await Shot("used", 2);
            _node.SetConfirmBeforeProgram(true);
            Run(new SetLayoutCommand(NewId(), CommandSource.Desktop, LayoutKind.PictureInPicture));
            await Shot("confirm");
            Take(Transition.Cut);
            await Shot("taken");
            _node.SetConfirmBeforeProgram(false);
            Run(new SetLayoutCommand(NewId(), CommandSource.Desktop, null));
            ShowAdd(browserAtOnce: true);
            await Shot("add", 3);
            OnCloseOverlay(this, new RoutedEventArgs());
        }
        OnSettings(this, new RoutedEventArgs());
        await Shot("settings");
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
            // Only the window's own area: a visual's bounds also include parts that are clipped on screen.
            dc.DrawRectangle(new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = size }, null, size);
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

    /// <summary>A picture arrived within the last second and a half.</summary>
    public bool IsFresh => Volatile.Read(ref _last) is var t and not 0 && System.Diagnostics.Stopwatch.GetElapsedTime(t) < TimeSpan.FromSeconds(1.5);
    private long _last;

    public void Push(MonitorImage img) => Push(img.Bgra, img.Width, img.Height);

    public void Push(byte[] bgra, int width, int height)
    {
        Volatile.Write(ref _last, System.Diagnostics.Stopwatch.GetTimestamp());
        lock (_gate)
        {
            var length = width * height * 4;
            if (_pending is null || _pending.Length != length) _pending = new byte[length];
            Buffer.BlockCopy(bgra, 0, _pending, 0, length);
            _w = width;
            _h = height;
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
