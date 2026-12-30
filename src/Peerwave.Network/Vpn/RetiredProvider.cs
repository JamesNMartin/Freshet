namespace Peerwave.Network.Vpn;

/// <summary>A NordVPN sign-in saved by version 0.7 or earlier. It never connects, so torrents stay blocked, and it says what to do instead.</summary>
sealed class RetiredProvider(SavedVpn saved) : VpnProvider(saved)
{
    public override string? Unusable => "Peerwave no longer signs in to NordVPN. Add NordVPN again on the VPN page with files from your Nord Account, then remove the old sign-in.";

    public override Task<IReadOnlyList<VpnServer>> GetServersAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<VpnServer>>([]);

    public override Task<ITunnelLink> CreateLinkAsync(VpnServer server, int failures, CancellationToken token) => throw new VpnException("RETIRED", Unusable!);
}
