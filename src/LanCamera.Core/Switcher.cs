namespace LanCamera.Core;

public enum CommandSource
{
    Desktop,
    Hotkey,
    Remote,
    Api,
}

public abstract record SwitcherCommand(string RequestId, CommandSource Source)
{
    /// <summary>When set, the command is rejected unless it matches the current state version (stale UI protection).</summary>
    public long? ExpectedStateVersion { get; init; }
}

public sealed record RecallSceneCommand(string RequestId, CommandSource Source, string SceneId) : SwitcherCommand(RequestId, Source);
public sealed record SelectCameraCommand(string RequestId, CommandSource Source, InputRef Input) : SwitcherCommand(RequestId, Source);
public sealed record SetPreviewCommand(string RequestId, CommandSource Source, Scene Scene) : SwitcherCommand(RequestId, Source);
/// <summary>Preview -> program using the preview scene's transition (or an override).</summary>
public sealed record TakeCommand(string RequestId, CommandSource Source, Transition? Override = null) : SwitcherCommand(RequestId, Source);
/// <summary>
/// 使用: adds or removes one input of the output, keeping the order of use. <paramref name="Auto"/> marks an arrival
/// (another PC, a browser): it is only placed when there is room and never displaces what the user chose.
/// </summary>
public sealed record UseInputCommand(string RequestId, CommandSource Source, InputRef Input, bool Use, bool Auto = false) : SwitcherCommand(RequestId, Source);
/// <summary>Arranges the used inputs; null = automatic (1 single, 2 left/right, 3-4 grid).</summary>
public sealed record SetLayoutCommand(string RequestId, CommandSource Source, LayoutKind? Layout) : SwitcherCommand(RequestId, Source);
/// <summary>The used inputs change places so that they follow <paramref name="Order"/>; places, sizes and frames stay.</summary>
public sealed record ReorderInputsCommand(string RequestId, CommandSource Source, IReadOnlyList<InputRef> Order) : SwitcherCommand(RequestId, Source);
/// <summary>Changes the crop and/or colour of one input, whether or not it is placed now; other inputs are untouched.</summary>
public sealed record AdjustInputCommand(string RequestId, CommandSource Source, InputRef Input, RectF? Crop, ColorAdjust? Adjust) : SwitcherCommand(RequestId, Source);
public sealed record CancelPreviewCommand(string RequestId, CommandSource Source) : SwitcherCommand(RequestId, Source);
public sealed record SavePreviewCommand(string RequestId, CommandSource Source, string? SceneId, string? Name) : SwitcherCommand(RequestId, Source);

public enum CommandStatus
{
    Done,
    Duplicate,
    StaleVersion,
    NotReady,
    Busy,
    UnknownScene,
    Invalid,
}

public sealed record CommandResult(CommandStatus Status, long StateVersion, string Message, IReadOnlyList<InputRef> MissingInputs)
{
    public bool Ok => Status is CommandStatus.Done or CommandStatus.Duplicate;
}

/// <summary>Immutable snapshot for renderers and UIs.</summary>
public sealed record SwitcherSnapshot(
    long StateVersion,
    Scene Preview,
    long PreviewVersion,
    Scene Program,
    long ProgramVersion,
    Scene? TransitionTarget,
    float TransitionMix,
    Transition? ActiveTransition)
{
    /// <summary>The program follows the preview by itself (no 本番に反映 step).</summary>
    public bool Instant { get; init; }

    /// <summary>The layout follows the number of used inputs.</summary>
    public bool AutoLayout { get; init; }

    /// <summary>Instant mode: the program has not caught up with the preview yet (waiting for video).</summary>
    public bool Pending { get; init; }

    public IReadOnlyList<InputRef> Recovering { get; init; } = [];
    internal Scene? Arranged { get; init; }
    internal Scene? ArrangedTarget { get; init; }

    /// <summary>What the output shows of <see cref="Program"/>: without the cameras that have been away for long.</summary>
    public Scene Shown => Arranged ?? Program;
    public Scene? ShownTarget => ArrangedTarget ?? TransitionTarget;
}

/// <summary>Crop and colour remembered for one input.</summary>
public sealed record InputLook(InputRef Input, RectF Source, ColorAdjust Adjust);

/// <summary>What is restored at the next start.</summary>
public sealed record OutputState(Scene Preview, bool AutoLayout, IReadOnlyList<InputLook> Looks);

/// <summary>
/// Preview/program state machine shared by the desktop UI, hotkeys and the remote (phone) page.
/// Invariants (design 3, imp P6, security S09):
///  * Preview and program are separate immutable scenes; editing preview never changes program.
///  * Only Take moves preview to program, and only when every input of the preview is ready
///    (first valid frame received). Otherwise program is kept and the missing inputs are reported.
///  * A Take while a transition runs is rejected (Busy): no double execution.
///  * A repeated RequestId returns the earlier result without executing again.
/// Instant mode (v0.1.0 design 2): the same preview edits are followed by the program on the render clock, with the
/// same readiness rule. A set of inputs that does not become complete within <see cref="PartialAfter"/> is shown with
/// what is there, but never without any video.
/// </summary>
public sealed class Switcher
{
    private const int RequestCacheSize = 256;
    private const int MaxLooks = 256;
    public static readonly TimeSpan PartialAfter = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan MotionTime = TimeSpan.FromMilliseconds(250);
    /// <summary>A camera without video for this long gives its room to the others. Its place is kept for when it is back.</summary>
    public static readonly TimeSpan AwayAfter = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly SceneStore? _store;
    private readonly TimeProvider _time;
    private readonly Func<InputRef, bool> _isReady;
    private readonly Dictionary<string, CommandResult> _results = [];
    private readonly Queue<string> _resultOrder = new();

    private Scene _preview;
    private Scene _program;
    private long _previewVersion = 1;
    private long _programVersion = 1;
    private long _stateVersion = 1;
    private Scene? _target;
    private Transition? _active;
    private long _transitionStart;
    private readonly Dictionary<InputRef, InputLook> _looks = [];
    private bool _instant;
    private bool _autoLayout = true;
    private bool _programAutoLayout = true, _targetAutoLayout;
    private bool _follow;
    private long _followSince;
    private List<InputRef> _aside = [];
    private HashSet<InputRef> _absent = []; // inputs already missing when a partial take started
    private readonly Dictionary<InputRef, long> _missingSince = [];
    private readonly HashSet<InputRef> _away = [];
    private readonly Dictionary<InputRef, long> _returned = [];
    private readonly Dictionary<InputRef, long> _checking = [];
    private static readonly TimeSpan RelapseWindow = TimeSpan.FromSeconds(6);
    // Longer than the compositor's 1s freshness limit: one isolated frame cannot pass.
    private static readonly TimeSpan SteadyFor = TimeSpan.FromMilliseconds(1500);
    private IReadOnlyList<SceneLayer>? _motionFrom;
    private long _motionStart;

    public Switcher(Scene initialProgram, SceneStore? store, Func<InputRef, bool> isReady, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(initialProgram);
        _program = initialProgram;
        _preview = initialProgram;
        _store = store;
        _isReady = isReady ?? throw new ArgumentNullException(nameof(isReady));
        _time = time ?? TimeProvider.System;
    }

    public event Action<SwitcherSnapshot>? StateChanged;

    /// <summary>Program follows the preview by itself. Switching it on applies the current preview.</summary>
    public bool Instant
    {
        get { lock (_gate) return _instant; }
        set
        {
            SwitcherSnapshot snap;
            lock (_gate)
            {
                if (_instant == value) return;
                _instant = value;
                _follow = false;
                if (value) FollowLocked();
                _stateVersion++;
                snap = SnapshotLocked();
            }
            StateChanged?.Invoke(snap);
        }
    }

    public OutputState Export()
    {
        lock (_gate) return new(_preview, _autoLayout, [.. _looks.Values]);
    }

    /// <summary>Restores the preview, the layout mode and the remembered crops. The program is only changed by the
    /// instant mode or by an explicit take.</summary>
    public void Restore(OutputState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        SwitcherSnapshot snap;
        lock (_gate)
        {
            foreach (var l in state.Looks ?? []) RememberLook(l with { Source = l.Source.Clamp(), Adjust = (l.Adjust ?? ColorAdjust.None).Clamp() });
            _autoLayout = state.AutoLayout;
            SetPreviewLocked(SceneStore.Sanitize(state.Preview));
            snap = SnapshotLocked();
        }
        StateChanged?.Invoke(snap);
    }

    /// <summary>Remembered crop and colour of an input (full picture, no correction when never adjusted).</summary>
    public InputLook LookOf(InputRef input)
    {
        lock (_gate) return LookLocked(input);
    }

    /// <summary>Removes inputs that no longer exist (e.g. an unpaired device) from the preview and the memory.</summary>
    public void Forget(Func<InputRef, bool> gone)
    {
        ArgumentNullException.ThrowIfNull(gone);
        SwitcherSnapshot? snap = null;
        lock (_gate)
        {
            foreach (var i in _looks.Keys.Where(gone).ToList()) _looks.Remove(i);
            var used = _preview.Inputs.ToList();
            if (used.Any(gone))
            {
                PlaceLocked([.. used.Where(i => !gone(i))], _autoLayout ? null : _preview.Layout);
                snap = SnapshotLocked();
            }
        }
        if (snap is not null) StateChanged?.Invoke(snap);
    }

    /// <summary>Takes inputs out of 本番 and the preview at once, also where a take is confirmed by hand: their video
    /// ends now. Crop and colour stay remembered.</summary>
    public void TakeOut(Func<InputRef, bool> ended)
    {
        ArgumentNullException.ThrowIfNull(ended);
        SwitcherSnapshot snap;
        lock (_gate)
        {
            var used = _preview.Inputs.ToList();
            var placed = used.Any(ended);
            var shown = _program.Inputs.Any(ended);
            var coming = _target?.Inputs.Any(ended) == true;
            if (!placed && !shown && !coming) return;
            if (shown)
            {
                _motionFrom = null;
                _program = _program.WithLayers([.. _program.Layers.Where(l => !ended(l.Input))]);
                _programVersion++;
            }
            if (coming)
            {
                _target = null;
                _active = null;
            }
            if (placed) PlaceLocked([.. used.Where(i => !ended(i))], _autoLayout ? null : _preview.Layout);
            else if (_instant) FollowLocked();
            _stateVersion++;
            snap = SnapshotLocked();
        }
        StateChanged?.Invoke(snap);
    }

    public static Scene EmptyScene { get; } = new("empty", "なし", LayoutKind.Single, [], Transition.Cut);

    // A read can be the first clock observation after the end of a fade.
    // Route it through Tick so subscribers release the old inputs exactly once.
    public SwitcherSnapshot Snapshot() => Tick();

    /// <summary>Called by the render clock; completes a finished transition.</summary>
    public SwitcherSnapshot Tick()
    {
        SwitcherSnapshot snap;
        bool changed;
        lock (_gate)
        {
            changed = AdvanceLocked() | WatchLocked();
            snap = SnapshotLocked();
        }
        if (changed) StateChanged?.Invoke(snap);
        return snap;
    }

    public CommandResult Execute(SwitcherCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        Tick();
        CommandResult result;
        SwitcherSnapshot? snap = null;
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(command.RequestId) && _results.TryGetValue(command.RequestId, out var previous))
                return previous.Ok ? previous with { Status = CommandStatus.Duplicate } : previous;
            if (command.ExpectedStateVersion is { } expected && expected != _stateVersion)
            {
                result = new(CommandStatus.StaleVersion, _stateVersion, "画面が古いため操作を取り消しました", []);
            }
            else
            {
                var before = _stateVersion;
                result = ExecuteLocked(command);
                if (_stateVersion != before) snap = SnapshotLocked();
            }
            Remember(command.RequestId, result);
        }
        if (snap is not null) StateChanged?.Invoke(snap);
        return result;
    }

    private CommandResult ExecuteLocked(SwitcherCommand command)
    {
        switch (command)
        {
            case RecallSceneCommand recall:
                {
                    var scene = _store?.Find(recall.SceneId);
                    if (scene is null) return new(CommandStatus.UnknownScene, _stateVersion, "シーンが見つかりません", []);
                    _autoLayout = false; // the scene's own arrangement counts from here
                    SetPreviewLocked(scene);
                    return Done(_instant ? "シーンを呼び出しました" : "プレビューに呼び出しました");
                }
            case SelectCameraCommand select:
                {
                    var scene = new Scene("camera:" + select.Input, select.Input.ToString(), LayoutKind.Single,
                        Layouts.Build(LayoutKind.Single, [select.Input], LooksFor([select.Input])), _preview.Transition);
                    SetPreviewLocked(scene);
                    return Done(_instant ? "カメラを切り替えました" : "プレビューのカメラを選択しました");
                }
            case UseInputCommand use:
                return UseLocked(use);
            case SetLayoutCommand layout:
                {
                    if (layout.Layout is { } k && !Enum.IsDefined(k)) return new(CommandStatus.Invalid, _stateVersion, "不明な並びです", []);
                    _autoLayout = layout.Layout is null;
                    // Inputs that do not fit are kept aside, so a wider layout brings them back.
                    var all = _preview.Inputs.Concat(_aside).Distinct().ToList();
                    var room = _autoLayout ? Layouts.AutoCapacity : Layouts.Capacity(layout.Layout!.Value);
                    PlaceLocked([.. all.Take(room)], layout.Layout);
                    _aside = [.. all.Skip(room)];
                    return Done("並びを変更しました");
                }
            case ReorderInputsCommand reorder:
                return ReorderLocked(reorder.Order);
            case AdjustInputCommand adjust:
                {
                    var look = LookLocked(adjust.Input);
                    look = look with { Source = adjust.Crop?.Clamp() ?? look.Source, Adjust = adjust.Adjust?.Clamp() ?? look.Adjust };
                    var aside = _aside;
                    if (_preview.Layers.Any(l => l.Input == adjust.Input))
                        SetPreviewLocked(_preview.WithLayers([.. _preview.Layers.Select(l => l.Input == adjust.Input ? l with { Source = look.Source, Adjust = look.Adjust } : l)]));
                    else
                        _stateVersion++;
                    _aside = aside;
                    RememberLook(look);
                    return Done("調整しました");
                }
            case SetPreviewCommand set:
                SetPreviewLocked(SceneStore.Sanitize(set.Scene));
                return Done("プレビューを更新しました");
            case SavePreviewCommand save:
                {
                    if (_store is null) return new(CommandStatus.Invalid, _stateVersion, "保存先がありません", []);
                    var id = string.IsNullOrWhiteSpace(save.SceneId) ? "scene-" + Guid.NewGuid().ToString("N")[..8] : save.SceneId!;
                    var scene = _preview with { Id = id, Name = string.IsNullOrWhiteSpace(save.Name) ? _preview.Name : save.Name! };
                    _store.Upsert(scene);
                    _preview = SceneStore.Sanitize(scene);
                    _previewVersion++;
                    _stateVersion++;
                    return Done("シーンを保存しました");
                }
            case CancelPreviewCommand:
                if (_instant || _active is not null) return new(CommandStatus.Busy, _stateVersion, "現在は取り消せません", []);
                SetPreviewLocked(_program);
                _autoLayout = _programAutoLayout;
                return Done("本番と同じ構図に戻しました");
            case TakeCommand take:
                return TakeLocked(take.Override);
            default:
                return new(CommandStatus.Invalid, _stateVersion, "不明な操作です", []);
        }
    }

    private CommandResult TakeLocked(Transition? overrideTransition, bool partial = false)
    {
        if (_active is not null) return new(CommandStatus.Busy, _stateVersion, "切替中です", []);
        var missing = _preview.Inputs.Where(i => !_isReady(i)).ToList();
        if (missing.Count > 0 && !partial) return new(CommandStatus.NotReady, _stateVersion, "映像が届いていない入力があります", missing);
        var transition = (overrideTransition ?? _preview.Transition).Clamp();
        if (transition.Kind == TransitionKind.Cut || transition.DurationMs <= 0)
        {
            _programAutoLayout = _autoLayout;
            _program = _preview;
            _motionFrom = null;
            _programVersion++;
        }
        else
        {
            _targetAutoLayout = _autoLayout;
            _target = _preview;
            _absent = [.. missing];
            _active = transition;
            _transitionStart = _time.GetTimestamp();
        }
        _follow = false;
        _stateVersion++;
        return Done(transition.Kind == TransitionKind.Cut ? "本番に切り替えました" : "本番へクロスフェード中です");
    }

    private void SetPreviewLocked(Scene scene)
    {
        _preview = scene;
        _aside = [];
        foreach (var l in scene.Layers) RememberLook(new InputLook(l.Input, l.Source, l.Adjust));
        _previewVersion++;
        _stateVersion++;
        if (_instant) FollowLocked();
    }

    private void FollowLocked()
    {
        _follow = true;
        _followSince = _time.GetTimestamp();
    }

    private InputLook LookLocked(InputRef input) => _looks.GetValueOrDefault(input) ?? new InputLook(input, RectF.Full, ColorAdjust.None);

    private void RememberLook(InputLook look)
    {
        if (look.Source == RectF.Full && look.Adjust == ColorAdjust.None) _looks.Remove(look.Input);
        else if (_looks.Count < MaxLooks || _looks.ContainsKey(look.Input)) _looks[look.Input] = look;
    }

    private List<SceneLayer> LooksFor(IEnumerable<InputRef> inputs) =>
        [.. inputs.Select(LookLocked).Select(l => new SceneLayer(l.Input, l.Source, RectF.Full, l.Adjust))];

    /// <summary>Puts the inputs into the preview; null layout = automatic.</summary>
    private void PlaceLocked(List<InputRef> inputs, LayoutKind? layout)
    {
        var kind = layout ?? Layouts.Auto(inputs.Count);
        SetPreviewLocked(new Scene(PlacedId, "使用中のカメラ", kind, Layouts.Build(kind, inputs, LooksFor(inputs)), _preview.Transition));
    }

    /// <summary>Id of a preview made by placing inputs (not a saved scene).</summary>
    public const string PlacedId = "preview";

    private CommandResult ReorderLocked(IReadOnlyList<InputRef> order)
    {
        int Place(InputRef i) { var at = order.ToList().IndexOf(i); return at < 0 ? int.MaxValue : at; }
        var aside = _aside.OrderBy(Place).ToList();
        var before = _preview.Inputs.ToList();
        var after = before.OrderBy(Place).ToList();
        if (!before.SequenceEqual(after))
        {
            SetPreviewLocked(_preview.WithLayers([.. _preview.Layers.Select(l =>
            {
                var look = LookLocked(after[before.IndexOf(l.Input)]);
                return l with { Input = look.Input, Source = look.Source, Adjust = look.Adjust };
            })]) with { Id = PlacedId, Name = "使用中のカメラ" });
        }
        _aside = aside;
        return Done("");
    }

    private CommandResult UseLocked(UseInputCommand use)
    {
        var used = _preview.Inputs.ToList();
        if (use.Use == used.Contains(use.Input)) return Done("");
        var message = use.Use ? "追加しました" : "除外しました";
        if (!use.Use)
        {
            used.Remove(use.Input);
        }
        else
        {
            var capacity = _autoLayout ? Layouts.AutoCapacity : Layouts.Capacity(_preview.Layout);
            if (used.Count >= capacity)
            {
                if (use.Auto) return new(CommandStatus.Invalid, _stateVersion, "空きがないため一覧だけに表示します", []);
                used.RemoveRange(0, used.Count - capacity + 1);
                message = $"この並びは{capacity}台までのため、先に追加したカメラを除外しました";
            }
            used.Add(use.Input);
        }
        PlaceLocked(used, _autoLayout ? null : _preview.Layout);
        return Done(message);
    }

    /// <summary>Instant mode: moves the program toward the preview when it may. Returns true when something changed.</summary>
    private bool FollowStepLocked()
    {
        if (!_follow || !_instant || _active is not null) return false;
        if (_program.Layers.Count == 0 && _preview.Layers.Count == 0)
        {
            _follow = false;
            return false;
        }
        if (SamePictures(_program, _preview))
        {
            // Only crops or colours differ: glide there instead of cross-fading a camera with itself.
            _motionFrom = ProgramLayersLocked();
            _motionStart = _time.GetTimestamp();
            _programAutoLayout = _autoLayout;
            _program = _preview;
            _programVersion++;
            _stateVersion++;
            _follow = false;
            return true;
        }
        var inputs = _preview.Inputs.ToList();
        var ready = inputs.Count(_isReady);
        if (ready < inputs.Count && (ready == 0 || _time.GetElapsedTime(_followSince) < PartialAfter)) return false;
        return TakeLocked(null, partial: true).Status == CommandStatus.Done;
    }

    private static bool SamePictures(Scene a, Scene b)
    {
        if (a.Layers.Count == 0 || a.Layers.Count != b.Layers.Count) return false;
        for (var i = 0; i < a.Layers.Count; i++)
        {
            var (x, y) = (a.Layers[i], b.Layers[i]);
            if (x.Input != y.Input || x.Dest != y.Dest || x.Opacity != y.Opacity || x.Border != y.Border) return false;
        }
        return true;
    }

    private IReadOnlyList<SceneLayer> ProgramLayersLocked()
    {
        if (_motionFrom is not { } from) return _program.Layers;
        var t = (float)(_time.GetElapsedTime(_motionStart) / MotionTime);
        if (t >= 1 || from.Count != _program.Layers.Count)
        {
            _motionFrom = null;
            return _program.Layers;
        }
        t = t * t * (3 - 2 * t);
        float Mix(float a, float b) => a + (b - a) * t;
        return [.. _program.Layers.Select((l, i) =>
        {
            var (s, a) = (from[i].Source, from[i].Adjust);
            return l with
            {
                Source = new RectF(Mix(s.X, l.Source.X), Mix(s.Y, l.Source.Y), Mix(s.W, l.Source.W), Mix(s.H, l.Source.H)),
                Adjust = new ColorAdjust(Mix(a.Brightness, l.Adjust.Brightness), Mix(a.Contrast, l.Adjust.Contrast),
                    Mix(a.Saturation, l.Adjust.Saturation), Mix(a.Hue, l.Adjust.Hue), Mix(a.Gamma, l.Adjust.Gamma)),
            };
        })];
    }

    private CommandResult Done(string message) => new(CommandStatus.Done, _stateVersion, message, []);

    private bool AdvanceLocked()
    {
        if (_active is null || _target is null) return FollowStepLocked();
        if (_target.Inputs.Any(i => !_absent.Contains(i) && !_isReady(i)) && _program.Inputs.All(_isReady))
        {
            _target = null;
            _active = null;
            _stateVersion++;
            if (_instant) FollowLocked(); // try again when the video is back
            return true;
        }
        if (_time.GetElapsedTime(_transitionStart).TotalMilliseconds < _active.DurationMs) return false;
        _programAutoLayout = _targetAutoLayout;
        _program = _target;
        _motionFrom = null;
        _programVersion++;
        _target = null;
        _active = null;
        _stateVersion++;
        return true;
    }

    /// <summary>Notes which cameras of the output have been away for long. Returns true when the output changes.</summary>
    private bool WatchLocked()
    {
        var watched = _program.Inputs.Concat(_preview.Inputs).Concat(_target?.Inputs ?? []).ToHashSet();
        foreach (var i in _missingSince.Keys.Where(i => !watched.Contains(i)).ToList()) _missingSince.Remove(i);
        var changed = _away.RemoveWhere(i => !watched.Contains(i)) > 0;
        foreach (var i in _returned.Keys.Where(i => !watched.Contains(i)).ToList()) _returned.Remove(i);
        foreach (var i in _checking.Keys.Where(i => !watched.Contains(i)).ToList()) changed |= _checking.Remove(i);
        foreach (var i in watched)
        {
            if (_isReady(i))
            {
                if (_missingSince.Remove(i))
                {
                    if (_away.Contains(i) && _returned.ContainsKey(i))
                    {
                        _checking[i] = _time.GetTimestamp();
                        changed = true;
                    }
                    _returned[i] = _time.GetTimestamp();
                }
                if (_checking.TryGetValue(i, out var start))
                {
                    if (_time.GetElapsedTime(start) < SteadyFor) continue;
                    changed |= _checking.Remove(i);
                }
                changed |= _away.Remove(i);
                if (_returned.TryGetValue(i, out var back) && _time.GetElapsedTime(back) >= RelapseWindow)
                    _returned.Remove(i);
            }
            else
            {
                changed |= _checking.Remove(i);
                if (!_missingSince.TryGetValue(i, out var since))
                {
                    _missingSince[i] = _time.GetTimestamp();
                    if (_returned.ContainsKey(i)) changed |= _away.Add(i);
                }
                else if (_time.GetElapsedTime(since) >= AwayAfter) changed |= _away.Add(i);
            }
        }
        if (changed) _stateVersion++;
        return changed;
    }

    /// <summary>The same arrangement for the cameras that are there; null when nothing is left out. With none of them
    /// there, and where the places were chosen freely, everything stays.</summary>
    private Scene? ArrangeLocked(Scene? scene)
    {
        if (scene is null || _away.Count == 0 || scene.Layout == LayoutKind.Free) return null;
        var here = scene.Layers.Where(l => !_away.Contains(l.Input)).ToList();
        if (here.Count == 0 || here.Count == scene.Layers.Count) return null;
        var kind = here.Count == 1 || scene.Layout == LayoutKind.Grid2x2 ? Layouts.Auto(here.Count) : scene.Layout;
        return scene with { Layout = kind, Layers = Layouts.Build(kind, [.. here.Select(l => l.Input)], here) };
    }

    private SwitcherSnapshot SnapshotLocked()
    {
        var mix = 0f;
        if (_active is not null)
            mix = (float)Math.Clamp(_time.GetElapsedTime(_transitionStart).TotalMilliseconds / _active.DurationMs, 0, 1);
        var program = _motionFrom is null ? _program : _program.WithLayers(ProgramLayersLocked());
        return new(_stateVersion, _preview, _previewVersion, program, _programVersion, _target, mix, _active)
            { Instant = _instant, AutoLayout = _autoLayout, Pending = _follow, Arranged = ArrangeLocked(program), ArrangedTarget = ArrangeLocked(_target),
                Recovering = _checking.Count == 0 ? [] : [.. _checking.Keys] };
    }

    private void Remember(string requestId, CommandResult result)
    {
        if (string.IsNullOrEmpty(requestId)) return;
        _results[requestId] = result;
        _resultOrder.Enqueue(requestId);
        while (_resultOrder.Count > RequestCacheSize) _results.Remove(_resultOrder.Dequeue());
    }
}
