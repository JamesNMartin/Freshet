using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace WinTorrent.Network;

/// <summary>A minimal A/AAAA resolver that asks the given servers over the given network, never through Windows.</summary>
sealed class DnsResolver(ITorrentNetwork network, IPAddress[] initial)
{
    volatile IPAddress[] servers = initial;

    readonly ConcurrentDictionary<(string, ushort), (IPAddress[] Addresses, long Expires)> cache = new();

    public void Clear() => cache.Clear();

    public void UseServers(IPAddress[] next)
    {
        servers = next;
        cache.Clear();
    }

    public async Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var literal))
            return [literal];
        if (servers.Length == 0)
            throw new SocketException((int)SocketError.HostNotFound);
        var name = new System.Globalization.IdnMapping().GetAscii(host.TrimEnd('.')).ToLowerInvariant();
        var v4 = family == AddressFamily.InterNetworkV6 ? Task.FromResult<IPAddress[]>([]) : QueryAsync(name, 1, token);
        var v6 = family == AddressFamily.InterNetwork ? Task.FromResult<IPAddress[]>([]) : QueryAsync(name, 28, token);
        await Task.WhenAll(v4, v6).ConfigureAwait(false);
        IPAddress[] all = [.. v4.Result, .. v6.Result];
        return all.Length > 0 ? all : throw new SocketException((int)SocketError.HostNotFound);
    }

    async Task<IPAddress[]> QueryAsync(string name, ushort type, CancellationToken token)
    {
        if (cache.TryGetValue((name, type), out var hit) && hit.Expires > Environment.TickCount64)
            return hit.Addresses;
        var answer = await AskAsync(name, type, (reply, id) => ParseReply(reply, id, type), token).ConfigureAwait(false);
        cache[(name, type)] = (answer.Addresses, Environment.TickCount64 + Math.Clamp(answer.Ttl, 30, 3600) * 1000L);
        return answer.Addresses;
    }

    /// <summary>The name an address's owner gave it, or an empty string. It is only a claim, so it is good for display and nothing else.</summary>
    public async Task<string> ResolveNameAsync(IPAddress address, CancellationToken token)
    {
        if (servers.Length == 0)
            return "";
        var bytes = address.GetAddressBytes();
        var name = bytes.Length == 4 ? $"{bytes[3]}.{bytes[2]}.{bytes[1]}.{bytes[0]}.in-addr.arpa"
            : string.Join('.', bytes.Reverse().Select(b => $"{b & 15:x}.{b >> 4:x}")) + ".ip6.arpa";
        return (await AskAsync(name, 12, (reply, id) => ParseName(reply, id) is { } found ? new Named(found) : (Named?)null, token).ConfigureAwait(false)).Name;
    }

    readonly record struct Named(string Name);

    async Task<T> AskAsync<T>(string name, ushort type, Func<byte[], ushort, T?> parse, CancellationToken token) where T : struct
    {
        var asked = servers;
        for (var attempt = 0; attempt < 4 && asked.Length > 0; attempt++)
        {
            var server = asked[attempt % asked.Length];
            var local = server.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
            using var channel = network.BindUdp(new IPEndPoint(local, 0));
            var id = (ushort)RandomNumberGenerator.GetInt32(65536);
            await channel.SendAsync(BuildQuery(id, name, type), new IPEndPoint(server, 53), token).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2 + attempt));
            try
            {
                while (true)
                {
                    var (reply, from) = await channel.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    if (!from.Address.Equals(server) || from.Port != 53 || parse(reply, id) is not { } answer)
                        continue;
                    return answer;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // Timed out; ask again.
            }
        }
        throw new SocketException((int)SocketError.TryAgain);
    }

    internal static byte[] BuildQuery(ushort id, string name, ushort type)
    {
        var message = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is 0 or > 63)
                throw new SocketException((int)SocketError.HostNotFound);
            message.Add((byte)bytes.Length);
            message.AddRange(bytes);
        }
        message.AddRange([0, (byte)(type >> 8), (byte)type, 0, 1]);
        return [.. message];
    }

    internal static (IPAddress[] Addresses, int Ttl)? ParseReply(ReadOnlySpan<byte> reply, ushort id, ushort type)
    {
        if (reply.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(reply) != id || (reply[2] & 0x80) == 0)
            return null;
        var code = reply[3] & 15;
        if (code is not (0 or 3))
            return null;
        var questions = BinaryPrimitives.ReadUInt16BigEndian(reply[4..]);
        var answers = BinaryPrimitives.ReadUInt16BigEndian(reply[6..]);
        var at = 12;
        for (var i = 0; i < questions; i++)
        {
            if (!SkipName(reply, ref at))
                return null;
            at += 4;
        }
        var found = new List<IPAddress>();
        var ttl = 300;
        for (var i = 0; i < answers; i++)
        {
            if (!SkipName(reply, ref at) || at + 10 > reply.Length)
                break;
            var recordType = BinaryPrimitives.ReadUInt16BigEndian(reply[at..]);
            var recordTtl = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(reply[(at + 4)..]));
            int length = BinaryPrimitives.ReadUInt16BigEndian(reply[(at + 8)..]);
            at += 10;
            if (at + length > reply.Length)
                break;
            // CNAME targets are followed by the server, so the records of the wanted type are the answer.
            if (recordType == type && length == (type == 1 ? 4 : 16))
            {
                found.Add(new IPAddress(reply.Slice(at, length)));
                ttl = Math.Min(ttl, recordTtl);
            }
            at += length;
        }
        return ([.. found], ttl);
    }

    internal static string? ParseName(byte[] reply, ushort id)
    {
        if (reply.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(reply) != id || (reply[2] & 0x80) == 0 || (reply[3] & 15) is not (0 or 3))
            return null;
        int questions = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(4)), answers = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(6)), at = 12;
        for (var i = 0; i < questions; i++, at += 4)
            if (!SkipName(reply, ref at))
                return null;
        for (var i = 0; i < answers; i++)
        {
            if (!SkipName(reply, ref at) || at + 10 > reply.Length)
                break;
            var type = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(at));
            int length = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(at + 8));
            at += 10;
            if (type == 12)
                return ReadName(reply, at);
            at += length;
        }
        return "";
    }

    /// <summary>Follows compressed names. Anything unusual gives an empty name, because this text ends up on screen.</summary>
    static string ReadName(byte[] reply, int at)
    {
        var name = new StringBuilder();
        for (var steps = 0; steps < 64 && at < reply.Length; steps++)
        {
            int length = reply[at++];
            if (length == 0)
                return name.ToString();
            if ((length & 0xc0) == 0xc0)
            {
                if (at >= reply.Length)
                    break;
                at = (length & 0x3f) << 8 | reply[at];
                continue;
            }
            if (length > 63 || at + length > reply.Length || name.Length + length > 253 || reply.AsSpan(at, length).ContainsAnyExcept(NameBytes))
                break;
            if (name.Length > 0)
                name.Append('.');
            name.Append(Encoding.ASCII.GetString(reply, at, length));
            at += length;
        }
        return "";
    }

    static readonly System.Buffers.SearchValues<byte> NameBytes = System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_"u8);

    static bool SkipName(ReadOnlySpan<byte> message, ref int at)
    {
        while (at < message.Length)
        {
            var length = message[at];
            if (length == 0)
            {
                at++;
                return true;
            }
            if ((length & 0xc0) == 0xc0)
            {
                at += 2;
                return at <= message.Length;
            }
            at += 1 + length;
        }
        return false;
    }
}
