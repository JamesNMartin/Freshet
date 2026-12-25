using System.Net;

namespace WinTorrent.Network;

static class VpnDns
{
    /// <summary>Quad9 and Cloudflare, for tunnels whose provider names no server. They are asked through the tunnel.</summary>
    public static readonly IPAddress[] Public = [IPAddress.Parse("9.9.9.9"), IPAddress.Parse("1.1.1.1")];
}
