using System.Net;
using System.Net.Sockets;
using WinTorrent.Network.Stack;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network;

public sealed record TunnelConfig(WireGuardConfig WireGuard, IPAddress? IPv4, IPAddress? IPv6, IPAddress[] DnsServers, int Mtu = 1380);

/// <summary>
/// Carries torrent traffic through a WireGuard tunnel that exists only inside this process. While the tunnel is down every
/// operation throws <see cref="NetworkBlockedException"/>, and there is no code path from here to an ordinary socket.
/// </summary>
public sealed class TunnelNetwork : ITorrentNetwork, IDisposable
{
    readonly UserspaceStack stack;
    readonly DnsResolver resolver;
    volatile WireGuardPeer? peer;

    public TunnelNetwork(IPAddress? ipv4, IPAddress? ipv6, IPAddress[] dnsServers, int mtu = 1380)
    {
        stack = new UserspaceStack(ipv4, ipv6, mtu, (buffer, offset, length) => peer?.Send(buffer, offset, length));
        resolver = new DnsResolver(this, dnsServers.Where(d => d.AddressFamily == AddressFamily.InterNetwork ? ipv4 is not null : ipv6 is not null).ToArray());
    }

    public string Name => "In-app VPN tunnel";
    public bool IsTunnel => true;
    public bool IsReady => peer is { IsAlive: true };
    public IPAddress? IPv4 => stack.IPv4;
    public IPAddress? IPv6 => stack.IPv6;
    public int ConnectionCount => stack.ConnectionCount;
    public long BytesSent => peer?.BytesSent ?? 0;
    public long BytesReceived => peer?.BytesReceived ?? 0;

    public TimeSpan? HandshakeAge => peer?.LastHandshakeAt is { } at ? TimeSpan.FromMilliseconds(Environment.TickCount64 - at) : null;

    /// <summary>Switches to a relay and waits for its first handshake. Connections through an earlier relay are broken.</summary>
    public async Task ConnectAsync(WireGuardConfig config, TimeSpan timeout, CancellationToken token)
    {
        Disconnect("The VPN relay changed.");
        var next = new WireGuardPeer(config);
        var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        next.HandshakeCompleted += () => established.TrySetResult();
        next.PacketReceived = stack.Receive;
        peer = next;
        try
        {
            next.Start();
            await established.Task.WaitAsync(timeout, token).ConfigureAwait(false);
        }
        catch
        {
            Disconnect("The VPN relay did not answer.");
            throw;
        }
    }

    public void Disconnect(string reason = "The VPN is disconnected.")
    {
        var old = Interlocked.Exchange(ref peer, null);
        if (old is null)
            return;
        stack.AbortConnections(reason);
        old.Dispose();
        resolver.Clear();
    }

    void EnsureReady()
    {
        if (!IsReady)
            throw new NetworkBlockedException("The VPN tunnel is down, so torrent traffic is blocked.");
    }

    public Task<Stream> ConnectTcpAsync(IPEndPoint remote, CancellationToken token)
    {
        EnsureReady();
        return stack.ConnectAsync(remote, token);
    }

    // Listening needs no live tunnel: the socket stays silent until packets can arrive through one.
    public ITcpAcceptor ListenTcp(IPEndPoint local) => stack.Listen(local);

    public IDatagramChannel BindUdp(IPEndPoint local) => stack.Bind(local);

    public Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, CancellationToken token)
    {
        EnsureReady();
        return resolver.ResolveAsync(host, family, token);
    }

    public Task<string> ResolveNameAsync(IPAddress address, CancellationToken token)
    {
        EnsureReady();
        return resolver.ResolveNameAsync(address, token);
    }

    public void Dispose()
    {
        Disconnect();
        stack.Dispose();
    }
}

/// <summary>Refuses everything. Used when the VPN is required but not set up.</summary>
public sealed class BlockedNetwork(string reason) : ITorrentNetwork
{
    public string Name => "Blocked";
    public bool IsTunnel => true;
    public bool IsReady => false;

    public Task<Stream> ConnectTcpAsync(IPEndPoint remote, CancellationToken token) => throw new NetworkBlockedException(reason);
    public ITcpAcceptor ListenTcp(IPEndPoint local) => throw new NetworkBlockedException(reason);
    public IDatagramChannel BindUdp(IPEndPoint local) => throw new NetworkBlockedException(reason);
    public Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, CancellationToken token) => throw new NetworkBlockedException(reason);
}
