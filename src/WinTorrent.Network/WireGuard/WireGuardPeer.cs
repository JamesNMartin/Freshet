using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace WinTorrent.Network.WireGuard;

public sealed record WireGuardConfig(
    byte[] PrivateKey,
    byte[] PeerPublicKey,
    IPEndPoint Endpoint,
    byte[]? PresharedKey = null,
    int KeepaliveSeconds = 25,
    int LocalPort = 0);

/// <summary>
/// One WireGuard peer over one ordinary UDP socket. Decrypted IP packets go to <see cref="PacketReceived"/> inside this
/// process and nowhere else: no network adapter is created and no system route is touched.
/// </summary>
sealed class WireGuardPeer : ITunnelLink
{
    /// <summary>Bytes a caller must leave free before the IP packet given to <see cref="Send"/>.</summary>
    public const int Headroom = Noise.TransportHeaderSize;
    /// <summary>Bytes a caller must leave free after it, for padding and the authentication tag.</summary>
    public const int Tailroom = 32;

    const long RekeyAfter = 120_000, RejectAfter = 180_000, HandshakeRetry = 5_000, KeepaliveTimeout = 10_000;

    sealed class Session(HandshakeResult keys) : IDisposable
    {
        public readonly uint LocalIndex = keys.LocalIndex;
        public readonly uint RemoteIndex = keys.RemoteIndex;
        public readonly bool Initiator = keys.Initiator;
        public readonly ChaCha20Poly1305 Sender = new(keys.SendKey);
        public readonly ChaCha20Poly1305 Receiver = new(keys.ReceiveKey);
        public readonly ReplayWindow Replay = new();
        public readonly long CreatedAt = Environment.TickCount64;
        public ulong Counter;
        public bool Usable => Environment.TickCount64 - CreatedAt < RejectAfter;

        public void Dispose()
        {
            Sender.Dispose();
            Receiver.Dispose();
        }
    }

    readonly Socket socket;
    readonly WireGuardConfig config;
    readonly TunnelAddresses? addresses;
    readonly Noise noise;
    readonly Lock gate = new();
    readonly CancellationTokenSource stop = new();
    readonly Queue<byte[]> waiting = new();
    Session? current, previous, next;
    long lastInitiationAt = long.MinValue / 2;
    long lastSentAt, dataSentUnansweredAt, dataReceivedUnansweredAt;
    bool disposed;

    public WireGuardPeer(WireGuardConfig config, TunnelAddresses? addresses = null)
    {
        this.config = config;
        this.addresses = addresses;
        noise = new Noise(config.PrivateKey, config.PeerPublicKey, config.PresharedKey);
        socket = new Socket(config.Endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
        {
            ReceiveBufferSize = 8 << 20,
            SendBufferSize = 4 << 20,
        };
        const int sioUdpConnReset = unchecked((int)0x9800000C);
        socket.IOControl(sioUdpConnReset, [0], null);
        if (config.LocalPort != 0)
            socket.Bind(new IPEndPoint(config.Endpoint.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, config.LocalPort));
        socket.Connect(config.Endpoint);
    }

    /// <summary>Receives each decrypted IP packet. The memory is only valid during the call.</summary>
    public PacketHandler? PacketReceived { get; set; }

    public event Action? HandshakeCompleted;

    /// <summary><see cref="Environment.TickCount64"/> of the latest completed handshake, or null if there has been none.</summary>
    public long? LastHandshakeAt { get; private set; }

    public long BytesSent { get; private set; }
    public long BytesReceived { get; private set; }

    /// <summary>True while there are keys the peer will still accept.</summary>
    public bool IsAlive
    {
        get
        {
            lock (gate)
                return !disposed && current is { Usable: true };
        }
    }

    public async Task<TunnelAddresses?> OpenAsync(CancellationToken token)
    {
        var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HandshakeCompleted += () => established.TrySetResult();
        Start();
        await established.Task.WaitAsync(token).ConfigureAwait(false);
        return addresses;
    }

    public void Start()
    {
        _ = Task.Factory.StartNew(ReceiveLoop, TaskCreationOptions.LongRunning);
        _ = TimerLoopAsync();
        lock (gate)
            Initiate();
    }

    /// <summary>Encrypts the IP packet at <paramref name="offset"/> in place and sends it. The buffer is reusable on return.</summary>
    public void Send(byte[] buffer, int offset, int length)
    {
        lock (gate)
        {
            if (disposed)
                return;
            if (current is not { Usable: true } session)
            {
                // Hold a few packets, so that opening a connection does not lose its first segment to the handshake.
                if (waiting.Count >= 64)
                    waiting.Dequeue();
                waiting.Enqueue(buffer.AsSpan(offset, length).ToArray());
                Initiate();
                return;
            }
            Transmit(session, buffer, offset, length);
            if (dataSentUnansweredAt == 0)
                dataSentUnansweredAt = Environment.TickCount64;
            if (session.Initiator && Environment.TickCount64 - session.CreatedAt > RekeyAfter)
                Initiate();
        }
    }

    void Transmit(Session session, byte[] buffer, int offset, int length)
    {
        var padded = (length + 15) & ~15;
        buffer.AsSpan(offset + length, padded - length).Clear();
        var start = offset - Headroom;
        var packet = buffer.AsSpan(start, Headroom + padded + WireGuardCrypto.TagSize);
        BinaryPrimitives.WriteUInt32LittleEndian(packet, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(packet[4..], session.RemoteIndex);
        BinaryPrimitives.WriteUInt64LittleEndian(packet[8..], session.Counter);
        Span<byte> nonce = stackalloc byte[12];
        WireGuardCrypto.WriteNonce(nonce, session.Counter++);
        var body = packet.Slice(Headroom, padded);
        session.Sender.Encrypt(nonce, body, body, packet[(Headroom + padded)..]);
        Raw(packet);
        lastSentAt = Environment.TickCount64;
        dataReceivedUnansweredAt = 0;
    }

    void Raw(ReadOnlySpan<byte> packet)
    {
        try
        {
            socket.Send(packet);
            BytesSent += packet.Length;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Equivalent to loss on the path. The timers retry, and there is deliberately no other route to try.
        }
    }

    void Initiate()
    {
        var now = Environment.TickCount64;
        if (disposed || now - lastInitiationAt < HandshakeRetry)
            return;
        lastInitiationAt = now;
        Raw(noise.CreateInitiation());
    }

    void SendKeepalive(Session session) => Transmit(session, new byte[Headroom + Tailroom], Headroom, 0);

    void ReceiveLoop()
    {
        var buffer = GC.AllocateUninitializedArray<byte>(65536);
        while (!stop.IsCancellationRequested)
        {
            int length;
            try
            {
                length = socket.Receive(buffer);
            }
            catch (SocketException)
            {
                if (stop.IsCancellationRequested)
                    return;
                Thread.Sleep(50);
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                Process(buffer.AsSpan(0, length));
            }
            catch (Exception ex)
            {
                // A malformed inner packet must not be able to stop the tunnel.
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }
    }

    void Process(Span<byte> message)
    {
        if (message.Length < 16)
            return;
        BytesReceived += message.Length;
        var completed = false;
        switch (BinaryPrimitives.ReadUInt32LittleEndian(message))
        {
            case 1:
                lock (gate)
                {
                    if (disposed || noise.ConsumeInitiation(message) is not { } reply)
                        return;
                    next?.Dispose();
                    next = new Session(reply.Keys);
                    Raw(reply.Response);
                }
                break;
            case 2:
                lock (gate)
                {
                    if (disposed || noise.ConsumeResponse(message) is not { } keys)
                        return;
                    Promote(new Session(keys));
                    completed = true;
                }
                break;
            case 3:
                lock (gate)
                    noise.ConsumeCookieReply(message);
                break;
            case 4:
                completed = ProcessTransport(message);
                break;
        }
        if (completed)
            HandshakeCompleted?.Invoke();
    }

    bool ProcessTransport(Span<byte> message)
    {
        if (message.Length < Noise.TransportHeaderSize + WireGuardCrypto.TagSize)
            return false;
        var index = BinaryPrimitives.ReadUInt32LittleEndian(message[4..]);
        var counter = BinaryPrimitives.ReadUInt64LittleEndian(message[8..]);
        Session? session;
        lock (gate)
        {
            session = current?.LocalIndex == index ? current
                : previous?.LocalIndex == index ? previous
                : next?.LocalIndex == index ? next : null;
        }
        if (session is not { Usable: true })
            return false;

        Span<byte> nonce = stackalloc byte[12];
        WireGuardCrypto.WriteNonce(nonce, counter);
        var body = message[Noise.TransportHeaderSize..^WireGuardCrypto.TagSize];
        try
        {
            session.Receiver.Decrypt(nonce, body, message[^WireGuardCrypto.TagSize..], body);
        }
        catch (Exception ex) when (ex is CryptographicException or ObjectDisposedException)
        {
            return false;
        }
        if (!session.Replay.TryAccept(counter))
            return false;

        var completed = false;
        lock (gate)
        {
            if (disposed)
                return false;
            // The peer has proved it holds the keys from a handshake it started, so they may now be used for sending.
            if (ReferenceEquals(session, next))
            {
                next = null;
                Promote(session);
                completed = true;
            }
            dataSentUnansweredAt = 0;
            if (body.Length > 0 && dataReceivedUnansweredAt == 0)
                dataReceivedUnansweredAt = Environment.TickCount64;
        }
        if (body.Length > 0)
            PacketReceived?.Invoke(body);
        return completed;
    }

    void Promote(Session session)
    {
        previous?.Dispose();
        previous = current;
        current = session;
        LastHandshakeAt = Environment.TickCount64;
        if (waiting.Count == 0 && session.Initiator)
            SendKeepalive(session); // confirms the new keys to the peer
        while (waiting.TryDequeue(out var packet))
        {
            var buffer = new byte[Headroom + packet.Length + Tailroom];
            packet.CopyTo(buffer, Headroom);
            Transmit(session, buffer, Headroom, packet.Length);
        }
    }

    async Task TimerLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                lock (gate)
                {
                    if (disposed)
                        return;
                    var now = Environment.TickCount64;
                    if (current is not { Usable: true } session)
                    {
                        Initiate();
                        continue;
                    }
                    if (session.Initiator && now - session.CreatedAt > RekeyAfter)
                        Initiate();
                    // We sent something and heard nothing back for long enough that the peer has probably lost our keys.
                    if (dataSentUnansweredAt != 0 && now - dataSentUnansweredAt > KeepaliveTimeout + HandshakeRetry)
                        Initiate();
                    if (dataReceivedUnansweredAt != 0 && now - dataReceivedUnansweredAt > KeepaliveTimeout)
                        SendKeepalive(session);
                    if (config.KeepaliveSeconds > 0 && now - lastSentAt > config.KeepaliveSeconds * 1000L)
                        SendKeepalive(session);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            stop.Cancel();
            socket.Dispose();
            current?.Dispose();
            previous?.Dispose();
            next?.Dispose();
            waiting.Clear();
        }
    }
}
