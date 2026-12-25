using System.Net;
using System.Net.Sockets;
using WinTorrent.Network.Stack;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network;

/// <summary>
/// Carries torrent traffic through a VPN tunnel that exists only inside this process. While the tunnel is down every
/// operation throws <see cref="NetworkBlockedException"/>, and there is no code path from here to an ordinary socket.
/// </summary>
public sealed class TunnelNetwork : ITorrentNetwork, IDisposable
{
    readonly UserspaceStack stack;
    readonly DnsResolver resolver;
    volatile ITunnelLink? link;
    volatile bool open;

    /// <summary>A tunnel whose addresses are not known until it connects.</summary>
    public TunnelNetwork() : this(null, null, [])
    {
    }

    public TunnelNetwork(IPAddress? ipv4, IPAddress? ipv6, IPAddress[] dnsServers, int mtu = 1380)
    {
        stack = new UserspaceStack(ipv4, ipv6, mtu, (buffer, offset, length) => link?.Send(buffer, offset, length));
        resolver = new DnsResolver(this, Reachable(dnsServers, ipv4, ipv6));
    }

    static IPAddress[] Reachable(IPAddress[] servers, IPAddress? ipv4, IPAddress? ipv6)
        => [.. servers.Where(d => (d.AddressFamily == AddressFamily.InterNetwork ? ipv4 : ipv6) is not null)];

    public string Name => "In-app VPN tunnel";
    public bool IsTunnel => true;
    public bool IsReady => open && link is { IsAlive: true };
    public IPAddress? IPv4 => stack.IPv4;
    public IPAddress? IPv6 => stack.IPv6;
    public int ConnectionCount => stack.ConnectionCount;
    public long BytesSent => link?.BytesSent ?? 0;
    public long BytesReceived => link?.BytesReceived ?? 0;

    public TimeSpan? HandshakeAge => link?.LastHandshakeAt is { } at ? TimeSpan.FromMilliseconds(Environment.TickCount64 - at) : null;

    /// <summary>Connects with a WireGuard configuration and the addresses this tunnel already has.</summary>
    public Task ConnectAsync(WireGuardConfig config, TimeSpan timeout, CancellationToken token) => ConnectAsync(new WireGuardPeer(config), timeout, token);

    /// <summary>Switches to another server and waits until it answers. Connections through an earlier one are broken.</summary>
    internal async Task ConnectAsync(ITunnelLink next, TimeSpan timeout, CancellationToken token)
    {
        Disconnect("The VPN server changed.");
        next.PacketReceived = stack.Receive;
        link = next;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            if (await next.OpenAsync(limit.Token).ConfigureAwait(false) is { } addresses)
            {
                stack.Configure(addresses.IPv4, addresses.IPv6, addresses.Mtu);
                resolver.UseServers(Reachable(addresses.DnsServers, addresses.IPv4, addresses.IPv6));
            }
            token.ThrowIfCancellationRequested();
            open = true;
        }
        catch (Exception ex)
        {
            Disconnect("The VPN server did not answer.");
            if (ex is OperationCanceledException && !token.IsCancellationRequested)
                throw new TimeoutException("The VPN server did not answer.");
            throw;
        }
    }

    public void Disconnect(string reason = "The VPN is disconnected.")
    {
        open = false;
        var old = Interlocked.Exchange(ref link, null);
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
        // Without IPv6 in the tunnel, looking those addresses up would only cost time.
        return resolver.ResolveAsync(host, family == AddressFamily.Unspecified && IPv6 is null ? AddressFamily.InterNetwork : family, token);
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
