using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network.Stack;

/// <summary>Sends an IP packet found at an offset in a buffer. The callee may overwrite the buffer but must not keep it.</summary>
delegate void PacketSink(byte[] buffer, int offset, int length);

/// <summary>
/// A small host-side TCP/IP stack that lives entirely in this process. It turns IP packets carried by the tunnel into
/// streams and datagrams, so the operating system never sees the inner traffic.
/// </summary>
sealed class UserspaceStack : IDisposable
{
    public const int PacketOffset = WireGuardPeer.Headroom;
    /// <summary>Buffers are this large whatever the current tunnel allows, so they survive a change of tunnel.</summary>
    public const int MaxMtu = 1500;
    const int EphemeralFirst = 32768, EphemeralCount = 28000;

    readonly record struct Flow(int LocalPort, IPEndPoint Remote);

    readonly PacketSink output;
    readonly ConcurrentDictionary<Flow, TcpConnection> connections = new();
    readonly ConcurrentDictionary<(AddressFamily, int), Listener> listeners = new();
    readonly ConcurrentDictionary<(AddressFamily, int), DatagramSocket> datagramSockets = new();
    readonly ConcurrentBag<byte[]> buffers = [];
    readonly CancellationTokenSource stop = new();
    int identification;

    public UserspaceStack(IPAddress? ipv4, IPAddress? ipv6, int mtu, PacketSink output)
    {
        Configure(ipv4, ipv6, mtu);
        this.output = output;
        _ = TickAsync();
    }

    public IPAddress? IPv4 { get; private set; }
    public IPAddress? IPv6 { get; private set; }
    public int Mtu { get; private set; }

    /// <summary>Takes on the addresses of a new tunnel. Listeners and datagram sockets carry on; connections must be broken first.</summary>
    public void Configure(IPAddress? ipv4, IPAddress? ipv6, int mtu) => (IPv4, IPv6, Mtu) = (ipv4, ipv6, Math.Clamp(mtu, 576, MaxMtu));

    public int ConnectionCount => connections.Count;

    IPAddress LocalAddress(AddressFamily family)
        => (family == AddressFamily.InterNetwork ? IPv4 : IPv6) ?? throw new NetworkBlockedException($"The tunnel has no {family} address.");

    // ---- Sockets ----------------------------------------------------------------------------------------------

    public async Task<Stream> ConnectAsync(IPEndPoint remote, CancellationToken token)
    {
        if (remote.Address.IsIPv4MappedToIPv6)
            remote = new IPEndPoint(remote.Address.MapToIPv4(), remote.Port);
        var address = LocalAddress(remote.AddressFamily);
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var port = EphemeralFirst + Random.Shared.Next(EphemeralCount);
            var connection = new TcpConnection(this, new IPEndPoint(address, port), remote);
            if (!connections.TryAdd(new Flow(port, remote), connection))
                continue;
            await connection.ConnectAsync(token).ConfigureAwait(false);
            return new TcpStream(connection);
        }
        throw new SocketException((int)SocketError.AddressAlreadyInUse);
    }

    public ITcpAcceptor Listen(IPEndPoint local)
    {
        return Register(listeners, local, port => new Listener(this, new IPEndPoint(local.Address, port)));
    }

    public IDatagramChannel Bind(IPEndPoint local)
    {
        return Register(datagramSockets, local, port => new DatagramSocket(this, new IPEndPoint(local.Address, port)));
    }

    static T Register<T>(ConcurrentDictionary<(AddressFamily, int), T> table, IPEndPoint local, Func<int, T> create)
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var port = local.Port != 0 ? local.Port : EphemeralFirst + Random.Shared.Next(EphemeralCount);
            var created = create(port);
            if (table.TryAdd((local.AddressFamily, port), created))
                return created;
            if (local.Port != 0)
                break;
        }
        throw new SocketException((int)SocketError.AddressAlreadyInUse);
    }

    public void Remove(TcpConnection connection)
        => connections.TryRemove(new KeyValuePair<Flow, TcpConnection>(new Flow(connection.Local.Port, connection.Remote), connection));

    /// <summary>Breaks every connection, for when the exit address changes and none of them can survive.</summary>
    public void AbortConnections(string reason)
    {
        foreach (var connection in connections.Values)
            connection.Abort(new IOException(reason));
    }

    // ---- Packets ----------------------------------------------------------------------------------------------

    public byte[] Rent() => buffers.TryTake(out var buffer) ? buffer : new byte[PacketOffset + MaxMtu + WireGuardPeer.Tailroom];

    /// <summary>Completes the packet whose transport segment starts just after the IP header in a rented buffer, and sends it.</summary>
    public void Send(byte[] buffer, IPAddress source, IPAddress destination, byte protocol, int segmentLength, int checksumOffset)
    {
        var header = IpPacket.HeaderSize(source.AddressFamily);
        var packet = buffer.AsSpan(PacketOffset, header + segmentLength);
        var segment = packet[header..];
        IpPacket.WriteHeader(packet, source, destination, protocol, segmentLength, (ushort)Interlocked.Increment(ref identification));
        segment.Slice(checksumOffset, 2).Clear();
        var checksum = protocol == IpPacket.Icmp
            ? IpPacket.Fold(IpPacket.Sum(segment))
            : IpPacket.TransportChecksum(source, destination, protocol, segment);
        if (checksum == 0 && protocol == IpPacket.Udp)
            checksum = 0xffff;
        BinaryPrimitives.WriteUInt16BigEndian(segment[checksumOffset..], checksum);
        output(buffer, PacketOffset, packet.Length);
        if (buffers.Count < 256)
            buffers.Add(buffer);
    }

    public void Receive(Span<byte> packet)
    {
        if (!IpPacket.TryParse(packet, out var ip))
            return;
        if (!ip.Destination.Equals(ip.Destination.AddressFamily == AddressFamily.InterNetwork ? IPv4 : IPv6))
            return;
        switch (ip.Protocol)
        {
            case IpPacket.Tcp:
                ReceiveTcp(ip);
                break;
            case IpPacket.Udp:
                ReceiveUdp(ip);
                break;
            case IpPacket.Icmp:
            case IpPacket.IcmpV6:
                ReceiveIcmp(ip);
                break;
        }
    }

    void ReceiveTcp(IpPacket.Parsed ip)
    {
        var segment = ip.Payload;
        if (segment.Length < 20)
            return;
        var header = (segment[12] >> 4) * 4;
        if (header < 20 || header > segment.Length || IpPacket.TransportChecksum(ip.Source, ip.Destination, IpPacket.Tcp, segment) != 0)
            return;

        var remote = new IPEndPoint(ip.Source, BinaryPrimitives.ReadUInt16BigEndian(segment));
        int port = BinaryPrimitives.ReadUInt16BigEndian(segment[2..]);
        var flow = new Flow(port, remote);
        if (connections.TryGetValue(flow, out var connection))
        {
            connection.Receive(segment);
            return;
        }

        var flags = segment[13];
        if ((flags & 0x17) == 0x02 && listeners.TryGetValue((ip.Destination.AddressFamily, port), out var listener) && listener.HasRoom)
        {
            connection = new TcpConnection(this, new IPEndPoint(ip.Destination, port), remote) { Established = listener.Offer };
            if (connections.TryAdd(flow, connection))
                connection.AcceptSyn(segment);
            return;
        }
        if ((flags & 0x04) == 0)
            Refuse(ip.Destination, remote, port, segment, header, flags);
    }

    void Refuse(IPAddress local, IPEndPoint remote, int port, ReadOnlySpan<byte> segment, int header, byte flags)
    {
        var buffer = Rent();
        var reply = buffer.AsSpan(PacketOffset + IpPacket.HeaderSize(local.AddressFamily), 20);
        reply.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(reply, (ushort)port);
        BinaryPrimitives.WriteUInt16BigEndian(reply[2..], (ushort)remote.Port);
        reply[12] = 5 << 4;
        if ((flags & 0x10) != 0)
        {
            segment.Slice(8, 4).CopyTo(reply[4..]);
            reply[13] = 0x04;
        }
        else
        {
            var length = (uint)(segment.Length - header + ((flags & 2) != 0 ? 1 : 0) + ((flags & 1) != 0 ? 1 : 0));
            BinaryPrimitives.WriteUInt32BigEndian(reply[8..], BinaryPrimitives.ReadUInt32BigEndian(segment[4..]) + length);
            reply[13] = 0x14;
        }
        Send(buffer, local, remote.Address, IpPacket.Tcp, 20, 16);
    }

    void ReceiveUdp(IpPacket.Parsed ip)
    {
        var segment = ip.Payload;
        if (segment.Length < 8)
            return;
        int length = BinaryPrimitives.ReadUInt16BigEndian(segment[4..]);
        if (length < 8 || length > segment.Length)
            return;
        segment = segment[..length];
        var unchecksummed = BinaryPrimitives.ReadUInt16BigEndian(segment[6..]) == 0 && ip.Source.AddressFamily == AddressFamily.InterNetwork;
        if (!unchecksummed && IpPacket.TransportChecksum(ip.Source, ip.Destination, IpPacket.Udp, segment) != 0)
            return;
        if (datagramSockets.TryGetValue((ip.Destination.AddressFamily, BinaryPrimitives.ReadUInt16BigEndian(segment[2..])), out var socket))
            socket.Deliver(segment[8..].ToArray(), new IPEndPoint(ip.Source, BinaryPrimitives.ReadUInt16BigEndian(segment)));
    }

    void ReceiveIcmp(IpPacket.Parsed ip)
    {
        var message = ip.Payload;
        if (message.Length < 8)
            return;
        var v4 = ip.Protocol == IpPacket.Icmp;
        var valid = v4 ? IpPacket.Fold(IpPacket.Sum(message)) == 0 : IpPacket.TransportChecksum(ip.Source, ip.Destination, IpPacket.IcmpV6, message) == 0;
        if (!valid)
            return;

        if (message[0] == (v4 ? 8 : 128) && message.Length <= Mtu - IpPacket.HeaderSize(ip.Source.AddressFamily))
        {
            var buffer = Rent();
            var reply = buffer.AsSpan(PacketOffset + IpPacket.HeaderSize(ip.Source.AddressFamily), message.Length);
            message.CopyTo(reply);
            reply[0] = v4 ? (byte)0 : (byte)129;
            Send(buffer, ip.Destination, ip.Source, ip.Protocol, message.Length, 2);
            return;
        }

        var tooBig = v4 ? message[0] == 3 && message[1] == 4 : message[0] == 2;
        if (!tooBig)
            return;
        var mtu = v4 ? BinaryPrimitives.ReadUInt16BigEndian(message[6..]) : (int)Math.Min(65535, BinaryPrimitives.ReadUInt32BigEndian(message[4..]));
        var original = message[8..];
        var header = v4 ? 20 : 40;
        if (original.Length < header + 4 || original[v4 ? 9 : 6] != IpPacket.Tcp)
            return;
        var destination = new IPAddress(original.Slice(v4 ? 16 : 24, v4 ? 4 : 16));
        var flow = new Flow(
            BinaryPrimitives.ReadUInt16BigEndian(original[header..]),
            new IPEndPoint(destination, BinaryPrimitives.ReadUInt16BigEndian(original[(header + 2)..])));
        if (mtu > 0 && connections.TryGetValue(flow, out var connection))
            connection.ReducePathMtu(mtu);
    }

    async Task TickAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                var now = Environment.TickCount64;
                foreach (var (_, connection) in connections)
                    connection.Tick(now);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        AbortConnections("The tunnel was closed.");
        foreach (var listener in listeners.Values)
            listener.Dispose();
        foreach (var socket in datagramSockets.Values)
            socket.Dispose();
    }

    sealed class Listener(UserspaceStack stack, IPEndPoint local) : ITcpAcceptor
    {
        readonly Channel<TcpConnection> ready = Channel.CreateBounded<TcpConnection>(128);

        public IPEndPoint LocalEndPoint { get; } = local;
        public bool HasRoom => ready.Reader.Count < 128;

        public void Offer(TcpConnection connection)
        {
            if (!ready.Writer.TryWrite(connection))
                connection.Abort(new IOException("Too many pending connections."));
        }

        public async Task<(Stream, IPEndPoint)> AcceptAsync(CancellationToken token)
        {
            try
            {
                var connection = await ready.Reader.ReadAsync(token).ConfigureAwait(false);
                return (new TcpStream(connection), connection.Remote);
            }
            catch (ChannelClosedException)
            {
                throw new ObjectDisposedException(nameof(ITcpAcceptor));
            }
        }

        public void Dispose()
        {
            stack.listeners.TryRemove((LocalEndPoint.AddressFamily, LocalEndPoint.Port), out _);
            ready.Writer.TryComplete();
            while (ready.Reader.TryRead(out var connection))
                connection.Close();
        }
    }

    sealed class DatagramSocket(UserspaceStack stack, IPEndPoint local) : IDatagramChannel
    {
        readonly Channel<(byte[], IPEndPoint)> incoming = Channel.CreateBounded<(byte[], IPEndPoint)>(
            new BoundedChannelOptions(4096) { FullMode = BoundedChannelFullMode.DropWrite });

        public IPEndPoint LocalEndPoint { get; } = local;

        public void Deliver(byte[] datagram, IPEndPoint remote) => incoming.Writer.TryWrite((datagram, remote));

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken token)
        {
            var source = stack.LocalAddress(remote.AddressFamily);
            var header = IpPacket.HeaderSize(remote.AddressFamily);
            if (header + 8 + datagram.Length > stack.Mtu)
                return ValueTask.FromException(new SocketException((int)SocketError.MessageSize));
            var buffer = stack.Rent();
            var segment = buffer.AsSpan(PacketOffset + header);
            BinaryPrimitives.WriteUInt16BigEndian(segment, (ushort)LocalEndPoint.Port);
            BinaryPrimitives.WriteUInt16BigEndian(segment[2..], (ushort)remote.Port);
            BinaryPrimitives.WriteUInt16BigEndian(segment[4..], (ushort)(8 + datagram.Length));
            datagram.Span.CopyTo(segment[8..]);
            stack.Send(buffer, source, remote.Address, IpPacket.Udp, 8 + datagram.Length, 6);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<(byte[], IPEndPoint)> ReceiveAsync(CancellationToken token)
        {
            try
            {
                return await incoming.Reader.ReadAsync(token).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                throw new ObjectDisposedException(nameof(IDatagramChannel));
            }
        }

        public void Dispose()
        {
            stack.datagramSockets.TryRemove((LocalEndPoint.AddressFamily, LocalEndPoint.Port), out _);
            incoming.Writer.TryComplete();
        }
    }
}
