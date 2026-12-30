namespace Peerwave.Network.Vpn;

/// <summary>One place to connect to. The country is empty for servers that come from a file, whose name is then the city.</summary>
public sealed record VpnServer(string Id, string CountryCode, string Country, string CityCode, string City, string Address = "", string PublicKey = "", int Weight = 1)
{
    public string Label => Country.Length == 0 ? City : City.Length == 0 ? Country : $"{City}, {Country}";
}

/// <summary>What the internet sees at the far end of the tunnel. The address is empty if it could not be checked.</summary>
/// <param name="Verified">Whether the provider recognised the address as its own, or null if it was not asked.</param>
public sealed record ExitInfo(string Address, string? Country, string? City, bool? Verified);

public enum VpnState { SignedOut, Disconnected, Connecting, Connected, Reconnecting }

public sealed record VpnStatus(VpnState State, string? Message, VpnServer? Server, ExitInfo? Exit);

/// <summary>A WireGuard or OpenVPN configuration file, complete with any keys it needs.</summary>
public sealed record VpnFile(string Name, string Text);

/// <summary>Saved as numbers, so the order must not change. <see cref="NordVpn"/> is a sign-in from version 0.7 or earlier that can only be removed.</summary>
public enum VpnKind { Mullvad, NordVpn, PrivateInternetAccess, Files }
