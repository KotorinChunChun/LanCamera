using System.Net;
using System.Net.Sockets;
using LanCamera.Runtime.Net;
using LanCamera.Transport;

namespace LanCamera.Runtime.Tests;

/// <summary>A busy fixed port must become a Japanese message naming the port, not an unhandled SocketException.</summary>
public class PortConflictTests
{
    [Fact]
    public void Busy_udp_media_port_is_classified_as_bind_failure()
    {
        using var holder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var ep = (IPEndPoint)holder.Client.LocalEndPoint!;
        var ex = Assert.Throws<SocketException>(() => new MediaSocket(new IPEndPoint(IPAddress.Loopback, ep.Port), true).Dispose());
        Assert.True(PortUnavailableException.IsBindFailure(ex));

        var wrapped = new PortUnavailableException("UDP", ep.Port, "映像通信", ex);
        Assert.Equal(ep.Port, wrapped.Port);
        Assert.Contains($"UDP {ep.Port} 番ポート", wrapped.Message, StringComparison.Ordinal);
        Assert.Contains("使用中", wrapped.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<InvalidOperationException>(wrapped);
    }

    [Fact]
    public void Busy_tcp_control_port_is_classified_as_bind_failure()
    {
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Server.ExclusiveAddressUse = true;
        holder.Start();
        try
        {
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;
            var second = new TcpListener(IPAddress.Loopback, port);
            second.Server.ExclusiveAddressUse = true;
            var ex = Assert.Throws<SocketException>(() => second.Start());
            second.Dispose();
            Assert.True(PortUnavailableException.IsBindFailure(ex));
        }
        finally { holder.Dispose(); }
    }

    [Fact]
    public void Bind_failure_is_found_inside_kestrel_style_wrapping()
    {
        var se = new SocketException((int)SocketError.AddressAlreadyInUse);
        var wrapped = new IOException("Failed to bind", new InvalidOperationException("Address in use", se));
        Assert.Same(se, PortUnavailableException.FindBindFailure(wrapped));
        Assert.Null(PortUnavailableException.FindBindFailure(new IOException("other", new SocketException((int)SocketError.ConnectionReset))));
        Assert.Null(PortUnavailableException.FindBindFailure(null));
    }

    [Fact]
    public void Reserved_port_message_differs_from_in_use()
    {
        var inUse = PortUnavailableException.Describe("TCP", 47602, "スマホ操作ページ", SocketError.AddressAlreadyInUse);
        var denied = PortUnavailableException.Describe("TCP", 47602, "スマホ操作ページ", SocketError.AccessDenied);
        Assert.Contains("スマホ操作ページの TCP 47602 番ポート", inUse, StringComparison.Ordinal);
        Assert.Contains("予約", denied, StringComparison.Ordinal);
        Assert.NotEqual(inUse, denied);
    }
}
