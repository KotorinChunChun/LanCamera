using LanCamera.Core;

namespace LanCamera.Runtime.Net;

/// <summary>Application messages carried on the authenticated control channel (types are stable wire names).</summary>
public static class MessageTypes
{
    public const string Hello = "cam.hello";
    public const string Inputs = "cam.inputs";
    public const string Subscribe = "cam.subscribe";
    public const string SubscribeResult = "cam.subscribe.result";
    public const string Unsubscribe = "cam.unsubscribe";
    public const string SetQuality = "cam.quality";
    public const string SetQualityResult = "cam.quality.result";
    public const string SubscriptionEnded = "cam.subscription.ended";
    public const string Ptz = "cam.ptz";
    public const string PtzResult = "cam.ptz.result";
}

public sealed record AdvertisedInput(string Key, string Name, string Kind, string Status, int Width, int Height);

public sealed record HelloBody(int Version, string Name, string Role, string Link, int MediaPort, IReadOnlyList<AdvertisedInput> Inputs, bool PtzSupported, int ControlPort = 0, int? CamerasOff = null, bool? Program = null);

/// <summary><c>CamerasOff</c>: how many cameras are present but not offered (配信 off or stopped); null from peers older than v0.1.2.
/// <c>Program</c>: the program may be asked for by this PC if it is a display (v0.1.9).</summary>
public sealed record InputsBody(IReadOnlyList<AdvertisedInput> Inputs, int? CamerasOff = null, bool? Program = null);

public sealed record SubscribeBody(string Key, string Quality, int ReceiverMediaPort);

/// <summary>Key material is sent only on the authenticated TLS control channel and never logged.</summary>
public sealed record SubscribeResultBody(bool Ok, string Reason, long Generation, uint Ssrc, byte[]? Key, byte[]? Salt, int SenderMediaPort, int Width, int Height);

public sealed record UnsubscribeBody(string Key, long Generation);

public sealed record SetQualityBody(string Key, long Generation, string Quality, bool Drain = false);

public sealed record SetQualityResultBody(bool Ok, string Reason);

public sealed record SubscriptionEndedBody(string Key, long Generation, string Reason);

public sealed record PtzBody(string Key, string Axis, int Value);

public sealed record PtzResultBody(bool Ok, string Reason);

/// <summary>Snapshot of a connected or known peer for UIs.</summary>
public sealed record PeerView(string DeviceId, string Name, bool Connected, string Endpoint, string PathKind, double? RttMs, IReadOnlyList<AdvertisedInput> Inputs, string? LastError,
    int Candidates = 0, string? PathReason = null, int? CamerasOff = null, string? Role = null, bool Receiving = false);

/// <summary>Snapshot of a remote input subscription on the receiver.</summary>
public sealed record RemoteInputView(InputRef Input, string Name, string Quality, bool Receiving, long Frames, long Lost, long Recovered, long Dropped, double CaptureToDecodeP50, double CaptureToDecodeP95, string State, long Delivered = 0, long Packets = 0, long DecodeFailures = 0, long QueueOverflows = 0, bool WaitingKeyframe = false, long KeyframeRequests = 0, string? Limit = null)
{
    /// <summary>The picture size as shown, with the reason when it was lowered; null before a picture is asked for.</summary>
    public string? QualityText => Quality == "-" ? null : Quality[..(Quality.IndexOf('p', StringComparison.Ordinal) + 1)] + (Limit is null ? "" : $"（{Limit}のため下げています）");
}

/// <summary>Snapshot of a local publication on the sender.</summary>
public sealed record PublicationView(string Key, string Quality, int Subscribers, long Encoded, long Dropped, long Refused, string? Codec, double EncodeP50, string? LastError, int BitrateKbps = 0, double ReportedLoss = 0, double ReceivedKbps = 0);

public static class QualityNames
{
    public static bool IsKnown(string q) => QualityProfile.Ladder.Any(l => l.Name == q);
}
