using System.Net;
using System.Text.Json;
using WinTorrent.Network.Mullvad;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network.Vpn;

sealed class MullvadProvider(SavedVpn saved, MullvadApi api, string folder) : VpnProvider(saved)
{
    readonly MullvadCredentials login = saved.Mullvad!;
    readonly string cache = Path.Combine(folder, "relays.json");
    RelayList? relays;
    DateTimeOffset? expiry;

    public override DateTimeOffset? Expiry => expiry;

    /// <summary>Checks the account and registers this app as a device. Throws <see cref="MullvadException"/> with a readable reason.</summary>
    public static async Task<SavedVpn> SignInAsync(string id, MullvadApi api, string accountInput, CancellationToken token)
    {
        var account = MullvadApi.NormalizeAccount(accountInput);
        if (account.Length != 16)
            throw new MullvadException("INVALID_ACCOUNT", "A Mullvad account number has 16 digits.");
        await api.GetExpiryAsync(account, token).ConfigureAwait(false);
        var privateKey = WireGuardCrypto.GeneratePrivateKey();
        var device = await api.AddDeviceAsync(account, WireGuardCrypto.PublicKey(privateKey), token).ConfigureAwait(false);
        return new SavedVpn(id, VpnKind.Mullvad, "Mullvad")
        {
            Mullvad = new MullvadCredentials(account, device.Id, device.Name, Convert.ToBase64String(privateKey), device.IPv4, device.IPv6),
        };
    }

    async Task<RelayList> GetRelaysAsync(CancellationToken token)
    {
        if (relays is not null)
            return relays;
        if (File.Exists(cache) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cache) < TimeSpan.FromHours(12))
        {
            try
            {
                return relays = MullvadApi.ParseRelays(await File.ReadAllTextAsync(cache, token).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException)
            {
                // Fetch a fresh copy below.
            }
        }
        try
        {
            var json = await api.GetRelayJsonAsync(token).ConfigureAwait(false);
            relays = MullvadApi.ParseRelays(json);
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(cache, json, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or MullvadException && File.Exists(cache))
        {
            relays = MullvadApi.ParseRelays(await File.ReadAllTextAsync(cache, token).ConfigureAwait(false));
        }
        return relays;
    }

    public override async Task<IReadOnlyList<VpnServer>> GetServersAsync(CancellationToken token)
        => [.. (await GetRelaysAsync(token).ConfigureAwait(false)).Relays.Select(r =>
            new VpnServer(r.Hostname, r.CountryCode, r.Country, r.CityCode, r.City, r.Address.ToString(), Convert.ToBase64String(r.PublicKey), r.Weight))];

    public override async Task<ITunnelLink> CreateLinkAsync(VpnServer server, int failures, CancellationToken token)
    {
        var ports = (await GetRelaysAsync(token).ConfigureAwait(false)).Ports;
        var range = failures == 0 ? (From: 51820, To: 51820) : ports[Random.Shared.Next(ports.Count)];
        var endpoint = new IPEndPoint(IPAddress.Parse(server.Address), Random.Shared.Next(range.From, range.To + 1));
        static IPAddress Address(string cidr) => IPAddress.Parse(cidr.Split('/')[0]);
        return new WireGuardPeer(new WireGuardConfig(Convert.FromBase64String(login.PrivateKey), Convert.FromBase64String(server.PublicKey), endpoint),
            new TunnelAddresses(Address(login.IPv4), Address(login.IPv6), [IPAddress.Parse("10.64.0.1")]));
    }

    public override async Task RefreshAsync(CancellationToken token) => expiry = await api.GetExpiryAsync(login.Account, token).ConfigureAwait(false);

    public override async Task<string?> ExplainSilenceAsync(CancellationToken token)
    {
        await RefreshAsync(token).ConfigureAwait(false);
        if (expiry < DateTimeOffset.UtcNow)
            return "Your Mullvad account has no time left. Add time on mullvad.net.";
        return (await api.GetDevicesAsync(login.Account, token).ConfigureAwait(false)).All(d => d.Id != login.DeviceId)
            ? "This device was removed from your Mullvad account. Remove Mullvad here and sign in again." : null;
    }

    public override async Task<string?> ForgetAsync()
    {
        try
        {
            await api.RemoveDeviceAsync(login.Account, login.DeviceId, default).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is VpnException or HttpRequestException or OperationCanceledException)
        {
            return $"Signed out here, but the device \"{login.DeviceName}\" could not be removed from your Mullvad account. You can remove it on mullvad.net.";
        }
    }

    public override async Task<ExitInfo> CheckExitAsync(HttpClient http, CancellationToken token)
    {
        using var document = JsonDocument.Parse(await http.GetStringAsync("https://am.i.mullvad.net/json", token).ConfigureAwait(false));
        var root = document.RootElement;
        return new ExitInfo(
            root.GetProperty("ip").GetString()!,
            root.TryGetProperty("country", out var country) ? country.GetString() : null,
            root.TryGetProperty("city", out var city) ? city.GetString() : null,
            root.TryGetProperty("mullvad_exit_ip", out var mullvad) && mullvad.GetBoolean());
    }
}
