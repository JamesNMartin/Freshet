using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace WinTorrent.Network.WireGuard;

/// <summary>
/// A WireGuard configuration as providers hand them out. Commands in it are never run, and "AllowedIPs" only matters for
/// whether the tunnel has IPv6: torrents have no other route, so everything goes in.
/// </summary>
public sealed record WireGuardFile(byte[] PrivateKey, byte[] PeerPublicKey, byte[]? PresharedKey, string Host, int Port, int Keepalive, TunnelAddresses Addresses)
{
    static VpnException Bad(string message) => new("BAD_FILE", message);

    public static bool Looks(string text) => text.Contains("[Interface]", StringComparison.OrdinalIgnoreCase);

    public static WireGuardFile Parse(string text)
    {
        var own = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var peer = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var section = own;
        var peers = 0;
        foreach (var raw in text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0 || line.StartsWith(';'))
                continue;
            if (line.StartsWith('['))
            {
                section = line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase) ? peer : own;
                peers += section == peer ? 1 : 0;
                continue;
            }
            if (line.IndexOf('=') is var at and > 0)
            {
                var (key, value) = (line[..at].Trim(), line[(at + 1)..].Trim());
                section[key] = section.TryGetValue(key, out var before) ? before + "," + value : value; // lists may be split over lines
            }
        }
        if (peers != 1)
            throw Bad(peers == 0 ? "The file does not name a server to connect to." : "The file describes several peers. Only files with one server are supported.");
        if (own.Keys.Any(k => k.ToUpperInvariant() is "JC" or "JMIN" or "JMAX" or "S1" or "S2" or "H1" or "H2" or "H3" or "H4"))
            throw Bad("This file is for AmneziaWG, a modified WireGuard that is not supported. Ask your provider for a standard WireGuard file.");

        if (!peer.TryGetValue("Endpoint", out var endpoint) || endpoint.LastIndexOf(':') is not (> 0 and var colon)
            || !int.TryParse(endpoint[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            throw Bad("The file has no valid server address (\"Endpoint\").");

        IPAddress? v4 = null, v6 = null;
        foreach (var item in List(own, "Address"))
            if (IPAddress.TryParse(item.Split('/')[0], out var address))
                _ = address.AddressFamily == AddressFamily.InterNetwork ? v4 ??= address : v6 ??= address;
        var allowed = List(peer, "AllowedIPs");
        if (allowed.Length > 0 && !allowed.Any(a => a.Contains(':')))
            v6 = null;
        if (v4 is null && v6 is null)
            throw Bad("The file has no tunnel address (\"Address\").");
        IPAddress[] dns = [.. List(own, "DNS").Select(d => IPAddress.TryParse(d, out var server) ? server : null).OfType<IPAddress>()];
        var mtu = own.TryGetValue("MTU", out var size) && int.TryParse(size, out var number) ? Math.Clamp(number, 1280, 1420) : 1380;
        return new WireGuardFile(
            Key(own, "PrivateKey", true)!, Key(peer, "PublicKey", true)!, Key(peer, "PresharedKey", false),
            endpoint[..colon].Trim('[', ']'), port,
            peer.TryGetValue("PersistentKeepalive", out var keepalive) && int.TryParse(keepalive, out var seconds) && seconds > 0 ? seconds : 25,
            new TunnelAddresses(v4, v6, dns.Length > 0 ? dns : VpnDns.Public, mtu));
    }

    static string[] List(Dictionary<string, string> section, string key)
        => section.TryGetValue(key, out var value) ? value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [];

    static byte[]? Key(Dictionary<string, string> section, string name, bool required)
    {
        if (!section.TryGetValue(name, out var text))
            return required ? throw Bad($"The file has no \"{name}\".") : null;
        var key = new byte[33];
        return Convert.TryFromBase64String(text, key, out var length) && length == 32 ? key[..32] : throw Bad($"The \"{name}\" in the file is not a valid key.");
    }
}
