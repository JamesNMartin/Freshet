using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network.Vpn;

/// <summary>Private Internet Access over WireGuard. Every connection registers a new key with the chosen server.</summary>
sealed class PiaProvider(SavedVpn saved, HttpClient http, HttpMessageHandler? standIn, string folder) : VpnProvider(saved)
{
    static readonly X509Certificate2 Authority = LoadAuthority();
    readonly ServerCache cache = new(Path.Combine(folder, "servers-pia.json"));
    string? session;
    DateTime sessionEnds;

    static X509Certificate2 LoadAuthority()
    {
        using var stream = typeof(PiaProvider).Assembly.GetManifestResourceStream("pia-ca.crt")!;
        using var reader = new StreamReader(stream);
        return X509Certificate2.CreateFromPem(reader.ReadToEnd());
    }

    public static async Task<SavedVpn> SignInAsync(string id, HttpClient http, string user, string password, CancellationToken token)
    {
        user = user.Trim();
        if (user.Length == 0 || password.Length == 0)
            throw new VpnException(VpnException.SignInRejected, "Enter your user name, which starts with a p, and your password.");
        await GetSessionAsync(http, user, password, token).ConfigureAwait(false);
        return new SavedVpn(id, VpnKind.PrivateInternetAccess, "Private Internet Access") { User = user, Password = password };
    }

    static async Task<string> GetSessionAsync(HttpClient http, string user, string password, CancellationToken token)
    {
        using var form = new FormUrlEncodedContent([new("username", user), new("password", password)]);
        using var response = await http.PostAsync("https://www.privateinternetaccess.com/api/client/v2/token", form, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new VpnException(VpnException.SignInRejected, "Private Internet Access did not accept this user name and password.");
        if (!response.IsSuccessStatusCode)
            throw new VpnException("API", $"Private Internet Access returned an error ({(int)response.StatusCode}). Try again later.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        return document.RootElement.TryGetProperty("token", out var value) && value.GetString() is { Length: > 0 } found ? found
            : throw new VpnException("API", "Private Internet Access did not return a session. Check that your subscription is active.");
    }

    public override Task<IReadOnlyList<VpnServer>> GetServersAsync(CancellationToken token) => cache.GetAsync(async () =>
    {
        var text = await http.GetStringAsync("https://serverlist.piaservers.net/vpninfo/servers/v6", token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(text.Split('\n')[0]); // a signature follows on the next lines
        return ParseServers(document.RootElement);
    }, token);

    internal static IReadOnlyList<VpnServer> ParseServers(JsonElement root)
    {
        var servers = new List<VpnServer>();
        foreach (var region in root.GetProperty("regions").EnumerateArray())
        {
            if (region.GetProperty("offline").GetBoolean() || !region.GetProperty("servers").TryGetProperty("wg", out var list))
                continue;
            var code = region.GetProperty("country").GetString()!.ToLowerInvariant();
            var name = region.GetProperty("name").GetString()!;
            string country;
            try
            {
                country = new RegionInfo(code).EnglishName;
            }
            catch (ArgumentException)
            {
                country = code.ToUpperInvariant();
            }
            // Many regions are called after their country, or start with its code: "Albania", "AU Sydney".
            var city = name.Equals(country, StringComparison.OrdinalIgnoreCase) ? "" : name.StartsWith(code + " ", StringComparison.OrdinalIgnoreCase) ? name[3..] : name;
            foreach (var server in list.EnumerateArray())
                servers.Add(new VpnServer(server.GetProperty("cn").GetString()!, code, country, $"{code}-{region.GetProperty("id").GetString()}", city, server.GetProperty("ip").GetString()!));
        }
        return servers;
    }

    public override async Task<ITunnelLink> CreateLinkAsync(VpnServer server, int failures, CancellationToken token)
    {
        var privateKey = WireGuardCrypto.GeneratePrivateKey();
        var publicKey = Convert.ToBase64String(WireGuardCrypto.PublicKey(privateKey));
        for (var attempt = 0; ; attempt++)
        {
            if (session is null || sessionEnds < DateTime.UtcNow)
                (session, sessionEnds) = (await GetSessionAsync(http, Saved.User!, Saved.Password!, token).ConfigureAwait(false), DateTime.UtcNow.AddHours(12));
            using var direct = ServerClient(server);
            using var reply = JsonDocument.Parse(await GetTextAsync(direct,
                $"https://{server.Id}:1337/addKey?pt={Uri.EscapeDataString(session)}&pubkey={Uri.EscapeDataString(publicKey)}", token).ConfigureAwait(false));
            var root = reply.RootElement;
            if (root.GetProperty("status").GetString() != "OK")
            {
                session = null;
                if (attempt == 0)
                    continue;
                throw new VpnException("API", "The Private Internet Access server refused the connection. Trying another one.");
            }
            IPAddress[] dns = [.. root.GetProperty("dns_servers").EnumerateArray().Select(d => IPAddress.Parse(d.GetString()!))];
            return new WireGuardPeer(
                new WireGuardConfig(privateKey, Convert.FromBase64String(root.GetProperty("server_key").GetString()!), new IPEndPoint(IPAddress.Parse(server.Address), root.GetProperty("server_port").GetInt32())),
                new TunnelAddresses(IPAddress.Parse(root.GetProperty("peer_ip").GetString()!.Split('/')[0]), null, dns.Length > 0 ? dns : VpnDns.Public));
        }
    }

    /// <summary>The address contains the session, so nothing of a failed request may end up in a message or the log.</summary>
    static async Task<string> GetTextAsync(HttpClient client, string address, CancellationToken token)
    {
        try
        {
            return await client.GetStringAsync(address, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new VpnException("NO_ANSWER", "The Private Internet Access server did not answer. Trying another one.");
        }
    }

    /// <summary>Servers are reached by address but have to prove their name with a certificate from the provider's own authority.</summary>
    internal HttpClient ServerClient(VpnServer server)
    {
        if (standIn is not null)
            return new HttpClient(standIn, disposeHandler: false);
        var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true };
        policy.CustomTrustStore.Add(Authority);
        return new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy },
            ConnectCallback = async (context, token) =>
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(IPAddress.Parse(server.Address), context.DnsEndPoint.Port), token).ConfigureAwait(false);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        }) { Timeout = TimeSpan.FromSeconds(10) };
    }
}
