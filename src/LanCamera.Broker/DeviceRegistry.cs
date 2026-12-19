using System.Text.Json;

namespace LanCamera.Broker;

internal enum EnrollOutcome
{
    AlreadyAllowed,
    Enrolled,
    NotAllowed,
    TokenInvalid,
}

/// <summary>Persistent broker-side state (enrollments, consumed tokens, admin revocations).</summary>
internal sealed class BrokerPersistentState
{
    public List<string> EnrolledDevices { get; set; } = [];
    public List<string> UsedTokenHashes { get; set; } = [];
    public List<string> RevokedDevices { get; set; } = [];
}

/// <summary>
/// Which devices may log in to the broker. This is only broker admission: device identity and
/// camera permissions are verified end-to-end by the devices, never derived from this list.
/// </summary>
internal sealed class DeviceRegistry
{
    private readonly Lock _gate = new();
    private readonly string? _statePath;
    private HashSet<string> _configAllowed = new(StringComparer.Ordinal);
    private Dictionary<string, DateTimeOffset> _tokens = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enrolled = new(StringComparer.Ordinal);
    private readonly HashSet<string> _usedTokens = new(StringComparer.Ordinal);
    private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);
    private string? _adminTokenHash;

    public DeviceRegistry(BrokerConfig config, string? statePath)
    {
        _statePath = statePath;
        if (statePath is not null && File.Exists(statePath))
        {
            var st = JsonSerializer.Deserialize<BrokerPersistentState>(File.ReadAllText(statePath), BrokerConfig.JsonOptions) ?? new BrokerPersistentState();
            _enrolled.UnionWith(st.EnrolledDevices ?? []);
            _usedTokens.UnionWith(st.UsedTokenHashes ?? []);
            _revoked.UnionWith(st.RevokedDevices ?? []);
        }
        ApplyConfigCore(config);
    }

    public string? AdminTokenHash
    {
        get
        {
            lock (_gate)
            {
                return _adminTokenHash;
            }
        }
    }

    public bool IsAllowed(string deviceId)
    {
        lock (_gate)
        {
            return IsAllowedCore(deviceId);
        }
    }

    public EnrollOutcome Admit(string deviceId, string? enrollmentToken, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (IsAllowedCore(deviceId)) return EnrollOutcome.AlreadyAllowed;
            if (string.IsNullOrEmpty(enrollmentToken)) return EnrollOutcome.NotAllowed;
            if (enrollmentToken.Length > 256) return EnrollOutcome.TokenInvalid;
            var hash = BrokerConfig.HashToken(enrollmentToken);
            if (!_tokens.TryGetValue(hash, out var exp) || exp <= now || _usedTokens.Contains(hash))
            {
                return EnrollOutcome.TokenInvalid;
            }
            _usedTokens.Add(hash);
            _enrolled.Add(deviceId);
            _revoked.Remove(deviceId); // an explicitly issued token re-admits a revoked device
            SaveCore();
            return EnrollOutcome.Enrolled;
        }
    }

    /// <summary>Applies a reloaded config; returns devices that lost admission.</summary>
    public IReadOnlyList<string> ApplyConfig(BrokerConfig config)
    {
        lock (_gate)
        {
            var before = AllAllowedCore();
            var previousConfig = _configAllowed;
            ApplyConfigCore(config);
            // a device newly (re-)added to the config by the operator clears an earlier admin revocation
            var changed = false;
            foreach (var d in _configAllowed)
            {
                if (!previousConfig.Contains(d) && _revoked.Remove(d)) changed = true;
            }
            if (changed) SaveCore();
            var after = AllAllowedCore();
            return [.. before.Where(d => !after.Contains(d))];
        }
    }

    /// <summary>Revokes admission (admin API). Returns true if the device was admitted.</summary>
    public bool Revoke(string deviceId)
    {
        lock (_gate)
        {
            var was = IsAllowedCore(deviceId);
            _enrolled.Remove(deviceId);
            _revoked.Add(deviceId);
            SaveCore();
            return was;
        }
    }

    private bool IsAllowedCore(string deviceId) =>
        (_configAllowed.Contains(deviceId) || _enrolled.Contains(deviceId)) && !_revoked.Contains(deviceId);

    private HashSet<string> AllAllowedCore()
    {
        var s = new HashSet<string>(_configAllowed, StringComparer.Ordinal);
        s.UnionWith(_enrolled);
        s.ExceptWith(_revoked);
        return s;
    }

    private void ApplyConfigCore(BrokerConfig config)
    {
        _configAllowed = new HashSet<string>(config.AllowedDevices, StringComparer.Ordinal);
        var tokens = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var t in config.EnrollmentTokens)
        {
            tokens[t.Sha256] = t.ExpiresAt;
        }
        _tokens = tokens;
        _adminTokenHash = config.AdminTokenSha256;
    }

    private void SaveCore()
    {
        if (_statePath is null) return;
        var st = new BrokerPersistentState
        {
            EnrolledDevices = [.. _enrolled.Order(StringComparer.Ordinal)],
            UsedTokenHashes = [.. _usedTokens.Order(StringComparer.Ordinal)],
            RevokedDevices = [.. _revoked.Order(StringComparer.Ordinal)],
        };
        var tmp = _statePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(st, BrokerConfig.JsonOptions));
        File.Move(tmp, _statePath, overwrite: true);
    }
}
