using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using WinTorrent.Network;
using WinTorrent.Tests.Interop;
using Xunit;



namespace WinTorrent.Tests;

[Collection("Tunnel")]
public class TunnelInteropTests(ITestOutputHelper log)
{
    static readonly IPAddress V4 = IPAddress.Parse("10.64.0.1"), V6 = IPAddress.Parse("fd00::1");

    static byte[] Length(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }

    async Task Download(TunnelNetwork network, IPAddress address, long size, string label)
    {
        await using var stream = await network.ConnectTcpAsync(new IPEndPoint(address, 5001), default);
        await stream.WriteAsync(Length(size));
        var clock = Stopwatch.StartNew();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 17];
        for (var left = size; left > 0;)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)));
            Assert.NotEqual(0, read);
            hash.AppendData(buffer, 0, read);
            left -= read;
        }
        log.WriteLine($"{label}: {size / 1e6 / clock.Elapsed.TotalSeconds:F1} MB/s");
        var expected = new byte[32];
        await stream.ReadExactlyAsync(expected);
        Assert.Equal(expected, hash.GetHashAndReset());
        Assert.Equal(0, await stream.ReadAsync(buffer)); // the FIN is delivered too
    }

    async Task Upload(TunnelNetwork network, IPAddress address, int size, string label)
    {
        await using var stream = await network.ConnectTcpAsync(new IPEndPoint(address, 5002), default);
        var data = RandomNumberGenerator.GetBytes(size);
        var clock = Stopwatch.StartNew();
        await stream.WriteAsync(Length(size));
        await stream.WriteAsync(data);
        var digest = new byte[32];
        await stream.ReadExactlyAsync(digest);
        log.WriteLine($"{label}: {size / 1e6 / clock.Elapsed.TotalSeconds:F1} MB/s");
        Assert.Equal(SHA256.HashData(data), digest);
    }

    [Fact(Timeout = 120_000)]
    public async Task Transfers_match_against_the_linux_kernel()
    {
        using var peer = await KernelPeer.StartAsync();
        using var network = await peer.ConnectAsync();
        await Download(network, V4, 200_000_000, "IPv4 download");
        await Upload(network, V4, 100_000_000, "IPv4 upload");
        await Download(network, V6, 20_000_000, "IPv6 download");
        await Upload(network, V6, 20_000_000, "IPv6 upload");
    }

    [Theory(Timeout = 180_000)]
    [InlineData(1, 10)]
    [InlineData(5, 5)]
    public async Task Transfers_survive_loss_and_delay(double loss, double delay)
    {
        using var peer = await KernelPeer.StartAsync(loss, delay);
        using var network = await peer.ConnectAsync();
        await Download(network, V4, 10_000_000, $"download, {loss}% loss {delay} ms");
        await Upload(network, V4, 10_000_000, $"upload, {loss}% loss {delay} ms");
    }

    [Fact(Timeout = 120_000)]
    public async Task Many_connections_run_at_once()
    {
        using var peer = await KernelPeer.StartAsync(loss: 0.5);
        using var network = await peer.ConnectAsync();
        await Task.WhenAll(Enumerable.Range(0, 150).Select(async i =>
        {
            await using var stream = await network.ConnectTcpAsync(new IPEndPoint(V4, 7), default);
            var data = RandomNumberGenerator.GetBytes(100_000 + i);
            var write = stream.WriteAsync(data).AsTask();
            var reply = new byte[data.Length];
            await stream.ReadExactlyAsync(reply);
            await write;
            Assert.Equal(data, reply);
        }));
        await Task.Delay(1000);
        Assert.InRange(network.ConnectionCount, 0, 150);
    }

    [Fact(Timeout = 60_000)]
    public async Task Udp_dns_and_inbound_tcp_work()
    {
        using var peer = await KernelPeer.StartAsync();
        using var network = await peer.ConnectAsync();

        using var udp = network.BindUdp(new IPEndPoint(IPAddress.Any, 0));
        await udp.SendAsync("ping"u8.ToArray(), new IPEndPoint(V4, 7));
        var (reply, from) = await udp.ReceiveAsync(default);
        Assert.Equal("ping", Encoding.ASCII.GetString(reply));
        Assert.Equal(new IPEndPoint(V4, 7), from);

        Assert.Equal([V4], await network.ResolveAsync("tracker.example", AddressFamily.InterNetwork, default));
        Assert.Equal([V6], await network.ResolveAsync("tracker.example", AddressFamily.InterNetworkV6, default));
        Assert.Equal("peer.example", await network.ResolveNameAsync(V4, default));
        Assert.Equal("", await network.ResolveNameAsync(IPAddress.Parse("192.0.2.1"), default));
        Assert.Equal("", await network.ResolveNameAsync(V6, default));
        await Assert.ThrowsAsync<SocketException>(() => network.ResolveAsync("missing.example", AddressFamily.InterNetwork, default));

        using var listener = network.ListenTcp(new IPEndPoint(IPAddress.Any, 6881));
        await using var control = await network.ConnectTcpAsync(new IPEndPoint(V4, 5003), default);
        await control.WriteAsync(new byte[] { 6881 >> 8, 6881 & 255 });
        var (accepted, _) = await listener.AcceptAsync(default);
        await using (accepted)
        {
            using var reader = new StreamReader(accepted, leaveOpen: true);
            Assert.Equal("hello from the kernel", await reader.ReadToEndAsync());
            await accepted.WriteAsync("ack"u8.ToArray());
        }
        using var result = new StreamReader(control);
        Assert.Equal("ack", await result.ReadToEndAsync());
    }

    [Fact(Timeout = 60_000)]
    public async Task Closed_port_is_refused_and_a_dropped_tunnel_blocks_everything()
    {
        using var peer = await KernelPeer.StartAsync();
        using var network = await peer.ConnectAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => network.ConnectTcpAsync(new IPEndPoint(V4, 9999), default));

        await using var open = await network.ConnectTcpAsync(new IPEndPoint(V4, 7), default);
        var pending = open.ReadAsync(new byte[1]).AsTask();
        network.Disconnect();
        await Assert.ThrowsAsync<IOException>(() => pending);
        Assert.False(network.IsReady);
        await Assert.ThrowsAsync<NetworkBlockedException>(() => network.ConnectTcpAsync(new IPEndPoint(IPAddress.Loopback, 80), default));
        await Assert.ThrowsAsync<NetworkBlockedException>(() => network.ResolveAsync("example.com", AddressFamily.InterNetwork, default));
    }

    [Fact(Timeout = 240_000)]
    public async Task Session_survives_a_rekey()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("WINTORRENT_SLOW_TESTS") == "1", "Takes over two minutes; set WINTORRENT_SLOW_TESTS=1.");
        using var peer = await KernelPeer.StartAsync();
        using var network = await peer.ConnectAsync();
        await using var stream = await network.ConnectTcpAsync(new IPEndPoint(V4, 7), default);
        var clock = Stopwatch.StartNew();
        var buffer = new byte[1000];
        while (clock.Elapsed < TimeSpan.FromSeconds(200))
        {
            await stream.WriteAsync(buffer);
            await stream.ReadExactlyAsync(buffer);
            await Task.Delay(250);
        }
        Assert.True(network.HandshakeAge < TimeSpan.FromSeconds(130), $"No rekey happened; age is {network.HandshakeAge}");
    }
}
