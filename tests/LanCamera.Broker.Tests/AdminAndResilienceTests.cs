using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using LanCamera.Broker.Client;
using Microsoft.AspNetCore.Http;
using Xunit.Abstractions;

namespace LanCamera.Broker.Tests;

public sealed class AdminAndResilienceTests(ITestOutputHelper output)
{
    private static string NewId() => Guid.NewGuid().ToString();

    private static HttpRequestMessage Delete(string id, string? token)
    {
        var req = new HttpRequestMessage(HttpMethod.Delete, new Uri("/admin/devices/" + id, UriKind.Relative));
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    [Fact]
    public async Task AdminRevoke_DisconnectsImmediately_AndDropsPending()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        using var c = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b, c));
        await using var ca = await host.ConnectAsync(a);
        await using var cb = await host.ConnectAsync(b);
        // queue one item from A and one from B for offline C
        Assert.Equal(SendStatus.Queued, (await ca.SendAsync(c.Id, NewId(), new byte[] { 1 }, TimeSpan.FromSeconds(30), CancellationToken.None)).Status);
        Assert.Equal(SendStatus.Queued, (await cb.SendAsync(c.Id, NewId(), new byte[] { 2 }, TimeSpan.FromSeconds(30), CancellationToken.None)).Status);
        Assert.Equal(2, host.Handle.GetStats().PendingTotal);

        using var http = host.CreateHttpClient();
        // revoke online B: its connection closes and its queued item to C is discarded
        var sw = Stopwatch.StartNew();
        using (var resp = await http.SendAsync(Delete(b.Id, BrokerTestHost.AdminToken)))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(1, body.GetProperty("closedSessions").GetInt32());
            Assert.Equal(1, body.GetProperty("droppedPending").GetInt32());
        }
        await Wait.ForStateAsync(cb, s => s == BrokerState.Rejected, 3000);
        output.WriteLine($"revoke → client Rejected in {sw.ElapsedMilliseconds} ms");
        Assert.Equal(BrokerReasons.Revoked, cb.LastReason);
        Assert.Equal(1, host.Handle.GetStats().PendingTotal);

        // revoke offline C: pending to C discarded, C cannot log in, nobody can address C
        using (var resp = await http.SendAsync(Delete(c.Id, BrokerTestHost.AdminToken)))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        Assert.Equal(0, host.Handle.GetStats().PendingTotal);
        var toC = await ca.SendAsync(c.Id, NewId(), new byte[] { 3 }, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(BrokerReasons.RecipientNotAllowed, toC.Reason);
        await using var cc = host.CreateClient(c);
        var inbox = new Inbox(cc);
        await cc.StartAsync();
        await Wait.ForStateAsync(cc, s => s == BrokerState.Rejected);
        Assert.Equal(BrokerReasons.NotAllowed, cc.LastReason);
        Assert.True(inbox.Items.IsEmpty);
        Assert.Equal(BrokerState.Online, ca.State);
    }

    [Fact]
    public async Task AdminApi_RequiresToken()
    {
        using var a = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a));
        await using var ca = await host.ConnectAsync(a);
        using var http = host.CreateHttpClient();
        using (var r = await http.SendAsync(Delete(a.Id, null))) Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        using (var r = await http.SendAsync(Delete(a.Id, "wrong-token"))) Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        using (var r = await http.SendAsync(Delete(a.Id, BrokerTestHost.AdminToken.ToUpperInvariant()))) Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        using (var r = await http.GetAsync(new Uri("/admin/devices/" + a.Id, UriKind.Relative))) Assert.NotEqual(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(BrokerState.Online, ca.State);
        using (var r = await http.SendAsync(Delete("not-a-device", BrokerTestHost.AdminToken))) Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task AdminApi_DisabledWithoutConfiguredToken()
    {
        using var a = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(new BrokerConfig { AllowedDevices = [a.Id] });
        using var http = host.CreateHttpClient();
        using var r = await http.SendAsync(Delete(a.Id, BrokerTestHost.AdminToken));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Theory]
    [InlineData("192.168.1.10", 403)]
    [InlineData("10.0.0.1", 403)]
    [InlineData("::ffff:192.168.1.10", 403)]
    [InlineData("fe80::1", 403)]
    [InlineData("127.0.0.1", 200)]
    [InlineData("::1", 200)]
    [InlineData("::ffff:127.0.0.1", 200)]
    public void AdminCheck_OnlyLoopbackWithToken(string remote, int expected)
    {
        var hash = BrokerConfig.HashToken(BrokerTestHost.AdminToken);
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        ctx.Request.Headers.Authorization = "Bearer " + BrokerTestHost.AdminToken;
        Assert.Equal(expected, BrokerHost.CheckAdmin(ctx, hash));

        var noToken = new DefaultHttpContext();
        noToken.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        Assert.Equal(expected == 200 ? 401 : 403, BrokerHost.CheckAdmin(noToken, hash));

        var unknownPeer = new DefaultHttpContext();
        unknownPeer.Request.Headers.Authorization = "Bearer " + BrokerTestHost.AdminToken;
        Assert.Equal(403, BrokerHost.CheckAdmin(unknownPeer, hash));
    }

    [Fact]
    public async Task ConfigHotReload_RemovingDevice_DisconnectsIt()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        var dir = Path.Combine(Path.GetTempPath(), "lcb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "broker.json");
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new BrokerConfig { AllowedDevices = [a.Id, b.Id] }));
            await using var host = await BrokerTestHost.StartAsync(configPath: path);
            await using var ca = await host.ConnectAsync(a);
            await using var cb = await host.ConnectAsync(b);
            Assert.Equal(SendStatus.Delivered, (await cb.SendAsync(a.Id, NewId(), new byte[] { 1 }, TimeSpan.FromSeconds(30), CancellationToken.None)).Status);

            var sw = Stopwatch.StartNew();
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new BrokerConfig { AllowedDevices = [a.Id] }));
            await Wait.ForStateAsync(cb, s => s == BrokerState.Rejected, 5000);
            output.WriteLine($"config reload → client Rejected in {sw.ElapsedMilliseconds} ms");
            Assert.Equal(BrokerReasons.Revoked, cb.LastReason);
            Assert.Equal(BrokerState.Online, ca.State);

            // a broken config is ignored (previous one stays in force)
            await File.WriteAllTextAsync(path, "{ not json");
            await Task.Delay(500);
            Assert.Equal(BrokerState.Online, ca.State);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ServerRestart_ClientGoesOffline_ThenRecoversAutomatically()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        var cfg = BrokerTestHost.Allow(a, b);
        using var cert = DevCertificate.Create(TimeSpan.FromDays(1));
        var host = await BrokerTestHost.StartAsync(cfg, cert: cert);
        var port = host.Uri.Port;
        BrokerTestHost? host2 = null;
        try
        {
            await using var ca = await host.ConnectAsync(a);
            await using var cb = await host.ConnectAsync(b);
            var inbox = new Inbox(cb);

            var sw = Stopwatch.StartNew();
            await host.DisposeAsync();
            await Wait.ForStateAsync(ca, s => s is BrokerState.Offline or BrokerState.Connecting, 5000);
            output.WriteLine($"server stop → client offline in {sw.ElapsedMilliseconds} ms");

            // while the broker is down the client neither throws nor goes Rejected
            for (var i = 0; i < 5; i++)
            {
                var r = await ca.SendAsync(b.Id, NewId(), new byte[] { 1 }, TimeSpan.FromSeconds(5), CancellationToken.None);
                Assert.Equal(SendStatus.Offline, r.Status);
                await Task.Delay(200);
            }
            Assert.NotEqual(BrokerState.Rejected, ca.State);

            sw.Restart();
            host2 = await BrokerTestHost.StartAsync(cfg, cert: cert, url: $"https://127.0.0.1:{port}");
            await Wait.ForStateAsync(ca, s => s == BrokerState.Online, 10000);
            await Wait.ForStateAsync(cb, s => s == BrokerState.Online, 10000);
            output.WriteLine($"server restart → both clients online in {sw.ElapsedMilliseconds} ms (ReconnectMax=400ms)");
            Assert.InRange(sw.ElapsedMilliseconds, 0, 5000);

            Assert.Equal(SendStatus.Delivered, (await ca.SendAsync(b.Id, NewId(), new byte[] { 7 }, TimeSpan.FromSeconds(5), CancellationToken.None)).Status);
            Assert.Equal(new byte[] { 7 }, (await inbox.NextAsync()).Payload);
        }
        finally
        {
            await host.DisposeAsync();
            if (host2 is not null) await host2.DisposeAsync();
        }
    }

    [Fact]
    public async Task Logs_ContainNoPayloadTokenSignatureOrNonce()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        using var newcomer = new TestDevice();
        const string enrollToken = "enroll-secret-token-93d1f0";
        var cfg = BrokerTestHost.Allow(a, b);
        cfg.EnrollmentTokens.Add(new EnrollmentTokenEntry { Sha256 = BrokerConfig.HashToken(enrollToken), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) });
        await using var host = await BrokerTestHost.StartAsync(cfg);

        await using var ca = await host.ConnectAsync(a);
        await using var cb = await host.ConnectAsync(b);
        var inbox = new Inbox(cb);
        await using var cn = host.CreateClient(newcomer, enrollmentToken: enrollToken);
        await cn.StartAsync();
        await cn.WaitUntilOnlineAsync(new CancellationTokenSource(5000).Token);

        var payload = "candidate:1 1 udp 2122260223 192.168.77.5 54321 typ host SECRETMARKER"u8.ToArray();
        var rid = NewId();
        await ca.SendAsync(b.Id, rid, payload, TimeSpan.FromSeconds(5), CancellationToken.None);
        await inbox.NextAsync();
        await ca.SendAsync(newcomer.Id, NewId(), payload, TimeSpan.FromSeconds(5), CancellationToken.None);

        byte[] nonce;
        await using (var raw = await RawConnection.OpenAsync(host))
        {
            nonce = raw.Nonce!;
        }
        // admin call with token
        using (var http = host.CreateHttpClient())
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, new Uri("/admin/devices/" + newcomer.Id, UriKind.Relative));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", BrokerTestHost.AdminToken);
            using var _ = await http.SendAsync(req);
            using var bad = new HttpRequestMessage(HttpMethod.Delete, new Uri("/admin/devices/" + newcomer.Id, UriKind.Relative));
            bad.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "guess-token-XYZ");
            using var __ = await http.SendAsync(bad);
        }
        await Task.Delay(300);
        var log = host.Log.All;
        Assert.NotEmpty(host.Log.Lines);
        Assert.Contains("auth ok", log, StringComparison.Ordinal);

        string[] forbidden =
        [
            "SECRETMARKER", "192.168.77.5", Convert.ToBase64String(payload), Convert.ToHexString(payload), Convert.ToHexStringLower(payload),
            enrollToken, BrokerConfig.HashToken(enrollToken), BrokerTestHost.AdminToken, "guess-token-XYZ",
            Convert.ToBase64String(nonce), Convert.ToHexString(nonce), Convert.ToHexStringLower(nonce),
            Convert.ToBase64String(a.Spki), a.Id, b.Id, newcomer.Id, rid,
        ];
        foreach (var sig in a.Signatures.Concat(b.Signatures).Concat(newcomer.Signatures))
        {
            Assert.DoesNotContain(Convert.ToBase64String(sig), log, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexStringLower(sig), log, StringComparison.Ordinal);
        }
        foreach (var f in forbidden)
        {
            var hit = host.Log.Lines.FirstOrDefault(l => l.Contains(f, StringComparison.OrdinalIgnoreCase));
            Assert.True(hit is null, "forbidden text in log line: " + hit);
        }
        output.WriteLine($"{host.Log.Lines.Count} log lines checked; sample:");
        foreach (var l in host.Log.Lines.Take(8)) output.WriteLine("  " + l);
    }
}
