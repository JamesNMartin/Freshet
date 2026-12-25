using System.Net;
using WinTorrent.Network.OpenVpn;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network.Vpn;

/// <summary>Any other VPN, described by files the user brought along. Every file is one location.</summary>
sealed class FileProvider(SavedVpn saved) : VpnProvider(saved)
{
    public override TimeSpan Timeout => TimeSpan.FromSeconds(25); // OpenVPN needs several round trips

    public override Task<IReadOnlyList<VpnServer>> GetServersAsync(CancellationToken token)
        => Task.FromResult<IReadOnlyList<VpnServer>>([.. Saved.Files.Select(f => new VpnServer(f.Name, "", "", "", f.Name))]);

    public override async Task<ITunnelLink> CreateLinkAsync(VpnServer server, int failures, CancellationToken token)
    {
        var file = Saved.Files.First(f => f.Name == server.Id);
        if (WireGuardFile.Looks(file.Text))
        {
            var wireGuard = WireGuardFile.Parse(file.Text);
            var address = await ResolveAsync(wireGuard.Host, token).ConfigureAwait(false);
            return new WireGuardPeer(new WireGuardConfig(wireGuard.PrivateKey, wireGuard.PeerPublicKey, new IPEndPoint(address, wireGuard.Port), wireGuard.PresharedKey, wireGuard.Keepalive), wireGuard.Addresses);
        }
        var profile = OpenVpnProfile.Parse(file.Text);
        var remote = profile.Remotes[profile.RemoteRandom ? Random.Shared.Next(profile.Remotes.Count) : failures % profile.Remotes.Count];
        var endpoint = new IPEndPoint(await ResolveAsync(remote.Host, token).ConfigureAwait(false), remote.Port);
        var (user, password) = profile.OwnLogin ?? (Saved.User, Saved.Password);
        return new OpenVpnLink(profile, endpoint, remote.Tcp, user, password);
    }
}
