using System.Net;

namespace WinTorrent.Network;

/// <summary>Handles one IP packet. The memory is only valid during the call.</summary>
delegate void PacketHandler(Span<byte> packet);

/// <summary>What the inside of a tunnel looks like. OpenVPN and some providers only decide this while connecting.</summary>
public sealed record TunnelAddresses(IPAddress? IPv4, IPAddress? IPv6, IPAddress[] DnsServers, int Mtu = 1380);

/// <summary>
/// One encrypted connection to a VPN server, whatever the protocol. Decrypted IP packets go to <see cref="PacketReceived"/>
/// inside this process and nowhere else: no network adapter is created and no system route is touched.
/// </summary>
interface ITunnelLink : IDisposable
{
    PacketHandler? PacketReceived { get; set; }

    /// <summary>True while the server is believed to be listening. False makes the tunnel refuse all traffic.</summary>
    bool IsAlive { get; }

    long BytesSent { get; }
    long BytesReceived { get; }

    /// <summary><see cref="Environment.TickCount64"/> of the latest key exchange, or null if there has been none.</summary>
    long? LastHandshakeAt { get; }

    /// <summary>Connects and agrees on keys. Returns the addresses to use, or null to keep the ones already set.</summary>
    Task<TunnelAddresses?> OpenAsync(CancellationToken token);

    /// <summary>
    /// Encrypts and sends the IP packet at <paramref name="offset"/>. The callee may overwrite the buffer, including
    /// <see cref="Stack.UserspaceStack.PacketOffset"/> bytes before the packet, and must not keep it.
    /// </summary>
    void Send(byte[] buffer, int offset, int length);
}
