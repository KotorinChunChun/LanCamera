using System.Net;
using LanCamera.Core;
using Microsoft.Extensions.Logging;

namespace LanCamera.Remote;

/// <summary>What a registered browser may do. The PC decides; both by default.</summary>
[Flags]
public enum BrowserRoles
{
    None = 0,
    /// <summary>May send its own camera to the PC.</summary>
    Camera = 1,
    /// <summary>May see all pictures and switch, zoom and crop.</summary>
    Control = 2,
    Both = Camera | Control,
}

/// <summary>One selectable input as shown on the page. <paramref name="Crop"/> is the shown part (whole picture when null).</summary>
public sealed record RemoteInputInfo(string InputRef, string Name, string State, bool Ready, bool Used = false, bool OnAir = false, RectF? Crop = null);

/// <summary>One JPEG; <paramref name="Version"/> grows with every new picture of the same source.</summary>
public sealed record RemotePicture(long Version, ReadOnlyMemory<byte> Jpeg);

/// <summary>Pictures for the controller page. Implementations share one encoded picture between all viewers.</summary>
public interface IRemoteVideoSource
{
    /// <summary>Keeps all inputs captured/received for viewing until disposed.</summary>
    IDisposable Watch();

    /// <summary>Program output, or null when there is nothing newer than <paramref name="after"/>.</summary>
    RemotePicture? Program(long after);

    /// <summary>One input without crop: a small tile, or the large picture used while zooming.</summary>
    RemotePicture? Input(string inputRef, bool large, long after);
}

/// <summary>Receives the camera of one browser. Disposing means the browser stopped or disconnected.</summary>
public interface IBrowserCamera : IDisposable
{
    void PushH264(ReadOnlySpan<byte> accessUnit, bool keyframe);
    void PushJpeg(ReadOnlySpan<byte> jpeg);
}

/// <summary>One saved scene as shown on the phone page.</summary>
public sealed record RemoteSceneInfo(string Id, string Name);

/// <summary>
/// Adapter implemented by the receiving node (App / CLI). The remote host never keeps its own
/// preview/program state: every change goes through <see cref="Switcher"/>.Execute.
/// </summary>
public interface IRemoteControlTarget
{
    /// <summary>Display name of the controlled PC.</summary>
    string NodeName { get; }

    string DeviceId { get; }

    Switcher Switcher { get; }

    /// <summary>Selectable inputs (name and state). Called from request threads; must not block.</summary>
    IReadOnlyList<RemoteInputInfo> Inputs();

    IReadOnlyList<RemoteSceneInfo> Scenes();

    /// <summary>Null when this target has no video (no preview on the page).</summary>
    IRemoteVideoSource? Video => null;

    /// <summary>The input a browser's camera appears as (stable across reconnects).</summary>
    string BrowserInputRef(string browserId) => "";

    /// <summary>Attaches a browser camera; <paramref name="requestKeyframe"/> may be called from any thread. Null when full.</summary>
    IBrowserCamera? OpenBrowserCamera(string browserId, string label, Action requestKeyframe) => null;

    /// <summary>The browser was unregistered or lost the camera role: remove its input.</summary>
    void ForgetBrowser(string browserId) { }

    /// <summary>Raised when the input or scene list changes. Optional: the host also polls.</summary>
    event Action? Changed;
}

public sealed record RemoteServerOptions
{
    /// <summary>Where the server certificate and registered browsers are stored (DPAPI, current user).</summary>
    public required string DataDirectory { get; init; }

    public IPAddress BindAddress { get; init; } = IPAddress.Loopback;

    /// <summary>0 = pick a free port.</summary>
    public int Port { get; init; }

    /// <summary>Test profile only: plain HTTP. Refused unless <see cref="BindAddress"/> is 127.0.0.1.</summary>
    public bool AllowInsecureLoopbackHttp { get; init; }

    public TimeSpan DeviceLifetime { get; init; } = TimeSpan.FromDays(30);

    /// <summary>Optional. Receives only short browser ids, operation kinds and results (never codes, tokens or cookies).</summary>
    public ILogger? Logger { get; init; }
}

public sealed record PairingCode(string Code, DateTimeOffset ExpiresAt);

public sealed record RegisteredBrowser(string Id, string Label, DateTimeOffset RegisteredAt, DateTimeOffset LastSeen, DateTimeOffset ExpiresAt, BrowserRoles Roles = BrowserRoles.Both);
