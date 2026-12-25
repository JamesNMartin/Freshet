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
public class OpenVpnTests(ITestOutputHelper log)
{
    static readonly IPAddress V4 = IPAddress.Parse("10.64.0.1"), V6 = IPAddress.Parse("fd00::1");

    async Task Transfer(TunnelNetwork network, IPAddress address, int size)
    {
        var length = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(length, size);
        var clock = Stopwatch.StartNew();
        await using (var stream = await network.ConnectTcpAsync(new IPEndPoint(address, 5001), default))
        {
            await stream.WriteAsync(length);
            var data = new byte[size + 32];
            await stream.ReadExactlyAsync(data);
            Assert.Equal(SHA256.HashData(data.AsSpan(0, size)), data[size..]);
        }
        log.WriteLine($"down {size / 1e6 / clock.Elapsed.TotalSeconds:F1} MB/s");
        clock.Restart();
        await using (var stream = await network.ConnectTcpAsync(new IPEndPoint(address, 5002), default))
        {
            var data = RandomNumberGenerator.GetBytes(size);
            await stream.WriteAsync(length);
            await stream.WriteAsync(data);
            var digest = new byte[32];
            await stream.ReadExactlyAsync(digest);
            Assert.Equal(SHA256.HashData(data), digest);
        }
        log.WriteLine($"up {size / 1e6 / clock.Elapsed.TotalSeconds:F1} MB/s");
    }

    public static TheoryData<string, object> Servers => new()
    {
        { "AES-256-GCM", new { } },
        { "ChaCha20 over TCP", new { proto = "tcp", tls = "auth", server = new[] { "data-ciphers CHACHA20-POLY1305" }, client = new[] { "data-ciphers CHACHA20-POLY1305" } } },
        { "CBC with SHA-512 and tls-auth", new { tls = "auth", server = new[] { "auth SHA512", "data-ciphers AES-256-CBC" }, client = new[] { "auth SHA512", "cipher AES-256-CBC" } } },
        { "tls-crypt with a client certificate", new { tls = "crypt", cert = true } },
        { "tls-crypt-v2", new { tls = "crypt-v2" } },
        { "fragments", new { tls = "auth", server = new[] { "fragment 1300", "data-ciphers AES-256-CBC", "auth SHA512" }, client = new[] { "fragment 1300", "mssfix 1200", "cipher AES-256-CBC", "auth SHA512" } } },
        { "small fragments that must be put together", new { server = new[] { "fragment 600", "mssfix 0" }, client = new[] { "fragment 1300" } } },
        { "comp-lzo framing", new { server = new[] { "comp-lzo no" }, client = new[] { "comp-lzo no" } } },
        { "compress stub pushed", new { server = new[] { "compress stub", "push \"compress stub\"" }, client = new[] { "compress" } } },
        { "stub-v2", new { server = new[] { "compress stub-v2", "push \"compress stub-v2\"" }, client = Array.Empty<string>() } },
        { "3% loss", new { loss = 3 } },
    };

    [Theory(Timeout = 180_000, DisableDiscoveryEnumeration = true)]
    [MemberData(nameof(Servers))]
    public async Task Works_with_a_real_server(string name, object options)
    {
        using var peer = await OpenVpnPeer.StartAsync(options);
        try
        {
            using var network = await peer.ConnectAsync();
            Assert.Equal(IPAddress.Parse("10.64.0.2"), network.IPv4);
            Assert.NotNull(network.IPv6);
            Assert.Equal([V4], await network.ResolveAsync("tracker.example", AddressFamily.InterNetwork, default));
            var size = name.Contains("loss") ? 1_000_000 : 20_000_000;
            await Transfer(network, V4, size);
            await Transfer(network, V6, size / 4);

            using var udp = network.BindUdp(new IPEndPoint(IPAddress.Any, 0));
            using var limit = new CancellationTokenSource(20_000);
            for (var i = 0; i < (name.Contains("loss") ? 0 : 20); i++)
            {
                var sent = RandomNumberGenerator.GetBytes(1100);
                await udp.SendAsync(sent, new IPEndPoint(V4, 7), default);
                Assert.Equal(sent, (await udp.ReceiveAsync(limit.Token)).Datagram);
            }
        }
        catch (Exception)
        {
            log.WriteLine($"{name}\n{peer.File[..400]}\n{(await peer.LogAsync())[^6000..]}");
            throw;
        }
    }

    [Theory(Timeout = 120_000)]
    [InlineData("udp", true)]
    [InlineData("udp", false)]
    [InlineData("tcp", true)]
    public async Task Keys_are_renewed_without_a_break(string proto, bool byServer)
    {
        using var peer = await OpenVpnPeer.StartAsync(new { proto, server = new[] { byServer ? "reneg-sec 6 6" : "reneg-sec 0" }, client = new[] { byServer ? "reneg-sec 0" : "reneg-sec 6" } });
        using var network = await peer.ConnectAsync();
        await using var stream = await network.ConnectTcpAsync(new IPEndPoint(V4, 7), default);
        var buffer = new byte[1000];
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(25);)
        {
            await stream.WriteAsync(buffer);
            await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(50);
        }
        Assert.True(network.IsReady);
        Assert.True(network.HandshakeAge < TimeSpan.FromSeconds(12), $"The keys are {network.HandshakeAge} old");
        Assert.InRange((await peer.LogAsync()).Split("Control Channel: TLS").Length - 1, 3, 20);
    }

    [Fact(Timeout = 60_000)]
    public async Task Wrong_password_is_reported_and_blocks()
    {
        using var peer = await OpenVpnPeer.StartAsync(new { tls = "auth" });
        var ex = await Assert.ThrowsAsync<VpnException>(() => peer.ConnectAsync(password: "wrong"));
        Assert.True(ex.IsFinal);
        using var network = await peer.ConnectAsync();
        Assert.True(network.IsReady);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("other", "serverAuth", "", "not issued by the authority")]
    [InlineData("ca", "clientAuth", "", "not meant for a server")]
    [InlineData("ca", "serverAuth", "verify-x509-name CN=vpn2.example", "not the name")]
    [InlineData("ca", "serverAuth", "verify-x509-name vpn2 name-prefix", "not the name")]
    public async Task Impostors_are_refused(string trust, string usage, string rule, string reason)
    {
        using var peer = await OpenVpnPeer.StartAsync(new { trust, usage, client = new[] { rule } });
        var ex = await Assert.ThrowsAsync<VpnException>(() => peer.ConnectAsync());
        Assert.Equal("UNTRUSTED", ex.Code);
        Assert.Contains(reason, ex.Message);
        Assert.DoesNotContain("tester", await peer.LogAsync()); // the user name was never sent
    }

    [Theory(Timeout = 60_000)]
    [InlineData("verify-x509-name CN=vpn1.example")]
    [InlineData("verify-x509-name vpn1.example name")]
    [InlineData("verify-x509-name vpn1 name-prefix")]
    public async Task The_right_name_is_accepted(string rule)
    {
        using var peer = await OpenVpnPeer.StartAsync(new { client = new[] { rule } });
        using var network = await peer.ConnectAsync();
        Assert.True(network.IsReady);
    }

    [Theory(Timeout = 90_000)]
    [InlineData("udp")]
    [InlineData("tcp")]
    public async Task A_server_that_disappears_blocks_everything(string proto)
    {
        var peer = await OpenVpnPeer.StartAsync(new { proto, server = new[] { "keepalive 1 5" } });
        using var network = await peer.ConnectAsync();
        await using var open = await network.ConnectTcpAsync(new IPEndPoint(V4, 7), default);
        Assert.True(network.IsReady);
        peer.Dispose();
        for (var i = 0; network.IsReady && i < 300; i++)
            await Task.Delay(100);
        Assert.False(network.IsReady);
        await Assert.ThrowsAsync<NetworkBlockedException>(() => network.ConnectTcpAsync(new IPEndPoint(IPAddress.Loopback, 80), default));
        await Assert.ThrowsAsync<NetworkBlockedException>(() => network.ResolveAsync("example.com", AddressFamily.InterNetwork, default));
    }
}
