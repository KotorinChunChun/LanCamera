using LanCamera.Broker.Client;

namespace LanCamera.Broker.Tests;

public sealed class RoutingTests
{
    private static string NewId() => Guid.NewGuid().ToString();

    [Fact]
    public async Task AllowedDevices_DeliverAtoB()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b));
        await using var ca = await host.ConnectAsync(a);
        await using var cb = await host.ConnectAsync(b);
        var inbox = new Inbox(cb);

        var rid = NewId();
        var r = await ca.SendAsync(b.Id, rid, new byte[] { 1, 2, 3 }, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal(SendStatus.Delivered, r.Status);
        var got = await inbox.NextAsync();
        Assert.Equal(a.Id, got.From);
        Assert.Equal(rid, got.RequestId);
        Assert.Equal(new byte[] { 1, 2, 3 }, got.Payload);
    }

    [Fact]
    public async Task OfflineRecipient_DeliveredWhenItConnectsWithinTtl()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b));
        await using var ca = await host.ConnectAsync(a);

        var rid = NewId();
        var r = await ca.SendAsync(b.Id, rid, new byte[] { 9 }, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal(SendStatus.Queued, r.Status);
        Assert.Equal(1, host.Handle.GetStats().PendingTotal);

        await using var cb = host.CreateClient(b);
        var inbox = new Inbox(cb);
        await cb.StartAsync();
        var got = await inbox.NextAsync();
        Assert.Equal(rid, got.RequestId);
        Assert.Equal(0, host.Handle.GetStats().PendingTotal);
    }

    [Fact]
    public async Task OfflineRecipient_NotDeliveredAfterTtl_SenderNotified()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b));
        await using var ca = await host.ConnectAsync(a);
        var expired = new List<string>();
        ca.Expired += (rid, to) =>
        {
            lock (expired) expired.Add(rid + "@" + to);
        };

        var rid = NewId();
        Assert.Equal(SendStatus.Queued, (await ca.SendAsync(b.Id, rid, new byte[] { 9 }, TimeSpan.FromSeconds(1), CancellationToken.None)).Status);
        await Wait.UntilAsync(() => host.Handle.GetStats().PendingTotal == 0, 3000, "expiry");
        await Wait.UntilAsync(() => { lock (expired) return expired.Count == 1; }, 2000, "expired notice");
        Assert.Equal(rid + "@" + b.Id, expired[0]);

        await using var cb = await host.ConnectAsync(b);
        var inbox = new Inbox(cb);
        await Task.Delay(500);
        Assert.True(inbox.Items.IsEmpty);
    }

    [Fact]
    public async Task Rejects_Self_NotAllowed_Duplicate()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        using var stranger = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b));
        await using var ca = await host.ConnectAsync(a);
        var ttl = TimeSpan.FromSeconds(5);

        var self = await ca.SendAsync(a.Id, NewId(), new byte[] { 1 }, ttl, CancellationToken.None);
        Assert.Equal((SendStatus.Rejected, BrokerReasons.SelfRecipient), (self.Status, self.Reason));

        var unknown = await ca.SendAsync(stranger.Id, NewId(), new byte[] { 1 }, ttl, CancellationToken.None);
        Assert.Equal((SendStatus.Rejected, BrokerReasons.RecipientNotAllowed), (unknown.Status, unknown.Reason));

        var rid = NewId();
        Assert.True((await ca.SendAsync(b.Id, rid, new byte[] { 1 }, ttl, CancellationToken.None)).Accepted);
        var dup = await ca.SendAsync(b.Id, rid, new byte[] { 2 }, ttl, CancellationToken.None);
        Assert.Equal((SendStatus.Rejected, BrokerReasons.DuplicateRequest), (dup.Status, dup.Reason));
        Assert.Equal(1, host.Handle.GetStats().PendingTotal);

        // client-side argument checks: oversize payload, bad ttl, malformed recipient
        await Assert.ThrowsAsync<ArgumentException>(() => ca.SendAsync(b.Id, NewId(), new byte[BrokerProtocol.MaxPayloadBytes + 1], ttl, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ca.SendAsync(b.Id, NewId(), new byte[1], TimeSpan.FromSeconds(61), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => ca.SendAsync("B", NewId(), new byte[1], ttl, CancellationToken.None));
        Assert.Equal(BrokerState.Online, ca.State);
    }

    [Fact]
    public async Task Server_RejectsMalformedSends_FromRawClient()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b));
        await using var raw = await RawConnection.OpenAuthenticatedAsync(host, a);

        async Task<string?> Send(string? to, int? ttl, byte[]? payload, string? rid = null)
        {
            await raw.SendAsync(new BrokerWireMessage { Type = "send", To = to, RequestId = rid ?? NewId(), TtlSeconds = ttl, Payload = payload });
            var m = await raw.ReceiveAsync();
            return m?.Type == "error" ? m.Code : m?.Status;
        }

        Assert.Equal(BrokerReasons.InvalidRecipient, await Send("ZZ", 5, [1]));
        Assert.Equal(BrokerReasons.InvalidRecipient, await Send(b.Id.ToUpperInvariant(), 5, [1]));
        Assert.Equal(BrokerReasons.InvalidTtl, await Send(b.Id, 0, [1]));
        Assert.Equal(BrokerReasons.InvalidTtl, await Send(b.Id, 61, [1]));
        Assert.Equal(BrokerReasons.InvalidTtl, await Send(b.Id, null, [1]));
        Assert.Equal(BrokerReasons.PayloadTooLarge, await Send(b.Id, 5, new byte[BrokerProtocol.MaxPayloadBytes + 1]));
        Assert.Equal(BrokerReasons.BadRequest, await Send(b.Id, 5, null));
        Assert.Equal(BrokerReasons.BadRequest, await Send(b.Id, 5, [1], rid: "bad id with spaces"));
        Assert.Equal(BrokerReasons.Queued, await Send(b.Id, 5, new byte[BrokerProtocol.MaxPayloadBytes]));
    }

    [Fact]
    public async Task Server_ClosesOnOversizedMessage()
    {
        using var a = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a));
        await using var raw = await RawConnection.OpenAuthenticatedAsync(host, a);
        var big = new byte[BrokerProtocol.MaxMessageBytes + 100];
        Array.Fill(big, (byte)' ');
        big[0] = (byte)'{';
        big[^1] = (byte)'}';
        await raw.SendRawAsync(big);
        Assert.Equal(BrokerCloseCodes.MessageTooBig, await raw.WaitCloseAsync());
    }

    [Fact]
    public async Task Server_ClosesOnUnknownMessageType_AndBinary()
    {
        using var a = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a));
        await using (var raw = await RawConnection.OpenAuthenticatedAsync(host, a))
        {
            await raw.SendAsync(new BrokerWireMessage { Type = "list_devices" });
            Assert.Equal(BrokerCloseCodes.ProtocolError, await raw.WaitCloseAsync());
        }
        await using (var raw = await RawConnection.OpenAuthenticatedAsync(host, a))
        {
            await raw.Socket.SendAsync(new byte[] { 1, 2 }, System.Net.WebSockets.WebSocketMessageType.Binary, true, CancellationToken.None);
            Assert.Equal(BrokerCloseCodes.ProtocolError, await raw.WaitCloseAsync());
        }
    }

    [Fact]
    public async Task RateLimit_RejectsBurstBeyondLimit()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b));
        await using var cb = await host.ConnectAsync(b);
        await using var raw = await RawConnection.OpenAuthenticatedAsync(host, a);
        const int n = 100;
        for (var i = 0; i < n; i++)
        {
            await raw.SendAsync(new BrokerWireMessage { Type = "send", To = b.Id, RequestId = NewId(), TtlSeconds = 5, Payload = [1] });
        }
        int ok = 0, limited = 0;
        for (var i = 0; i < n; i++)
        {
            var m = await raw.ReceiveAsync();
            if (m?.Type == "ack") ok++;
            else if (m?.Code == BrokerReasons.RateLimited) limited++;
        }
        // burst 40 plus a few refilled tokens at 20/s
        Assert.InRange(ok, 40, 55);
        Assert.Equal(n, ok + limited);
    }

    [Fact]
    public async Task PendingQueue_IsBoundedPerDevice()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        var cfg = BrokerTestHost.Allow(a, b);
        cfg.Limits.RateBurst = 1000;
        await using var host = await BrokerTestHost.StartAsync(cfg);
        await using var ca = await host.ConnectAsync(a);
        var results = new List<SendResult>();
        for (var i = 0; i < 34; i++)
        {
            results.Add(await ca.SendAsync(b.Id, NewId(), new byte[] { 1 }, TimeSpan.FromSeconds(10), CancellationToken.None));
        }
        Assert.Equal(32, results.Count(r => r.Status == SendStatus.Queued));
        Assert.Equal(2, results.Count(r => r.Reason == BrokerReasons.QueueFull));
    }

    [Fact]
    public async Task SecondConnectionOfSameDevice_ReplacesFirst()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b));
        await using var first = await host.ConnectAsync(b);
        await using var second = await host.ConnectAsync(b);
        Assert.Equal(BrokerState.Rejected, await Wait.ForStateAsync(first, s => s == BrokerState.Rejected));
        Assert.Equal(BrokerReasons.Replaced, first.LastReason);

        var inbox = new Inbox(second);
        await using var ca = await host.ConnectAsync(a);
        Assert.Equal(SendStatus.Delivered, (await ca.SendAsync(b.Id, NewId(), new byte[] { 1 }, TimeSpan.FromSeconds(5), CancellationToken.None)).Status);
        await inbox.NextAsync();
    }

    [Fact]
    public async Task ThrowingDeliveredHandler_DoesNotBreakClient()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b));
        await using var ca = await host.ConnectAsync(a);
        await using var cb = await host.ConnectAsync(b);
        cb.Delivered += (_, _, _) => throw new InvalidOperationException("consumer bug");
        var inbox = new Inbox(cb);
        await ca.SendAsync(b.Id, NewId(), new byte[] { 1 }, TimeSpan.FromSeconds(5), CancellationToken.None);
        await ca.SendAsync(b.Id, NewId(), new byte[] { 2 }, TimeSpan.FromSeconds(5), CancellationToken.None);
        await inbox.NextAsync();
        await inbox.NextAsync();
        Assert.Equal(BrokerState.Online, cb.State);
    }

    [Fact]
    public async Task Healthz_ReturnsOk_OverPinnedHttps()
    {
        await using var host = await BrokerTestHost.StartAsync();
        using var http = host.CreateHttpClient();
        Assert.Equal("ok", await http.GetStringAsync(new Uri("/healthz", UriKind.Relative)));
        // the connect endpoint does not serve plain HTTP requests or browser origins
        using var resp = await http.GetAsync(new Uri("/v1/connect", UriKind.Relative));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, resp.StatusCode);
        // no device listing endpoint exists
        using var list = await http.GetAsync(new Uri("/admin/devices", UriKind.Relative));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, list.StatusCode);
    }
}
