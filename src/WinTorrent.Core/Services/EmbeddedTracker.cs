using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MonoTorrent.BEncoding;
using WinTorrent.Network;

namespace WinTorrent.Core.Services;

/// <summary>A small HTTP tracker, so that a few people can share a torrent without anyone else's server. It remembers nothing across restarts.</summary>
public sealed class EmbeddedTracker : IDisposable
{
    const int Interval = 1800, MostTorrents = 2000, MostPeers = 2000;

    sealed record Peer(IPEndPoint Address, string Id, bool Seeding, DateTimeOffset Seen);

    readonly Dictionary<string, Dictionary<string, Peer>> torrents = [];
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim busy = new(64, 64);
    readonly ITcpAcceptor acceptor;

    public EmbeddedTracker(ITorrentNetwork network, int port)
    {
        acceptor = network.ListenTcp(new IPEndPoint(IPAddress.Any, port));
        Port = acceptor.LocalEndPoint.Port;
        _ = LoopAsync();
    }

    public int Port { get; }

    async Task LoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var (stream, remote) = await acceptor.AcceptAsync(stop.Token).ConfigureAwait(false);
                if (busy.Wait(0))
                    _ = ServeAsync(stream, remote);
                else
                    await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (SocketException)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                return;
            }
        }
    }

    async Task ServeAsync(Stream stream, IPEndPoint remote)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var buffer = new byte[8192];
            var length = 0;
            while (length < buffer.Length && buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length), limit.Token).ConfigureAwait(false);
                if (read == 0)
                    return;
                length += read;
            }
            var line = Encoding.Latin1.GetString(buffer, 0, length).Split("\r\n")[0].Split(' ');
            var (status, body) = line switch
            {
                ["GET", var target, ..] when target.StartsWith("/announce", StringComparison.Ordinal) => ("200 OK", Announce(target, remote).Encode()),
                ["GET", var target, ..] when target.StartsWith("/scrape", StringComparison.Ordinal) => ("200 OK", Scrape(target).Encode()),
                _ => ("404 Not Found", Array.Empty<byte>()),
            };
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), limit.Token).ConfigureAwait(false);
            await stream.WriteAsync(body, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            busy.Release();
        }
    }

    static BEncodedDictionary Failure(string reason) => new() { ["failure reason"] = new BEncodedString(reason) };

    static IEnumerable<(string Name, byte[] Value)> Query(string target)
        => target[(target.IndexOf('?') + 1)..].Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).Select(p => (p[0], System.Web.HttpUtility.UrlDecodeToBytes(p[1], Encoding.Latin1)));

    /// <summary>Counts for the torrents asked about. A request that names none gets none, so the list stays private.</summary>
    BEncodedDictionary Scrape(string target)
    {
        var files = new BEncodedDictionary();
        lock (torrents)
            foreach (var (_, hash) in Query(target).Where(q => q.Name == "info_hash").Take(50))
                if (torrents.TryGetValue(Encoding.Latin1.GetString(hash), out var swarm))
                    files[new BEncodedString(hash)] = new BEncodedDictionary { ["complete"] = new BEncodedNumber(swarm.Values.Count(p => p.Seeding)), ["incomplete"] = new BEncodedNumber(swarm.Values.Count(p => !p.Seeding)), ["downloaded"] = new BEncodedNumber(0) };
        return new BEncodedDictionary { ["files"] = files };
    }

    BEncodedDictionary Announce(string target, IPEndPoint remote)
    {
        // The hash and peer id are raw bytes, percent-encoded, so they are kept one character per byte.
        var query = new Dictionary<string, string>();
        foreach (var (name, value) in Query(target))
            query[name] = Encoding.Latin1.GetString(value);
        if (query.GetValueOrDefault("info_hash") is not { Length: 20 } hash || query.GetValueOrDefault("peer_id") is not { Length: 20 } id)
            return Failure("The request has no valid info_hash or peer_id.");
        if (!ushort.TryParse(query.GetValueOrDefault("port"), out var port) || port == 0)
            return Failure("The request has no valid port.");
        // Only the address the request came from counts. Believing an "ip" parameter would let anyone aim peers at a stranger.
        var address = new IPEndPoint(remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address, port);
        var wanted = int.TryParse(query.GetValueOrDefault("numwant"), out var n) ? Math.Clamp(n, 0, 200) : 50;
        lock (torrents)
        {
            var old = DateTimeOffset.UtcNow.AddSeconds(-Interval * 1.5);
            if (!torrents.TryGetValue(hash, out var swarm))
            {
                if (torrents.Count >= MostTorrents)
                    foreach (var (key, idle) in torrents.Where(t => t.Value.Values.All(p => p.Seen < old)).ToList())
                        torrents.Remove(key);
                if (torrents.Count >= MostTorrents)
                    return Failure("This tracker is full.");
                torrents[hash] = swarm = [];
            }
            foreach (var gone in swarm.Where(p => p.Value.Seen < old).Select(p => p.Key).ToList())
                swarm.Remove(gone);
            var self = address.ToString();
            if (query.GetValueOrDefault("event") == "stopped")
                swarm.Remove(self);
            else if (swarm.Count < MostPeers || swarm.ContainsKey(self))
                swarm[self] = new Peer(address, id, query.GetValueOrDefault("left") == "0", DateTimeOffset.UtcNow);
            var chosen = swarm.Where(p => p.Key != self).Select(p => p.Value).OrderBy(_ => Random.Shared.Next()).Take(wanted).ToList();
            var reply = new BEncodedDictionary
            {
                ["interval"] = new BEncodedNumber(Interval), ["complete"] = new BEncodedNumber(swarm.Values.Count(p => p.Seeding)), ["incomplete"] = new BEncodedNumber(swarm.Values.Count(p => !p.Seeding)),
                ["peers"] = new BEncodedString(Compact(AddressFamily.InterNetwork)),
            };
            if (Compact(AddressFamily.InterNetworkV6) is { Length: > 0 } six)
                reply["peers6"] = new BEncodedString(six);
            return reply;

            byte[] Compact(AddressFamily family) => [.. chosen.Where(p => p.Address.AddressFamily == family).SelectMany(p =>
            {
                var port = new byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(port, (ushort)p.Address.Port);
                return p.Address.Address.GetAddressBytes().Concat(port);
            })];
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        acceptor.Dispose();
    }
}
