using System.Net;
using System.Net.Sockets;

namespace WinTorrent.Network;

/// <summary>
/// The only route by which torrent code may reach the network. An implementation that cannot currently
/// carry traffic must throw; it must never fall back to another route.
/// </summary>
public interface ITorrentNetwork
{
    string Name { get; }

    /// <summary>True when traffic is carried by a VPN tunnel rather than the operating system's routes.</summary>
    bool IsTunnel { get; }

    bool IsReady { get; }

    Task<Stream> ConnectTcpAsync(IPEndPoint remote, CancellationToken token);

    ITcpAcceptor ListenTcp(IPEndPoint local);

    IDatagramChannel BindUdp(IPEndPoint local);

    Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, CancellationToken token);

    /// <summary>The host name of an address, or an empty string.</summary>
    Task<string> ResolveNameAsync(IPAddress address, CancellationToken token) => Task.FromResult("");
}

public interface ITcpAcceptor : IDisposable
{
    IPEndPoint LocalEndPoint { get; }
    Task<(Stream Stream, IPEndPoint Remote)> AcceptAsync(CancellationToken token);
}

public interface IDatagramChannel : IDisposable
{
    IPEndPoint LocalEndPoint { get; }
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken token = default);
    ValueTask<(byte[] Datagram, IPEndPoint Remote)> ReceiveAsync(CancellationToken token);
}

/// <summary>Thrown when the selected network cannot carry traffic. This is the kill switch taking effect.</summary>
public sealed class NetworkBlockedException(string message) : IOException(message);

public static class NetworkExtensions
{
    /// <summary>Resolves <paramref name="host"/> on the given network and connects to the first address that answers.</summary>
    public static async Task<Stream> ConnectHostAsync(this ITorrentNetwork network, string host, int port, AddressFamily family, CancellationToken token)
    {
        var literal = host.Trim('[', ']');
        var addresses = IPAddress.TryParse(literal, out var ip) ? [ip] : await network.ResolveAsync(host, family, token).ConfigureAwait(false);
        Exception? last = null;
        foreach (var address in addresses.Where(a => family == AddressFamily.Unspecified || a.AddressFamily == family))
        {
            try
            {
                return await network.ConnectTcpAsync(new IPEndPoint(address, port), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                last = ex;
            }
        }
        throw last ?? new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>Creates an HTTP client whose DNS lookups and connections all use this network.</summary>
    public static HttpClient CreateHttpClient(this ITorrentNetwork network, AddressFamily family = AddressFamily.Unspecified, bool allowRedirects = true, CookieContainer? cookies = null)
    {
        var handler = new SocketsHttpHandler
        {
            // A system proxy would be dialled through our ConnectCallback, but would still see the traffic.
            UseProxy = false,
            AllowAutoRedirect = allowRedirects,
            UseCookies = cookies is not null,
            CookieContainer = cookies ?? new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            ConnectCallback = async (context, token) =>
                await network.ConnectHostAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, family, token).ConfigureAwait(false),
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
    }
}
