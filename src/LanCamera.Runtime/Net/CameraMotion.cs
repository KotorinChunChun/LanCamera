using System.Collections.Concurrent;
using System.Diagnostics;
using LanCamera.Core;
using LanCamera.Transport;

namespace LanCamera.Runtime.Net;

internal sealed class MotionGate
{
    private readonly Lock _sync = new();
    private string? _owner;
    private long _last;
    private bool _busy;

    internal bool Enter(string owner, long timestamp)
    {
        lock (_sync)
        {
            if (_busy || (_owner != null && Stopwatch.GetElapsedTime(_last, timestamp).TotalMilliseconds <
                (_owner == owner ? 120 : 1500))) return false;
            _busy = true;
            _owner = owner;
            _last = timestamp;
            return true;
        }
    }

    internal void Release() { lock (_sync) _busy = false; }
}

public sealed partial class LanCameraNode
{
    private readonly ConcurrentDictionary<string, MotionGate> _motion = new(StringComparer.Ordinal);

    public async Task<PtzResultBody> MoveCameraAsync(InputRef input, string axis, int step)
    {
        var move = new PtzBody(input.CameraKey, axis, step);
        if (!ValidMove(move)) return new(false, "操作が不正です");
        if (input.DeviceId == Identity.DeviceId)
            return await Task.Run(() => MoveLocal(null, move), _cts.Token).ConfigureAwait(false);
        if (Session(input.DeviceId) is not { } peer) return new(false, "送信元と接続していません");
        try
        {
            var reply = await peer.Connection.RequestAsync(ControlMessage.Create(MessageTypes.Ptz, move),
                TimeSpan.FromSeconds(3), _cts.Token).ConfigureAwait(false);
            if (reply.Type == MessageTypes.PtzResult && reply.GetBody<PtzResultBody>() is { } r)
                return new(r.Ok, SafeText(r.Reason));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RuntimeLog.Warn($"camera move: {ex.GetType().Name}");
        }
        // A timeout must never automatically repeat a movement.
        return new(false, "カメラの応答を確認できません");
    }

    internal static bool ValidMove(PtzBody? move) =>
        move is { Axis: "pan" or "tilt" or "zoom", Value: -1 or 1 } && IsValidKey(move.Key);

    private PtzResultBody MoveLocal(PeerSession? peer, PtzBody? request)
    {
        if (request is null || !ValidMove(request)) return new(false, "操作が不正です");
        var key = request.Key;
        var owner = peer?.Connection.RemoteDeviceId ?? Identity.DeviceId;
        if (peer != null)
        {
            if (!Profile.PtzPeers.Contains(owner) || SendingStopped || !ReferenceEquals(Session(owner), peer) ||
                !Trust.TryGet(owner, out var trusted) || trusted is null ||
                !trusted.Permissions.HasFlag(PeerPermissions.Ptz | PeerPermissions.ViewStreams))
                return new(false, "送信側で操作が許可されていません");
            lock (_gate)
                if (!_publications.ContainsKey((owner, key))) return new(false, "配信中のカメラを選択してください");
        }
        var source = Sources.Find(key);
        if (source is not { Present: true, Descriptor.Origin: InputOrigin.PhysicalCamera } ||
            (peer != null && !source.Descriptor.ExplicitlyAllowed))
            return new(false, "物理カメラがありません");
        var gate = _motion.GetOrAdd(key, static _ => new());
        if (!gate.Enter(owner, Stopwatch.GetTimestamp())) return new(false, "別の操作を処理中です");
        try
        {
            return source.Move(request.Axis switch { "pan" => 0, "tilt" => 1, _ => 2 }, request.Value) switch
            {
                0 => new(true, "カメラを調整しました"),
                1 => new(false, "可動範囲の端です"),
                null => new(false, "カメラは停止中です"),
                _ => new(false, "非対応またはデバイスが応答しません")
            };
        }
        finally { gate.Release(); }
    }
}
