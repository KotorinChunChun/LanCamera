using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using LanCamera.Core;

namespace LanCamera.Runtime;

public enum NodeRole
{
    Sender,
    Receiver,
    Both,
}

public sealed record BrokerSettings
{
    public bool Enabled { get; init; }
    public string? Url { get; init; }
    /// <summary>DER certificate file to pin (test profiles); null = OS certificate validation.</summary>
    public string? PinnedCertificatePath { get; init; }
}

public sealed record PeerEndpoint(string DeviceId, string Host, int Port);

/// <summary>
/// Settings of one logical terminal. Each A/B/C test terminal has its own data directory, keys, ports,
/// IPC channel and settings (security doc 1). A test profile is confined to loopback.
/// </summary>
public sealed record NodeProfile
{
    public string Name { get; init; } = "LanCamera";
    public NodeRole Role { get; init; } = NodeRole.Both;
    /// <summary>本番前に確認する: the program changes only by 本番に反映. Off: it follows by itself.</summary>
    public bool ConfirmBeforeProgram { get; init; }
    /// <summary>Cameras of other PCs and browsers are used when they arrive for the first time.</summary>
    public bool AutoUseReceived { get; init; } = true;
    /// <summary>Loopback-only test profile: binds and connects only to 127.0.0.1/::1, no discovery, no external broker.</summary>
    public bool TestProfile { get; init; }
    public int ControlPort { get; init; } = 47600;
    public int MediaPort { get; init; } = 47601;
    public int RemotePort { get; init; } = 47602;
    public bool DiscoveryEnabled { get; init; } = true;
    public bool RemoteControlEnabled { get; init; }
    public List<string> PtzPeers { get; init; } = [];
    public NodeRole? RoleOnRestart { get; init; }
    /// <summary>Test profile only: serve the phone page over plain HTTP on 127.0.0.1 (for the in-app browser check).</summary>
    public bool RemoteInsecureLoopbackHttp { get; init; }
    public bool PhysicalCamerasEnabled { get; init; } = true;
    public List<string> AllowedCameraKeys { get; init; } = [];
    public List<TestSourceSettings> TestSources { get; init; } = [];
    public bool TestSourcesAllowed { get; init; } = true;
    /// <summary>Virtual camera channel for program output (only one node per PC should use "LanCamera").</summary>
    public string? OutputChannel { get; init; } = "LanCamera";
    public bool RegisterVirtualCamera { get; init; } = true;
    public string DefaultQuality { get; init; } = QualityProfile.P1080.Name;
    public int ReceiveBudgetKbps { get; init; } = 20000;
    public List<PeerEndpoint> ManualPeers { get; init; } = [];
    public BrokerSettings Broker { get; init; } = new();

    [JsonIgnore]
    public IPAddress BindAddress => TestProfile ? IPAddress.Loopback : IPAddress.Any;

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static NodeProfile LoadOrCreate(string path, Func<NodeProfile> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (File.Exists(path))
        {
            try
            {
                var p = JsonSerializer.Deserialize<NodeProfile>(File.ReadAllText(path), Json);
                if (p is not null) return p.Validate();
            }
            catch (JsonException ex)
            {
                RuntimeLog.Error("profile is broken, using defaults", ex);
                File.Copy(path, path + ".broken", true);
            }
        }
        var created = factory().Validate();
        created.Save(path);
        return created;
    }

    public void Save(string path) => AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, Json));

    public static NodeProfile LoadForStart(string path, bool test, Func<NodeProfile> factory)
    {
        // Never rewrite an existing product profile as a test profile, even with explicit --data.
        if (test && File.Exists(path))
        {
            var saved = JsonSerializer.Deserialize<NodeProfile>(File.ReadAllText(path), Json);
            if (saved?.TestProfile != true)
                throw new InvalidOperationException("試験には製品設定と別の保存フォルダーを指定してください。");
        }
        if (test && !File.Exists(path) && Directory.Exists(Path.Combine(Path.GetDirectoryName(path)!, "identity")))
            throw new InvalidOperationException("既存の端末IDがあるため試験用の新規フォルダーを指定してください。");
        return LoadOrCreate(path, () => factory() with { TestProfile = test });
    }

    /// <summary>Enforces the loopback confinement of test profiles.</summary>
    public NodeProfile Validate()
    {
        if (!TestProfile)
        {
            // Test generators exist only in test profiles: a product profile never sends synthetic video.
            return TestSources.Count == 0 ? this : this with { TestSources = [] };
        }
        if (Broker.Enabled && Broker.Url is { } url)
        {
            var host = new Uri(url).Host;
            if (!(host is "127.0.0.1" or "::1" or "[::1]" or "localhost"))
                throw new InvalidOperationException("test profile broker must be loopback");
        }
        foreach (var p in ManualPeers)
        {
            if (!(IPAddress.TryParse(p.Host, out var a) && IPAddress.IsLoopback(a)))
                throw new InvalidOperationException("test profile peers must be loopback addresses");
        }
        // A test profile never writes the product output (review R3): the product channel name is replaced by a
        // test channel so a test run can not feed Teams/Zoom through the registered virtual camera.
        var output = IsProductChannel(OutputChannel) || OutputChannel?.Trim().StartsWith("LanCamera.Logon.", StringComparison.OrdinalIgnoreCase) == true
            ? $"{TestOutputChannel}.{Guid.NewGuid():N}" : OutputChannel;
        return this with { DiscoveryEnabled = false, OutputChannel = output, RegisterVirtualCamera = false, PhysicalCamerasEnabled = false };
    }

    public const string ProductOutputChannel = "LanCamera";
    public const string TestOutputChannel = "LanCamera.Test";

    public static bool IsProductChannel(string? channel) =>
        channel is not null && string.Equals(channel.Trim(), ProductOutputChannel, StringComparison.OrdinalIgnoreCase);
}

public sealed record TestSourceSettings(int Index, int Width, int Height, int Fps, string Label);
