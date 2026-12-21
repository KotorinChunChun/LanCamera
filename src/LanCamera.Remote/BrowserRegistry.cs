using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LanCamera.Remote;

/// <summary>
/// Registered phone browsers. Only SHA-256 of each browser token is kept (in memory and on disk);
/// the file is additionally protected with DPAPI (current user).
/// </summary>
internal sealed class BrowserRegistry
{
    internal const string FileName = "remote-browsers.bin";
    internal const int MaxBrowsers = 32;
    private const string Purpose = "Remote.Browsers.v1";
    private static readonly TimeSpan LastSeenPersistInterval = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, Entry> _byHash = new(StringComparer.Ordinal);
    private readonly Action<string>? _log;

    public BrowserRegistry(string dataDirectory, TimeProvider time, Action<string>? log)
    {
        _path = Path.Combine(dataDirectory, FileName);
        _time = time;
        _log = log;
    }

    internal sealed class Entry
    {
        public required string Id { get; init; }
        public required string TokenHash { get; init; }
        public required string Label { get; init; }
        public required DateTimeOffset RegisteredAt { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
        public DateTimeOffset LastSeen { get; set; }
        public DateTimeOffset LastSeenPersisted { get; set; }

        public BrowserRoles Roles { get; set; } = BrowserRoles.Both;

        /// <summary>Cancelled (and replaced) when the PC changes the roles: ends the video connections.</summary>
        public CancellationTokenSource RolesChanged { get; set; } = new();

        /// <summary>Cancelled when the browser is revoked or logs out: ends its SSE streams.</summary>
        public CancellationTokenSource Revoked { get; } = new();

        public RegisteredBrowser ToPublic() => new(Id, Label, RegisteredAt, LastSeen, ExpiresAt, Roles);
    }

    public IReadOnlyList<RegisteredBrowser> List()
    {
        lock (_gate) return [.. _byHash.Values.OrderBy(e => e.RegisteredAt).Select(e => e.ToPublic())];
    }

    public void Load()
    {
        lock (_gate)
        {
            _byHash.Clear();
            if (!File.Exists(_path)) return;
            try
            {
                var json = Dpapi.Unprotect(File.ReadAllBytes(_path), Purpose);
                var dto = JsonSerializer.Deserialize<FileDto>(json, Json);
                var now = _time.GetUtcNow();
                foreach (var b in dto?.Browsers ?? [])
                {
                    if (string.IsNullOrEmpty(b.Id) || b.TokenHash is not { Length: 64 } || b.ExpiresAt <= now) continue;
                    _byHash[b.TokenHash] = new Entry
                    {
                        Id = b.Id, TokenHash = b.TokenHash, Label = b.Label ?? "", RegisteredAt = b.RegisteredAt,
                        ExpiresAt = b.ExpiresAt, LastSeen = b.LastSeen, LastSeenPersisted = b.LastSeen,
                        Roles = b.Roles is { } roles ? (BrowserRoles)roles & BrowserRoles.Both : BrowserRoles.Both,
                    };
                }
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or IOException)
            {
                // Unreadable registry: start empty (every phone must pair again) rather than crash.
                _log?.Invoke("browser registry unreadable; starting empty (" + ex.GetType().Name + ")");
                _byHash.Clear();
            }
        }
    }

    /// <summary>Creates a browser and returns its token (plaintext is never stored).</summary>
    public (Entry Entry, string Token)? Register(string label, TimeSpan lifetime)
    {
        lock (_gate)
        {
            RemoveExpiredLocked();
            if (_byHash.Count >= MaxBrowsers) return null;
            var raw = RandomNumberGenerator.GetBytes(32);
            var token = Base64Url(raw);
            CryptographicOperations.ZeroMemory(raw);
            var hash = Hash(token);
            var now = _time.GetUtcNow();
            var entry = new Entry
            {
                Id = hash[..12], TokenHash = hash, Label = label, RegisteredAt = now,
                ExpiresAt = now + lifetime, LastSeen = now, LastSeenPersisted = now,
            };
            _byHash[hash] = entry;
            SaveLocked();
            return (entry, token);
        }
    }

    /// <summary>Looks up a presented token; returns null if unknown, revoked or expired.</summary>
    public Entry? Authenticate(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128) return null;
        var hash = Hash(token);
        Entry? revokedExpired = null;
        lock (_gate)
        {
            if (!_byHash.TryGetValue(hash, out var e)) return null;
            var now = _time.GetUtcNow();
            if (e.ExpiresAt <= now)
            {
                _byHash.Remove(hash);
                SaveLocked();
                revokedExpired = e;
            }
            else
            {
                e.LastSeen = now;
                if (now - e.LastSeenPersisted > LastSeenPersistInterval)
                {
                    e.LastSeenPersisted = now;
                    SaveLocked();
                }
                return e;
            }
        }
        _ = revokedExpired.Revoked.CancelAsync();
        return null;
    }

    public bool IsActive(Entry e)
    {
        lock (_gate) return _byHash.TryGetValue(e.TokenHash, out var cur) && ReferenceEquals(cur, e) && e.ExpiresAt > _time.GetUtcNow();
    }

    public bool Revoke(string id)
    {
        Entry? removed = null;
        lock (_gate)
        {
            foreach (var e in _byHash.Values)
            {
                if (e.Id != id) continue;
                removed = e;
                break;
            }
            if (removed is null) return false;
            _byHash.Remove(removed.TokenHash);
            SaveLocked();
        }
        // Never run SSE continuations on the caller's (possibly UI) thread.
        _ = removed.Revoked.CancelAsync();
        return true;
    }

    public bool SetRoles(string id, BrowserRoles roles)
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            var e = _byHash.Values.FirstOrDefault(e => e.Id == id);
            if (e is null) return false;
            roles &= BrowserRoles.Both;
            if (e.Roles == roles) return true;
            e.Roles = roles;
            old = e.RolesChanged;
            e.RolesChanged = new CancellationTokenSource();
            SaveLocked();
        }
        _ = old.CancelAsync();
        return true;
    }

    public (BrowserRoles Roles, CancellationToken Changed) RolesOf(Entry e)
    {
        lock (_gate) return (e.Roles, e.RolesChanged.Token);
    }

    public void Flush()
    {
        lock (_gate) SaveLocked();
    }

    private void RemoveExpiredLocked()
    {
        var now = _time.GetUtcNow();
        foreach (var e in _byHash.Values.Where(e => e.ExpiresAt <= now).ToList())
        {
            _byHash.Remove(e.TokenHash);
            _ = e.Revoked.CancelAsync();
        }
    }

    private void SaveLocked()
    {
        var dto = new FileDto
        {
            Version = 1,
            Browsers = [.. _byHash.Values.Select(e => new BrowserDto
            {
                Id = e.Id, TokenHash = e.TokenHash, Label = e.Label, RegisteredAt = e.RegisteredAt,
                ExpiresAt = e.ExpiresAt, LastSeen = e.LastSeen, Roles = (int)e.Roles,
            })],
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, Json);
        Dpapi.WriteFile(_path, bytes, Purpose);
    }

    internal static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal static string Base64Url(ReadOnlySpan<byte> raw) => Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class FileDto
    {
        public int Version { get; set; }
        public List<BrowserDto>? Browsers { get; set; }
    }

    private sealed class BrowserDto
    {
        public string? Id { get; set; }
        public string? TokenHash { get; set; }
        public string? Label { get; set; }
        public DateTimeOffset RegisteredAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset LastSeen { get; set; }
        public int? Roles { get; set; }
    }
}

/// <summary>One-time 6-digit pairing code opened from the PC. Expires, single use, invalid after 5 failures.</summary>
internal sealed class PairingGate
{
    internal const int MaxFailures = 5;
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private byte[]? _code;
    private DateTimeOffset _expires;
    private int _failures;

    public PairingGate(TimeProvider time) => _time = time;

    public PairingCode Open(TimeSpan validFor)
    {
        if (validFor <= TimeSpan.Zero || validFor > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(validFor));
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        lock (_gate)
        {
            _code = Encoding.ASCII.GetBytes(code);
            _expires = _time.GetUtcNow() + validFor;
            _failures = 0;
            return new PairingCode(code, _expires);
        }
    }

    public void Close()
    {
        lock (_gate) _code = null;
    }

    /// <summary>Consumes the code on success. Constant-time comparison.</summary>
    public bool TryConsume(string? candidate)
    {
        var given = Encoding.ASCII.GetBytes((candidate ?? "").Trim());
        lock (_gate)
        {
            if (_code is null) return false;
            if (_time.GetUtcNow() >= _expires)
            {
                _code = null;
                return false;
            }
            // Pad to the same length so the comparison time does not depend on the input length.
            var padded = new byte[_code.Length];
            given.AsSpan(0, Math.Min(given.Length, padded.Length)).CopyTo(padded);
            var ok = CryptographicOperations.FixedTimeEquals(padded, _code) & (given.Length == _code.Length);
            if (ok)
            {
                _code = null;
                return true;
            }
            if (++_failures >= MaxFailures) _code = null;
            return false;
        }
    }
}
