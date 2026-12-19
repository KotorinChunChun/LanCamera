using System.Net;
using LanCamera.Core;
using Microsoft.Extensions.Logging;

namespace LanCamera.Remote;

/// <summary>One selectable input as shown on the phone page.</summary>
public sealed record RemoteInputInfo(string InputRef, string Name, string State, bool Ready);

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

public sealed record RegisteredBrowser(string Id, string Label, DateTimeOffset RegisteredAt, DateTimeOffset LastSeen, DateTimeOffset ExpiresAt);
