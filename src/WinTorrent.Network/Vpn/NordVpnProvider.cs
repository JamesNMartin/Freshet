using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network.Vpn;

/// <summary>NordVPN over WireGuard, which it calls NordLynx. An access token is exchanged once for the account's key.</summary>
sealed class NordVpnProvider(SavedVpn saved, HttpClient http, string folder) : VpnProvider(saved)
{
    const string Api = "https://api.nordvpn.com/";
    const int WireGuardTechnology = 35, PeerToPeerGroup = 15;

    static readonly TunnelAddresses Inside = new(IPAddress.Parse("10.5.0.2"), null, [IPAddress.Parse("103.86.96.100"), IPAddress.Parse("103.86.99.100")]);
    readonly ServerCache cache = new(Path.Combine(folder, "servers-nordvpn.json"));

    public static async Task<SavedVpn> SignInAsync(string id, HttpClient http, string accessToken, CancellationToken token)
    {
        accessToken = accessToken.Trim();
        if (accessToken.Length < 32 || !accessToken.All(char.IsAsciiLetterOrDigit))
            throw new VpnException(VpnException.SignInRejected, "That is not a NordVPN access token. It is a long row of letters and digits that you create in your Nord Account.");
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + "v1/users/services/credentials");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("token:" + accessToken)));
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new VpnException(VpnException.SignInRejected, "NordVPN did not accept this access token. It may have expired, so create a new one in your Nord Account.");
        if (!response.IsSuccessStatusCode)
            throw new VpnException("API", $"NordVPN returned an error ({(int)response.StatusCode}). Try again later.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        var key = document.RootElement.TryGetProperty("nordlynx_private_key", out var value) ? value.GetString() : null;
        var decoded = new byte[33];
        if (key is null || !Convert.TryFromBase64String(key, decoded, out var length) || length != 32)
            throw new VpnException("API", "NordVPN did not return a key. Check that your subscription is active.");
        // The token has done its job and is not kept.
        return new SavedVpn(id, VpnKind.NordVpn, "NordVPN") { PrivateKey = key };
    }

    public override Task<IReadOnlyList<VpnServer>> GetServersAsync(CancellationToken token) => cache.GetAsync(async () =>
    {
        await using var stream = await http.GetStreamAsync(Api + $"v2/servers?limit=0&filters[servers_technologies][identifier]=wireguard_udp", token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        return ParseServers(document.RootElement);
    }, token);

    /// <summary>Only servers that NordVPN sets aside for file sharing are used.</summary>
    internal static IReadOnlyList<VpnServer> ParseServers(JsonElement root)
    {
        var places = root.GetProperty("locations").EnumerateArray().ToDictionary(l => l.GetProperty("id").GetInt32(), l =>
        {
            var country = l.GetProperty("country");
            var city = country.GetProperty("city");
            var code = country.GetProperty("code").GetString()!.ToLowerInvariant();
            return (Code: code, Country: country.GetProperty("name").GetString()!, CityCode: $"{code}-{city.GetProperty("dns_name").GetString()}", City: city.GetProperty("name").GetString()!);
        });
        var servers = new List<VpnServer>();
        foreach (var server in root.GetProperty("servers").EnumerateArray())
        {
            if (server.GetProperty("status").GetString() != "online" || !server.GetProperty("group_ids").EnumerateArray().Any(g => g.GetInt32() == PeerToPeerGroup))
                continue;
            string? key = null;
            foreach (var technology in server.GetProperty("technologies").EnumerateArray())
                if (technology.GetProperty("id").GetInt32() == WireGuardTechnology && technology.GetProperty("status").GetString() == "online" && technology.TryGetProperty("metadata", out var metadata))
                    foreach (var item in metadata.EnumerateArray())
                        if (item.GetProperty("name").GetString() == "public_key")
                            key = item.GetProperty("value").GetString();
            var place = server.GetProperty("location_ids").EnumerateArray().Select(l => places.GetValueOrDefault(l.GetInt32())).FirstOrDefault(p => p.Code is not null);
            if (key is null || place.Code is null || !IPAddress.TryParse(server.GetProperty("station").GetString(), out var address))
                continue;
            servers.Add(new VpnServer(server.GetProperty("hostname").GetString()!.Split('.')[0], place.Code, place.Country, place.CityCode, place.City,
                address.ToString(), key, Math.Max(1, 100 - server.GetProperty("load").GetInt32())));
        }
        return servers;
    }

    public override Task<ITunnelLink> CreateLinkAsync(VpnServer server, int failures, CancellationToken token)
        => Task.FromResult<ITunnelLink>(new WireGuardPeer(
            new WireGuardConfig(Convert.FromBase64String(Saved.PrivateKey!), Convert.FromBase64String(server.PublicKey), new IPEndPoint(IPAddress.Parse(server.Address), 51820)), Inside));

    public override Task<string?> ExplainSilenceAsync(CancellationToken token)
        => Task.FromResult<string?>("The NordVPN server did not answer. Trying another one. If this keeps happening, your subscription or key may have ended: remove NordVPN here and sign in again.");
}
