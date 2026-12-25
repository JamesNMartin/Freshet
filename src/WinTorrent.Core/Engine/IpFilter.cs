using System.Buffers.Binary;
using System.Net;

namespace WinTorrent.Core.Engine;

/// <summary>An address blocklist loaded from eMule (.dat) or PeerGuardian (.p2p text, .p2b binary) files, plus manual bans.</summary>
public sealed class IpFilter
{
    readonly HashSet<IPAddress> manual = [];
    (UInt128 From, UInt128 To)[] ranges = [];

    public int RangeCount => ranges.Length;

    static UInt128 Key(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        address.MapToIPv6().TryWriteBytes(bytes, out _);
        return BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }

    static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public void SetManual(IEnumerable<string> addresses)
    {
        lock (manual)
        {
            manual.Clear();
            foreach (var text in addresses)
                if (IPAddress.TryParse(text, out var address))
                    manual.Add(Plain(address));
        }
    }

    public void Clear() => ranges = [];

    static ReadOnlySpan<byte> BinaryMark => [0xFF, 0xFF, 0xFF, 0xFF, (byte)'P', (byte)'2', (byte)'B'];

    /// <summary>Tells the formats apart by content, because the extension is often wrong.</summary>
    public void LoadFile(string path)
    {
        var start = new byte[7];
        using (var file = File.OpenRead(path))
            file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        if (start.AsSpan().SequenceEqual(BinaryMark))
            Use(ParseBinary(File.ReadAllBytes(path)));
        else
            Load(File.ReadLines(path));
    }

    public void Load(IEnumerable<string> lines) => Use([.. lines.Select(ParseLine).OfType<(UInt128, UInt128)>()]);

    /// <summary>Versions 1 and 2 store name, first and last address in turn. Version 3 has a table of names, then the ranges.</summary>
    internal static List<(UInt128 From, UInt128 To)> ParseBinary(ReadOnlySpan<byte> data)
    {
        var parsed = new List<(UInt128, UInt128)>();
        try
        {
            var version = data[7];
            data = data[8..];
            if (version is 1 or 2)
            {
                while (data.Length > 0)
                {
                    data = data[(data.IndexOf((byte)0) + 1)..];
                    Add(data);
                    data = data[8..];
                }
            }
            else if (version == 3)
            {
                var names = BinaryPrimitives.ReadUInt32BigEndian(data);
                data = data[4..];
                for (var i = 0u; i < names; i++)
                    data = data[(data.IndexOf((byte)0) is var end and >= 0 ? end + 1 : throw new FormatException("The block list is damaged."))..];
                var count = BinaryPrimitives.ReadUInt32BigEndian(data);
                data = data[4..];
                for (var i = 0u; i < count; i++, data = data[12..])
                    Add(data[4..]);
            }
            else
            {
                throw new FormatException($"Version {version} of this block list format is not known.");
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new FormatException("The block list is damaged.");
        }
        return parsed;

        void Add(ReadOnlySpan<byte> pair)
        {
            var (from, to) = (Key(new IPAddress(pair[..4])), Key(new IPAddress(pair[4..8])));
            if (from <= to)
                parsed.Add((from, to));
        }
    }

    void Use(List<(UInt128 From, UInt128 To)> parsed)
    {
        parsed.Sort((a, b) => a.From.CompareTo(b.From));
        var merged = new List<(UInt128 From, UInt128 To)>();
        foreach (var range in parsed)
        {
            if (merged.Count > 0 && range.From <= merged[^1].To)
                merged[^1] = (merged[^1].From, UInt128.Max(merged[^1].To, range.To));
            else
                merged.Add(range);
        }
        ranges = [.. merged];
    }

    internal static (UInt128, UInt128)? ParseLine(string line)
    {
        line = line.Trim();
        if (line.Length == 0 || line[0] is '#' or ';' || line.StartsWith("//", StringComparison.Ordinal))
            return null;
        // eMule:        001.002.003.000 - 001.002.003.255 , 000 , Description     (levels above 127 are allowed)
        // PeerGuardian: Description:1.2.3.0-1.2.3.255
        var comma = line.Split(',');
        if (comma.Length >= 2 && int.TryParse(comma[1], out var level))
            return level > 127 ? null : ParseRange(comma[0]);
        return ParseRange(line) ?? (line.LastIndexOf(':') is var colon and > 0 ? ParseRange(line[(colon + 1)..]) : null);
    }

    static (UInt128, UInt128)? ParseRange(string text)
    {
        var parts = text.Split('-', StringSplitOptions.TrimEntries);
        return parts.Length == 2 && ParseAddress(parts[0]) is { } from && ParseAddress(parts[1]) is { } to && Key(from) <= Key(to)
            ? (Key(from), Key(to)) : null;
    }

    static IPAddress? ParseAddress(string text)
    {
        // Leading zeros in these files are padding, whereas IPAddress.Parse would read them as octal.
        if (text.Count(c => c == '.') == 3 && !text.Contains(':'))
        {
            var parts = text.Split('.');
            var bytes = new byte[4];
            for (var i = 0; i < 4; i++)
                if (!byte.TryParse(parts[i], out bytes[i]))
                    return null;
            return new IPAddress(bytes);
        }
        return text.Contains(':') && IPAddress.TryParse(text, out var address) ? address : null;
    }

    public bool IsBlocked(IPAddress address)
    {
        lock (manual)
            if (manual.Contains(Plain(address)))
                return true;
        var current = ranges;
        var key = Key(address);
        int low = 0, high = current.Length - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (key < current[middle].From)
                high = middle - 1;
            else if (key > current[middle].To)
                low = middle + 1;
            else
                return true;
        }
        return false;
    }
}
