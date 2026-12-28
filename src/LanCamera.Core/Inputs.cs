using System.Globalization;
using System.Text.RegularExpressions;

namespace LanCamera.Core;

/// <summary>Identifies one camera input: the device (logical terminal) that owns it plus a camera key unique on that device.</summary>
public readonly record struct InputRef(string DeviceId, string CameraKey)
{
    public override string ToString() => $"{DeviceId}/{CameraKey}";

    public static bool TryParse(string? text, out InputRef value)
    {
        value = default;
        if (string.IsNullOrEmpty(text)) return false;
        var i = text.IndexOf('/', StringComparison.Ordinal);
        if (i <= 0 || i == text.Length - 1) return false;
        value = new InputRef(text[..i], text[(i + 1)..]);
        return true;
    }
}

/// <summary>Where the frames of an input come from. Decided inside the app, never from a remote claim.</summary>
public enum InputOrigin
{
    PhysicalCamera,
    TestGenerator,
    Decoded,
    Composited,
    VirtualCameraOutput,
    Unknown,
    ScreenCapture,
}

/// <summary>Classification of a capture device (mirrors LCM_DEVICE_KIND_*).</summary>
public enum CameraKind
{
    Physical = 0,
    Virtual = 1,
    LanCamera = 2,
    Redirected = 3,
    Unknown = 4,
}

/// <summary>Describes a local frame source considered for network sending.</summary>
public sealed record LocalSourceDescriptor(
    string CameraKey,
    InputOrigin Origin,
    CameraKind Kind,
    string HardwareKey,
    bool ExplicitlyAllowed);

public sealed record SendDecision(bool Allowed, string Reason)
{
    public static readonly SendDecision Ok = new(true, "ok");
    public static SendDecision Deny(string reason) => new(false, reason);
}

/// <summary>
/// Signal-loop prevention: the only things that may be sent are explicitly allowed physical cameras, user-picked screens
/// and (in test builds/profiles) the synthetic test generator. Received, composited, virtual-camera
/// and unknown-origin frames are never sendable. Checked at enumeration, settings restore, reconnect
/// and immediately before sending.
/// </summary>
public static class SendPolicy
{
    public static SendDecision Evaluate(LocalSourceDescriptor source, bool testGeneratorsAllowed)
    {
        ArgumentNullException.ThrowIfNull(source);
        switch (source.Origin)
        {
            case InputOrigin.PhysicalCamera:
                if (source.Kind != CameraKind.Physical) return SendDecision.Deny($"device-kind-{source.Kind.ToString().ToLowerInvariant()}");
                if (string.IsNullOrEmpty(source.HardwareKey)) return SendDecision.Deny("no-hardware-key");
                if (!source.ExplicitlyAllowed) return SendDecision.Deny("not-allowed-by-user");
                return SendDecision.Ok;
            case InputOrigin.ScreenCapture:
                if (!CameraKeys.IsScreenKey(source.CameraKey) || source.Kind != CameraKind.Unknown ||
                    source.HardwareKey.Length != 0) return SendDecision.Deny("invalid-screen-source");
                return source.ExplicitlyAllowed ? SendDecision.Ok : SendDecision.Deny("not-allowed-by-user");
            case InputOrigin.TestGenerator:
                if (!testGeneratorsAllowed) return SendDecision.Deny("test-generator-disabled");
                return source.ExplicitlyAllowed ? SendDecision.Ok : SendDecision.Deny("not-allowed-by-user");
            case InputOrigin.Decoded:
                return SendDecision.Deny("received-video");
            case InputOrigin.Composited:
                return SendDecision.Deny("composited-video");
            case InputOrigin.VirtualCameraOutput:
                return SendDecision.Deny("virtual-camera-output");
            default:
                return SendDecision.Deny("unknown-origin");
        }
    }
}

/// <summary>
/// Stable local camera keys. A physical camera is keyed by its hardware bus path, never by its friendly
/// name, so two identical cameras stay distinct and a missing camera is never replaced by another one.
/// </summary>
public static partial class CameraKeys
{
    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlnum();

    public static string ForPhysical(string hardwareKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(hardwareKey);
        var h = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(hardwareKey.ToLowerInvariant()));
        return "cam-" + Convert.ToHexStringLower(h, 0, 6);
    }

    public static string ForTest(int index) => "test-" + index.ToString(CultureInfo.InvariantCulture);

    public static bool IsTestKey(string key) => key.StartsWith("test-", StringComparison.Ordinal);

    public static bool IsScreenKey(string key) => key.StartsWith("screen-", StringComparison.Ordinal)
        && Guid.TryParseExact(key.AsSpan(7), "N", out _);

    public static string Sanitize(string text) => NonAlnum().Replace(text.ToLowerInvariant(), "-").Trim('-');
}
