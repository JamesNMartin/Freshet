using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WinTorrent.Core.Services;

/// <summary>Looks up the country of an address in a MaxMind DB (.mmdb) file: a binary tree over address bits that ends in records.</summary>
public sealed class CountryDatabase
{
    static readonly byte[] Marker = [0xAB, 0xCD, 0xEF, .. "MaxMind.com"u8];

    readonly byte[] data;
    readonly int nodes, recordBits, dataStart;
    readonly bool six;

    public CountryDatabase(byte[] file)
    {
        data = file;
        var at = file.AsSpan().LastIndexOf(Marker);
        if (at < 0)
            throw new FormatException("This is not a country database.");
        try
        {
            var position = at + Marker.Length;
            var info = Read(ref position, at + Marker.Length, 0) as Dictionary<string, object?> ?? throw new FormatException("The country database is damaged.");
            nodes = checked((int)(ulong)info["node_count"]!);
            recordBits = (int)(ulong)info["record_size"]!;
            six = (ulong)info["ip_version"]! == 6;
            Built = DateTimeOffset.FromUnixTimeSeconds((long)(ulong)info["build_epoch"]!);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidCastException or IndexOutOfRangeException or ArgumentException or OverflowException or NullReferenceException)
        {
            throw new FormatException("The country database is damaged.", ex);
        }
        if (recordBits is not (24 or 28 or 32) || nodes <= 0 || (long)nodes * recordBits / 4 + 16 > at)
            throw new FormatException("The country database is damaged.");
        dataStart = nodes * (recordBits / 4) + 16;
    }

    public DateTimeOffset Built { get; }

    /// <summary>The two letter country code, or an empty string.</summary>
    public string Find(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        var node = 0;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            for (var i = 0; six && i < 96 && node < nodes; i++) // IPv4 sits under ::/96
                node = Child(node, 0);
        }
        else if (!six)
        {
            return "";
        }
        for (var i = 0; i < bytes.Length * 8 && node < nodes; i++)
            node = Child(node, bytes[i / 8] >> (7 - i % 8) & 1);
        if (node <= nodes)
            return "";
        try
        {
            var position = node - nodes - 16 + dataStart;
            return Read(ref position, dataStart, 0) is Dictionary<string, object?> record && record.GetValueOrDefault("country") is Dictionary<string, object?> country
                && country.GetValueOrDefault("iso_code") is string code ? code : "";
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException or InvalidCastException or FormatException)
        {
            return "";
        }
    }

    int Child(int node, int side)
    {
        var at = node * (recordBits / 4);
        return recordBits switch
        {
            24 => data[at + side * 3] << 16 | data[at + side * 3 + 1] << 8 | data[at + side * 3 + 2],
            28 => side == 0 ? (data[at + 3] & 0xF0) << 20 | data[at] << 16 | data[at + 1] << 8 | data[at + 2]
                : (data[at + 3] & 0x0F) << 24 | data[at + 4] << 16 | data[at + 5] << 8 | data[at + 6],
            _ => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at + side * 4)),
        };
    }

    object? Read(ref int position, int start, int depth)
    {
        if (depth > 16)
            throw new FormatException("The country database is damaged.");
        int control = data[position++], type = control >> 5, size = control & 31;
        if (type == 1)
        {
            var length = size >> 3;
            var target = length == 3 ? 0 : size & 7;
            for (var i = 0; i <= length; i++)
                target = target << 8 | data[position++];
            var from = start + target + length switch { 1 => 2048, 2 => 526336, _ => 0 };
            return Read(ref from, start, depth + 1);
        }
        if (type == 0)
            type = 7 + data[position++];
        size = size switch
        {
            29 => 29 + data[position++],
            30 => 285 + (data[position++] << 8 | data[position++]),
            31 => 65821 + (data[position++] << 16 | data[position++] << 8 | data[position++]),
            _ => size,
        };
        switch (type)
        {
            case 7:
                var map = new Dictionary<string, object?>();
                for (var i = 0; i < size; i++)
                {
                    var key = (string)Read(ref position, start, depth + 1)!;
                    map[key] = Read(ref position, start, depth + 1);
                }
                return map;
            case 11:
                var list = new List<object?>();
                for (var i = 0; i < size; i++)
                    list.Add(Read(ref position, start, depth + 1));
                return list;
            case 14:
                return size != 0;
        }
        var value = data.AsSpan(position, size);
        position += size;
        if (type == 2)
            return Encoding.UTF8.GetString(value);
        if (type is not (5 or 6 or 9))
            return null; // kinds no lookup here needs
        ulong number = 0;
        foreach (var b in value)
            number = number << 8 | b;
        return number;
    }
}
