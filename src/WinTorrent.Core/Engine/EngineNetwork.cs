using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.PortForwarding;
using MonoTorrent.Trackers;
using ReusableTasks;
using WinTorrent.Network;

namespace WinTorrent.Core.Engine;

/// <summary>
/// Points every place the BitTorrent engine opens a socket or resolves a name at one <see cref="ITorrentNetwork"/>.
/// If a future engine version gains another such place, it has to be covered here or the VPN guarantee is lost.
/// </summary>
static class EngineNetwork
{
    public static Factories CreateFactories(ITorrentNetwork network)
    {
        NetworkHooks.ResolveHostAsync = (host, family) => network.ResolveAsync(host, family, CancellationToken.None);
        Func<AddressFamily, HttpClient> http = family => network.CreateHttpClient(family);

        Factories.TrackerCreator webTracker = uri => new Tracker(
            new HttpTrackerConnection(uri, http, AddressFamily.InterNetwork),
            new HttpTrackerConnection(uri, http, AddressFamily.InterNetworkV6));

        var factories = Factories.Default
            .WithPeerConnectionCreator("ipv4", uri => new NetworkPeerConnection(uri, network))
            .WithPeerConnectionCreator("ipv6", uri => new NetworkPeerConnection(uri, network))
            .WithPeerConnectionListenerCreator(endPoint => new NetworkPeerListener(endPoint, network))
            .WithUdpListenerCreator(endPoint => new NetworkUdpListener(endPoint, network))
            .WithSocketConnectorCreator(() => new RefusingConnector())
            .WithHttpClientCreator(family => network.CreateHttpClient(family))
            .WithTrackerCreator("http", webTracker)
            .WithTrackerCreator("https", webTracker)
            .WithTrackerCreator("udp", uri => new Tracker(
                new UdpTrackerConnection(uri, AddressFamily.InterNetwork, OpenChannel),
                new UdpTrackerConnection(uri, AddressFamily.InterNetworkV6, OpenChannel)));

        // Both of these talk to the local network by design, which a tunnel must never do.
        return network.IsTunnel
            ? factories.WithLocalPeerDiscoveryCreator(() => new SilentPeerDiscovery()).WithPortForwarderCreator(() => new NoPortForwarder())
            : factories;

        async Task<IUdpTrackerChannel> OpenChannel(string host, int port, AddressFamily family, CancellationToken token)
        {
            var literal = host.Trim('[', ']');
            var addresses = IPAddress.TryParse(literal, out var ip) ? [ip] : await network.ResolveAsync(host, family, token).ConfigureAwait(false);
            var address = addresses.FirstOrDefault(a => a.AddressFamily == family) ?? throw new SocketException((int)SocketError.HostNotFound);
            var any = family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
            return new TrackerChannel(network.BindUdp(new IPEndPoint(any, 0)), new IPEndPoint(address, port));
        }
    }

    sealed class TrackerChannel(IDatagramChannel channel, IPEndPoint tracker) : IUdpTrackerChannel
    {
        public Task SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken token) => channel.SendAsync(datagram, tracker, token).AsTask();

        public async Task<byte[]> ReceiveAsync(CancellationToken token)
        {
            while (true)
            {
                var (datagram, from) = await channel.ReceiveAsync(token).ConfigureAwait(false);
                if (from.Equals(tracker))
                    return datagram;
            }
        }

        public void Dispose() => channel.Dispose();
    }

    /// <summary>Nothing should ask for a raw socket any more. If something does, fail rather than leak.</summary>
    sealed class RefusingConnector : ISocketConnector
    {
        public ReusableTask<Socket> ConnectAsync(Uri uri, CancellationToken token)
            => throw new NetworkBlockedException("Raw sockets are not allowed.");
    }

    sealed class SilentPeerDiscovery : ILocalPeerDiscovery
    {
        public event EventHandler<EventArgs>? StatusChanged { add { } remove { } }
        public event EventHandler<LocalPeerFoundEventArgs>? PeerFound { add { } remove { } }
        public TimeSpan MinimumAnnounceInternal => TimeSpan.FromHours(1);
        public TimeSpan AnnounceInternal => TimeSpan.FromHours(1);
        public ListenerStatus Status => ListenerStatus.NotListening;
        public Task Announce(InfoHash infoHash, IPEndPoint listeningPort) => Task.CompletedTask;
        public void Start() { }
        public void Stop() { }
    }

    sealed class NoPortForwarder : IPortForwarder
    {
        public event EventHandler? MappingsChanged { add { } remove { } }
        public bool Active => false;
        public Mappings Mappings => Mappings.Empty;
        public Task RegisterMappingAsync(Mapping mapping) => Task.CompletedTask;
        public Task UnregisterMappingAsync(Mapping mapping, CancellationToken token) => Task.CompletedTask;
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
        public Task StopAsync(bool removeExistingMappings, CancellationToken token) => Task.CompletedTask;
    }
}

sealed class NetworkPeerConnection : IPeerConnection
{
    readonly ITorrentNetwork? network;
    readonly CancellationTokenSource cancel = new();
    Stream? stream;

    public NetworkPeerConnection(Uri uri, ITorrentNetwork network)
    {
        this.network = network;
        Uri = uri;
        EndPoint = new IPEndPoint(IPAddress.Parse(uri.Host), uri.Port);
        AddressBytes = EndPoint.Address.GetAddressBytes();
    }

    public NetworkPeerConnection(Stream stream, IPEndPoint remote)
    {
        this.stream = stream;
        IsIncoming = true;
        EndPoint = remote;
        AddressBytes = remote.Address.GetAddressBytes();
        Uri = new Uri($"{(remote.AddressFamily == AddressFamily.InterNetwork ? "ipv4" : "ipv6")}://{remote}");
    }

    public ReadOnlyMemory<byte> AddressBytes { get; }
    public bool CanReconnect => !IsIncoming;
    public bool Disposed { get; private set; }
    public IPEndPoint EndPoint { get; }
    public bool IsIncoming { get; }
    public Uri Uri { get; }

    public async ReusableTask<bool> ConnectAsync()
    {
        try
        {
            stream = await network!.ConnectTcpAsync(EndPoint, cancel.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
        if (!Disposed)
            return true;
        stream.Dispose();
        return false;
    }

    Stream Connected => stream ?? throw new InvalidOperationException("Not connected.");

    public async ReusableTask<int> ReceiveAsync(Memory<byte> buffer) => await Connected.ReadAsync(buffer).ConfigureAwait(false);

    public async ReusableTask<int> SendAsync(ReadOnlyMemory<byte> buffer)
    {
        await Connected.WriteAsync(buffer).ConfigureAwait(false);
        return buffer.Length;
    }

    public void Dispose()
    {
        Disposed = true;
        cancel.Cancel();
        stream?.Dispose();
    }
}

sealed class NetworkPeerListener(IPEndPoint endPoint, ITorrentNetwork network) : SocketListener(endPoint), IPeerConnectionListener
{
    public event EventHandler<PeerConnectionEventArgs>? ConnectionReceived;
    public PeerTransport Protocol => PeerTransport.Tcp;

    protected override void Start(CancellationToken token)
    {
        base.Start(token);
        var acceptor = network.ListenTcp(PreferredLocalEndPoint);
        LocalEndPoint = acceptor.LocalEndPoint;
        token.Register(acceptor.Dispose);
        _ = AcceptLoopAsync(acceptor, token);
    }

    async Task AcceptLoopAsync(ITcpAcceptor acceptor, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var (stream, remote) = await acceptor.AcceptAsync(token).ConfigureAwait(false);
                ConnectionReceived?.Invoke(this, new PeerConnectionEventArgs(new NetworkPeerConnection(stream, remote), null));
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>The shared datagram socket for DHT and uTP, on the selected network.</summary>
sealed class NetworkUdpListener(IPEndPoint endPoint, ITorrentNetwork network) : UdpListener(endPoint)
{
    IDatagramChannel? channel;

    protected override void Start(CancellationToken token)
    {
        // Deliberately does not call the base class, which would open an operating system socket.
        var opened = network.BindUdp(PreferredLocalEndPoint);
        channel = opened;
        LocalEndPoint = opened.LocalEndPoint;
        token.Register(() =>
        {
            LocalEndPoint = null;
            channel = null;
            opened.Dispose();
        });
        _ = ReceiveLoopAsync(opened, token);
    }

    async Task ReceiveLoopAsync(IDatagramChannel source, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var (datagram, remote) = await source.ReceiveAsync(token).ConfigureAwait(false);
                ProcessDatagram(datagram, new CompactEndPoint(remote.Address, remote.Port));
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex); // one bad datagram must not stop the DHT
            }
        }
    }

    protected override async ReusableTask SendAsync(ReadOnlyMemory<byte> buffer, CompactEndPoint endpoint, bool dontFragment)
    {
        var target = channel ?? throw new InvalidOperationException("The listener is not running.");
        await target.SendAsync(buffer, new IPEndPoint(new IPAddress(endpoint.Address), endpoint.Port)).ConfigureAwait(false);
    }
}
