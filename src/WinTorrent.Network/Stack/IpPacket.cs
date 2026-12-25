using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace WinTorrent.Network.Stack;

/// <summary>Reading and writing of IPv4 and IPv6 headers and the checksums that cover them.</summary>
static class IpPacket
{
    public const byte Icmp = 1, Tcp = 6, Udp = 17, IcmpV6 = 58;

    public ref struct Parsed
    {
        public byte Protocol;
        public IPAddress Source;
        public IPAddress Destination;
        public Span<byte> Payload;
    }

    public static int HeaderSize(AddressFamily family) => family == AddressFamily.InterNetwork ? 20 : 40;

    public static bool TryParse(Span<byte> packet, out Parsed parsed)
    {
        parsed = default;
        if (packet.IsEmpty)
            return false;
        if (packet[0] >> 4 == 4)
        {
            var header = (packet[0] & 15) * 4;
            if (packet.Length < 20 || header < 20 || packet.Length < header)
                return false;
            int total = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
            if (total < header || total > packet.Length || Fold(Sum(packet[..header])) != 0)
                return false;
            // Fragments are dropped. TCP never sends them here (we clamp the MSS) and torrent datagrams fit the MTU.
            if ((BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) & 0x3fff) != 0)
                return false;
            parsed.Protocol = packet[9];
            parsed.Source = new IPAddress(packet.Slice(12, 4));
            parsed.Destination = new IPAddress(packet.Slice(16, 4));
            parsed.Payload = packet[header..total];
            return true;
        }
        if (packet[0] >> 4 == 6)
        {
            if (packet.Length < 40)
                return false;
            var total = 40 + BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
            if (total > packet.Length)
                return false;
            parsed.Protocol = packet[6];
            parsed.Source = new IPAddress(packet.Slice(8, 16));
            parsed.Destination = new IPAddress(packet.Slice(24, 16));
            parsed.Payload = packet[40..total];
            return true;
        }
        return false;
    }

    public static void WriteHeader(Span<byte> packet, IPAddress source, IPAddress destination, byte protocol, int payloadLength, ushort identification)
    {
        if (source.AddressFamily == AddressFamily.InterNetwork)
        {
            packet[0] = 0x45;
            packet[1] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(packet[2..], (ushort)(20 + payloadLength));
            BinaryPrimitives.WriteUInt16BigEndian(packet[4..], identification);
            BinaryPrimitives.WriteUInt16BigEndian(packet[6..], 0x4000);
            packet[8] = 64;
            packet[9] = protocol;
            packet[10] = packet[11] = 0;
            source.TryWriteBytes(packet[12..], out _);
            destination.TryWriteBytes(packet[16..], out _);
            BinaryPrimitives.WriteUInt16BigEndian(packet[10..], Fold(Sum(packet[..20])));
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(packet, 0x60000000);
            BinaryPrimitives.WriteUInt16BigEndian(packet[4..], (ushort)payloadLength);
            packet[6] = protocol;
            packet[7] = 64;
            source.TryWriteBytes(packet[8..], out _);
            destination.TryWriteBytes(packet[24..], out _);
        }
    }

    /// <summary>Checksum over the pseudo header and segment. Zero when verifying a segment that is intact.</summary>
    public static ushort TransportChecksum(IPAddress source, IPAddress destination, byte protocol, ReadOnlySpan<byte> segment)
    {
        Span<byte> addresses = stackalloc byte[32];
        source.TryWriteBytes(addresses, out var a);
        destination.TryWriteBytes(addresses[a..], out var b);
        return Fold(Sum(segment, Sum(addresses[..(a + b)]) + protocol + (ulong)segment.Length));
    }

    /// <summary>Unfolded one's complement sum. Every call but the last in a chain must cover an even number of bytes.</summary>
    public static ulong Sum(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        var sum = seed;
        // Summing 32 bits at a time is equivalent after folding, because 2^16 is congruent to 1 modulo 65535.
        foreach (var word in MemoryMarshal.Cast<byte, uint>(data))
            sum += BinaryPrimitives.ReverseEndianness(word);
        var rest = data[(data.Length & ~3)..];
        if (rest.Length >= 2)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(rest);
            rest = rest[2..];
        }
        if (rest.Length == 1)
            sum += (uint)rest[0] << 8;
        return sum;
    }

    public static ushort Fold(ulong sum)
    {
        while (sum >> 16 != 0)
            sum = (sum & 0xffff) + (sum >> 16);
        return (ushort)~sum;
    }
}
