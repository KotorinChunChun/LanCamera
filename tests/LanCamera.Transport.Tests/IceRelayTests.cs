using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LanCamera.Transport.Tests;

/// <summary>v0.1.9: phones that hide their address come in through the media port. Loopback only.</summary>
public sealed class IceRelayTests
{
    private static byte[] Ask(string user)
    {
        var name = Encoding.ASCII.GetBytes(user);
        var d = new byte[24 + ((name.Length + 3) & ~3)];
        BinaryPrimitives.WriteUInt16BigEndian(d, 1);
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(2), (ushort)(d.Length - 20));
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(4), 0x2112A442);
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(20), 6);
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(22), (ushort)name.Length);
        name.CopyTo(d, 24);
        return d;
    }

    private static UdpClient Client() => new(new IPEndPoint(IPAddress.Loopback, 0));

    private static async Task<UdpReceiveResult?> Next(UdpClient c, int ms = 2000)
    {
        using var cts = new CancellationTokenSource(ms);
        try { return await c.ReceiveAsync(cts.Token); }
        catch (OperationCanceledException) { return null; }
    }

    [Fact]
    public async Task Passes_on_only_announced_connections_and_both_ways()
    {
        using var media = new MediaSocket(new IPEndPoint(IPAddress.Loopback, 0), loopbackOnly: true);
        using var relay = new IceRelay(media);
        using var browser = Client();
        using var phone = Client();
        using var stranger = Client();
        var at = (IPEndPoint)browser.Client.LocalEndPoint!;
        Assert.True(relay.Add("p1", "abcd", at));
        Assert.False(relay.Add("p2", "abcd", at)); // taken
        Assert.False(relay.Add("p2", "efgh", new IPEndPoint(IPAddress.Parse("192.0.2.1"), 5000))); // not this PC
        Assert.False(relay.Add("p2", "ef:gh", at));

        await stranger.SendAsync(Ask("wxyz:remote"), media.LocalEndPoint);
        await stranger.SendAsync(new byte[] { 22, 1, 2, 3 }, media.LocalEndPoint); // DTLS from nobody
        Assert.Null(await Next(browser, 300));

        await phone.SendAsync(Ask("abcd:remote"), media.LocalEndPoint);
        var first = await Next(browser);
        Assert.Equal(Ask("abcd:remote"), first!.Value.Buffer);
        await phone.SendAsync(new byte[] { 22, 1, 2, 3 }, media.LocalEndPoint);
        Assert.Equal(new byte[] { 22, 1, 2, 3 }, (await Next(browser))!.Value.Buffer);
        await browser.SendAsync(new byte[] { 23, 9 }, first.Value.RemoteEndPoint);
        var back = await Next(phone);
        Assert.Equal(new byte[] { 23, 9 }, back!.Value.Buffer);
        Assert.Equal(media.LocalEndPoint, back.Value.RemoteEndPoint);
        Assert.Equal(1, relay.Paths);

        relay.Remove("p1");
        Assert.Equal(0, relay.Paths);
        await phone.SendAsync(Ask("abcd:remote"), media.LocalEndPoint);
        Assert.Null(await Next(browser, 300));
    }

    [Fact]
    public void Broken_requests_name_nobody()
    {
        var good = Ask("abcd:x");
        Assert.Equal("abcd", IceRelay.UserOf(good));
        for (var n = 0; n < good.Length; n++) Assert.Null(IceRelay.UserOf(good.AsSpan(0, n)));
        var bad = Ask("abcd:x");
        BinaryPrimitives.WriteUInt16BigEndian(bad.AsSpan(22), 500);
        Assert.Null(IceRelay.UserOf(bad));
        Assert.Null(IceRelay.UserOf(Ask("nocolon")));
    }
}
