using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Transport;

namespace LanCamera.Runtime.Net;

/// <summary>
/// v0.1.9: the program of a receiver goes to a display PC. It is the only composited video that is ever sent, and it can
/// not go round: a receiver sends it only to PCs whose role is Display and that were permitted one by one; a display
/// opens no camera, sends nothing and takes nothing but the program of one receiver; and the program has a key of its
/// own, is never listed among the cameras and is refused by every other role.
/// </summary>
public sealed partial class LanCameraNode
{
    public const string ProgramKey = "program";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _programOffers = new(StringComparer.Ordinal);
    private LocalSource? _program;

    public bool IsDisplay => Profile.Role == NodeRole.Display;
    private bool SendsCameras => Profile.Role is NodeRole.Sender or NodeRole.Both;
    private bool OpensCameras => Profile.PhysicalCamerasEnabled && !IsDisplay;
    private bool HasProgram => Composition is not null && !IsDisplay;

    // ------------------------------------------------------------------ receiver

    public bool IsProgramPeer(string peerId) => Profile.ProgramPeers.Contains(peerId);

    /// <summary>本番の映像を送る, for one PC. Only a PC in the display role ever asks for it.</summary>
    public void SetProgramPeer(string peerId, bool on)
    {
        if (!Trust.TryGet(peerId, out _) || IsProgramPeer(peerId) == on) return;
        UpdateProfile(p => p with { ProgramPeers = on ? [.. p.ProgramPeers, peerId] : [.. p.ProgramPeers.Where(id => id != peerId)] });
        if (!on) EndProgram(peerId, "not-permitted");
        _ = BroadcastInputsAsync();
    }

    private bool OffersProgramTo(string peerId) => HasProgram && !SendingStopped && IsProgramPeer(peerId);

    private void EndProgram(string peerId, string reason)
    {
        Publication? pub;
        lock (_gate) _publications.TryGetValue((peerId, ProgramKey), out pub);
        if (pub is null) return;
        HandleUnsubscribe(peerId, ProgramKey, pub.Generation);
        if (_sessions.TryGetValue(peerId, out var s))
            _ = s.Connection.SendAsync(ControlMessage.Create(MessageTypes.SubscriptionEnded, new SubscriptionEndedBody(ProgramKey, pub.Generation, reason)), _cts.Token);
    }

    private LocalSource? SourceOf(string key) => key != ProgramKey ? Sources.Find(key) : HasProgram ? ProgramSource() : null;

    /// <summary>Checked when something is asked for and again before every encoded picture.</summary>
    private SendDecision? SendableOf(string key) => SendingStopped ? SendDecision.Deny("sending-stopped")
        : key != ProgramKey ? Sources.Sendable(key) : HasProgram ? SendDecision.Ok : null;

    /// <summary>The compositor's output in the shape of a source. It is not in <see cref="Sources"/>, and its origin would be refused by the camera policy.</summary>
    private LocalSource ProgramSource()
    {
        lock (_gate)
            return _program ??= new LocalSource(new LocalSourceDescriptor(ProgramKey, InputOrigin.Composited, CameraKind.Unknown, "", false), "本番", null, src =>
            {
                void Push(Native.VideoFrame frame) => src.OnFrame(frame);
                Composition!.ProgramFrame += Push;
                return new Undo(() => Composition.ProgramFrame -= Push);
            });
    }

    private sealed class Undo(Action act) : IDisposable
    {
        public void Dispose() => act();
    }

    // ------------------------------------------------------------------ display

    /// <summary>The receiver whose program is shown here; null: none chosen yet.</summary>
    public string? DisplaySource => Profile.DisplaySource is { } id && Trust.TryGet(id, out _) ? id : null;

    private static InputRef ProgramOf(string peerId) => new(peerId, ProgramKey);

    public void SetDisplaySource(string peerId)
    {
        if (!IsDisplay || !Trust.TryGet(peerId, out _)) return;
        if (DisplaySource != peerId) UpdateProfile(p => p with { DisplaySource = peerId });
        ShowSource();
    }

    private void ShowSource()
    {
        if (!IsDisplay || Switcher is null || DisplaySource is not { } id) return;
        Switcher.Execute(new SelectCameraCommand("display-" + Guid.NewGuid().ToString("N"), CommandSource.Api, ProgramOf(id)));
    }

    /// <summary>The first receiver that permits it is taken, and then kept.</summary>
    private void OnProgramOffer(string peerId, bool offered)
    {
        _programOffers[peerId] = offered;
        if (offered && IsDisplay && DisplaySource is null) SetDisplaySource(peerId);
    }

    /// <summary>What a display shows now, or why it shows nothing. Null on other PCs.</summary>
    public DisplayView? Display()
    {
        if (!IsDisplay) return null;
        if (DisplaySource is not { } id)
            return new(null, false, Trust.Peers.Count == 0 ? "受信機が登録されていません" : "受信機で「本番の映像を送る」をオンにしてください");
        var name = Trust.TryGet(id, out var p) ? p!.DisplayName : "";
        var input = ProgramOf(id);
        var why = Session(id) is null ? "接続していません" : !_programOffers.GetValueOrDefault(id) ? "受信機で「本番の映像を送る」をオンにしてください"
            : Composition?.IsReady(input) == true ? null : "映像を待っています";
        return new(name, why is null, why, why is null ? RemoteInputs().FirstOrDefault(r => r.Input == input)?.QualityText : null);
    }

    /// <summary>What a display asks other PCs for, whatever a scene or a list refers to; and what nobody else ever asks for.</summary>
    private bool MayAsk(InputRef input) => IsDisplay ? DisplaySource is { } id && input == ProgramOf(id) : input.CameraKey != ProgramKey && IsReceiving(input.DeviceId);
}

/// <summary>State of a display PC: the receiver's name, whether its picture is live, and otherwise the reason.</summary>
public sealed record DisplayView(string? Receiver, bool Live, string? Problem, string? Quality = null);
