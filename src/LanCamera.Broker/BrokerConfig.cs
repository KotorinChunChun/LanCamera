using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LanCamera.Broker.Client;

namespace LanCamera.Broker;

/// <summary>broker.json. Secrets are stored only as SHA-256 hex hashes.</summary>
public sealed class BrokerConfig
{
    /// <summary>Device ids (32 lowercase hex) permitted to connect.</summary>
    public List<string> AllowedDevices { get; set; } = [];

    /// <summary>One-time enrollment tokens (hash + expiry). Using one registers the presenting device.</summary>
    public List<EnrollmentTokenEntry> EnrollmentTokens { get; set; } = [];

    /// <summary>SHA-256 hex of the admin bearer token. Null disables the admin API.</summary>
    public string? AdminTokenSha256 { get; set; }

    /// <summary>Limits are read at start; changing them requires a restart.</summary>
    public BrokerLimits Limits { get; set; } = new();

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public static BrokerConfig Load(string path)
    {
        var json = File.ReadAllText(path);
        var cfg = JsonSerializer.Deserialize<BrokerConfig>(json, JsonOptions) ?? new BrokerConfig();
        cfg.Validate();
        return cfg;
    }

    /// <summary>Normalizes and validates; throws <see cref="InvalidDataException"/> on bad entries.</summary>
    public void Validate()
    {
        AllowedDevices = [.. (AllowedDevices ?? []).Select(d => (d ?? string.Empty).Trim().ToLowerInvariant())];
        foreach (var d in AllowedDevices)
        {
            if (!BrokerProtocol.IsValidDeviceId(d)) throw new InvalidDataException("AllowedDevices contains an invalid device id");
        }
        EnrollmentTokens ??= [];
        foreach (var t in EnrollmentTokens)
        {
            t.Sha256 = (t.Sha256 ?? string.Empty).Trim().ToLowerInvariant();
            if (!IsSha256Hex(t.Sha256)) throw new InvalidDataException("EnrollmentTokens contains an invalid hash");
        }
        if (AdminTokenSha256 is not null)
        {
            AdminTokenSha256 = AdminTokenSha256.Trim().ToLowerInvariant();
            if (!IsSha256Hex(AdminTokenSha256)) throw new InvalidDataException("AdminTokenSha256 is not a SHA-256 hex string");
        }
        Limits ??= new BrokerLimits();
        Limits.Validate();
    }

    public static string HashToken(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    internal static bool IsSha256Hex(string s) =>
        s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public sealed class EnrollmentTokenEntry
{
    public string Sha256 { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class BrokerLimits
{
    public int MaxConnections { get; set; } = 256;
    public int MaxPendingPerDevice { get; set; } = 32;
    public int MaxPendingTotal { get; set; } = 4096;
    public double RatePerSecond { get; set; } = 20;
    public double RateBurst { get; set; } = 40;
    public int AuthTimeoutSeconds { get; set; } = 10;
    public int MaxDedupEntries { get; set; } = 65536;
    public int OutboundQueuePerConnection { get; set; } = 128;

    internal void Validate()
    {
        if (MaxConnections < 1 || MaxPendingPerDevice < 0 || MaxPendingTotal < 0 || RatePerSecond <= 0 || RateBurst < 1
            || AuthTimeoutSeconds < 1 || MaxDedupEntries < 1 || OutboundQueuePerConnection < 4)
        {
            throw new InvalidDataException("Limits contains an out-of-range value");
        }
    }
}
