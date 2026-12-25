using System.Buffers.Binary;

namespace WinTorrent.Network.OpenVpn;

/// <summary>Adds and removes the small headers for fragments and compression that sit between encryption and the IP packet.</summary>
sealed class Framer(Framing framing, bool fragments)
{
    const byte LzoPlain = 0xfa, SwapPlain = 0xfb, V2Marker = 0x50;
    public const int MaxOverhead = 6;

    readonly byte[]?[][] parts = new byte[]?[256][];
    readonly int[] lastPart = new int[256];

    /// <summary>The server sent compressed data although it was told that this client cannot read it.</summary>
    public bool SawCompression { get; private set; }

    public int Wrap(ReadOnlySpan<byte> packet, Span<byte> into)
    {
        var at = 0;
        if (fragments)
        {
            into[..4].Clear(); // a whole packet; the tunnel's size is chosen so that none has to be split
            at = 4;
        }
        switch (framing)
        {
            case Framing.Lzo:
                into[at++] = LzoPlain;
                break;
            case Framing.Swap when packet.Length > 0:
                into[at] = SwapPlain;
                packet[1..].CopyTo(into[(at + 1)..]);
                into[at + packet.Length] = packet[0];
                return at + packet.Length + 1;
            case Framing.V2 when packet.Length > 0 && packet[0] == V2Marker:
                into[at++] = V2Marker;
                into[at++] = 0;
                break;
        }
        packet.CopyTo(into[at..]);
        return at + packet.Length;
    }

    /// <summary>Returns the IP packet inside, or an empty span if there is none yet.</summary>
    public Span<byte> Unwrap(Span<byte> data)
    {
        if (fragments)
        {
            if (data.Length < 4)
                return [];
            var header = BinaryPrimitives.ReadUInt32BigEndian(data);
            data = data[4..];
            var kind = header & 3;
            if (kind == 3)
                return [];
            if (kind != 0 && !Collect((int)(header >> 2 & 0xff), (int)(header >> 10 & 0x1f), kind == 2, ref data))
                return [];
        }
        if (data.Length == 0)
            return data;
        switch (framing)
        {
            case Framing.Lzo or Framing.Swap when data[0] == LzoPlain:
                return data[1..];
            case Framing.Lzo or Framing.Swap when data[0] == SwapPlain && data.Length > 1:
                data[0] = data[^1];
                return data[..^1];
            case Framing.Lzo or Framing.Swap:
                SawCompression = true;
                return [];
            case Framing.V2 when data[0] == V2Marker:
                if (data.Length > 2 && data[1] == 0)
                    return data[2..];
                SawCompression = true;
                return [];
            default:
                return data;
        }
    }

    bool Collect(int sequence, int index, bool last, ref Span<byte> data)
    {
        if (index == 0 || parts[sequence] is null)
            (parts[sequence], lastPart[sequence]) = (new byte[]?[32], -1);
        var pieces = parts[sequence];
        pieces[index] = data.ToArray();
        if (last)
            lastPart[sequence] = index;
        if (lastPart[sequence] < 0 || pieces.Take(lastPart[sequence] + 1).Any(p => p is null))
            return false;
        data = pieces.Take(lastPart[sequence] + 1).SelectMany(p => p!).ToArray();
        parts[sequence] = null!;
        return true;
    }
}
