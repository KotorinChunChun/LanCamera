using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace LanCamera.Remote;

/// <summary>A person and device as SharePoint told them. <paramref name="Own"/>: the same person as at this PC.</summary>
public sealed record PageVisitor(string PersonId, string PersonName, string DeviceId, string DeviceName, bool Own);

/// <summary>Why a tunnel ended. The page shows a sentence for each and does not reconnect by itself.</summary>
public static class TunnelEnd
{
    public const int Replaced = 4010, Removed = 4011, Full = 4012;
}

/// <summary>
/// Carries one phone of the SharePoint page to the ordinary browser server of this PC over loopback (v0.1.8), so that
/// Origin, cookie, CSRF and roles are checked in one place only. The phone reaches nothing but the paths listed here.
/// A frame is one flag byte and up to 16 KB; the parts of a message follow each other on their channel.
/// </summary>
public sealed class RemoteTunnel : IAsyncDisposable
{
    public const int ChunkSize = 16 * 1024 - 1;
    internal const byte Last = 1, Text = 2, Control = 4;
    private const int MaxChannels = 8, MaxRequest = 8 * 1024, MaxWaiting = 4 * 1024 * 1024;
    private const string Rpc = "/rpc", Events = "/api/events", View = "/ws/view", Camera = "/ws/camera";
    private static readonly HashSet<string> Commands = ["/api/select", "/api/use", "/api/crop", "/api/lens", "/api/recall", "/api/take", "/api/cut", "/api/cancel", "/api/qr", "/api/layout", "/api/move", "/api/save"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Uri _url;
    private readonly string _fingerprint, _cookie, _origin;
    private readonly Action<int, byte[]> _send;
    private readonly Action<int> _closed;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, Pipe> _pipes = new();
    private readonly CancellationTokenRegistration _revoked;
    private int _ended;

    /// <param name="send">One frame for a channel of the phone. Called from any thread, in order within a channel.</param>
    /// <param name="closed">The channel ended on this side.</param>
    /// <param name="ended">Registration removed or taken over: see <see cref="TunnelEnd"/>.</param>
    internal RemoteTunnel(Uri url, string fingerprint, string cookie, BrowserRegistry.Entry entry, Action<int, byte[]> send, Action<int> closed, Action<int> ended)
    {
        (_url, _fingerprint, _cookie, _send, _closed) = (url, fingerprint, cookie, send, closed);
        _origin = url.GetLeftPart(UriPartial.Authority);
        BrowserId = entry.Id;
        var handler = new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) => Pinned(cert);
        _http = new HttpClient(handler) { BaseAddress = url, Timeout = Timeout.InfiniteTimeSpan };
        _revoked = entry.Revoked.Token.Register(() => { if (Interlocked.Exchange(ref _ended, 1) == 0) ended(entry.Replaced ? TunnelEnd.Replaced : TunnelEnd.Removed); });
    }

    public string BrowserId { get; }

    private bool Pinned(X509Certificate? cert) => cert is not null && _fingerprint.Length > 0 &&
        string.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256), _fingerprint, StringComparison.OrdinalIgnoreCase);

    private sealed class Pipe(int id, CancellationTokenSource stop)
    {
        public int Id { get; } = id;
        public CancellationTokenSource Stop { get; } = stop;
        public Channel<(bool Text, byte[] Data)> In { get; } = System.Threading.Channels.Channel.CreateUnbounded<(bool, byte[])>(new() { SingleReader = true, SingleWriter = true });
        public MemoryStream Part { get; } = new();
        public int Limit;
        public long Waiting;
        public object SendGate { get; } = new();
    }

    /// <summary>The phone opened a channel. Unknown paths are closed at once.</summary>
    public void Open(int channel, string path)
    {
        Func<Pipe, CancellationToken, Task>? run = path switch
        {
            Rpc => RpcAsync,
            Events => EventsAsync,
            View => (p, ct) => SocketAsync(p, View, ct),
            Camera => (p, ct) => SocketAsync(p, Camera, ct),
            _ => null,
        };
        if (run is null || _stop.IsCancellationRequested || _pipes.Count >= MaxChannels) { _closed(channel); return; }
        var pipe = new Pipe(channel, CancellationTokenSource.CreateLinkedTokenSource(_stop.Token)) { Limit = path == Camera ? RemoteControlHost.MaxCameraMessage : MaxRequest };
        if (!_pipes.TryAdd(channel, pipe)) { pipe.Stop.Dispose(); return; }
        _ = Task.Run(async () =>
        {
            try { await run(pipe, pipe.Stop.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or WebSocketException or IOException or ChannelClosedException or ObjectDisposedException) { }
            finally
            {
                if (_pipes.TryRemove(channel, out _)) _closed(channel);
                pipe.Stop.Dispose();
            }
        });
    }

    /// <summary>One frame from the phone. Too large or too fast ends the channel.</summary>
    public void Receive(int channel, ReadOnlySpan<byte> frame)
    {
        if (frame.Length == 0 || !_pipes.TryGetValue(channel, out var pipe)) return;
        var flags = frame[0];
        if ((flags & Control) != 0) return; // only this side sends those
        var data = frame[1..];
        if (pipe.Part.Length + data.Length > pipe.Limit || Interlocked.Read(ref pipe.Waiting) + data.Length > MaxWaiting) { Close(channel); return; }
        pipe.Part.Write(data);
        if ((flags & Last) == 0) return;
        var whole = pipe.Part.ToArray();
        pipe.Part.SetLength(0);
        Interlocked.Add(ref pipe.Waiting, whole.Length);
        pipe.In.Writer.TryWrite(((flags & Text) != 0, whole));
    }

    /// <summary>The phone closed the channel, or it is refused.</summary>
    public void Close(int channel)
    {
        if (!_pipes.TryGetValue(channel, out var pipe)) return;
        pipe.In.Writer.TryComplete();
        try { pipe.Stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void Send(Pipe pipe, ReadOnlySpan<byte> data, bool text)
    {
        lock (pipe.SendGate)
        {
            do
            {
                var part = data[..Math.Min(data.Length, ChunkSize)];
                data = data[part.Length..];
                var frame = new byte[part.Length + 1];
                frame[0] = (byte)((data.Length == 0 ? Last : 0) | (text ? Text : 0));
                part.CopyTo(frame.AsSpan(1));
                _send(pipe.Id, frame);
            }
            while (data.Length > 0);
        }
    }

    public static byte[] ControlFrame(object message) => [Control | Last, .. JsonSerializer.SerializeToUtf8Bytes(message, Json)];

    private void Tell(Pipe pipe, object message) => _send(pipe.Id, ControlFrame(message));

    // ---- requests

    private sealed record Ask(int Id, string? Path, string? Csrf, JsonElement? Body);

    private async Task RpcAsync(Pipe pipe, CancellationToken ct)
    {
        Tell(pipe, new { open = true });
        await foreach (var (_, data) in pipe.In.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            Interlocked.Add(ref pipe.Waiting, -data.Length);
            Ask? ask;
            try { ask = JsonSerializer.Deserialize<Ask>(data, Json); }
            catch (JsonException) { return; }
            if (ask is null) return;
            // One after the other: the page has at most a few under way, and their order is kept.
            var (status, body) = await AnswerAsync(ask, ct).ConfigureAwait(false);
            Send(pipe, JsonSerializer.SerializeToUtf8Bytes(new { ask.Id, status, body }, Json), text: true);
        }
    }

    private async Task<(int Status, string Body)> AnswerAsync(Ask ask, CancellationToken ct)
    {
        HttpRequestMessage request;
        if (ask.Path == "/api/state") request = Request(HttpMethod.Get, ask.Path);
        else if (ask.Path is { } path && Commands.Contains(path) && ask.Body is { ValueKind: JsonValueKind.Object } sent)
        {
            request = Request(HttpMethod.Post, path);
            request.Headers.Add("Origin", _origin);
            if (ask.Csrf is { Length: > 0 and < 200 } csrf && csrf.All(char.IsAscii)) request.Headers.TryAddWithoutValidation(RemoteControlHost.CsrfHeader, csrf);
            request.Content = new StringContent(sent.GetRawText(), Encoding.UTF8, "application/json");
        }
        else return (404, "{}");
        using (request)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
                return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                return (503, "{}");
            }
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Cookie", _cookie);
        return request;
    }

    private async Task EventsAsync(Pipe pipe, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, Events);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return;
        Tell(pipe, new { open = true });
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            if (line.StartsWith("data: ", StringComparison.Ordinal)) Send(pipe, Encoding.UTF8.GetBytes(line[6..]), text: true);
    }

    // ---- video

    private async Task SocketAsync(Pipe pipe, string path, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        ws.Options.SetRequestHeader("Cookie", _cookie);
        ws.Options.SetRequestHeader("Origin", _origin);
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => Pinned(cert);
        await ws.ConnectAsync(new UriBuilder(_url) { Scheme = _url.Scheme == "https" ? "wss" : "ws", Path = path }.Uri, ct).ConfigureAwait(false);
        Tell(pipe, new { open = true });
        var sending = Task.Run(async () =>
        {
            try
            {
                await foreach (var (text, data) in pipe.In.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    Interlocked.Add(ref pipe.Waiting, -data.Length);
                    await ws.SendAsync(data.AsMemory(), text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException) { }
        }, CancellationToken.None);
        var buffer = new ArrayBufferWriter<byte>(64 * 1024);
        try
        {
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer.GetMemory(32 * 1024), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) { Tell(pipe, new { close = (int)(ws.CloseStatus ?? WebSocketCloseStatus.NormalClosure) }); return; }
                buffer.Advance(r.Count);
                if (!r.EndOfMessage) continue;
                Send(pipe, buffer.WrittenSpan, r.MessageType == WebSocketMessageType.Text);
                buffer.ResetWrittenCount();
            }
        }
        finally
        {
            pipe.In.Writer.TryComplete();
            ws.Abort();
            await sending.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _ended, 1);
        await _revoked.DisposeAsync().ConfigureAwait(false);
        await _stop.CancelAsync().ConfigureAwait(false);
        for (var i = 0; i < 40 && !_pipes.IsEmpty; i++) await Task.Delay(50).ConfigureAwait(false);
        _http.Dispose();
    }
}
