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
    Transition? ActiveTransition);

/// <summary>
/// Preview/program state machine shared by the desktop UI, hotkeys and the remote (phone) page.
/// Invariants (design 3, imp P6, security S09):
///  * Preview and program are separate immutable scenes; editing preview never changes program.
///  * Only Take moves preview to program, and only when every input of the preview is ready
///    (first valid frame received). Otherwise program is kept and the missing inputs are reported.
///  * A Take while a transition runs is rejected (Busy): no double execution.
///  * A repeated RequestId returns the earlier result without executing again.
/// </summary>
public sealed class Switcher
{
    private const int RequestCacheSize = 256;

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
            changed = AdvanceLocked();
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
                    SetPreviewLocked(scene);
                    return Done("プレビューに呼び出しました");
                }
            case SelectCameraCommand select:
                {
                    var scene = new Scene("camera:" + select.Input, select.Input.ToString(), LayoutKind.Single,
                        Layouts.Build(LayoutKind.Single, [select.Input], _preview.Layers), _preview.Transition);
                    SetPreviewLocked(scene);
                    return Done("プレビューのカメラを選択しました");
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
            case TakeCommand take:
                return TakeLocked(take.Override);
            default:
                return new(CommandStatus.Invalid, _stateVersion, "不明な操作です", []);
        }
    }

    private CommandResult TakeLocked(Transition? overrideTransition)
    {
        if (_active is not null) return new(CommandStatus.Busy, _stateVersion, "切替中です", []);
        var missing = _preview.Inputs.Where(i => !_isReady(i)).ToList();
        if (missing.Count > 0) return new(CommandStatus.NotReady, _stateVersion, "映像が届いていない入力があります", missing);
        var transition = (overrideTransition ?? _preview.Transition).Clamp();
        if (transition.Kind == TransitionKind.Cut || transition.DurationMs <= 0)
        {
            _program = _preview;
            _programVersion++;
        }
        else
        {
            _target = _preview;
            _active = transition;
            _transitionStart = _time.GetTimestamp();
        }
        _stateVersion++;
        return Done(transition.Kind == TransitionKind.Cut ? "本番に切り替えました" : "本番へクロスフェード中です");
    }

    private void SetPreviewLocked(Scene scene)
    {
        _preview = scene;
        _previewVersion++;
        _stateVersion++;
    }

    private CommandResult Done(string message) => new(CommandStatus.Done, _stateVersion, message, []);

    private bool AdvanceLocked()
    {
        if (_active is null || _target is null) return false;
        if (_target.Inputs.Any(i => !_isReady(i)) && _program.Inputs.All(_isReady))
        {
            _target = null;
            _active = null;
            _stateVersion++;
            return true;
        }
        if (_time.GetElapsedTime(_transitionStart).TotalMilliseconds < _active.DurationMs) return false;
        _program = _target;
        _programVersion++;
        _target = null;
        _active = null;
        _stateVersion++;
        return true;
    }

    private SwitcherSnapshot SnapshotLocked()
    {
        var mix = 0f;
        if (_active is not null)
            mix = (float)Math.Clamp(_time.GetElapsedTime(_transitionStart).TotalMilliseconds / _active.DurationMs, 0, 1);
        return new(_stateVersion, _preview, _previewVersion, _program, _programVersion, _target, mix, _active);
    }

    private void Remember(string requestId, CommandResult result)
    {
        if (string.IsNullOrEmpty(requestId)) return;
        _results[requestId] = result;
        _resultOrder.Enqueue(requestId);
        while (_resultOrder.Count > RequestCacheSize) _results.Remove(_resultOrder.Dequeue());
    }
}
