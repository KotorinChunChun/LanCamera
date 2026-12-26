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

        /// <summary>Person at the SharePoint page (v0.1.8); null for a browser registered with a code.</summary>
        public string? Person { get; init; }

        /// <summary>Device of that person; together with it the same registration is found again.</summary>
        public string? Device { get; init; }

        /// <summary>A newer connection of the same device took over.</summary>
        public volatile bool Replaced;

        /// <summary>Cancelled (and replaced) when the PC changes the roles: ends the video connections.</summary>
        public CancellationTokenSource RolesChanged { get; set; } = new();

        /// <summary>Cancelled when the browser is revoked or logs out: ends its SSE streams.</summary>
        public CancellationTokenSource Revoked { get; } = new();

        public RegisteredBrowser ToPublic() => new(Id, Label, RegisteredAt, LastSeen, ExpiresAt, Roles, Person is not null);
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
                        Person = b.Person, Device = b.Device,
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

    /// <summary>
    /// A device of the SharePoint page. Known before: same id and roles, new token, and the older connection ends.
    /// New: the roles its person already has here, otherwise <paramref name="first"/>. When the list is full, the one
    /// unused for the longest time that has nothing but the first roles makes room.
    /// </summary>
    public (Entry Entry, string Token)? RegisterVisitor(string person, string device, string label, TimeSpan lifetime, BrowserRoles first, Func<string, bool> connected)
    {
        Entry? old, dropped = null;
        (Entry, string) result;
        lock (_gate)
        {
            RemoveExpiredLocked();
            old = _byHash.Values.FirstOrDefault(e => e.Person == person && e.Device == device);
            if (old is null && _byHash.Count >= MaxBrowsers)
            {
                dropped = _byHash.Values.Where(e => e.Person is not null && e.Roles == BrowserRoles.Camera && !connected(e.Id)).MinBy(e => e.LastSeen);
                if (dropped is null) return null;
                _byHash.Remove(dropped.TokenHash);
            }
            var raw = RandomNumberGenerator.GetBytes(32);
            var token = Base64Url(raw);
            CryptographicOperations.ZeroMemory(raw);
            var hash = Hash(token);
            var now = _time.GetUtcNow();
            var entry = new Entry
            {
                Id = old?.Id ?? hash[..12], TokenHash = hash, Label = label, RegisteredAt = old?.RegisteredAt ?? now,
                ExpiresAt = now + lifetime, LastSeen = now, LastSeenPersisted = now, Person = person, Device = device,
                Roles = (old ?? _byHash.Values.FirstOrDefault(e => e.Person == person))?.Roles ?? first,
            };
            if (old is not null)
            {
                old.Replaced = true;
                _byHash.Remove(old.TokenHash);
            }
            _byHash[hash] = entry;
            SaveLocked();
            result = (entry, token);
        }
        _ = old?.Revoked.CancelAsync();
        _ = dropped?.Revoked.CancelAsync();
        return result;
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
            try { SaveLocked(); }
            catch { _byHash.Add(removed.TokenHash, removed); throw; }
        }
        // Never run SSE continuations on the caller's (possibly UI) thread.
        _ = removed.Revoked.CancelAsync();
        return true;
    }

    public bool SetRoles(string id, BrowserRoles roles)
    {
        var changed = new List<(Entry Device, BrowserRoles Roles)>();
        lock (_gate)
        {
            var asked = _byHash.Values.FirstOrDefault(e => e.Id == id);
            if (asked is null) return false;
            roles &= BrowserRoles.Both;
            // A person of the SharePoint page is allowed or not, whatever device they hold.
            foreach (var e in _byHash.Values.Where(e => e == asked || (asked.Person is not null && e.Person == asked.Person)))
            {
                if (e.Roles == roles) continue;
                changed.Add((e, e.Roles));
                e.Roles = roles;
            }
            if (changed.Count == 0) return true;
            try { SaveLocked(); }
            catch
            {
                foreach (var (device, previous) in changed) device.Roles = previous;
                throw;
            }
            foreach (var (device, _) in changed)
            {
                var old = device.RolesChanged;
                device.RolesChanged = new CancellationTokenSource();
                _ = old.CancelAsync();
            }
        }
        return true;
    }

    /// <summary>The registration and, for a person of the SharePoint page, all their devices.</summary>
    public IReadOnlyList<string> SamePerson(string id)
    {
        lock (_gate)
        {
            var asked = _byHash.Values.FirstOrDefault(e => e.Id == id);
            return asked is null ? [] : [.. _byHash.Values.Where(e => e == asked || (asked.Person is not null && e.Person == asked.Person)).Select(e => e.Id)];
        }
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
                Person = e.Person, Device = e.Device,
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
        public string? Person { get; set; }
        public string? Device { get; set; }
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

    /// <param name="scanOnly">Too long to type or to guess: for a code that is only shown as a QR code, but for a long time.</param>
    public PairingCode Open(TimeSpan validFor, bool scanOnly = false)
    {
        if (validFor <= TimeSpan.Zero || validFor > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(validFor));
        var code = scanOnly ? BrowserRegistry.Base64Url(RandomNumberGenerator.GetBytes(16))
            : RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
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

    public bool IsOpen(string code)
    {
        lock (_gate) return _code is not null && _time.GetUtcNow() < _expires && Encoding.ASCII.GetString(_code) == code;
    }

    /// <summary>Closes only this code: another one may have been opened since.</summary>
    public void Close(string code)
    {
        lock (_gate) if (_code is not null && Encoding.ASCII.GetString(_code) == code) _code = null;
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
