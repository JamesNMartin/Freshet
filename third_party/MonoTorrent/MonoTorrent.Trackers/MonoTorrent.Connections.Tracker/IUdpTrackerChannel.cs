// WinTorrent patch: see PATCHES.md. Lets the host application own the datagram socket used for UDP trackers.
using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MonoTorrent.Connections.Tracker
{
    public interface IUdpTrackerChannel : IDisposable
    {
        Task SendAsync (ReadOnlyMemory<byte> datagram, CancellationToken token);
        Task<byte[]> ReceiveAsync (CancellationToken token);
    }

    public delegate Task<IUdpTrackerChannel> UdpTrackerChannelCreator (string host, int port, AddressFamily family, CancellationToken token);

    sealed class SocketUdpTrackerChannel : IUdpTrackerChannel
    {
        readonly UdpClient client;

        SocketUdpTrackerChannel (UdpClient client) => this.client = client;

        public static Task<IUdpTrackerChannel> CreateAsync (string host, int port, AddressFamily family, CancellationToken token)
            => Task.Run<IUdpTrackerChannel> (() => {
                var client = new UdpClient (family);
                try {
                    client.Connect (host, port);
                    return new SocketUdpTrackerChannel (client);
                } catch {
                    client.Dispose ();
                    throw;
                }
            }, token);

        public async Task SendAsync (ReadOnlyMemory<byte> datagram, CancellationToken token)
            => await client.SendAsync (datagram, token).ConfigureAwait (false);

        public async Task<byte[]> ReceiveAsync (CancellationToken token)
            => (await client.ReceiveAsync (token).ConfigureAwait (false)).Buffer;

        public void Dispose () => client.Dispose ();
    }
}
