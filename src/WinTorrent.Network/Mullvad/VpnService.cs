using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network.Mullvad;

public enum VpnState { SignedOut, Disconnected, Connecting, Connected, Reconnecting }

/// <summary>What the internet sees at the far end of the tunnel, according to Mullvad's own checker.</summary>
public sealed record ExitInfo(string Address, string? Country, string? City, bool IsMullvad);

public sealed record VpnStatus(VpnState State, string? Message, MullvadRelay? Relay, ExitInfo? Exit);

/// <summary>Owns the Mullvad login and keeps the in-app tunnel up for as long as the user wants it.</summary>
public sealed class VpnService : IAsyncDisposable
{
    static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(12);

    readonly MullvadApi api;
    readonly CredentialVault vault;
    readonly string relayCache;
    readonly SemaphoreSlim gate = new(1, 1);
    MullvadCredentials? credentials;
    RelayList? relays;
    CancellationTokenSource? session;
    Task supervisor = Task.CompletedTask;

    public VpnService(string dataDirectory, MullvadApi? api = null)
    {
        this.api = api ?? new MullvadApi();
        vault = new CredentialVault(Path.Combine(dataDirectory, "vpn.dat"));
        relayCache = Path.Combine(dataDirectory, "relays.json");
        credentials = vault.Load();
        if (credentials is not null)
        {
            Tunnel = CreateTunnel(credentials);
            Status = new VpnStatus(VpnState.Disconnected, null, null, null);
        }
    }

    public VpnStatus Status { get; private set; } = new(VpnState.SignedOut, null, null, null);
    public event Action<VpnStatus>? StatusChanged;

    /// <summary>Raised when signing in or out replaces <see cref="Tunnel"/>, because the tunnel address belongs to the device.</summary>
    public event Action? TunnelReplaced;

    public TunnelNetwork? Tunnel { get; private set; }
    public bool IsSignedIn => credentials is not null;
    public string? DeviceName => credentials?.DeviceName;
    public DateTimeOffset? AccountExpiry { get; private set; }

    /// <summary>Two letter country, "xx-yyy" city code or full relay host name. Empty picks the user's own region if possible.</summary>
    public string Location { get; set; } = "";

    void Publish(VpnState state, string? message = null, MullvadRelay? relay = null, ExitInfo? exit = null)
    {
        Status = new VpnStatus(state, message, relay, exit);
        StatusChanged?.Invoke(Status);
    }

    static IPAddress Address(string cidr) => IPAddress.Parse(cidr.Split('/')[0]);

    static TunnelNetwork CreateTunnel(MullvadCredentials c)
        => new(Address(c.IPv4), Address(c.IPv6), [IPAddress.Parse("10.64.0.1")]);

    // ---- Account ----------------------------------------------------------------------------------------------

    /// <summary>Signs in and registers this app as a device. Throws <see cref="MullvadException"/> with a readable reason.</summary>
    public async Task SignInAsync(string accountInput, CancellationToken token = default)
    {
        var account = MullvadApi.NormalizeAccount(accountInput);
        if (account.Length != 16)
            throw new MullvadException("INVALID_ACCOUNT", "A Mullvad account number has 16 digits.");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (credentials is not null)
                throw new InvalidOperationException("Already signed in.");
            var expiry = await api.GetExpiryAsync(account, token).ConfigureAwait(false);
            var privateKey = WireGuardCrypto.GeneratePrivateKey();
            var device = await api.AddDeviceAsync(account, WireGuardCrypto.PublicKey(privateKey), token).ConfigureAwait(false);
            var created = new MullvadCredentials(account, device.Id, device.Name, Convert.ToBase64String(privateKey), device.IPv4, device.IPv6);
            vault.Save(created);
            credentials = created;
            AccountExpiry = expiry;
            Tunnel = CreateTunnel(created);
        }
        finally
        {
            gate.Release();
        }
        Publish(VpnState.Disconnected);
        TunnelReplaced?.Invoke();
    }

    /// <summary>Lists the devices of an account that is full, so that the user can choose one to remove.</summary>
    public Task<IReadOnlyList<MullvadDevice>> GetDevicesAsync(string account, CancellationToken token = default)
        => api.GetDevicesAsync(MullvadApi.NormalizeAccount(account), token);

    public Task RemoveDeviceAsync(string account, string deviceId, CancellationToken token = default)
        => api.RemoveDeviceAsync(MullvadApi.NormalizeAccount(account), deviceId, token);

    /// <summary>Disconnects, removes this device from the account and forgets the login.</summary>
    public async Task SignOutAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        if (credentials is not { } old)
            return;
        credentials = null;
        vault.Clear();
        var tunnel = Tunnel;
        Tunnel = null;
        AccountExpiry = null;
        Publish(VpnState.SignedOut);
        TunnelReplaced?.Invoke();
        tunnel?.Dispose();
        try
        {
            await api.RemoveDeviceAsync(old.Account, old.DeviceId, default).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MullvadException or HttpRequestException or OperationCanceledException)
        {
            Publish(VpnState.SignedOut, $"Signed out here, but the device \"{old.DeviceName}\" could not be removed from your Mullvad account. You can remove it on mullvad.net.");
        }
    }

    public async Task RefreshAccountAsync(CancellationToken token = default)
    {
        if (credentials is { } c)
        {
            AccountExpiry = await api.GetExpiryAsync(c.Account, token).ConfigureAwait(false);
            StatusChanged?.Invoke(Status);
        }
    }

    // ---- Relays -----------------------------------------------------------------------------------------------

    public async Task<RelayList> GetRelaysAsync(CancellationToken token = default)
    {
        if (relays is not null)
            return relays;
        if (File.Exists(relayCache) && DateTime.UtcNow - File.GetLastWriteTimeUtc(relayCache) < TimeSpan.FromHours(12))
        {
            try
            {
                return relays = MullvadApi.ParseRelays(await File.ReadAllTextAsync(relayCache, token).ConfigureAwait(false));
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
            Directory.CreateDirectory(Path.GetDirectoryName(relayCache)!);
            await File.WriteAllTextAsync(relayCache, json, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or MullvadException && File.Exists(relayCache))
        {
            relays = MullvadApi.ParseRelays(await File.ReadAllTextAsync(relayCache, token).ConfigureAwait(false));
        }
        return relays;
    }

    internal static MullvadRelay PickRelay(RelayList list, string location, MullvadRelay? avoid)
    {
        var wanted = location.Length > 0 ? location : RegionInfo.CurrentRegion.TwoLetterISORegionName.ToLowerInvariant();
        var matches = list.Relays.Where(r => r.Hostname == wanted || r.CityCode == wanted || r.CountryCode == wanted).ToList();
        if (matches.Count == 0)
        {
            // An explicit choice is never silently replaced by another country; only the automatic one may fall back.
            if (location.Length > 0)
                throw new MullvadException("NO_RELAY", $"No Mullvad server is available for \"{location}\". Choose another location.");
            matches = list.Relays.ToList();
        }
        if (matches.Count > 1)
            matches.RemoveAll(r => r.Hostname == avoid?.Hostname);
        var total = matches.Sum(r => Math.Max(1, r.Weight));
        var pick = Random.Shared.Next(total);
        foreach (var relay in matches)
            if ((pick -= Math.Max(1, relay.Weight)) < 0)
                return relay;
        return matches[^1];
    }

    // ---- Connection -------------------------------------------------------------------------------------------

    public async Task ConnectAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        if (credentials is not { } login || Tunnel is not { } tunnel)
            throw new MullvadException("SIGNED_OUT", "Sign in to Mullvad first.");
        session = new CancellationTokenSource();
        Publish(VpnState.Connecting);
        supervisor = Task.Run(() => SuperviseAsync(login, tunnel, session.Token));
    }

    public async Task DisconnectAsync()
    {
        var old = Interlocked.Exchange(ref session, null);
        if (old is null)
            return;
        await old.CancelAsync().ConfigureAwait(false);
        await supervisor.ConfigureAwait(false);
        old.Dispose();
        Tunnel?.Disconnect();
        Publish(VpnState.Disconnected);
    }

    async Task SuperviseAsync(MullvadCredentials login, TunnelNetwork tunnel, CancellationToken token)
    {
        MullvadRelay? relay = null;
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var list = await GetRelaysAsync(token).ConfigureAwait(false);
                relay = PickRelay(list, Location, relay);
                Publish(failures == 0 && Status.State == VpnState.Connecting ? VpnState.Connecting : VpnState.Reconnecting, Status.Message, relay);
                var range = failures == 0 ? (51820, 51820) : list.Ports[Random.Shared.Next(list.Ports.Count)];
                var port = Random.Shared.Next(range.Item1, range.Item2 + 1);
                await tunnel.ConnectAsync(
                    new WireGuardConfig(Convert.FromBase64String(login.PrivateKey), relay.PublicKey, new IPEndPoint(relay.Address, port)),
                    HandshakeTimeout, token).ConfigureAwait(false);

                failures = 0;
                Publish(VpnState.Connected, null, relay);
                _ = CheckExitAsync(tunnel, relay, token);
                await WatchAsync(tunnel, token).ConfigureAwait(false);
                Publish(VpnState.Reconnecting, "The VPN server stopped answering. Torrent traffic is blocked until it reconnects.", relay);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failures++;
                var reason = ex is TimeoutException ? await ExplainSilenceAsync(login, token).ConfigureAwait(false) : ex.Message;
                Publish(VpnState.Reconnecting, reason, relay);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(failures, 6))), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>A relay never says why it ignores a key, so ask the account API whether the login itself is the problem.</summary>
    async Task<string> ExplainSilenceAsync(MullvadCredentials login, CancellationToken token)
    {
        try
        {
            AccountExpiry = await api.GetExpiryAsync(login.Account, token).ConfigureAwait(false);
            if (AccountExpiry < DateTimeOffset.UtcNow)
                return "Your Mullvad account has no time left. Add time on mullvad.net.";
            if ((await api.GetDevicesAsync(login.Account, token).ConfigureAwait(false)).All(d => d.Id != login.DeviceId))
                return "This device was removed from your Mullvad account. Sign out and sign in again.";
        }
        catch (Exception ex) when (ex is MullvadException or HttpRequestException or OperationCanceledException)
        {
        }
        return "The VPN server did not answer. Trying another one.";
    }

    static async Task WatchAsync(TunnelNetwork tunnel, CancellationToken token)
    {
        // Keys renew every two minutes and expire after three, at which point the tunnel reports that it is not ready.
        while (tunnel.IsReady)
            await Task.Delay(1000, token).ConfigureAwait(false);
    }

    async Task CheckExitAsync(TunnelNetwork tunnel, MullvadRelay relay, CancellationToken token)
    {
        try
        {
            using var http = tunnel.CreateHttpClient(AddressFamily.InterNetwork);
            using var document = JsonDocument.Parse(await http.GetStringAsync("https://am.i.mullvad.net/json", token).ConfigureAwait(false));
            var root = document.RootElement;
            var exit = new ExitInfo(
                root.GetProperty("ip").GetString()!,
                root.TryGetProperty("country", out var country) ? country.GetString() : null,
                root.TryGetProperty("city", out var city) ? city.GetString() : null,
                root.TryGetProperty("mullvad_exit_ip", out var mullvad) && mullvad.GetBoolean());
            if (Status is { State: VpnState.Connected } && Status.Relay == relay)
                Publish(VpnState.Connected, null, relay, exit);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException or SocketException)
        {
            // Informational only. The tunnel is judged by its handshakes, not by this web page.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        Tunnel?.Dispose();
        api.Dispose();
    }
}
