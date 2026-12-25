using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using WinTorrent.Network;

namespace WinTorrent.Core.Search;

/// <summary>
/// Lets a child process use the torrent network. It accepts only CONNECT, only from this computer, and only with a token that
/// is new for every run, so other programs cannot borrow the tunnel.
/// </summary>
sealed class LoopbackProxy : IDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource stop = new();
    readonly ITorrentNetwork network;

    public LoopbackProxy(ITorrentNetwork network)
    {
        this.network = network;
        listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    async Task AcceptAsync()
    {
        try
        {
            while (true)
                _ = ServeAsync(await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var local = client.GetStream();
                var lines = await ReadHeadAsync(local).ConfigureAwait(false);
                var request = lines[0].Split(' ');
                var authorised = lines.Any(l => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(l), Encoding.ASCII.GetBytes($"Proxy-Authorization: Bearer {Token}")));
                var colon = request.Length > 1 ? request[1].LastIndexOf(':') : -1;
                if (!authorised || request[0] != "CONNECT" || colon <= 0 || !int.TryParse(request[1][(colon + 1)..], out var port))
                {
                    await ReplyAsync(local, "403 Forbidden").ConfigureAwait(false);
                    return;
                }
                Stream remote;
                try
                {
                    remote = await network.ConnectHostAsync(request[1][..colon], port, AddressFamily.Unspecified, stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or SocketException or TimeoutException)
                {
                    await ReplyAsync(local, "502 " + ex.Message.ReplaceLineEndings(" ")).ConfigureAwait(false);
                    return;
                }
                await using (remote)
                {
                    await ReplyAsync(local, "200 OK").ConfigureAwait(false);
                    await Task.WhenAny(local.CopyToAsync(remote, stop.Token), remote.CopyToAsync(local, stop.Token)).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    static Task ReplyAsync(Stream stream, string status) => stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\n\r\n")).AsTask();

    async Task<string[]> ReadHeadAsync(Stream stream)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (head.Count < 8192)
        {
            await stream.ReadExactlyAsync(one, stop.Token).ConfigureAwait(false);
            head.Add(one[0]);
            if (head.Count >= 4 && head[^1] == '\n' && head[^2] == '\r' && head[^3] == '\n')
                return Encoding.UTF8.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        }
        throw new IOException("The request was too long.");
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
    }
}
