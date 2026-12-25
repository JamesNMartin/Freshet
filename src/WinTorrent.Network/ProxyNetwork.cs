using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WinTorrent.Network;

public sealed record ProxyServer(bool Socks5, string Host, int Port, string User = "", string Password = "");

/// <summary>
/// Reaches peers and trackers through a SOCKS5 or HTTP CONNECT proxy, itself reached over another network. These proxies
/// carry TCP only, so datagrams (DHT, uTP, UDP trackers) and listening are refused instead of going around the proxy.
/// </summary>
public sealed class ProxyNetwork(ITorrentNetwork inner, ProxyServer proxy) : ITorrentNetwork
{
    public string Name => $"{inner.Name} through a proxy";
    public bool IsTunnel => true;
    public bool IsReady => inner.IsReady;

    public Task<Stream> ConnectTcpAsync(IPEndPoint remote, CancellationToken token)
        => ConnectAsync(remote.Address.ToString(), remote.Address, remote.Port, token);

    async Task<Stream> ConnectAsync(string host, IPAddress? address, int port, CancellationToken token)
    {
        var stream = await inner.ConnectHostAsync(proxy.Host, proxy.Port, AddressFamily.Unspecified, token).ConfigureAwait(false);
        try
        {
            if (proxy.Socks5)
                await Socks5Async(stream, host, address, port, token).ConfigureAwait(false);
            else
                await HttpAsync(stream, host, address, port, token).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    async Task Socks5Async(Stream stream, string host, IPAddress? address, int port, CancellationToken token)
    {
        var useLogin = proxy.User.Length > 0;
        await stream.WriteAsync(useLogin ? new byte[] { 5, 2, 0, 2 } : [5, 1, 0], token).ConfigureAwait(false);
        var reply = new byte[2];
        await stream.ReadExactlyAsync(reply, token).ConfigureAwait(false);
        if (reply[0] == 5 && reply[1] == 2 && useLogin)
        {
            byte[] user = Encoding.UTF8.GetBytes(proxy.User), password = Encoding.UTF8.GetBytes(proxy.Password);
            await stream.WriteAsync((byte[])[1, (byte)user.Length, .. user, (byte)password.Length, .. password], token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(reply, token).ConfigureAwait(false);
            if (reply[1] != 0)
                throw new IOException("The proxy rejected the user name or password.");
        }
        else if (reply[0] != 5 || reply[1] != 0)
        {
            throw new IOException("The proxy did not accept a supported sign-in method.");
        }
        byte[] target = address switch
        {
            null => [3, (byte)Encoding.ASCII.GetByteCount(host), .. Encoding.ASCII.GetBytes(host)],
            { AddressFamily: AddressFamily.InterNetwork } => [1, .. address.GetAddressBytes()],
            _ => [4, .. address.GetAddressBytes()],
        };
        await stream.WriteAsync((byte[])[5, 1, 0, .. target, (byte)(port >> 8), (byte)port], token).ConfigureAwait(false);
        var head = new byte[4];
        await stream.ReadExactlyAsync(head, token).ConfigureAwait(false);
        if (head[1] != 0)
            throw new IOException($"The proxy could not connect (SOCKS error {head[1]}).");
        var skip = head[3] switch { 1 => 4, 4 => 16, 3 => -1, _ => throw new IOException("The proxy sent a malformed reply.") };
        if (skip < 0)
        {
            await stream.ReadExactlyAsync(head.AsMemory(0, 1), token).ConfigureAwait(false);
            skip = head[0];
        }
        await stream.ReadExactlyAsync(new byte[skip + 2], token).ConfigureAwait(false);
    }

    async Task HttpAsync(Stream stream, string host, IPAddress? address, int port, CancellationToken token)
    {
        var target = address?.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{host}]:{port}" : $"{host}:{port}";
        var login = proxy.User.Length > 0
            ? $"Proxy-Authorization: Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"{proxy.User}:{proxy.Password}"))}\r\n" : "";
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n{login}\r\n"), token).ConfigureAwait(false);
        var header = new StringBuilder();
        var one = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            await stream.ReadExactlyAsync(one, token).ConfigureAwait(false);
            header.Append((char)one[0]);
            if (header.Length > 8192)
                throw new IOException("The proxy sent a malformed reply.");
        }
        if (header.ToString().Split(' ') is not [_, "200", ..])
            throw new IOException("The proxy refused the connection.");
    }

    public ITcpAcceptor ListenTcp(IPEndPoint local) => throw new NetworkBlockedException("Incoming connections are not available through a proxy.");
    public IDatagramChannel BindUdp(IPEndPoint local) => throw new NetworkBlockedException("UDP is not available through a proxy.");

    public Task<string> ResolveNameAsync(IPAddress address, CancellationToken token) => inner.ResolveNameAsync(address, token);

    /// <summary>Uses the inner network's resolver, which is the tunnel's own DNS whenever a tunnel is in use.</summary>
    public Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, CancellationToken token) => inner.ResolveAsync(host, family, token);
}
