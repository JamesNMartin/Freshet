using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinTorrent.Network.Mullvad;

public sealed record MullvadDevice(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("pubkey")] string PublicKey,
    [property: JsonPropertyName("ipv4_address")] string IPv4,
    [property: JsonPropertyName("ipv6_address")] string IPv6,
    [property: JsonPropertyName("created")] DateTimeOffset? Created);

public sealed record MullvadRelay(string Hostname, string CountryCode, string Country, string City, string CityCode, IPAddress Address, byte[] PublicKey, int Weight, bool Owned);

public sealed record RelayList(IReadOnlyList<MullvadRelay> Relays, IPAddress DnsIPv4, IPAddress? DnsIPv6, IReadOnlyList<(int From, int To)> Ports);

public sealed class MullvadException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Mullvad's account and relay API. These calls go to api.mullvad.net over the normal connection, since they are what
/// makes a tunnel possible. They carry nothing about torrents.
/// </summary>
public sealed class MullvadApi : IDisposable
{
    readonly HttpClient http;
    string? token;
    string? tokenAccount;
    DateTimeOffset tokenExpiry;

    public MullvadApi(HttpMessageHandler? handler = null)
    {
        http = new HttpClient(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
        {
            BaseAddress = new Uri("https://api.mullvad.net/"),
            Timeout = TimeSpan.FromSeconds(20),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WinTorrent/0.1");
    }

    public static string NormalizeAccount(string input) => new(input.Where(char.IsAsciiDigit).ToArray());

    sealed record TokenReply([property: JsonPropertyName("access_token")] string Token, [property: JsonPropertyName("expiry")] DateTimeOffset Expiry);
    sealed record AccountReply([property: JsonPropertyName("expiry")] DateTimeOffset Expiry);

    async Task<string> GetTokenAsync(string account, CancellationToken cancel)
    {
        if (token is not null && tokenAccount == account && tokenExpiry > DateTimeOffset.UtcNow.AddMinutes(1))
            return token;
        using var response = await http.PostAsJsonAsync("auth/v1/token", new { account_number = account }, cancel).ConfigureAwait(false);
        await ThrowOnErrorAsync(response, cancel).ConfigureAwait(false);
        var reply = (await response.Content.ReadFromJsonAsync<TokenReply>(cancel).ConfigureAwait(false))!;
        (token, tokenAccount, tokenExpiry) = (reply.Token, account, reply.Expiry);
        return token;
    }

    async Task<HttpResponseMessage> SendAsync(string account, HttpMethod method, string path, object? body, CancellationToken cancel)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(account, cancel).ConfigureAwait(false));
            if (body is not null)
                request.Content = JsonContent.Create(body);
            var response = await http.SendAsync(request, cancel).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                token = null;
                response.Dispose();
                continue;
            }
            try
            {
                await ThrowOnErrorAsync(response, cancel).ConfigureAwait(false);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    public async Task<DateTimeOffset> GetExpiryAsync(string account, CancellationToken cancel)
    {
        using var response = await SendAsync(account, HttpMethod.Get, "accounts/v1/accounts/me", null, cancel).ConfigureAwait(false);
        return (await response.Content.ReadFromJsonAsync<AccountReply>(cancel).ConfigureAwait(false))!.Expiry;
    }

    public async Task<IReadOnlyList<MullvadDevice>> GetDevicesAsync(string account, CancellationToken cancel)
    {
        using var response = await SendAsync(account, HttpMethod.Get, "accounts/v1/devices", null, cancel).ConfigureAwait(false);
        return (await response.Content.ReadFromJsonAsync<List<MullvadDevice>>(cancel).ConfigureAwait(false))!;
    }

    public async Task<MullvadDevice> AddDeviceAsync(string account, byte[] publicKey, CancellationToken cancel)
    {
        var body = new { pubkey = Convert.ToBase64String(publicKey), hijack_dns = false };
        using var response = await SendAsync(account, HttpMethod.Post, "accounts/v1/devices", body, cancel).ConfigureAwait(false);
        return (await response.Content.ReadFromJsonAsync<MullvadDevice>(cancel).ConfigureAwait(false))!;
    }

    public async Task RemoveDeviceAsync(string account, string deviceId, CancellationToken cancel)
        => (await SendAsync(account, HttpMethod.Delete, $"accounts/v1/devices/{Uri.EscapeDataString(deviceId)}", null, cancel).ConfigureAwait(false)).Dispose();

    public async Task<string> GetRelayJsonAsync(CancellationToken cancel)
    {
        using var response = await http.GetAsync("app/v1/relays", cancel).ConfigureAwait(false);
        await ThrowOnErrorAsync(response, cancel).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
    }

    public static RelayList ParseRelays(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var locations = root.GetProperty("locations").EnumerateObject().ToDictionary(p => p.Name, p => (
            Country: p.Value.GetProperty("country").GetString()!, City: p.Value.GetProperty("city").GetString()!));
        var wireguard = root.GetProperty("wireguard");
        var relays = new List<MullvadRelay>();
        foreach (var relay in wireguard.GetProperty("relays").EnumerateArray())
        {
            var location = relay.GetProperty("location").GetString()!;
            if (!relay.GetProperty("active").GetBoolean() || !locations.TryGetValue(location, out var place))
                continue;
            relays.Add(new MullvadRelay(
                relay.GetProperty("hostname").GetString()!,
                location.Split('-')[0], place.Country, place.City, location,
                IPAddress.Parse(relay.GetProperty("ipv4_addr_in").GetString()!),
                Convert.FromBase64String(relay.GetProperty("public_key").GetString()!),
                relay.TryGetProperty("weight", out var weight) ? weight.GetInt32() : 1,
                relay.TryGetProperty("owned", out var owned) && owned.GetBoolean()));
        }
        var ports = wireguard.GetProperty("port_ranges").EnumerateArray().Select(r => (r[0].GetInt32(), r[1].GetInt32())).ToList();
        return new RelayList(relays,
            IPAddress.Parse(wireguard.GetProperty("ipv4_gateway").GetString()!),
            wireguard.TryGetProperty("ipv6_gateway", out var v6) ? IPAddress.Parse(v6.GetString()!) : null,
            ports);
    }

    static async Task ThrowOnErrorAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        if (response.IsSuccessStatusCode)
            return;
        var code = "";
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
            foreach (var name in (string[])["code", "type"])
                if (code.Length == 0 && document.RootElement.TryGetProperty(name, out var value))
                    code = value.GetString() ?? "";
        }
        catch (JsonException)
        {
        }
        throw new MullvadException(code, code switch
        {
            "INVALID_ACCOUNT" => "Mullvad does not recognise that account number.",
            "MAX_DEVICES_REACHED" => "This Mullvad account already has its maximum number of devices. Remove one to continue.",
            "PUBKEY_IN_USE" => "Mullvad already has this device key. Try signing in again.",
            "INVALID_ACCESS_TOKEN" => "Mullvad rejected the session. Try signing in again.",
            _ when response.StatusCode == HttpStatusCode.TooManyRequests => "Mullvad is rate limiting sign-ins. Wait a few minutes and try again.",
            _ => $"Mullvad returned an error ({(int)response.StatusCode} {code}).",
        });
    }

    public void Dispose() => http.Dispose();
}
