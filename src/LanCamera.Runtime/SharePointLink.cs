using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using LanCamera.Remote;

namespace LanCamera.Runtime;

public enum PageState
{
    Off,
    /// <summary>The page is being opened, or did not answer yet.</summary>
    Opening,
    Waiting,
    /// <summary>The page answers, but its list can not be used at the moment.</summary>
    Trouble,
}

/// <summary>
/// The app's side of the SharePoint page that is open inside the app (v0.1.8). The page finds the phones and holds the
/// WebRTC connections; everything they send comes here as messages and goes on through a <see cref="RemoteTunnel"/>.
/// Knows nothing about the browser control: the app moves the texts in both directions.
/// </summary>
public sealed class SharePointLink : IAsyncDisposable
{
    private const int MaxVisitors = 12, MaxText = 200_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Loopback = ["127.0.0.1"];
    private readonly NodeHost _host;
    private readonly ConcurrentDictionary<string, RemoteTunnel> _visitors = new(StringComparer.Ordinal);
    private string? _userId;
    private long _heard;

    public SharePointLink(NodeHost host)
    {
        _host = host;
        host.RemoteChanged += DropAll;
    }

    /// <summary>A text for the page. Raised on any thread; the order must be kept.</summary>
    public event Action<string>? Outgoing;
    public event Action? Changed;

    public PageState State { get; private set; }
    public string? Trouble { get; private set; }
    public string? UserName { get; private set; }
    public int Connected => _visitors.Count;
    public TimeSpan Silence => Interlocked.Read(ref _heard) is var h and not 0 ? System.Diagnostics.Stopwatch.GetElapsedTime(h) : TimeSpan.MaxValue;

    /// <summary>The address without anything that belongs to one visit; null when it is not usable.</summary>
    public static Uri? PageAddress(string? text, bool test)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var u) || u.UserInfo.Length > 0) return null;
        var allowed = test ? u.IsLoopback : u.Scheme == Uri.UriSchemeHttps && u.Host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase);
        return allowed && u.AbsolutePath.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase) ? new Uri(u.GetLeftPart(UriPartial.Path)) : null;
    }

    public Uri? Page => _host.Node.Profile is { SharePointEnabled: true } p ? PageAddress(p.SharePointUrl, p.TestProfile) : null;

    /// <summary>The page is opened now; anything of an earlier one is over.</summary>
    public void Opening()
    {
        DropAll();
        Set(PageState.Opening, null);
        Interlocked.Exchange(ref _heard, 0);
    }

    public void Closed()
    {
        DropAll();
        _host.Node.SetJoinLink(null);
        Set(PageState.Off, null);
    }

    private void Set(PageState state, string? trouble)
    {
        if (State == state && Trouble == trouble) return;
        (State, Trouble) = (state, trouble);
        Changed?.Invoke();
    }

    /// <summary>Number, name and ways in. Sent again when the name changes: the page shows it to phones within four minutes.</summary>
    public void Introduce()
    {
        if (_userId is null || _host.Node.Profile.SharePointId is not { } id) return;
        // udp, hosts: where phones that hide their address can come in (v0.1.9). Without hosts the page knows this PC's addresses itself.
        Post(new { t = "start", id, name = _host.Node.Profile.Name, udp = _host.Node.Relay?.Port ?? 0, hosts = _host.Node.Profile.TestProfile ? Loopback : [] });
    }

    private sealed record Message(string? T, string? P, int C, string? Path, string? B, string? PersonId, string? PersonName, string? DeviceId, string? DeviceName, bool Ok, string? Text, string? Ufrag, string? Host, int Port);

    private void Post(object message) => Outgoing?.Invoke(JsonSerializer.Serialize(message, Json));

    /// <summary>A text from the page. The caller has checked that it comes from <see cref="Page"/>.</summary>
    public void Receive(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > MaxText) return;
        Message? m;
        try { m = JsonSerializer.Deserialize<Message>(text, Json); }
        catch (JsonException) { return; }
        if (m is null) return;
        Interlocked.Exchange(ref _heard, System.Diagnostics.Stopwatch.GetTimestamp());
        switch (m.T)
        {
            case "ready" when IsNumber(m.PersonId) && Page is { } page:
                _userId = m.PersonId;
                UserName = m.PersonName;
                var id = _host.Node.Profile.SharePointId;
                if (id is not { Length: 16 })
                {
                    id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
                    _host.Node.UpdateProfile(p => p with { SharePointId = id });
                }
                DropAll();
                Introduce();
                _host.Node.SetJoinLink($"{page}?env=WebView&to={id}.{_userId}");
                break;
            case "state":
                Set(m.Ok ? PageState.Waiting : PageState.Trouble, m.Ok ? null : Clean(m.Text, 100));
                break;
            case "route" when IsKey(m.P) && System.Net.IPAddress.TryParse(m.Host, out var at) && m.Port is > 0 and <= 65535:
                if (_host.Node.Relay?.Add(m.P!, m.Ufrag ?? "", new System.Net.IPEndPoint(at, m.Port)) != true) RuntimeLog.Warn("page route refused");
                break;
            case "peer" when IsKey(m.P) && IsNumber(m.PersonId) && IsKey(m.DeviceId):
                Welcome(m);
                break;
            case "open" when m.P is not null && _visitors.TryGetValue(m.P, out var o):
                o.Open(m.C, m.Path ?? "");
                break;
            case "data" when m is { P: not null, B: not null } && _visitors.TryGetValue(m.P, out var d):
                byte[] frame;
                try { frame = Convert.FromBase64String(m.B); }
                catch (FormatException) { return; }
                d.Receive(m.C, frame);
                break;
            case "close" when m.P is not null && _visitors.TryGetValue(m.P, out var c):
                c.Close(m.C);
                break;
            case "gone" when m.P is not null:
                _host.Node.Relay?.Remove(m.P);
                Drop(m.P);
                break;
        }
    }

    private void Welcome(Message m)
    {
        var p = m.P!;
        if (_visitors.ContainsKey(p)) return;
        if (_visitors.Count >= MaxVisitors) { Post(new { t = "end", p, code = TunnelEnd.Full }); return; }
        if (_host.Remote is not { } remote) { Post(new { t = "end", p, code = 0 }); return; }
        RemoteTunnel? tunnel;
        try
        {
            tunnel = remote.OpenTunnel(new PageVisitor(m.PersonId!, Clean(m.PersonName, 40), m.DeviceId!, Clean(m.DeviceName, 20), m.PersonId == _userId),
                id => _visitors.Values.Any(v => v.BrowserId == id),
                (c, frame) => Post(new { t = "data", p, c, b = Convert.ToBase64String(frame) }),
                c => Post(new { t = "close", p, c }),
                code => { Post(new { t = "end", p, code }); Drop(p); });
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { tunnel = null; }
        if (tunnel is null) { Post(new { t = "end", p, code = TunnelEnd.Full }); return; }
        _visitors[p] = tunnel;
        RuntimeLog.Info("page visitor connected");
        Post(new { t = "welcome", p });
        Changed?.Invoke();
    }

    private void Drop(string p)
    {
        if (!_visitors.TryRemove(p, out var tunnel)) return;
        _ = Task.Run(async () => await tunnel.DisposeAsync().ConfigureAwait(false));
        Changed?.Invoke();
    }

    /// <summary>The browser server was started anew or the page goes away: the phones connect again by themselves.</summary>
    private void DropAll()
    {
        foreach (var p in _visitors.Keys)
        {
            _host.Node.Relay?.Remove(p);
            Post(new { t = "end", p, code = 0 });
            Drop(p);
        }
    }

    private static bool IsNumber(string? s) => s is { Length: > 0 and < 12 } && s.All(char.IsAsciiDigit);
    private static bool IsKey(string? s) => s is { Length: >= 8 and <= 40 } && s.All(char.IsAsciiLetterOrDigit);
    private static string Clean(string? s, int most)
    {
        var t = new string([.. (s ?? "").Where(c => !char.IsControl(c))]).Trim();
        return t.Length > most ? t[..most] : t;
    }

    public async ValueTask DisposeAsync()
    {
        _host.RemoteChanged -= DropAll;
        foreach (var p in _visitors.Keys)
            if (_visitors.TryRemove(p, out var tunnel)) await tunnel.DisposeAsync().ConfigureAwait(false);
    }
}
