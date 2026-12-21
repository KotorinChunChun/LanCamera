using System.Buffers;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.Logging;

namespace LanCamera.Remote;

/// <summary>
/// Video connections of the page (v0.1.0 design 5). /ws/view sends JPEG pictures to a controller and waits for its
/// receipts, so a slow link gets fewer pictures instead of old ones. /ws/camera receives a browser camera.
/// Both need the registered cookie, the page's own Origin and the matching role.
/// </summary>
public sealed partial class RemoteControlHost
{
    internal const int MaxCameraMessage = 1024 * 1024;
    private const int MaxViewers = 16;
    private const int MaxUnconfirmed = 2;
    private const byte KindProgram = 0, KindTile = 1, KindLarge = 2;
    private const byte CameraKey = 1, CameraDelta = 2, CameraJpeg = 3;
    private static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(70);
    private static readonly TimeSpan TileInterval = TimeSpan.FromMilliseconds(250);

    private readonly Dictionary<string, CameraSlot> _cameras = new(StringComparer.Ordinal);
    private int _viewers;

    /// <summary>Checks everything before the upgrade; answers with a plain status when refused.</summary>
    private BrowserRegistry.Entry? AuthorizeSocket(HttpContext ctx, BrowserRoles role)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return null;
        }
        if (!SameOriginPost(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return null;
        }
        if (Authenticate(ctx) is not { } e)
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return null;
        }
        if (!_browsers.RolesOf(e).Roles.HasFlag(role))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return null;
        }
        // Over HTTP/2 the messages count as the request body, which is limited to a few kilobytes for commands.
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
        if (ctx.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } rate)
        {
            try { rate.MinDataRate = null; }
            catch (NotSupportedException) { } // HTTP/2 has no such limit per request
        }
        return e;
    }

    private async Task ViewAsync(HttpContext ctx)
    {
        if (AuthorizeSocket(ctx, BrowserRoles.Control) is not { } e) return;
        if (_target.Video is not { } video)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (Interlocked.Increment(ref _viewers) > MaxViewers)
        {
            Interlocked.Decrement(ref _viewers);
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, e.Revoked.Token, _browsers.RolesOf(e).Changed, _shutdown.Token);
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            using var watch = video.Watch();
            using var view = new ViewState();
            var receive = ReceiveViewAsync(ws, view, linked);
            try
            {
                await SendViewAsync(ws, video, view, e, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                await linked.CancelAsync().ConfigureAwait(false);
                await receive.ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
        finally
        {
            Interlocked.Decrement(ref _viewers);
        }
    }

    private sealed class ViewState : IDisposable
    {
        public int Unconfirmed;
        public volatile string? Large;
        public readonly SemaphoreSlim Wake = new(0);
        public void Dispose() => Wake.Dispose();
    }

    private static async Task ReceiveViewAsync(WebSocket ws, ViewState view, CancellationTokenSource stop)
    {
        var buffer = new byte[1024];
        try
        {
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer.AsMemory(), stop.Token).ConfigureAwait(false);
                if (r.MessageType != WebSocketMessageType.Text || !r.EndOfMessage) break; // close, or not our page
                ViewMessage? m;
                try { m = JsonSerializer.Deserialize<ViewMessage>(buffer.AsSpan(0, r.Count), Json); }
                catch (JsonException) { break; }
                if (m?.Ack == true && Interlocked.Decrement(ref view.Unconfirmed) < 0) Interlocked.Exchange(ref view.Unconfirmed, 0);
                if (m?.Large is { } large) view.Large = large.Length == 0 ? null : large;
                view.Wake.Release();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
        await stop.CancelAsync().ConfigureAwait(false);
    }

    private sealed record ViewMessage(bool? Ack, string? Large);

    private async Task SendViewAsync(WebSocket ws, IRemoteVideoSource video, ViewState view, BrowserRegistry.Entry e, CancellationToken ct)
    {
        var sent = new Dictionary<string, (long Version, long Time)>(StringComparer.Ordinal);
        IReadOnlyList<string> inputs = [];
        long listed = 0, listVersion = -1;
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open && _browsers.IsActive(e))
        {
            if (Volatile.Read(ref view.Unconfirmed) >= MaxUnconfirmed)
            {
                await view.Wake.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                continue;
            }
            var version = Interlocked.Read(ref _listVersion);
            if (listed == 0 || version != listVersion || Stopwatch.GetElapsedTime(listed) > TimeSpan.FromSeconds(1))
            {
                inputs = [.. _target.Inputs().Select(i => i.InputRef)];
                (listed, listVersion) = (Stopwatch.GetTimestamp(), version);
            }
            var large = view.Large;
            if (Next(video, sent, inputs, large) is not { } next)
            {
                await view.Wake.WaitAsync(TimeSpan.FromMilliseconds(15), ct).ConfigureAwait(false);
                continue;
            }
            Interlocked.Increment(ref view.Unconfirmed);
            await SendPictureAsync(ws, next.Kind, next.Id, next.Picture.Jpeg, ct).ConfigureAwait(false);
        }
    }

    private static (byte Kind, string Id, RemotePicture Picture)? Next(IRemoteVideoSource video, Dictionary<string, (long Version, long Time)> sent, IReadOnlyList<string> inputs, string? large)
    {
        (byte, string, RemotePicture)? Try(byte kind, string id, TimeSpan interval)
        {
            var key = kind + id;
            var last = sent.GetValueOrDefault(key);
            if (last.Time != 0 && Stopwatch.GetElapsedTime(last.Time) < interval) return null;
            var p = kind == KindProgram ? video.Program(last.Version) : video.Input(id, kind == KindLarge, last.Version);
            if (p is null) return null;
            sent[key] = (p.Version, Stopwatch.GetTimestamp());
            return (kind, id, p);
        }
        // While one input is zoomed only its large picture matters.
        if (large is not null) return Try(KindLarge, large, FastInterval);
        if (Try(KindProgram, "", FastInterval) is { } program) return program;
        foreach (var id in inputs.OrderBy(i => sent.GetValueOrDefault(KindTile + i).Time))
            if (Try(KindTile, id, TileInterval) is { } tile) return tile;
        return null;
    }

    /// <summary>One message: kind, length of the input id, input id, JPEG.</summary>
    private static async Task SendPictureAsync(WebSocket ws, byte kind, string id, ReadOnlyMemory<byte> jpeg, CancellationToken ct)
    {
        var name = Encoding.UTF8.GetBytes(id);
        var header = new byte[2 + name.Length];
        header[0] = kind;
        header[1] = (byte)Math.Min(name.Length, 255);
        name.CopyTo(header, 2);
        await ws.SendAsync(header.AsMemory(), WebSocketMessageType.Binary, endOfMessage: false, ct).ConfigureAwait(false);
        await ws.SendAsync(jpeg, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
    }

    /// <summary>The connection that currently delivers one browser's camera.</summary>
    private sealed class CameraSlot(CancellationTokenSource stop) : IDisposable
    {
        public readonly CancellationTokenSource Stop = stop;
        private readonly SemaphoreSlim _signal = new(0);
        private int _keyframe;
        private int _closeCode;

        public void RequestKeyframe()
        {
            Volatile.Write(ref _keyframe, 1);
            Signal();
        }

        /// <summary>Ends the connection with a code the page understands; cut after two seconds if it does not answer.</summary>
        public void Close(int code)
        {
            Interlocked.CompareExchange(ref _closeCode, code, 0);
            Signal();
            try { Stop.CancelAfter(TimeSpan.FromSeconds(2)); }
            catch (ObjectDisposedException) { }
        }

        private void Signal()
        {
            try { _signal.Release(); }
            catch (ObjectDisposedException) { }
        }

        /// <summary>The only sender on this socket.</summary>
        public async Task RunAsync(WebSocket ws)
        {
            var message = "keyframe"u8.ToArray();
            var ct = Stop.Token;
            try
            {
                while (true)
                {
                    await _signal.WaitAsync(ct).ConfigureAwait(false);
                    while (_signal.Wait(0, CancellationToken.None)) { } // several requests, one keyframe
                    if (Volatile.Read(ref _closeCode) is var code and not 0)
                    {
                        await ws.CloseOutputAsync((WebSocketCloseStatus)code, null, ct).ConfigureAwait(false);
                        return;
                    }
                    if (Interlocked.Exchange(ref _keyframe, 0) == 0) continue;
                    await ws.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
            {
            }
        }

        public void Dispose() => _signal.Dispose();
    }

    /// <summary>Close codes the page acts on: another tab took over / too many cameras.</summary>
    internal const int CloseReplaced = 4001, CloseFull = 4002;

    private async Task CameraAsync(HttpContext ctx)
    {
        if (AuthorizeSocket(ctx, BrowserRoles.Camera) is not { } e) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, e.Revoked.Token, _browsers.RolesOf(e).Changed, _shutdown.Token);
        using var slot = new CameraSlot(linked);
        // One camera per browser: a second tab or a reconnect takes over from the older connection.
        CameraSlot? older;
        lock (_cameras)
        {
            _cameras.TryGetValue(e.Id, out older);
            _cameras[e.Id] = slot;
        }
        older?.Close(CloseReplaced);
        try
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            using var camera = _target.OpenBrowserCamera(e.Id, e.Label, slot.RequestKeyframe);
            if (camera is null) slot.Close(CloseFull);
            else _log?.LogInformation("remote: camera device={Device} result={Result}", Short(e.Id), "Started");
            var sending = slot.RunAsync(ws);
            try
            {
                await ReceiveCameraAsync(ws, camera, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                await linked.CancelAsync().ConfigureAwait(false);
                await sending.ConfigureAwait(false);
                _log?.LogInformation("remote: camera device={Device} result={Result}", Short(e.Id), "Ended");
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
        finally
        {
            lock (_cameras)
            {
                if (_cameras.TryGetValue(e.Id, out var current) && ReferenceEquals(current, slot)) _cameras.Remove(e.Id);
            }
        }
    }

    private static async Task ReceiveCameraAsync(WebSocket ws, IBrowserCamera? camera, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaxCameraMessage);
        try
        {
            while (true)
            {
                var length = 0;
                ValueWebSocketReceiveResult r;
                do
                {
                    if (length == MaxCameraMessage)
                    {
                        return; // ends the connection
                    }
                    r = await ws.ReceiveAsync(buffer.AsMemory(length, MaxCameraMessage - length), ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    length += r.Count;
                }
                while (!r.EndOfMessage);
                if (r.MessageType != WebSocketMessageType.Binary || length < 2) continue;
                switch (buffer[0])
                {
                    case CameraKey or CameraDelta: camera?.PushH264(buffer.AsSpan(1, length - 1), buffer[0] == CameraKey); break;
                    case CameraJpeg: camera?.PushJpeg(buffer.AsSpan(1, length - 1)); break;
                    default: return; // not our page
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
