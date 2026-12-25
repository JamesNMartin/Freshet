using System.Net;
using System.Net.Sockets;

namespace WinTorrent.Network;

/// <summary>Uses ordinary operating system sockets, optionally pinned to one local address.</summary>
public sealed class DirectNetwork(IPAddress? bindAddress = null) : ITorrentNetwork
{
    public string Name => bindAddress is null ? "Direct connection" : $"Direct connection ({bindAddress})";
    public bool IsTunnel => false;
    public bool IsReady => true;

    IPEndPoint Local(IPEndPoint wanted)
        => bindAddress is not null && bindAddress.AddressFamily == wanted.AddressFamily ? new IPEndPoint(bindAddress, wanted.Port) : wanted;

    public async Task<Stream> ConnectTcpAsync(IPEndPoint remote, CancellationToken token)
    {
        if (bindAddress is not null && bindAddress.AddressFamily != remote.AddressFamily)
            throw new NetworkBlockedException("The selected local address cannot reach this address family.");
        var socket = new Socket(remote.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (bindAddress is not null)
                socket.Bind(new IPEndPoint(bindAddress, 0));
            await socket.ConnectAsync(remote, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public ITcpAcceptor ListenTcp(IPEndPoint local) => new Acceptor(Local(local));

    public IDatagramChannel BindUdp(IPEndPoint local) => new Datagrams(Local(local));

    public Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, CancellationToken token)
        => Dns.GetHostAddressesAsync(host, family, token);

    public async Task<string> ResolveNameAsync(IPAddress address, CancellationToken token)
    {
        try
        {
            var name = (await Dns.GetHostEntryAsync(address).WaitAsync(token).ConfigureAwait(false)).HostName;
            return IPAddress.TryParse(name, out _) ? "" : name;
        }
        catch (SocketException)
        {
            return "";
        }
    }

    sealed class Acceptor : ITcpAcceptor
    {
        readonly Socket socket;

        public Acceptor(IPEndPoint local)
        {
            socket = new Socket(local.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.Bind(local);
                socket.Listen(64);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        }

        public IPEndPoint LocalEndPoint { get; }

        public async Task<(Stream, IPEndPoint)> AcceptAsync(CancellationToken token)
        {
            var peer = await socket.AcceptAsync(token).ConfigureAwait(false);
            peer.NoDelay = true;
            return (new NetworkStream(peer, ownsSocket: true), (IPEndPoint)peer.RemoteEndPoint!);
        }

        public void Dispose() => socket.Dispose();
    }

    sealed class Datagrams : IDatagramChannel
    {
        const int SioUdpConnReset = unchecked((int)0x9800000C);
        readonly Socket socket;
        readonly byte[] buffer = new byte[65536];

        public Datagrams(IPEndPoint local)
        {
            socket = new Socket(local.AddressFamily, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 1 << 20 };
            try
            {
                socket.IOControl(SioUdpConnReset, [0], null);
                socket.Bind(local);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
            LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        }

        public IPEndPoint LocalEndPoint { get; }

        public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken token)
            => await socket.SendToAsync(datagram, SocketFlags.None, remote, token).ConfigureAwait(false);

        public async ValueTask<(byte[], IPEndPoint)> ReceiveAsync(CancellationToken token)
        {
            var any = new IPEndPoint(LocalEndPoint.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
            var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, token).ConfigureAwait(false);
            return (buffer.AsSpan(0, result.ReceivedBytes).ToArray(), (IPEndPoint)result.RemoteEndPoint);
        }

        public void Dispose() => socket.Dispose();
    }
}
