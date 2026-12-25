// WinTorrent patch: see PATCHES.md. Upstream resolves DHT bootstrap routers with System.Net.Dns directly,
// which cannot be redirected through Factories.
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace MonoTorrent.Connections
{
    public static class NetworkHooks
    {
        /// <summary>Resolves the host names used to bootstrap the DHT.</summary>
        public static Func<string, AddressFamily, Task<IPAddress[]>> ResolveHostAsync { get; set; } =
            (host, family) => Dns.GetHostAddressesAsync (host, family);
    }
}
