using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using LanCamera.Core;

namespace LanCamera.Remote.Tests;

/// <summary>v0.1.8: phones of the SharePoint page reach the ordinary server through a tunnel.</summary>
public sealed class TunnelTests
{
    private static readonly PageVisitor Me = new("10", "試験 太郎", "aaaaaaaaaaaaaaaa", "iPhone", true);
    private static readonly PageVisitor Guest = new("20", "試験 花子", "bbbbbbbbbbbbbbbb", "Android", false);

    private sealed class Line : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<int, MemoryStream> _parts = new();
        private int _id;
        public BlockingCollection<(int Channel, byte Flags, string Text)> Heard { get; } = [];
        public ConcurrentBag<int> Closed { get; } = [];
        public TaskCompletionSource<int> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RemoteTunnel Tunnel { get; private set; } = null!;

        public static Line? Open(RemoteControlHost host, PageVisitor visitor, Func<string, bool>? connected = null)
        {
            var line = new Line();
            if (host.OpenTunnel(visitor, connected ?? (_ => false), line.Take, line.Closed.Add, c => line.Ended.TrySetResult(c)) is not { } tunnel) return null;
            line.Tunnel = tunnel;
            return line;
        }

        private void Take(int channel, byte[] frame)
        {
            Assert.InRange(frame.Length, 1, RemoteTunnel.ChunkSize + 1);
            var part = _parts.GetOrAdd(channel, _ => new MemoryStream());
            part.Write(frame.AsSpan(1));
            if ((frame[0] & 1) == 0) return;
            Heard.Add((channel, frame[0], Encoding.UTF8.GetString(part.ToArray())));
            part.SetLength(0);
        }

        public (int Channel, byte Flags, string Text) Next()
        {
            Assert.True(Heard.TryTake(out var m, 10000), "no answer");
            return m;
        }

        public Line Rpc()
        {
            Tunnel.Open(1, "/rpc");
            Assert.Equal((1, (byte)5, "{\"open\":true}"), Next());
            return this;
        }

        public (int Status, JsonElement Body) Ask(string path, object? body = null, string? csrf = null)
        {
            var id = ++_id;
            Tunnel.Receive(1, [3, .. JsonSerializer.SerializeToUtf8Bytes(new { id, path, csrf, body })]);
            var r = JsonDocument.Parse(Next().Text).RootElement;
            Assert.Equal(id, r.GetProperty("id").GetInt32());
            return (r.GetProperty("status").GetInt32(), JsonDocument.Parse(r.GetProperty("body").GetString()!).RootElement.Clone());
        }

        public ValueTask DisposeAsync() => Tunnel.DisposeAsync();
    }

    private static object Pick(JsonElement state) => new { requestId = Harness.NewId(), deviceId = state.GetProperty("deviceId").GetString(), input = TestTarget.B.ToString(), expectedStateVersion = state.GetProperty("stateVersion").GetInt64() };
    private static string Csrf(JsonElement state) => state.GetProperty("csrf").GetString()!;

    [Fact]
    public async Task Own_person_controls_and_another_only_sends_a_camera()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        await using var mine = Line.Open(host, Me)!.Rpc();
        await using var guest = Line.Open(host, Guest)!.Rpc();

        var (status, state) = mine.Ask("/api/state");
        Assert.Equal(200, status);
        Assert.True(state.GetProperty("canControl").GetBoolean());
        Assert.Equal(403, mine.Ask("/api/select", Pick(state)).Status); // the check of the server stays in force
        Assert.Equal(200, mine.Ask("/api/select", Pick(state), Csrf(state)).Status);

        var theirs = guest.Ask("/api/state").Body;
        Assert.False(theirs.GetProperty("canControl").GetBoolean());
        Assert.Equal(403, guest.Ask("/api/select", Pick(theirs), Csrf(theirs)).Status);
        Assert.Equal(["試験 太郎 iPhone", "試験 花子 Android"], host.Devices.Select(d => d.Label).Order(StringComparer.Ordinal));
        Assert.All(host.Devices, d => Assert.True(d.FromPage));
    }

    [Theory]
    [InlineData("/api/pair")]
    [InlineData("/api/logout")]
    [InlineData("/")]
    [InlineData("/app.js")]
    [InlineData("//example.com/api/state")]
    [InlineData("/api/state?x=1")]
    public async Task Other_paths_are_not_reachable(string path)
    {
        using var dir = new TempDir();
        await using var host = await Harness.StartAsync(new TestTarget(dir.Path), dir.Path);
        await using var line = Line.Open(host, Me)!.Rpc();
        Assert.Equal(404, line.Ask(path, new { }).Status);
        line.Tunnel.Open(2, path);
        Assert.Contains(2, line.Closed);
    }

    [Fact]
    public async Task Events_follow_and_too_much_ends_the_channel()
    {
        using var dir = new TempDir();
        var target = new TestTarget(dir.Path);
        await using var host = await Harness.StartAsync(target, dir.Path);
        await using var line = Line.Open(host, Me)!;
        line.Tunnel.Open(4, "/api/events");
        Assert.Equal(5, line.Next().Flags);
        Assert.Contains("stateVersion", line.Next().Text, StringComparison.Ordinal);
        line.Tunnel.Open(5, "/rpc");
        while (line.Next().Channel != 5) { }
        line.Tunnel.Receive(5, new byte[6000]);
        line.Tunnel.Receive(5, new byte[6000]);
        for (var i = 0; i < 100 && !line.Closed.Contains(5); i++) await Task.Delay(50);
        Assert.Contains(5, line.Closed);
    }

    [Fact]
    public async Task The_same_device_takes_over_and_a_removed_one_ends()
    {
        using var dir = new TempDir();
        await using var host = await Harness.StartAsync(new TestTarget(dir.Path), dir.Path);
        await using var first = Line.Open(host, Me)!;
        await using var second = Line.Open(host, Me)!;
        Assert.Equal(TunnelEnd.Replaced, await first.Ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(first.Tunnel.BrowserId, second.Tunnel.BrowserId);
        host.Revoke(Assert.Single(host.Devices).Id);
        Assert.Equal(TunnelEnd.Removed, await second.Ended.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_role_belongs_to_the_person_and_is_kept()
    {
        using var dir = new TempDir();
        await using (var host = await Harness.StartAsync(new TestTarget(dir.Path), dir.Path))
        {
            await using var one = Line.Open(host, Guest)!;
            await using var two = Line.Open(host, Guest with { DeviceId = "cccccccccccccccc" })!;
            host.SetRoles(one.Tunnel.BrowserId, BrowserRoles.Both);
            Assert.All(host.Devices, d => Assert.Equal(BrowserRoles.Both, d.Roles));
        }
        await using (var host = await Harness.StartAsync(new TestTarget(dir.Path), dir.Path))
        {
            await using var three = Line.Open(host, Guest with { DeviceId = "dddddddddddddddd" })!.Rpc();
            Assert.True(three.Ask("/api/state").Body.GetProperty("canControl").GetBoolean());
        }
    }

    [Fact]
    public async Task A_full_list_makes_room_only_among_unused_camera_only_visitors()
    {
        using var dir = new TempDir();
        await using var host = await Harness.StartAsync(new TestTarget(dir.Path), dir.Path);
        var lines = new List<Line>();
        for (var i = 0; ; i++)
        {
            Assert.InRange(i, 0, 100);
            if (Line.Open(host, Guest with { PersonId = $"{100 + i}", DeviceId = $"{i:x16}" }, _ => true) is not { } line) break;
            lines.Add(line);
        }
        var count = host.Devices.Count;
        Assert.Equal(lines.Count, count);
        await using var next = Line.Open(host, Guest with { PersonId = "999", DeviceId = "eeeeeeeeeeeeeeee" });
        Assert.NotNull(next);
        Assert.Equal(count, host.Devices.Count);
        foreach (var l in lines) await l.DisposeAsync();
    }
}
