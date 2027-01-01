using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using LanCamera.Core;

namespace LanCamera.Remote.Tests;

internal sealed class FakeVideo : IRemoteVideoSource
{
    public int Watchers, ProgramWatchers;
    public readonly List<string?> Watched = [];
    public long Version = 1;
    public byte[] Jpeg = [0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9];

    public IDisposable WatchProgram()
    {
        Interlocked.Increment(ref ProgramWatchers);
        return new Lease(() => Interlocked.Decrement(ref ProgramWatchers));
    }

    public IDisposable WatchInputs(string? inputRef)
    {
        Interlocked.Increment(ref Watchers);
        lock (Watched) Watched.Add(inputRef);
        return new Lease(() => Interlocked.Decrement(ref Watchers));
    }

    public RemotePicture? Program(long after) => Volatile.Read(ref Version) == after ? null : new(Volatile.Read(ref Version), Jpeg);
    public RemotePicture? Input(string inputRef, bool large, long after) => Program(after);

    private sealed class Lease(Action end) : IDisposable
    {
        public void Dispose() => end();
    }
}

internal sealed class FakeCamera(Action requestKeyframe) : IBrowserCamera
{
    public readonly List<(char Kind, int Length)> Received = [];
    public Action RequestKeyframe { get; } = requestKeyframe;
    public volatile bool Closed;
    public volatile int Decoded;
    public long DecodedFrames => Decoded;
    public volatile bool LowRate;
    public void SetLowRate(bool enabled) => LowRate = enabled;
    public void PushH264(ReadOnlySpan<byte> accessUnit, bool keyframe) { lock (Received) Received.Add((keyframe ? 'K' : 'D', accessUnit.Length)); }
    public void PushJpeg(ReadOnlySpan<byte> jpeg) { lock (Received) Received.Add(('J', jpeg.Length)); }
    public volatile string? Name;
    public void Describe(string camera) => Name = camera;
    public void Dispose() => Closed = true;
    public int Count { get { lock (Received) return Received.Count; } }
}

public class VideoSocketTests
{
    private static async Task<ClientWebSocket> OpenAsync(Phone phone, string path, string? cookie = null, string? origin = null, bool withCookie = true)
    {
        var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null;
        ws.Options.Proxy = null;
        ws.Options.SetRequestHeader("Origin", origin ?? phone.Origin);
        if (withCookie) ws.Options.SetRequestHeader("Cookie", cookie ?? phone.Cookie);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await ws.ConnectAsync(new Uri(phone.Base.ToString().Replace("https", "wss", StringComparison.Ordinal) + path), cts.Token);
        }
        catch
        {
            ws.Dispose();
            throw;
        }
        return ws;
    }

    private static async Task RefusedAsync(Task<ClientWebSocket> open, string status)
    {
        var ex = await Assert.ThrowsAsync<WebSocketException>(() => open);
        Assert.Contains(status, ex.Message, StringComparison.Ordinal);
    }

    private static async Task<(WebSocketReceiveResult Result, byte[] Data)> ReceiveAsync(ClientWebSocket ws, int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[4096];
        var length = 0;
        while (true)
        {
            var r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), cts.Token);
            length += r.Count;
            if (r.EndOfMessage) return (r, buffer[..length]);
        }
    }

    private static Task SendAsync(ClientWebSocket ws, string text) => ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
    private static Task SendAsync(ClientWebSocket ws, params byte[] data) => ws.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition());
    }

    /// <summary>The connection ends; how (close frame or cut) depends on the reason.</summary>
    private static async Task EndsAsync(ClientWebSocket ws)
    {
        try
        {
            while ((await ReceiveAsync(ws)).Result.MessageType != WebSocketMessageType.Close) { }
        }
        catch (WebSocketException) { }
    }

    [Theory]
    [InlineData("ws/view")]
    [InlineData("ws/camera")]
    public async Task Unregistered_or_cross_site_connections_are_refused(string path)
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path) { Video = new FakeVideo() };
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        await RefusedAsync(OpenAsync(phone, path, withCookie: false), "401");
        await RefusedAsync(OpenAsync(phone, path, cookie: phone.Cookie!.Split('=')[0] + "=" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))), "401");
        await RefusedAsync(OpenAsync(phone, path, origin: "https://evil.example"), "403");
        using var req = phone.Request(HttpMethod.Get, "/" + path);
        using var res = await phone.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode); // not a WebSocket
        Assert.Empty(target.Cameras);
        Assert.Equal(0, ((FakeVideo)target.Video!).Watchers);
    }

    [Fact]
    public async Task Pictures_wait_for_receipts_and_carry_their_input()
    {
        using var dir = new TempDir();
        var video = new FakeVideo();
        await using var host = await Harness.StartAsync(new TestTarget(dir.Path) { Video = video }, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        using (var ws = await OpenAsync(phone, "ws/view"))
        {
            await Task.Delay(150);
            Assert.Equal(0, video.Watchers + video.ProgramWatchers); // nothing is captured before the page tells what it shows
            await SendAsync(ws, """{"large":""}"""); // as a page of an older version does: everything
            var (_, first) = await ReceiveAsync(ws);
            Assert.Equal([0, 0, .. video.Jpeg], first); // program first
            var (_, second) = await ReceiveAsync(ws);
            Assert.Equal(1, second[0]);
            Assert.Equal(TestTarget.A.ToString(), Encoding.UTF8.GetString(second, 2, second[1]));
            Assert.Equal(video.Jpeg, second[(2 + second[1])..]);
            Assert.Equal(1, video.Watchers);
            // Two pictures are unconfirmed: nothing more is sent, however many new ones exist.
            var next = ReceiveAsync(ws, 8000);
            for (var i = 0; i < 10; i++) { Interlocked.Increment(ref video.Version); await Task.Delay(40); }
            Assert.False(next.IsCompleted);
            await SendAsync(ws, """{"ack":true}""");
            await next;
            // Zooming one input stops the others.
            await SendAsync(ws, $$"""{"large":"{{TestTarget.B}}","ack":true}""");
            for (var i = 0; ; i++)
            {
                Interlocked.Increment(ref video.Version);
                await SendAsync(ws, """{"ack":true}""");
                var (_, m) = await ReceiveAsync(ws);
                if (m[0] == 2) { Assert.Equal(TestTarget.B.ToString(), Encoding.UTF8.GetString(m, 2, m[1])); break; }
                Assert.True(i < 6);
            }
        }
        await Until(() => video.Watchers == 0);
    }

    [Fact]
    public async Task Only_what_the_page_shows_is_sent_and_kept_coming()
    {
        using var dir = new TempDir();
        var video = new FakeVideo();
        await using var host = await Harness.StartAsync(new TestTarget(dir.Path) { Video = video }, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        using var ws = await OpenAsync(phone, "ws/view");
        // The kinds of the next pictures, after those already on their way.
        async Task<int[]> KindsAsync(string wish)
        {
            await SendAsync(ws, wish);
            var kinds = new List<int>();
            for (var i = 0; i < 9; i++)
            {
                Interlocked.Increment(ref video.Version);
                var (_, m) = await ReceiveAsync(ws);
                if (i > 2) kinds.Add(m[0]);
                await SendAsync(ws, """{"ack":true}""");
            }
            return [.. kinds.Distinct().Order()];
        }
        Assert.Equal(0, Assert.Single(await KindsAsync("""{"program":true,"tiles":false,"large":""}""")));
        Assert.Equal((1, 0), (video.ProgramWatchers, video.Watchers));
        Assert.Equal(1, Assert.Single(await KindsAsync("""{"program":false,"tiles":true,"large":""}""")));
        Assert.Equal((0, 1), (video.ProgramWatchers, video.Watchers));
        Assert.Equal(2, Assert.Single(await KindsAsync($$"""{"program":true,"tiles":false,"large":"{{TestTarget.B}}"}""")));
        Assert.Equal((1, 1), (video.ProgramWatchers, video.Watchers));
        Assert.Equal([null, TestTarget.B.ToString()], video.Watched);
        await SendAsync(ws, """{"program":false,"tiles":false,"large":""}""");
        await Until(() => video.Watchers + video.ProgramWatchers == 0);
    }

    [Fact]
    public async Task Camera_frames_reach_the_target_and_keyframes_are_requested()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        using var ws = await OpenAsync(phone, "ws/camera");
        await SendAsync(ws, 1, 10, 11);
        await SendAsync(ws, 2, 10);
        await SendAsync(ws, 3, 10, 11, 12);
        await Until(() => target.Cameras.Count == 1 && target.Cameras[0].Count == 3);
        Assert.Equal([('K', 2), ('D', 1), ('J', 3)], target.Cameras[0].Received);
        target.Cameras[0].RequestKeyframe();
        Assert.Equal("keyframe", Encoding.UTF8.GetString((await ReceiveAsync(ws)).Data));

        // A second connection of the same browser takes over; the first is told so and does not come back.
        using var newer = await OpenAsync(phone, "ws/camera");
        var (closed, _) = await ReceiveAsync(ws);
        Assert.Equal(RemoteControlHost.CloseReplaced, (int)closed.CloseStatus!);
        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await SendAsync(newer, 1, 1);
        await Until(() => target.Cameras.Count == 2 && target.Cameras[1].Count == 1 && target.Cameras[0].Closed && !target.Cameras[1].Closed);
    }

    [Fact]
    public async Task Camera_feedback_counts_decodes_only_and_is_scoped_to_the_socket()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        using var other = await Harness.PairedPhoneAsync(host);
        using var ws = await OpenAsync(phone, "ws/camera");
        await SendAsync(ws, """{"feedback":true,"fps":1,"lenses":[]}""");
        await SendAsync(ws, 3, 1);
        await Until(() => target.Cameras.Count == 1 && target.Cameras[0].Count == 1 && target.Cameras[0].LowRate);
        using var another = await OpenAsync(other, "ws/camera");
        await SendAsync(another, """{"feedback":true,"lenses":[]}""");
        await Until(() => target.Cameras.Count == 2);
        target.Cameras[1].Decoded = 7;
        Assert.Equal("decoded:7", Encoding.UTF8.GetString((await ReceiveAsync(another)).Data));
        // Even with a packet queued and another device decoding, only the keyframe request should arrive.
        target.Cameras[0].RequestKeyframe();
        Assert.Equal("keyframe", Encoding.UTF8.GetString((await ReceiveAsync(ws)).Data));
        target.Cameras[0].Decoded = 1;
        Assert.Equal("decoded:1", Encoding.UTF8.GetString((await ReceiveAsync(ws)).Data));
        await SendAsync(ws, """{"feedback":true,"fps":30,"lenses":[]}""");
        await Until(() => !target.Cameras[0].LowRate);
        await Task.Delay(550);
        target.Cameras[0].RequestKeyframe();
        Assert.Equal("keyframe", Encoding.UTF8.GetString((await ReceiveAsync(ws)).Data));
    }

    [Fact]
    public async Task A_controller_chooses_among_the_lenses_the_phone_told()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        var id = Assert.Single(host.Devices).Id;
        var input = target.BrowserInput = target.BrowserInputRef(id);
        using var controller = await Harness.PairedPhoneAsync(host);
        var other = host.Devices.Single(d => d.Id != id).Id;
        async Task<System.Text.Json.JsonElement> Info() => (await controller.GetStateAsync()).Body.GetProperty("inputs").EnumerateArray().Single(i => i.GetProperty("inputRef").GetString() == input).Clone();
        async Task<string?> Of(string name) => (await Info()).GetProperty(name).GetString();
        async Task Becomes(string name, string? value)
        {
            for (var i = 0; i < 200 && await Of(name) != value; i++) await Task.Delay(25);
            Assert.Equal(value, await Of(name));
        }
        async Task<HttpStatusCode> Ask(string? lens, string? of = null) => (await controller.PostAsync("/api/lens", new { requestId = Harness.NewId(), deviceId = target.DeviceId, input = of ?? input, lens })).Status;

        Assert.Equal(HttpStatusCode.BadRequest, await Ask("1")); // not sending
        using (var ws = await OpenAsync(phone, "ws/camera"))
        {
            // Not lists of lenses: ignored, and the connection goes on.
            foreach (var bad in new[] { "x", "[]", "{}", "{\"lenses\":[null]}", "{\"lenses\":[{\"id\":\"a:b\",\"name\":\"x\"}]}", "{\"lenses\":[{\"id\":\"1\"},{\"id\":\"1\"}]}" }) await SendAsync(ws, bad);
            await SendAsync(ws, "{\"lenses\":[{\"id\":\"1\",\"name\":\"背面\\u0007カメラ\"},{\"id\":\"2\",\"name\":\"望遠\"}],\"lens\":\"1\"}");
            await Becomes("lens", "1");
            Assert.Equal("背面カメラ", target.Cameras[^1].Name);
            Assert.Equal(["背面カメラ", "望遠"], (await Info()).GetProperty("lenses").EnumerateArray().Select(l => l.GetProperty("name").GetString()));

            Assert.Equal(HttpStatusCode.BadRequest, await Ask("3"));
            Assert.Equal(HttpStatusCode.BadRequest, await Ask(null));
            Assert.Equal(HttpStatusCode.BadRequest, await Ask("1", TestTarget.A.ToString()));
            Assert.Equal(HttpStatusCode.OK, await Ask("2"));
            Assert.Equal("lens:2", Encoding.UTF8.GetString((await ReceiveAsync(ws)).Data));
            Assert.Equal("2", await Of("lens")); // the choice is shown at once
            await SendAsync(ws, "{\"lenses\":[{\"id\":\"1\",\"name\":\"背面\"},{\"id\":\"2\",\"name\":\"望遠\"}],\"lens\":\"1\",\"failed\":\"2\"}");
            await Becomes("lensFailed", "2");
            Assert.Equal("1", await Of("lens"));

            host.SetRoles(other, BrowserRoles.Camera);
            Assert.Equal(HttpStatusCode.Forbidden, await Ask("2"));
            host.SetRoles(other, BrowserRoles.Both);
        }
        await Until(() => target.Cameras[0].Closed);
        for (var i = 0; i < 200 && (await Info()).GetProperty("lenses").ValueKind != System.Text.Json.JsonValueKind.Null; i++) await Task.Delay(25);
        Assert.Equal(HttpStatusCode.BadRequest, await Ask("2"));
    }

    [Fact]
    public async Task Oversized_unknown_and_surplus_cameras_are_ended()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        using (var ws = await OpenAsync(phone, "ws/camera"))
        {
            try { await SendAsync(ws, new byte[RemoteControlHost.MaxCameraMessage + 10]); } catch (WebSocketException) { }
            await EndsAsync(ws);
        }
        using (var ws = await OpenAsync(phone, "ws/camera"))
        {
            await SendAsync(ws, 99, 1);
            await EndsAsync(ws);
        }
        await Until(() => target.Cameras.Count == 2 && target.Cameras.All(c => c.Closed));
        Assert.All(target.Cameras, c => Assert.Equal(0, c.Count));
        target.CamerasFull = true;
        using var full = await OpenAsync(phone, "ws/camera");
        Assert.Equal(RemoteControlHost.CloseFull, (int)(await ReceiveAsync(full)).Result.CloseStatus!);
    }

    [Fact]
    public async Task Roles_limit_a_browser_at_once_and_survive_a_restart()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path) { Video = new FakeVideo() };
        string cookie, id;
        await using (var host = await Harness.StartAsync(target, dir.Path))
        {
            using var phone = await Harness.PairedPhoneAsync(host);
            cookie = phone.Cookie!;
            id = Assert.Single(host.Devices).Id;
            Assert.Equal(BrowserRoles.Both, host.Devices[0].Roles);
            using var view = await OpenAsync(phone, "ws/view");
            using var camera = await OpenAsync(phone, "ws/camera");
            await Until(() => target.Cameras.Count == 1);

            Assert.True(host.SetRoles(id, BrowserRoles.Camera));
            await EndsAsync(view);
            await EndsAsync(camera); // both reconnect according to the new roles
            await RefusedAsync(OpenAsync(phone, "ws/view"), "403");
            using (await OpenAsync(phone, "ws/camera")) { }
            var (_, state) = await phone.GetStateAsync();
            Assert.False(state.GetProperty("canControl").GetBoolean());
            Assert.Equal(0, state.GetProperty("inputs").GetArrayLength());
            foreach (var path in new[] { "/api/select", "/api/use", "/api/crop", "/api/recall", "/api/take", "/api/cut" })
            {
                var (status, body) = await phone.PostAsync(path, new { requestId = Harness.NewId(), deviceId = target.DeviceId, expectedStateVersion = 1, input = TestTarget.B.ToString(), use = true, sceneId = "s2" });
                Assert.Equal((HttpStatusCode.Forbidden, "NoRole"), (status, body.Status()));
            }
            Assert.DoesNotContain(id, target.Forgotten);

            Assert.True(host.SetRoles(id, BrowserRoles.Control));
            await RefusedAsync(OpenAsync(phone, "ws/camera"), "403");
            using (await OpenAsync(phone, "ws/view")) { }
            Assert.Contains(id, target.Forgotten);
        }
        await using var again = await Harness.StartAsync(target, dir.Path);
        Assert.Equal(BrowserRoles.Control, Assert.Single(again.Devices).Roles);
        using var back = new Phone(again) { Cookie = cookie };
        await RefusedAsync(OpenAsync(back, "ws/camera"), "403");
        using var open = await OpenAsync(back, "ws/view");
        Assert.True(again.Revoke(id));
        await EndsAsync(open);
        await RefusedAsync(OpenAsync(back, "ws/view"), "401");
    }

    [Fact]
    public async Task Use_and_crop_change_the_output_and_bad_values_are_refused()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        target.Switcher.Instant = true;
        await using var host = await Harness.StartAsync(target, dir.Path);
        using var phone = await Harness.PairedPhoneAsync(host);
        Task<(HttpStatusCode Status, System.Text.Json.JsonElement Body)> Post(string path, object extra) =>
            phone.PostAsync(path, System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(extra))!.AsObject().Also(o => { o["requestId"] = Harness.NewId(); o["deviceId"] = target.DeviceId; }));
        var b = TestTarget.B.ToString();
        // No version is needed in instant mode; take still asks for one.
        Assert.Equal("Done", (await Post("/api/use", new { input = b, use = true })).Body.Status());
        Assert.Equal([TestTarget.A, TestTarget.B], target.Switcher.Snapshot().Preview.Inputs);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/take", new { })).Status);
        Assert.Equal("Done", (await Post("/api/crop", new { input = b, crop = new { x = 0.5, y = 0.25, w = 0.5, h = 0.5 } })).Body.Status());
        Assert.Equal(new RectF(0.5f, 0.25f, 0.5f, 0.5f), target.Switcher.LookOf(TestTarget.B).Source);
        object[] bad =
        [
            new { input = b },
            new { input = b, crop = new { x = 0.6, y = 0, w = 0.5, h = 0.5 } },
            new { input = b, crop = new { x = -0.1, y = 0, w = 0.5, h = 0.5 } },
            new { input = b, crop = new { x = 0, y = 0, w = 0.01, h = 0.01 } },
            new { input = "nobody/cam", crop = new { x = 0, y = 0, w = 0.5, h = 0.5 } },
        ];
        foreach (var body in bad) Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/crop", body)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/use", new { input = b })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/use", new { input = "nobody/cam", use = true })).Status);
        Assert.Equal(0.5f, target.Switcher.LookOf(TestTarget.B).Source.X);
        // With 本番前に確認する the page must have seen the current preview.
        target.Switcher.Instant = false;
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/use", new { input = b, use = false })).Status);
    }
}

internal static class ObjectExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
