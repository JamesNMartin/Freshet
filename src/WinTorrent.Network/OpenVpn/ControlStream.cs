using System.Buffers.Binary;
using System.Threading.Channels;

namespace WinTorrent.Network.OpenVpn;

/// <summary>
/// Carries TLS over control packets that may be lost or reordered: numbers them, acknowledges the server's and repeats
/// our own until they are acknowledged. There is one for every key id.
/// </summary>
sealed class ControlStream(byte keyId, Action<byte, byte, uint[], uint?, byte[]> send) : Stream
{
    const int ChunkSize = 1100, Window = 4, GiveUpAfter = 60_000;

    sealed class Pending(byte opcode, byte[] payload)
    {
        public readonly byte Opcode = opcode;
        public readonly byte[] Payload = payload;
        public readonly long FirstSent = Environment.TickCount64;
        public long NextSend = Environment.TickCount64 + 1000;
        public int Wait = 1000;
    }

    readonly Lock gate = new();
    readonly SortedDictionary<uint, Pending> unacknowledged = [];
    readonly SortedDictionary<uint, byte[]> early = [];
    readonly Queue<uint> toAcknowledge = new();
    readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();
    readonly SemaphoreSlim room = new(Window, Window);
    uint nextSend, nextReceive;
    ReadOnlyMemory<byte> current;

    /// <summary>The server has not acknowledged anything for so long that it must be gone.</summary>
    public bool HasFailed { get; private set; }

    public async Task SendAsync(byte opcode, byte[] payload, CancellationToken token)
    {
        await room.WaitAsync(token).ConfigureAwait(false);
        lock (gate)
        {
            var id = nextSend++;
            unacknowledged[id] = new Pending(opcode, payload);
            send(opcode, keyId, TakeAcknowledgements(), id, payload);
        }
    }

    uint[] TakeAcknowledgements()
    {
        var count = Math.Min(4, toAcknowledge.Count);
        var ids = new uint[count];
        for (var i = 0; i < count; i++)
            ids[i] = toAcknowledge.Dequeue();
        return ids;
    }

    /// <summary>Handles the part of a control packet after the session id: acknowledgements, and unless it is only that, a message.</summary>
    public void Receive(ReadOnlySpan<byte> body, bool acknowledgementOnly)
    {
        if (body.Length < 1)
            return;
        int count = body[0];
        body = body[1..];
        if (body.Length < count * 4 + (count > 0 ? 8 : 0))
            return;
        lock (gate)
        {
            for (var i = 0; i < count; i++)
                if (unacknowledged.Remove(BinaryPrimitives.ReadUInt32BigEndian(body[(i * 4)..])))
                    room.Release();
            body = body[(count * 4 + (count > 0 ? 8 : 0))..];
            if (acknowledgementOnly || body.Length < 4)
                return;
            var id = BinaryPrimitives.ReadUInt32BigEndian(body);
            if (id >= nextReceive + 64)
                return;
            // A repeated message means that our acknowledgement was lost, so it is acknowledged again.
            toAcknowledge.Enqueue(id);
            if (id >= nextReceive)
                early.TryAdd(id, body[4..].ToArray());
            while (early.Remove(nextReceive, out var payload))
            {
                nextReceive++;
                if (payload.Length > 0)
                    incoming.Writer.TryWrite(payload);
            }
            while (toAcknowledge.Count > 0)
                send(OpenVpnLink.Acknowledge, keyId, TakeAcknowledgements(), null, []);
        }
    }

    public void Tick(long now)
    {
        lock (gate)
        {
            foreach (var (id, message) in unacknowledged)
            {
                if (now - message.FirstSent > GiveUpAfter)
                    HasFailed = true;
                if (now < message.NextSend)
                    continue;
                message.Wait = Math.Min(8000, message.Wait * 2);
                message.NextSend = now + message.Wait;
                send(message.Opcode, keyId, [], id, message.Payload);
            }
        }
    }

    public void Fail(Exception reason) => incoming.Writer.TryComplete(reason);

    // ---- Stream -----------------------------------------------------------------------------------------------

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (buffer.Length == 0)
            return 0;
        if (current.Length == 0)
            current = await incoming.Reader.ReadAsync(token).ConfigureAwait(false);
        var count = Math.Min(buffer.Length, current.Length);
        current[..count].CopyTo(buffer);
        current = current[count..];
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        for (var at = 0; at < buffer.Length; at += ChunkSize)
            await SendAsync(OpenVpnLink.Control, buffer.Slice(at, Math.Min(ChunkSize, buffer.Length - at)).ToArray(), token).ConfigureAwait(false);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>SslStream uses this for one thing only: telling the server why it was refused. Nobody waits for that.</summary>
    public override void Write(byte[] buffer, int offset, int count) => _ = WriteAsync(buffer.AsMemory(offset, count).ToArray(), CancellationToken.None).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    protected override void Dispose(bool disposing)
    {
        Fail(new IOException("The VPN connection was closed."));
        base.Dispose(disposing);
    }
}
