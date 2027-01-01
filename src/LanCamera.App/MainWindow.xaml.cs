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
    private int _fadeMs = 500;
    private bool _allowClose;
    private string _scenesSignature = "";
    internal SharePointPage? SharePoint { get; }
    private string? _joinDrawn;
    private readonly JoinCode _join;
    private Action? _overlayRefresh;

    internal MainWindow(NodeHost host, string dataDirectory, SharePointPage? sharePoint = null)
    {
        InitializeComponent();
        _host = host;
        SharePoint = sharePoint;
        _node = host.Node;
        Title = App.Title("メイン");
        _placementPath = Path.Combine(dataDirectory, "window.json");
        _trayNoticePath = Path.Combine(dataDirectory, "tray-notice-shown");
        _preview = new MonitorSink(PreviewImage, Dispatcher);
        _program = new MonitorSink(ProgramImage, Dispatcher);
        TilePictures = new TileVideo(_node);
        _join = new JoinCode(host);
        _addButton = AddTile.Create(() => ShowAdd());
        if (_node.IsDisplay)
        {
            ScreenButton.Visibility = Visibility.Collapsed;
            SwitchBar.Visibility = SceneBar.Visibility = TileScroll.Visibility = StopButton.Visibility = PreviewPane.Visibility = Visibility.Collapsed;
            PreviewColumn.Width = new GridLength(0);
            ProgramLabel.Text = "受信機の本番";
        }
        InputTiles.Children.Add(_addButton);
        _ = new TileDrag(InputTiles, Move);
        IsVisibleChanged += (_, _) => UpdateViewing();
        StateChanged += (_, _) => UpdateViewing();
        SizeChanged += (_, e) => FitSwitchBar(e.NewSize.Width < 1000);
        _hotkeys = HotkeyMap.CreateDefault(_node.Scenes.Scenes.Select(s => s.Id).ToList());
        foreach (var (kind, label) in Layouts.Choices) AddLayoutButton(label, kind);
        FadeButton.Content = FadeLabel();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();
        SourceInitialized += (_, _) => ApplyPlacement();
        Loaded += (_, _) => { if (_node.IsDisplay && _node.Profile.FullScreen) ShowFullScreen(); };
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

    /// <summary>Narrow window: less room inside the buttons, so that all of them stay whole at the smallest size.</summary>
    private void FitSwitchBar(bool narrow)
    {
        foreach (Button b in LayoutButtons.Children) b.Padding = new Thickness(narrow ? 5 : 11, 7, narrow ? 5 : 11, 7);
        foreach (Button b in SwitchButtons.Children) b.Padding = new Thickness(narrow ? 8 : 14, 7, narrow ? 8 : 14, 7);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>All cameras are captured and shown while the window can be seen; closed to the tray, only what is
    /// used or sent keeps running.</summary>
    private void UpdateViewing()
    {
        if (_frozen) return;
        var seen = IsVisible && WindowState != WindowState.Minimized;
        if (!IsVisible && _page is not null) CloseOverlay(); // closed to the tray: nobody sees the PIN
        if (!seen) { ShowJoinCode(); CloseFullScreen(); }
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

    // ---------------------------------------------------------------- full screen

    private FullScreenWindow? _full;

    private void OnFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void OnProgramPressed(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        e.Handled = true;
        ToggleFullScreen();
    }

    /// <summary>Asked for here: a display starts this way from now on, or no longer.</summary>
    private void ToggleFullScreen()
    {
        if (_full is null) ShowFullScreen(); else CloseFullScreen();
        RememberFullScreen(_full is not null);
    }

    private void RememberFullScreen(bool on)
    {
        if (_node.IsDisplay && _node.Profile.FullScreen != on) _node.UpdateProfile(p => p with { FullScreen = on });
    }

    private void ShowFullScreen()
    {
        if (_full is not null || Monitors.Visibility != Visibility.Visible || _node.Composition is not { } c) return;
        _full = new FullScreenWindow(this, c);
        _full.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Escape or Key.F11)) { OnKey(this, e); return; }
            e.Handled = true;
            _full?.Close();
        };
        _full.Closed += (_, _) =>
        {
            if (_full is not null) _excluded.Remove(_full);
            _full = null;
            if (!_leavingFullScreen) { RememberFullScreen(false); Activate(); }
        };
        _full.Show();
        if (_screen is not null && !ExcludeFromShare(_full)) StopScreenShare();
    }

    private bool _leavingFullScreen;

    /// <summary>The window goes to the tray or the app ends: that does not change how a display starts.</summary>
    private void CloseFullScreen()
    {
        _leavingFullScreen = true;
        _full?.Close();
        _leavingFullScreen = false;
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
        _placed = true;
        if (p.Maximized) Loaded += (_, _) => WindowState = WindowState.Maximized;
    }

    private bool _placed;

    public void SavePlacement()
    {
        if (!_placed) return; // started in the tray and never shown
        var dpi = VisualTreeHelper.GetDpi(this);
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (r.IsEmpty) return;
        try
        {
            WindowPlacementStore.Save(_placementPath, new WindowPlacementData(r.Left * dpi.DpiScaleX, r.Top * dpi.DpiScaleY, r.Width * dpi.DpiScaleX, r.Height * dpi.DpiScaleY, WindowState == WindowState.Maximized, null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RuntimeLog.Warn($"window placement not saved: {ex.GetType().Name}");
        }
    }

    internal DirectConnection Direct { get; } = new();
    public void AllowClose()
    {
        _allowClose = true;
        StopScreenShare();
        CloseFullScreen();
        _timer.Stop();
        TilePictures.Dispose();
        _join.Close();
        Direct.Dispose();
    }

    private bool _frozen;

    /// <summary>The node behind this window ends: only the text is left until a new window covers it.</summary>
    internal void Freeze(string text)
    {
        foreach (var w in OwnedWindows.Cast<Window>().ToList()) w.Close();
        CloseTrayNotice();
        OpenOverlay(text);
        OverlayClose.Visibility = Visibility.Collapsed;
        AllowClose();
        _frozen = true;
        if (_viewing is not null && _node.Composition is { } c) c.ProgramMonitor -= _program.Push;
        AttachPreview(false);
        _viewing?.Dispose();
        _viewing = null;
    }

    /// <summary>What ends when the role changes now; empty when nothing is sent, received or used.</summary>
    internal IReadOnlyList<string> Running()
    {
        var running = new List<string>();
        var names = _node.Peers().ToDictionary(p => p.DeviceId, p => p.Name);
        var sentTo = _node.Subscriptions.Snapshot().Select(s => names.GetValueOrDefault(s.SubscriberDeviceId, "不明な端末")).Distinct().Order(StringComparer.CurrentCulture).ToList();
        if (_node.SendingBrowserVideo) sentTo.Add("ブラウザー");
        if (sentTo.Count > 0) running.Add($"{string.Join("、", sentTo)} へ配信中");
        var from = _node.Display() is { Live: true } display ? [display.Receiver ?? "受信機"]
            : _node.Inputs().Where(i => i.Kind != InputKind.Own && i.State == "受信中").Select(i => i.Name).ToList();
        if (from.Count > 0) running.Add($"{string.Join("、", from)} を受信中");
        if (_node.Composition?.Stats().ConsumerActive == true) running.Add("会議アプリで使用中");
        return running;
    }

    private void OnClosingWindow(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return; // App.End already saved it
        SavePlacement();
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
        if (_allowClose) return; // a change told while everything is closed
        var snap = _node.Switcher?.Snapshot();
        NodeTitle.Text = $"{_node.Profile.Name}（{Roles.Text(_node.Profile.Role)}）";
        if (_node.Display() is { } display) { RefreshDisplay(display); return; }
        var peers = _node.Peers();
        PeerSummary.Text = string.Join("　", peers.Select(p => $"{(p.Connected ? "●" : "○")} {p.Name}{(OffersNothing(p) ? "（配信オフ）" : "")}"));
        var names = peers.ToDictionary(p => p.DeviceId, p => p.Name);
        var receivers = _node.Subscriptions.Snapshot().ToLookup(s => s.CameraKey, s => names.GetValueOrDefault(s.SubscriberDeviceId, "不明な端末"));
        var capturing = _node.Sources.Sources.Count(s => s.Users > 0);
        var sentTo = receivers.SelectMany(r => r).Distinct().Order(StringComparer.CurrentCulture).ToList();
        if (_node.SendingBrowserVideo) sentTo.Add("ブラウザー");
        // Red means that somebody receives it. Capturing for the own window is not.
        CaptureState.Text = (capturing > 0 ? $"撮影中 {capturing}台　" : "") +
            (_node.SendingStopped ? "端末向け配信を停止中" : sentTo.Count > 0 ? $"● 配信中：{string.Join("、", sentTo)} へ" : "");
        if (_node.SendingStateSaveFailed) CaptureState.Text += "　保存失敗・再起動時は要確認";
        CaptureState.Foreground = (Brush)FindResource(_node.SendingStopped || _node.SendingStateSaveFailed ? "Warn" : sentTo.Count > 0 ? "Program" : "SubText");
        StopButton.Content = _node.SendingStopped ? "端末向け配信を再開" : "端末向け配信を停止";
        StopButton.ToolTip = _node.SendingStopped ? "端末向け配信を再開します。画面共有には再度選択が必要です。"
            : "PC・ブラウザー向けの配信とこのPCの画面共有を停止します。会議映像は会議アプリ側で停止してください。";
        StopButton.Visibility = _node.SendingStopped || sentTo.Count > 0 || _host.Remote is not null || _node.Sources.Sources.Any(s => s.Usable && s.Descriptor.ExplicitlyAllowed) ? Visibility.Visible : Visibility.Collapsed;
        if (Message.Text.Length > 0 && DateTime.UtcNow - _messageAt > TimeSpan.FromSeconds(6)) Message.Text = "";
        var inputs = _node.Inputs();
        BrowserLimit.Visibility = _node.BrowserCameraLimitReached ? Visibility.Visible : Visibility.Collapsed;
        if (BrowserLimit.Visibility == Visibility.Visible)
            BrowserLimit.Text = $"ブラウザー映像は{LanCameraNode.MaxBrowserCameras}枠使用中です。不要な送信を停止し、本番・プレビューから外して再接続してください。";
        if (snap is not null)
        {
            SyncFade(snap);
            PreviewName.Text = DisplayName(snap.Preview, inputs);
            ProgramName.Text = snap.ShownTarget is null ? DisplayName(snap.Shown, inputs) : $"{DisplayName(snap.Shown, inputs)} → {DisplayName(snap.ShownTarget, inputs)}";
            // Also what 本番 still waits for: after a start it stays empty until the first picture.
            var missing = (snap.Instant ? snap.Program.Inputs.Concat(snap.Preview.Inputs).Distinct() : snap.Program.Inputs).Where(i => _node.Composition?.IsReady(i) == false)
                .Select(i => inputs.FirstOrDefault(x => x.Input == i)).Where(i => i is not null && i.State is not ("受信中" or "取得中"))
                .Select(i => $"{i!.Name}：{i.State}").ToList();
            ProgramNote.Text = string.Join("　", missing);
            ProgramNote.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var st = _node.Composition?.Stats();
            if (st is not null && st.OutputOwnerBusy)
                ProgramStats.Text = "別の LanCamera が同じ出力に書き込み中のため、この端末からは出力していません";
            else if (st is not null)
                ProgramStats.Text = st.ProgramUpdates == 0 ? $"出力 {st.OutputWidth}×{st.OutputHeight}" : $"出力 {st.OutputWidth}×{st.OutputHeight}　遅延 {st.LatencyP50:0}ms（p95 {st.LatencyP95:0}）{(st.ConsumerActive ? "　会議アプリ使用中" : "")}";
            var lowered = _node.RemoteInputs().Where(r => r.Limit is not null && r.QualityText is not null && snap.Program.Inputs.Contains(r.Input)).ToList();
            if (st is { OutputOwnerBusy: false } && lowered.Count > 0)
                ProgramStats.Text += "　" + string.Join("　", lowered.Select(r => $"{NameOf(r.Input, inputs)}：画質 {r.QualityText}"));
            foreach (Button b in LayoutButtons.Children)
                b.BorderBrush = (Brush)FindResource((snap.AutoLayout ? b.Tag is null : b.Tag is LayoutKind k && k == snap.Preview.Layout) ? "Accent" : "Line");
        }
        RefreshScenes();
        RefreshTiles(snap, inputs, receivers);
        ShowJoinCode();
        ShowNeeded(snap);
        UpdateMeeting(snap, inputs);
        _overlayRefresh?.Invoke();
    }

    /// <summary>A code for the LAN registers whoever reads it: it is accepted only while it can be seen here.</summary>
    private void ShowJoinCode()
    {
        var link = _join.Current(IsVisible && WindowState != WindowState.Minimized && Overlay.Visibility != Visibility.Visible);
        if (_joinDrawn == link) return;
        _joinDrawn = link;
        AddTile.ShowQr(_addButton, link, _node.Profile.ShownJoinQr == JoinQr.Lan ? "LAN" : "SharePoint");
        ArrangeTiles();
    }

    /// <summary>A display PC: the picture of the receiver, where it comes from, and what is output.</summary>
    private void RefreshDisplay(DisplayView display)
    {
        PeerSummary.Text = display.Receiver is { } name ? $"接続先：{name}" : "";
        ProgramNote.Text = display.Problem ?? "";
        ProgramNote.Visibility = display.Problem is null ? Visibility.Collapsed : Visibility.Visible;
        var st = _node.Composition?.Stats();
        ProgramStats.Text = st is null ? "" : st.OutputOwnerBusy ? "別の LanCamera が同じ出力に書き込み中のため、この端末からは出力していません"
            : $"出力 {st.OutputWidth}×{st.OutputHeight}{(display.Live && !double.IsNaN(st.LatencyP50) ? $"　遅延 {st.LatencyP50:0}ms（p95 {st.LatencyP95:0}）" : "")}{(display.Quality is { } q ? $"　画質 {q}" : "")}{(st.ConsumerActive ? "　会議アプリ使用中" : "")}";
        _overlayRefresh?.Invoke();
    }

    /// <summary>Nothing used: only the cameras, as large as possible. Used: 本番. スタジオモード: also プレビュー and 反映.</summary>
    private void ShowNeeded(SwitcherSnapshot? snap)
    {
        var used = snap is not null && (snap.Preview.Layers.Count > 0 || snap.Program.Layers.Count > 0 || snap.TransitionTarget is not null);
        var confirm = used && !snap!.Instant;
        static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        Monitors.Visibility = Show(used);
        SwitchBar.Visibility = Show(used && !_meeting);
        PreviewPane.Visibility = CutButton.Visibility = TakeButton.Visibility = Show(confirm);
        PreviewColumn.Width = confirm ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        MonitorRow.Height = used ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        TileRow.Height = used || _meeting ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        if (_meeting) MonitorRow.Height = new GridLength(1, GridUnitType.Star);
        QrButton.Visibility = Show(_node.JoinLink is not null);
        QrButton.BorderBrush = (Brush)FindResource(_node.Profile.ShowProgramQr ? "Accent" : "Line");
        SceneButtons.Visibility = Show(!_meeting);
        ScenesButton.Visibility = Show(!_meeting && SceneButtons.Children.Count > 0);
        SceneBar.Visibility = Show((!_meeting && SceneButtons.Children.Count > 0) || Message.Text.Length > 0);
        AttachPreview(_viewing is not null && confirm);
        if (_tilesLarge != !used)
        {
            _tilesLarge = !used;
            ArrangeTiles();
        }
    }

    private string DisplayName(Scene scene, IReadOnlyList<InputListItem> inputs)
    {
        // Placed by hand, or no longer saved: name the cameras. A saved scene has its own name.
        if (_node.Scenes.Find(scene.Id) is { } saved) return saved.Name;
        return scene.Layers.Count == 0 ? "なし" : string.Join("＋", scene.Inputs.Select(i => inputs.FirstOrDefault(x => x.Input == i)?.ShortName ?? "カメラ"));
    }

    private static string NameOf(InputRef input, IReadOnlyList<InputListItem> inputs) => inputs.FirstOrDefault(i => i.Input == input)?.Name ?? "カメラ";

    private void SyncFade(SwitcherSnapshot snap)
    {
        var fade = snap.Preview.Transition.Kind == TransitionKind.Fade ? snap.Preview.Transition.DurationMs : 0;
        if (fade == _fadeMs && FadeButton.Content is not null) return;
        _fadeMs = fade;
        FadeButton.Content = FadeLabel();
    }

    /// <summary>Connected, has cameras, and sends none of them: the most common reason of 「映らない」.</summary>
    internal static bool OffersNothing(PeerView p) => p is { Connected: true, Inputs.Count: 0, CamerasOff: > 0 };

    // ---------------------------------------------------------------- camera tiles

    private bool _tilesLarge;

    private void RefreshTiles(SwitcherSnapshot? snap, IReadOnlyList<InputListItem> inputs, ILookup<string, string> receivers)
    {
        var order = snap?.Preview.Inputs.ToList() ?? [];
        var onAir = snap?.Shown.Inputs.ToHashSet() ?? [];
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
            if (snap?.Recovering.Contains(i.Input) == true) i = i with { State = "復帰確認中" };
            if (!_tiles.TryGetValue(i.Input, out var tile))
            {
                // The place in the list, not the number of use: it stays while cameras are taken in and out.
                _tiles[i.Input] = tile = new CameraTile(i.Input, Dispatcher, SetUsed, SetSending, OpenAdjust, Select, Receive);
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
            tile.Update(new TileState(i, order.IndexOf(i.Input) + 1, onAir.Contains(i.Input), snap is not null, sending, _node.SendingStopped, [.. receivers[i.Input.CameraKey].Where(_ => i.Kind == InputKind.Own)], i.State == InputText.NotReceiving, order.Count == 1 && order[0] == i.Input, n + 1));
        }
        if (!changed) return;
        TilePictures.SetTiles(_tiles.Values);
        ArrangeTiles();
    }

    private void OnTileAreaChanged(object sender, SizeChangedEventArgs e) => ArrangeTiles();

    /// <summary>The strip scrolls sideways: the ordinary wheel moves it.</summary>
    private void OnTileWheel(object sender, MouseWheelEventArgs e)
    {
        if (_tilesLarge) return;
        TileScroll.ScrollToHorizontalOffset(TileScroll.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    /// <summary>Large: the biggest width at which all tiles fit. Otherwise one strip below 本番, which gets all other room.</summary>
    private void ArrangeTiles()
    {
        const double gap = 6, small = 228;
        TileScroll.HorizontalScrollBarVisibility = _tilesLarge ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        TileScroll.VerticalScrollBarVisibility = _tilesLarge ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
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
        foreach (var t in _tiles.Values) t.SetWidth(tile);
        _addButton.Height = CameraTile.HeightOf(tile) + 2;
        _addButton.Width = _tilesLarge && _tiles.Count == 0 ? 220 : _joinDrawn is null ? 90 : 160;
    }

    private void SetUsed(InputRef input, bool use) => Run(new UseInputCommand(NewId(), CommandSource.Desktop, input, use));

    private void Move(InputRef input, InputRef? before)
    {
        _node.MoveInput(input, before);
        RefreshStatus();
    }

    /// <summary>Only this camera, as on the browser page.</summary>
    private void Select(InputRef input) => Run(new SelectCameraCommand(NewId(), CommandSource.Desktop, input));

    private void SetSending(InputRef input, bool send)
    {
        _node.SetCameraAllowed(input.CameraKey, send);
        RefreshStatus();
    }

    /// <summary>「受信する」 on a tile: for all cameras of that PC.</summary>
    private void Receive(InputRef input)
    {
        _node.SetReceiving(input.DeviceId, true);
        RefreshStatus();
    }

    private void OpenAdjust(InputRef input, string name)
    {
        if (_node.Switcher is not { } sw) return;
        var adjust = new AdjustWindow(_host, sw, input, name) { Owner = this };
        adjust.Closed += (_, _) => _excluded.Remove(adjust);
        adjust.Show();
        if (_screen is not null && !ExcludeFromShare(adjust)) StopScreenShare();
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
            b.MouseRightButtonUp += (_, _) => ShowScenes();
            SceneButtons.Children.Add(b);
            index++;
        }
        ScenesButton.Visibility = scenes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _hotkeysDirty = true;
    }

    private void OnScenes(object sender, RoutedEventArgs e) => ShowScenes();

    private void ShowScenes()
    {
        OpenOverlay("シーンの管理");
        new SceneList(_node, OverlayBody, id =>
        {
            if (_node.Switcher is { } sw && _node.Scenes.Find(id) is { } scene)
                Run(new SavePreviewCommand(NewId(), CommandSource.Desktop, id, scene.Name) { ExpectedStateVersion = sw.Snapshot().StateVersion });
        }).Build(out _overlayRefresh);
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

    private void OnQr(object sender, RoutedEventArgs e)
    {
        _node.SetProgramQr(!_node.Profile.ShowProgramQr);
        RefreshStatus();
    }

    private void OnSaveScene(object sender, RoutedEventArgs e)
    {
        if (_node.Switcher is not { } sw) return;
        var version = sw.Snapshot().StateVersion;
        if (_node.NewSceneName() is { } name) Run(new SavePreviewCommand(NewId(), CommandSource.Desktop, null, name) { ExpectedStateVersion = version });
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11 && !e.IsRepeat) { e.Handled = true; ToggleFullScreen(); return; }
        if (e.OriginalSource is TextBox || _node.IsDisplay) return;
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
        if (mods == KeyModifiers.None && Overlay.Visibility != Visibility.Visible && NumberKeys.Place(vk) is { } place)
        {
            e.Handled = true;
            if (!e.IsRepeat && _node.Inputs().ElementAtOrDefault(place - 1) is { } camera && camera.State != InputText.NotReceiving) Select(camera.Input);
            return;
        }
        var action = _hotkeys.Resolve(new KeyGesture(mods, vk), e.IsRepeat);
        if (action is null) return;
        e.Handled = true;
        if (action.Kind == HotkeyActionKind.RecallScene && action.SceneId is not null) { Recall(action.SceneId); return; }
        // 本番 follows by itself in the instant mode: there is nothing to confirm.
        if (HotkeyMap.ToCommand(action) is { } cmd && _node.Switcher is { Instant: false }) Run(cmd);
    }

    private void OnStopSending(object sender, RoutedEventArgs e)
    {
        if (_node.SendingStopped) _node.ResumeSending();
        else { StopScreenShare(); _node.StopAllSending(); }
        RefreshStatus();
    }

    // ---------------------------------------------------------------- settings overlay

    private PairingPage? _page;
    private Action? _back;

    private void OnCloseOverlay(object sender, RoutedEventArgs e) => CloseOverlay();

    private void CloseOverlay()
    {
        LeavePage();
        Overlay.Visibility = Visibility.Collapsed;
        OverlayBody.Children.Clear();
        _overlayRefresh = null;
    }

    /// <summary>Waiting for a PC and reading a QR code end with their screen.</summary>
    private void LeavePage()
    {
        _page?.Leave();
        _page = null;
        _back = null;
        OverlayBack.Visibility = Visibility.Collapsed;
    }

    private void OnOverlayBack(object sender, RoutedEventArgs e)
    {
        if (_page?.GoBack() != true) _back?.Invoke();
    }

    /// <summary>「＋」 and 「別端末のカメラを追加する」 of the settings: waits for PCs, phones and browsers.</summary>
    internal void ShowAdd(Action? back = null) => ShowPage(new AddPage(_host, SharePoint), back);

    internal void ShowConnect(Action back, string? address = null, Func<IReadOnlyList<DiscoveredDevice>>? found = null) => ShowPage(new ConnectPage(_node, found, address), back);

    private void ShowPage(PairingPage page, Action? back)
    {
        OpenOverlay(page.Title);
        _page = page;
        _back = back;
        void UpdateHeader()
        {
            if (page != _page) return;
            OverlayTitle.Text = page.Title;
            OverlayBack.Content = page.BackLabel ?? "戻る";
            OverlayBack.Visibility = back is null && page.BackLabel is null ? Visibility.Collapsed : Visibility.Visible;
            OverlayScroll.ScrollToTop();
            if (page.BackLabel is not null) OverlayBack.Focus();
        }
        page.TitleChanged += UpdateHeader;
        OverlayBody.Children.Add(page);
        UpdateHeader();
        _overlayRefresh = page.Refresh;
    }

    private void OpenOverlay(string title)
    {
        LeavePage();
        OverlayTitle.Text = title;
        OverlayBody.Children.Clear();
        OverlayTabs.Children.Clear();
        _overlayRefresh = null;
        Overlay.Visibility = Visibility.Visible;
    }

    private void OnSettings(object sender, RoutedEventArgs e) => ShowSettings();

    internal void ShowSettings(string? tab = null)
    {
        OpenOverlay("設定");
        new SettingsBuilder(this, _host, OverlayBody, OverlayTabs).Build(out _overlayRefresh);
        if (tab is not null) OverlayTabs.Children.OfType<Button>().First(b => (string)b.Content == tab).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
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
            _node.Profile.TestSources.Count >= 2 && _host.ReceivesPhones)
        {
            var inputs = _node.Profile.TestSources.Take(2).Select(s => _node.LocalInput($"test-{s.Index}")).ToArray();
            foreach (var input in _node.Switcher!.Snapshot().Preview.Inputs.ToList()) SetUsed(input, false);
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
            var key = $"test-{_node.Profile.TestSources[0].Index}";
            SetSending(_node.LocalInput(key), true);
            await Shot("sending-on");
            OnStopSending(this, new RoutedEventArgs());
            await Shot("sending-stopped");
            OnStopSending(this, new RoutedEventArgs());
            Select(inputs[1]);
            await Shot("selected");
            OnMeetingMode(this, new RoutedEventArgs());
            await Shot("meeting", 0.5);
            _node.SetConfirmBeforeProgram(true);
            Select(inputs[0]);
            await Shot("meeting-planned", 0.5);
            Select(inputs[1]);
            await Shot("meeting-cancel", 0.5);
            Select(inputs[0]);
            Take(Transition.Cut);
            await Shot("meeting-taken", 0.5);
            OnStopSending(this, new RoutedEventArgs());
            await Shot("meeting-stop", 0.5);
            OnStopSending(this, new RoutedEventArgs());
            _node.SetConfirmBeforeProgram(false);
            OnMeetingMode(this, new RoutedEventArgs());
            // Test profiles never search the network: two made-up PCs show how the list looks.
            static DiscoveredDevice Made(string name) => new("sample-" + name, name, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 47600), false, DateTimeOffset.UtcNow);
            ShowAdd();
            await Shot("add");
            if (_host.RemoteAddresses().Count > 0) await SnapshotGuideAsync(dir, Shot);
            void Back() => ShowSettings("接続");
            ShowConnect(Back, null, () => [Made("会議室PC"), Made("受付PC")]);
            await Shot("connect");
            ((ConnectPage)_page!).ChooseFirst();
            await Shot("connect-pin");
            ShowConnect(Back, "192.0.2.10");
            await Shot("connect-address");
            ShowConnect(Back);
            ((ConnectPage)_page!).ScanFirst();
            await Shot("connect-scan");
            await _host.EnableRemoteAsync();
            var now = DateTimeOffset.UtcNow;
            ShowPage(new AddPage(_host, SharePoint, () => [("482915", now.AddSeconds(582))]), Back);
            await Shot("add-all");
            var help = PageControls(OverlayBody).OfType<Button>().FirstOrDefault(b => b.Content as string == "証明書の確認手順");
            help?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (help is not null)
            {
                var size = (Width, Height);
                (Width, Height) = (900, 600);
                await Shot("certificate-example", 0.35);
                (Width, Height) = size;
            }
            OnCloseOverlay(this, new RoutedEventArgs());
        }
        OnSettings(this, new RoutedEventArgs());
        foreach (var tab in OverlayTabs.Children.OfType<Button>().ToList())
        {
            tab.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Shot("settings-" + tab.Content);
        }
        OnCloseOverlay(this, new RoutedEventArgs());
        File.WriteAllText(Path.Combine(dir, "placement.txt"), $"Left={Left} Top={Top} Width={Width} Height={Height} State={WindowState}");
    }

    private static IEnumerable<FrameworkElement> PageControls(FrameworkElement parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<FrameworkElement>())
        {
            yield return child;
            foreach (var element in PageControls(child)) yield return element;
        }
    }

    // Run only inside the synthetic snapshot scenario. Exercise the real buttons without touching the clipboard.
    private async Task SnapshotGuideAsync(string dir, Func<string, double, Task> shot)
    {
        var size = (Width, Height);
        var controls = PageControls(OverlayBody).ToList();
        var code = controls.OfType<TextBlock>().FirstOrDefault(t => t.Text.StartsWith("コード ", StringComparison.Ordinal));
        if (code is null) return;
        var original = code.Text;
        Button? Copy(string label) => controls.OfType<Button>().FirstOrDefault(b =>
            System.Windows.Automation.AutomationProperties.GetName(b) == label + "をコピー");
        var emptyDisabled = Copy("SharePoint URL")?.IsEnabled == false;
        var pageAddress = controls.OfType<TextBox>().FirstOrDefault(t =>
            System.Windows.Automation.AutomationProperties.GetName(t) == "SharePoint のページのアドレス");
        var editUpdates = false;
        if (pageAddress is { Text.Length: 0 } && Copy("SharePoint URL") is { } pageCopy)
        {
            pageAddress.Text = "https://example.invalid/";
            editUpdates = pageCopy.IsEnabled;
            pageAddress.Text = "   ";
            editUpdates &= !pageCopy.IsEnabled;
            pageAddress.Text = "";
        }
        var addressEnabled = Copy("LAN URL")?.IsEnabled == true;
        var help = controls.OfType<Button>().Single(b => b.Content as string == "証明書の確認手順");
        Width = 900;
        Height = 600;
        await shot("add-small", 0.4);
        var helpVisible = help.TranslatePoint(new Point(0, help.ActualHeight), OverlayScroll).Y <= OverlayScroll.ActualHeight;
        help.BringIntoView();
        await Task.Delay(100);
        help.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await shot("certificate-small", 0.4);
        var bottom = OverlayBack.TranslatePoint(new Point(0, OverlayBack.ActualHeight), this).Y;
        var backVisible = OverlayBack.IsVisible && bottom > 0 && bottom < ActualHeight && OverlayScroll.VerticalOffset == 0;
        var displayed = PageControls(OverlayBody).OfType<TextBlock>().Select(t => t.Text)
            .FirstOrDefault(text => text.Replace(" ", "").Replace("\n", "").Length == 64 &&
                text.All(c => char.IsAsciiHexDigit(c) || char.IsWhiteSpace(c))) ?? "";
        var hash = string.Concat(displayed.Where(char.IsAsciiHexDigit));
        var port = _host.RemoteAddresses().FirstOrDefault(a => a.IsLoopback)?.Port;
        OverlayBack.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await shot("add-returned", 0.35);
        var sameCode = code.IsVisible && original == code.Text;
        File.WriteAllText(Path.Combine(dir, "pairing-checks.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            Width, Height, bottom, helpVisible, backVisible, sameCode, emptyDisabled, editUpdates, addressEnabled, port, hash,
            grouped = displayed.Split([' ', '\n']).Count(s => s.Length == 8) == 8,
            matches = hash.Length == 64 && hash == _host.Remote?.CertificateFingerprint
        }));
        (Width, Height) = size;
    }

    private void SaveVisual(string path)
    {
        if (Content is not FrameworkElement root) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen()) dc.DrawRectangle(Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        bmp.Render(dv);
        bmp.Render(root); // as laid out: clipped parts do not change the scale
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    internal static TextBlock Section(string title) => Ui.Heading(title);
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
