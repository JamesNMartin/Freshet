using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace WinTorrent.Network.Stack;

enum TcpState { SynSent, SynReceived, Established, FinWait1, FinWait2, CloseWait, Closing, LastAck, TimeWait, Closed }

/// <summary>
/// One TCP connection (RFC 9293) with window scaling (RFC 7323), selective acknowledgement (RFC 2018 and 6675)
/// and CUBIC congestion control (RFC 9438).
/// </summary>
sealed class TcpConnection
{
    const byte Fin = 1, Syn = 2, Rst = 4, Psh = 8, Ack = 16;
    const int SendCapacity = 1 << 20, ReceiveCapacity = 4 << 20, WindowShift = 7;
    const long MinRto = 200, MaxRto = 60_000, SynTimeout = 20_000, LingerTimeout = 15_000, DelayedAck = 25;
    const int MaxRetries = 10;

    sealed class Segment
    {
        public uint Sequence;
        public int Length;
        public bool Fin;
        public bool Sacked, Lost, Retransmitted;
        public long SentAt;
        public uint End => Sequence + (uint)Length + (Fin ? 1u : 0u);
    }

    readonly UserspaceStack stack;
    readonly Lock gate = new();
    readonly ByteRing sendBuffer = new(SendCapacity);
    readonly ByteRing receiveBuffer = new(ReceiveCapacity);
    readonly LinkedList<Segment> inFlight = new();
    readonly List<(uint Start, byte[] Data)> outOfOrder = [];
    readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource? readable, writable;

    // Sending
    readonly uint initialSend;
    uint sendUnacked, sendNext;
    long sendWindow;
    int sendShift;
    int segmentSize;
    bool sackAllowed, closeRequested, finSent;
    double congestionWindow, slowStartThreshold = double.MaxValue;
    double cubicMax, cubicOrigin;
    long cubicEpoch;
    bool recovering;
    uint recoveryPoint;
    int duplicateAcks;

    // Receiving
    uint receiveNext, advertisedEdge, lastOutOfOrderStart;
    int outOfOrderBytes, unackedSegments;
    long ackDueAt;
    bool finReceived;
    uint finSequence;
    bool finKnown;

    // Timers, as Environment.TickCount64 values. Zero means not armed.
    long retransmitAt, probeAt, stateDeadline;
    double smoothedRtt, rttVariance;
    long rto = 1000;
    int retries, probes;
    Exception? failure;

    public TcpConnection(UserspaceStack stack, IPEndPoint local, IPEndPoint remote)
    {
        this.stack = stack;
        Local = local;
        Remote = remote;
        initialSend = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        sendUnacked = initialSend;
        sendNext = initialSend + 1;
        segmentSize = MaxSegment;
        stateDeadline = Environment.TickCount64 + SynTimeout;
    }

    public IPEndPoint Local { get; }
    public IPEndPoint Remote { get; }
    public TcpState State { get; private set; }

    /// <summary>Called once when a connection accepted from a listener finishes its handshake.</summary>
    public Action<TcpConnection>? Established { get; set; }

    int MaxSegment => stack.Mtu - IpPacket.HeaderSize(Local.AddressFamily) - 20;

    static bool Before(uint a, uint b) => (int)(a - b) < 0;
    static bool AtOrBefore(uint a, uint b) => (int)(a - b) <= 0;

    // ---- Application side -------------------------------------------------------------------------------------

    public async Task ConnectAsync(CancellationToken token)
    {
        lock (gate)
        {
            State = TcpState.SynSent;
            SendSyn();
            retransmitAt = Environment.TickCount64 + rto;
        }
        await using var registration = token.Register(() => Abort(new OperationCanceledException(token)));
        await connected.Task.ConfigureAwait(false);
    }

    public void AcceptSyn(ReadOnlySpan<byte> segment)
    {
        lock (gate)
        {
            State = TcpState.SynReceived;
            receiveNext = BinaryPrimitives.ReadUInt32BigEndian(segment[4..]) + 1;
            ReadSynOptions(segment);
            sendWindow = BinaryPrimitives.ReadUInt16BigEndian(segment[14..]);
            SendSyn();
            retransmitAt = Environment.TickCount64 + rto;
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                if (receiveBuffer.Count > 0)
                {
                    var count = receiveBuffer.Read(destination.Span);
                    // Reopen a window that had closed enough to matter, without announcing every small read.
                    var gain = (int)(receiveNext + (uint)ReceiveWindow() - advertisedEdge);
                    if (gain >= ReceiveCapacity / 4 && State < TcpState.Closed)
                        SendAck();
                    return count;
                }
                if (finReceived || destination.IsEmpty)
                    return 0;
                if (failure is not null || State == TcpState.Closed)
                    throw Broken();
                readable ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = readable.Task;
            }
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken token)
    {
        while (!source.IsEmpty)
        {
            Task? wait = null;
            lock (gate)
            {
                if (failure is not null || State is not (TcpState.Established or TcpState.CloseWait) || closeRequested)
                    throw Broken();
                var count = Math.Min(source.Length, sendBuffer.Free);
                if (count > 0)
                {
                    sendBuffer.Write(source.Span[..count]);
                    source = source[count..];
                    Transmit();
                }
                else
                {
                    writable ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = writable.Task;
                }
            }
            if (wait is not null)
                await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>Closes the connection. Data already written is still delivered; unread data turns the close into a reset.</summary>
    public void Close()
    {
        lock (gate)
        {
            if (closeRequested || State == TcpState.Closed)
                return;
            closeRequested = true;
            if (State is TcpState.SynSent or TcpState.SynReceived || receiveBuffer.Count > 0)
            {
                if (State != TcpState.SynSent)
                    SendControl(Rst | Ack, sendNext);
                Finish(new IOException("The connection was closed."));
                return;
            }
            stateDeadline = Environment.TickCount64 + LingerTimeout;
            State = State == TcpState.CloseWait ? TcpState.LastAck : TcpState.FinWait1;
            Transmit();
        }
    }

    public void Abort(Exception reason)
    {
        lock (gate)
        {
            if (State == TcpState.Closed)
                return;
            if (State != TcpState.SynSent)
                SendControl(Rst | Ack, sendNext);
            Finish(reason);
        }
    }

    IOException Broken() => new(failure?.Message ?? "The connection is closed.", failure);

    void Finish(Exception? reason)
    {
        if (State == TcpState.Closed)
            return;
        State = TcpState.Closed;
        failure = reason;
        inFlight.Clear();
        outOfOrder.Clear();
        stack.Remove(this);
        connected.TrySetException(reason ?? new IOException("The connection was closed."));
        _ = connected.Task.Exception; // observed here in case nobody awaits it
        Wake(ref readable);
        Wake(ref writable);
    }

    static void Wake(ref TaskCompletionSource? waiter)
    {
        waiter?.TrySetResult();
        waiter = null;
    }

    // ---- Incoming segments ------------------------------------------------------------------------------------

    public void Receive(ReadOnlySpan<byte> segment)
    {
        lock (gate)
        {
            if (State == TcpState.Closed)
                return;
            var sequence = BinaryPrimitives.ReadUInt32BigEndian(segment[4..]);
            var acknowledged = BinaryPrimitives.ReadUInt32BigEndian(segment[8..]);
            var flags = segment[13];
            var window = BinaryPrimitives.ReadUInt16BigEndian(segment[14..]);
            var payload = segment[((segment[12] >> 4) * 4)..];

            if (State == TcpState.SynSent)
            {
                ReceiveInSynSent(segment, sequence, acknowledged, flags, window);
                return;
            }

            var length = (uint)payload.Length + ((flags & Fin) != 0 ? 1u : 0u);
            if (!Acceptable(sequence, length))
            {
                if ((flags & Rst) == 0)
                    SendAck();
                return;
            }
            if ((flags & Rst) != 0)
            {
                // Only an exact match resets us; anything else in the window is challenged (RFC 5961).
                if (sequence == receiveNext)
                    Finish(new SocketException((int)(State == TcpState.SynReceived ? SocketError.ConnectionRefused : SocketError.ConnectionReset)));
                else
                    SendAck();
                return;
            }
            if ((flags & Syn) != 0)
            {
                if (State == TcpState.SynReceived)
                    SendSyn(); // our reply was lost
                else
                    SendAck();
                return;
            }
            if ((flags & Ack) == 0)
                return;

            if (State == TcpState.SynReceived)
            {
                if (acknowledged != sendNext)
                {
                    SendControl(Rst, acknowledged);
                    return;
                }
                sendUnacked = acknowledged;
                sendWindow = (long)window << sendShift;
                BecomeEstablished();
                Established?.Invoke(this);
            }

            if (!ProcessAck(segment, acknowledged, (long)window << sendShift, payload.IsEmpty && (flags & Fin) == 0))
                return;
            if (!payload.IsEmpty || (flags & Fin) != 0)
                ProcessData(sequence, payload, (flags & Fin) != 0);
            if (State != TcpState.Closed)
                Transmit();
        }
    }

    void ReceiveInSynSent(ReadOnlySpan<byte> segment, uint sequence, uint acknowledged, byte flags, ushort window)
    {
        if ((flags & Ack) == 0)
            return;
        if (acknowledged != sendNext)
        {
            if ((flags & Rst) == 0)
                SendControl(Rst, acknowledged);
            return;
        }
        if ((flags & Rst) != 0)
        {
            Finish(new SocketException((int)SocketError.ConnectionRefused));
            return;
        }
        if ((flags & Syn) == 0)
            return;
        receiveNext = sequence + 1;
        ReadSynOptions(segment);
        sendUnacked = acknowledged;
        sendWindow = window; // the window in a SYN is never scaled
        if (retries == 0)
            SampleRtt(Environment.TickCount64 - (stateDeadline - SynTimeout));
        BecomeEstablished();
        SendAck();
    }

    void BecomeEstablished()
    {
        State = TcpState.Established;
        retransmitAt = stateDeadline = 0;
        retries = 0;
        congestionWindow = 10 * segmentSize;
        connected.TrySetResult();
    }

    void ReadSynOptions(ReadOnlySpan<byte> segment)
    {
        var options = segment[20..((segment[12] >> 4) * 4)];
        var peerSegment = 536;
        var scaled = false;
        while (!options.IsEmpty && options[0] != 0)
        {
            if (options[0] == 1)
            {
                options = options[1..];
                continue;
            }
            if (options.Length < 2 || options[1] < 2 || options[1] > options.Length)
                break;
            switch (options[0])
            {
                case 2 when options[1] == 4:
                    peerSegment = Math.Max(88, (int)BinaryPrimitives.ReadUInt16BigEndian(options[2..]));
                    break;
                case 3 when options[1] == 3:
                    sendShift = Math.Min((int)options[2], 14);
                    scaled = true;
                    break;
                case 4:
                    sackAllowed = true;
                    break;
            }
            options = options[options[1]..];
        }
        peerScales = scaled;
        segmentSize = Math.Min(peerSegment, MaxSegment);
    }

    bool peerScales = true;

    bool Acceptable(uint sequence, uint length)
    {
        var window = (uint)Math.Max(ReceiveWindow(), (int)(advertisedEdge - receiveNext));
        if (length == 0)
            return sequence == receiveNext || (!Before(sequence, receiveNext) && Before(sequence, receiveNext + window));
        return Before(receiveNext, sequence + length) && Before(sequence, receiveNext + Math.Max(window, 1));
    }

    bool ProcessAck(ReadOnlySpan<byte> segment, uint acknowledged, long window, bool pure)
    {
        if (Before(sendNext, acknowledged))
        {
            SendAck();
            return false;
        }
        var sackedNew = sackAllowed && ReadSackBlocks(segment);
        if (Before(sendUnacked, acknowledged))
        {
            AcknowledgeUpTo(acknowledged);
            duplicateAcks = 0;
        }
        else if (acknowledged == sendUnacked && pure && inFlight.Count > 0 && window == sendWindow)
        {
            duplicateAcks++;
        }
        if (!Before(acknowledged, sendUnacked))
        {
            sendWindow = window;
            if (window > 0)
            {
                probeAt = 0;
                probes = 0;
            }
        }
        if (inFlight.Count > 0 && (sackedNew || duplicateAcks >= 3))
            DetectLoss();

        if (finSent && sendUnacked == sendNext)
        {
            switch (State)
            {
                case TcpState.FinWait1:
                    State = TcpState.FinWait2;
                    break;
                case TcpState.Closing:
                    EnterTimeWait();
                    break;
                case TcpState.LastAck:
                    Finish(null);
                    return false;
            }
        }
        return true;
    }

    void AcknowledgeUpTo(uint acknowledged)
    {
        var now = Environment.TickCount64;
        var advanced = acknowledged - sendUnacked;
        sendUnacked = acknowledged;
        retries = 0;
        while (inFlight.First is { } node && Before(node.Value.Sequence, acknowledged))
        {
            var sent = node.Value;
            if (Before(acknowledged, sent.End))
            {
                // Only part of it arrived, which happens when the peer or the path re-segments.
                var part = (int)(acknowledged - sent.Sequence);
                sendBuffer.Discard(part);
                sent.Sequence = acknowledged;
                sent.Length -= part;
                break;
            }
            // Karn's algorithm: a retransmitted segment gives an ambiguous measurement.
            if (!sent.Retransmitted && !sent.Sacked)
                SampleRtt(now - sent.SentAt);
            sendBuffer.Discard(sent.Length);
            inFlight.RemoveFirst();
        }

        if (recovering)
        {
            if (!Before(acknowledged, recoveryPoint))
            {
                recovering = false;
                congestionWindow = Math.Max(slowStartThreshold, 2 * segmentSize);
            }
            else if (!sackAllowed && inFlight.First is { } first)
            {
                first.Value.Lost = true; // NewReno: a partial ACK exposes the next hole
            }
        }
        else
        {
            GrowWindow(advanced, now);
        }
        retransmitAt = inFlight.Count > 0 ? now + rto : 0;
        if (sendBuffer.Free >= SendCapacity / 4)
            Wake(ref writable);
    }

    void GrowWindow(uint acknowledged, long now)
    {
        if (congestionWindow > SendCapacity * 2)
            return;
        if (congestionWindow < slowStartThreshold)
        {
            congestionWindow += acknowledged;
            return;
        }
        if (cubicEpoch == 0)
        {
            cubicEpoch = now;
            cubicOrigin = Math.Max(cubicMax, congestionWindow);
        }
        const double c = 0.4, beta = 0.7;
        var mss = (double)segmentSize;
        var t = (now - cubicEpoch + smoothedRtt) / 1000;
        var k = Math.Cbrt(Math.Max(0, cubicOrigin - congestionWindowAtEpoch) / mss / c);
        var target = (c * Math.Pow(t - k, 3) + cubicOrigin / mss) * mss;
        var reno = congestionWindowAtEpoch + 3 * (1 - beta) / (1 + beta) * t * 1000 / Math.Max(smoothedRtt, 1) * mss;
        target = Math.Clamp(Math.Max(target, reno), congestionWindow, congestionWindow * 1.5);
        congestionWindow += (target - congestionWindow) * acknowledged / congestionWindow;
    }

    double congestionWindowAtEpoch;

    void ReduceWindow()
    {
        cubicMax = congestionWindow;
        slowStartThreshold = Math.Max(congestionWindow * 0.7, 2 * segmentSize);
        congestionWindow = slowStartThreshold;
        congestionWindowAtEpoch = congestionWindow;
        cubicEpoch = 0;
    }

    bool ReadSackBlocks(ReadOnlySpan<byte> segment)
    {
        var options = segment[20..((segment[12] >> 4) * 4)];
        var changed = false;
        while (!options.IsEmpty && options[0] != 0)
        {
            if (options[0] == 1)
            {
                options = options[1..];
                continue;
            }
            if (options.Length < 2 || options[1] < 2 || options[1] > options.Length)
                break;
            if (options[0] == 5)
            {
                for (var at = 2; at + 8 <= options[1]; at += 8)
                {
                    var start = BinaryPrimitives.ReadUInt32BigEndian(options[at..]);
                    var end = BinaryPrimitives.ReadUInt32BigEndian(options[(at + 4)..]);
                    if (!Before(start, end) || Before(start, sendUnacked) || Before(sendNext, end))
                        continue;
                    foreach (var sent in inFlight)
                    {
                        if (!Before(sent.Sequence, end))
                            break;
                        if (!sent.Sacked && AtOrBefore(start, sent.Sequence) && AtOrBefore(sent.End, end))
                        {
                            sent.Sacked = changed = true;
                            sent.Lost = false;
                        }
                    }
                }
            }
            options = options[options[1]..];
        }
        return changed;
    }

    void DetectLoss()
    {
        var found = false;
        if (sackAllowed)
        {
            var sackedAbove = 0;
            long newestSacked = 0;
            for (var node = inFlight.Last; node is not null; node = node.Previous)
            {
                var sent = node.Value;
                if (sent.Sacked)
                {
                    sackedAbove++;
                    newestSacked = Math.Max(newestSacked, sent.SentAt);
                }
                else if (!sent.Lost && sackedAbove >= 3)
                {
                    // A retransmission counts as lost again only once something sent well after it has arrived.
                    if (!sent.Retransmitted || newestSacked > sent.SentAt + smoothedRtt / 4 + 1)
                        sent.Lost = found = true;
                }
            }
        }
        else if (!recovering && inFlight.First is { } first)
        {
            first.Value.Lost = found = true;
        }
        if (found && !recovering)
        {
            recovering = true;
            recoveryPoint = sendNext;
            ReduceWindow();
        }
    }

    void ProcessData(uint sequence, ReadOnlySpan<byte> payload, bool fin)
    {
        if (fin && !finKnown)
        {
            finKnown = true;
            finSequence = sequence + (uint)payload.Length;
        }
        if (closeRequested && !payload.IsEmpty)
        {
            // Nobody will ever read this, and the peer should find that out.
            SendControl(Rst | Ack, sendNext);
            Finish(new IOException("The connection was closed."));
            return;
        }
        if (Before(sequence, receiveNext))
        {
            var skip = (int)Math.Min(receiveNext - sequence, (uint)payload.Length);
            payload = payload[skip..];
            sequence = receiveNext;
        }

        if (sequence == receiveNext)
        {
            Accept(payload);
            var filledGap = outOfOrder.Count > 0;
            DrainOutOfOrder();
            if (finKnown && !finReceived && receiveNext == finSequence)
            {
                ReceiveFin();
                return;
            }
            if (filledGap || ++unackedSegments >= 2)
                SendAck();
            else if (ackDueAt == 0)
                ackDueAt = Environment.TickCount64 + DelayedAck;
        }
        else
        {
            if (!payload.IsEmpty)
                Store(sequence, payload);
            SendAck(); // an immediate duplicate is what triggers the sender's fast recovery
        }
    }

    void Accept(ReadOnlySpan<byte> payload)
    {
        var count = Math.Min(payload.Length, receiveBuffer.Free);
        if (count == 0)
            return;
        receiveBuffer.Write(payload[..count]);
        receiveNext += (uint)count;
        Wake(ref readable);
    }

    void Store(uint sequence, ReadOnlySpan<byte> payload)
    {
        if (outOfOrderBytes + payload.Length > ReceiveCapacity)
            return;
        var index = outOfOrder.Count;
        while (index > 0 && Before(sequence, outOfOrder[index - 1].Start))
            index--;
        if (index > 0)
        {
            var before = outOfOrder[index - 1];
            var end = before.Start + (uint)before.Data.Length;
            if (AtOrBefore(sequence + (uint)payload.Length, end))
                return; // already have it
            if (Before(sequence, end))
            {
                payload = payload[(int)(end - sequence)..];
                sequence = end;
            }
        }
        outOfOrder.Insert(index, (sequence, payload.ToArray()));
        outOfOrderBytes += payload.Length;
        lastOutOfOrderStart = sequence;
    }

    void DrainOutOfOrder()
    {
        var used = 0;
        foreach (var (start, data) in outOfOrder)
        {
            if (Before(receiveNext, start))
                break;
            var skip = receiveNext - start;
            if (skip < data.Length)
            {
                if (receiveBuffer.Free < data.Length - (int)skip)
                    break;
                Accept(data.AsSpan((int)skip));
            }
            outOfOrderBytes -= data.Length;
            used++;
        }
        outOfOrder.RemoveRange(0, used);
    }

    void ReceiveFin()
    {
        finReceived = true;
        receiveNext++;
        SendAck();
        Wake(ref readable);
        switch (State)
        {
            case TcpState.Established:
                State = TcpState.CloseWait;
                break;
            case TcpState.FinWait1:
                State = TcpState.Closing;
                break;
            case TcpState.FinWait2:
                EnterTimeWait();
                break;
        }
    }

    void EnterTimeWait()
    {
        State = TcpState.TimeWait;
        retransmitAt = 0;
        stateDeadline = Environment.TickCount64 + 5_000;
    }

    // ---- Outgoing segments ------------------------------------------------------------------------------------

    void Transmit()
    {
        if (State is TcpState.SynSent or TcpState.SynReceived or TcpState.TimeWait or TcpState.Closed)
            return;
        var now = Environment.TickCount64;
        long pipe = 0;
        foreach (var sent in inFlight)
            if (!sent.Sacked && !sent.Lost)
                pipe += sent.Length;

        for (var node = inFlight.First; node is not null && pipe < congestionWindow; node = node.Next)
        {
            var sent = node.Value;
            if (!sent.Lost)
                continue;
            sent.Lost = false;
            sent.Retransmitted = true;
            sent.SentAt = now;
            SendData(sent);
            pipe += sent.Length;
        }

        while (!finSent)
        {
            var queued = (int)(sendNext - sendUnacked);
            var unsent = sendBuffer.Count - queued;
            var room = Math.Min(sendWindow - queued, (long)(congestionWindow - pipe));
            var length = (int)Math.Min(Math.Min(unsent, segmentSize), room);
            var last = closeRequested && length == unsent;
            if (length <= 0 && !(last && unsent == 0))
            {
                if (unsent > 0 && sendWindow <= queued && inFlight.Count == 0 && probeAt == 0)
                    probeAt = now + rto;
                break;
            }
            // Avoid silly small segments while a full one is only waiting for room.
            if (length < segmentSize && length < unsent && inFlight.Count > 0)
                break;
            length = Math.Max(length, 0);
            var segment = new Segment { Sequence = sendNext, Length = length, Fin = last, SentAt = now };
            inFlight.AddLast(segment);
            sendNext = segment.End;
            finSent = last;
            SendData(segment);
            pipe += length;
            if (retransmitAt == 0)
                retransmitAt = now + rto;
        }
    }

    void SendData(Segment segment)
    {
        var flags = (byte)(Ack | (segment.Fin ? Fin : 0) | (segment.Length > 0 ? Psh : 0));
        Emit(flags, segment.Sequence, (int)(segment.Sequence - sendUnacked), segment.Length, syn: false);
    }

    void SendAck() => Emit(Ack, sendNext, 0, 0, syn: false);

    void SendControl(int flags, uint sequence) => Emit((byte)flags, sequence, 0, 0, syn: false);

    void SendSyn() => Emit((byte)(State == TcpState.SynReceived ? Syn | Ack : Syn), initialSend, 0, 0, syn: true);

    int ReceiveWindow() => Math.Max(0, receiveBuffer.Free - outOfOrderBytes);

    void Emit(byte flags, uint sequence, int dataOffset, int length, bool syn)
    {
        var ip = IpPacket.HeaderSize(Local.AddressFamily);
        var packet = stack.Rent();
        var tcp = packet.AsSpan(UserspaceStack.PacketOffset + ip);
        BinaryPrimitives.WriteUInt16BigEndian(tcp, (ushort)Local.Port);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[2..], (ushort)Remote.Port);
        BinaryPrimitives.WriteUInt32BigEndian(tcp[4..], sequence);
        BinaryPrimitives.WriteUInt32BigEndian(tcp[8..], (flags & Ack) != 0 ? receiveNext : 0);
        tcp[13] = flags;
        tcp[16..20].Clear();

        var header = 20;
        if (syn)
        {
            tcp[20] = 2;
            tcp[21] = 4;
            BinaryPrimitives.WriteUInt16BigEndian(tcp[22..], (ushort)MaxSegment);
            header = 24;
            var reply = (flags & Ack) != 0;
            if (!reply || peerScales)
            {
                tcp[24] = 1;
                tcp[25] = 3;
                tcp[26] = 3;
                tcp[27] = WindowShift;
                header = 28;
            }
            if (!reply || sackAllowed)
            {
                tcp[header] = tcp[header + 1] = 1;
                tcp[header + 2] = 4;
                tcp[header + 3] = 2;
                header += 4;
            }
        }
        else if (sackAllowed && outOfOrder.Count > 0)
        {
            header += WriteSackBlocks(tcp[20..], length == 0 || segmentSize - length >= 36 ? 4 : 0);
        }
        tcp[12] = (byte)(header / 4 << 4);

        var window = ReceiveWindow();
        var field = syn || !peerScales ? Math.Min(window, 65535) : Math.Min(window >> WindowShift, 65535);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[14..], (ushort)field);
        if ((flags & Ack) != 0)
        {
            advertisedEdge = receiveNext + (uint)(syn || !peerScales ? field : field << WindowShift);
            unackedSegments = 0;
            ackDueAt = 0;
        }

        sendBuffer.Peek(dataOffset, tcp.Slice(header, length));
        stack.Send(packet, Local.Address, Remote.Address, IpPacket.Tcp, header + length, checksumOffset: 16);
    }

    int WriteSackBlocks(Span<byte> options, int limit)
    {
        if (limit == 0)
            return 0;
        var ranges = new List<(uint Start, uint End)>();
        foreach (var (start, data) in outOfOrder)
        {
            var end = start + (uint)data.Length;
            if (ranges.Count > 0 && ranges[^1].End == start)
                ranges[^1] = (ranges[^1].Start, end);
            else
                ranges.Add((start, end));
        }
        // The block holding the newest arrival goes first, so the sender sees fresh information in every ACK.
        var newest = ranges.FindIndex(r => AtOrBefore(r.Start, lastOutOfOrderStart) && Before(lastOutOfOrderStart, r.End));
        if (newest > 0)
        {
            var range = ranges[newest];
            ranges.RemoveAt(newest);
            ranges.Insert(0, range);
        }
        var count = Math.Min(limit, ranges.Count);
        options[0] = options[1] = 1;
        options[2] = 5;
        options[3] = (byte)(2 + count * 8);
        for (var i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(options[(4 + i * 8)..], ranges[i].Start);
            BinaryPrimitives.WriteUInt32BigEndian(options[(8 + i * 8)..], ranges[i].End);
        }
        return 4 + count * 8;
    }

    // ---- Timers -----------------------------------------------------------------------------------------------

    void SampleRtt(long measured)
    {
        var sample = Math.Max(1, measured);
        if (smoothedRtt == 0)
        {
            smoothedRtt = sample;
            rttVariance = sample / 2.0;
        }
        else
        {
            rttVariance += (Math.Abs(smoothedRtt - sample) - rttVariance) / 4;
            smoothedRtt += (sample - smoothedRtt) / 8;
        }
        rto = Math.Clamp((long)(smoothedRtt + Math.Max(20, 4 * rttVariance)), MinRto, MaxRto);
    }

    public void Tick(long now)
    {
        lock (gate)
        {
            if (State == TcpState.Closed)
                return;
            if (stateDeadline != 0 && now >= stateDeadline)
            {
                var handshake = State is TcpState.SynSent or TcpState.SynReceived;
                if (State != TcpState.TimeWait && !handshake)
                    SendControl(Rst | Ack, sendNext);
                Finish(handshake ? new SocketException((int)SocketError.TimedOut) : null);
                return;
            }
            if (ackDueAt != 0 && now >= ackDueAt)
                SendAck();
            if (probeAt != 0 && now >= probeAt)
            {
                SendControl(Ack, sendUnacked - 1); // out of window, so the peer must answer with its current window
                probeAt = now + Math.Min(MaxRto, rto << Math.Min(++probes, 6));
            }
            if (retransmitAt == 0 || now < retransmitAt)
                return;

            if (++retries > MaxRetries)
            {
                SendControl(Rst | Ack, sendNext);
                Finish(new SocketException((int)SocketError.TimedOut));
                return;
            }
            rto = Math.Min(MaxRto, rto * 2);
            retransmitAt = now + rto;
            if (State is TcpState.SynSent or TcpState.SynReceived)
            {
                SendSyn();
                return;
            }
            // Timeout: presume everything unacknowledged is gone and begin again from one segment.
            if (retries == 1)
                ReduceWindow();
            congestionWindow = segmentSize;
            recovering = true;
            recoveryPoint = sendNext;
            foreach (var sent in inFlight)
            {
                sent.Sacked = false;
                sent.Lost = true;
            }
            Transmit();
        }
    }

    /// <summary>Applies a smaller path MTU reported by ICMP.</summary>
    public void ReducePathMtu(int mtu)
    {
        lock (gate)
        {
            var size = Math.Max(536, mtu - IpPacket.HeaderSize(Local.AddressFamily) - 20);
            if (size >= segmentSize || State == TcpState.Closed)
                return;
            segmentSize = size;
            for (var node = inFlight.First; node is not null; node = node.Next)
            {
                var sent = node.Value;
                sent.Lost = !sent.Sacked;
                if (sent.Length <= size)
                    continue;
                inFlight.AddAfter(node, new Segment
                {
                    Sequence = sent.Sequence + (uint)size,
                    Length = sent.Length - size,
                    Fin = sent.Fin,
                    Lost = true,
                    Retransmitted = true,
                    SentAt = sent.SentAt,
                });
                sent.Length = size;
                sent.Fin = false;
            }
            Transmit();
        }
    }
}

/// <summary>Presents a tunnel TCP connection as a stream.</summary>
sealed class TcpStream(TcpConnection connection) : Stream
{
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => connection.ReadAsync(buffer, token);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => connection.WriteAsync(buffer, token);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        connection.Close();
        base.Dispose(disposing);
    }
}
