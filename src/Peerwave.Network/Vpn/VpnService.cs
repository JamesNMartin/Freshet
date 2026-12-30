using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using Peerwave.Network.Mullvad;

namespace Peerwave.Network.Vpn;

/// <summary>Owns the VPNs the user has set up and keeps the in-app tunnel up through one of them for as long as the user wants it.</summary>
public sealed class VpnService : IAsyncDisposable
{
    const int GiveUpAfterRejections = 3;

    readonly string folder;
    readonly MullvadApi mullvad;
    readonly HttpMessageHandler? standIn;
    readonly HttpClient http;
    readonly CredentialVault vault;
    readonly SemaphoreSlim gate = new(1, 1);
    SavedVpns saved;
    VpnProvider? provider;
    CancellationTokenSource? session;
    Task supervisor = Task.CompletedTask;

    /// <param name="standIn">Answers every web request of the providers, in tests.</param>
    public VpnService(string dataDirectory, HttpMessageHandler? standIn = null)
    {
        folder = dataDirectory;
        this.standIn = standIn;
        mullvad = new MullvadApi(standIn);
        http = new HttpClient(standIn ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10), AutomaticDecompression = System.Net.DecompressionMethods.All }, standIn is null) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Peerwave/0.4");
        vault = new CredentialVault(Path.Combine(dataDirectory, "vpn.dat"));
        saved = MarkRetired(vault.Load());
        if (Active is { } active)
        {
            provider = CreateProvider(active);
            Tunnel = new TunnelNetwork();
            Status = new VpnStatus(VpnState.Disconnected, provider.Unusable, null, null);
        }
    }

    public VpnStatus Status { get; private set; } = new(VpnState.SignedOut, null, null, null);
    public event Action<VpnStatus>? StatusChanged;

    /// <summary>Raised when the first VPN is added or the last one removed, and so <see cref="Tunnel"/> appears or goes away.</summary>
    public event Action? TunnelReplaced;

    /// <summary>The one route for torrents. It stays the same when the user changes server or provider.</summary>
    public TunnelNetwork? Tunnel { get; private set; }

    public IReadOnlyList<SavedVpn> Saved => saved.Items;
    public SavedVpn? Active => saved.Items.FirstOrDefault(v => v.Id == saved.ActiveId) ?? saved.Items.FirstOrDefault();
    public bool IsSignedIn => Active is not null;
    public DateTimeOffset? AccountExpiry => provider?.Expiry;

    void Publish(VpnState state, string? message = null, VpnServer? server = null, ExitInfo? exit = null)
    {
        Status = new VpnStatus(state, message, server, exit);
        StatusChanged?.Invoke(Status);
    }

    /// <summary>Not connected, with the reason if the VPN in use can never connect.</summary>
    void PublishIdle() => Publish(VpnState.Disconnected, provider?.Unusable);

    /// <summary>Tells an old NordVPN sign-in apart from NordVPN files added since.</summary>
    static SavedVpns MarkRetired(SavedVpns all) => all with
    {
        Items = [.. all.Items.Select(v => v.Kind == VpnKind.NordVpn && v.Name.StartsWith("NordVPN", StringComparison.Ordinal) ? v with { Name = "Old NordVPN sign-in" + v.Name["NordVPN".Length..] } : v)],
    };

    VpnProvider CreateProvider(SavedVpn vpn) => vpn.Kind switch
    {
        VpnKind.Mullvad => new MullvadProvider(vpn, mullvad, folder),
        VpnKind.NordVpn => new RetiredProvider(vpn),
        VpnKind.PrivateInternetAccess => new PiaProvider(vpn, http, standIn, folder),
        _ => new FileProvider(vpn),
    };

    // ---- Setting up VPNs --------------------------------------------------------------------------------------

    /// <summary>Signs in and registers this app as a device. Throws <see cref="VpnException"/> with a readable reason.</summary>
    public Task AddMullvadAsync(string account, CancellationToken token = default)
        => AddAsync(id => MullvadProvider.SignInAsync(id, mullvad, account, token), token);

    public Task AddPrivateInternetAccessAsync(string user, string password, CancellationToken token = default)
        => AddAsync(id => PiaProvider.SignInAsync(id, http, user, password, token), token);

    public Task AddFilesAsync(string name, IReadOnlyList<VpnFile> files, string user, string password, CancellationToken token = default)
        => AddAsync(id => files.Count == 0
            ? throw new VpnException("BAD_FILE", "Choose at least one file.")
            : VpnFiles.NeedLogin(files) && (user.Length == 0 || password.Length == 0)
                ? throw new VpnException("NO_LOGIN", "These files need a user name and password. Your provider shows them next to the files.")
                : Task.FromResult(new SavedVpn(id, VpnKind.Files, name.Trim() is { Length: > 0 } given ? given : files[0].Name) { Files = files, User = user, Password = password }), token);

    async Task AddAsync(Func<string, Task<SavedVpn>> signIn, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var added = await signIn(Guid.NewGuid().ToString("N")).ConfigureAwait(false);
            if (saved.Items.Any(v => v.Name == added.Name))
                added = added with { Name = Enumerable.Range(2, 1000).Select(i => $"{added.Name} ({i})").First(n => saved.Items.All(v => v.Name != n)) };
            Store(new SavedVpns(added.Id, [.. saved.Items, added]));
            await StopAsync().ConfigureAwait(false);
            provider = CreateProvider(added);
            var first = Tunnel is null;
            Tunnel ??= new TunnelNetwork();
            PublishIdle();
            if (first)
                TunnelReplaced?.Invoke();
        }
        finally
        {
            gate.Release();
        }
    }

    void Store(SavedVpns next)
    {
        vault.Save(next);
        saved = next;
    }

    /// <summary>Switches to another VPN. Torrents stay blocked in between, and a connection that was up is made again.</summary>
    public Task UseAsync(string id) => LockedAsync(async () =>
    {
        if (Active?.Id == id || saved.Items.All(v => v.Id != id))
            return;
        var connected = session is not null;
        await StopAsync().ConfigureAwait(false);
        Store(saved with { ActiveId = id });
        provider = CreateProvider(Active!);
        PublishIdle();
        if (connected)
            Start();
    });

    /// <summary>Sets a two letter country, a city code or a server name. Empty picks the user's own region if possible.</summary>
    public Task SetLocationAsync(string location) => LockedAsync(async () =>
    {
        if (Active is not { } active || active.Location == location)
            return;
        Store(saved with { Items = [.. saved.Items.Select(v => v.Id == active.Id ? v with { Location = location } : v)] });
        if (session is null)
            return;
        await StopAsync().ConfigureAwait(false);
        Start();
    });

    /// <summary>Disconnects if it is in use, forgets the login, and removes this device from the account where there is such a thing.</summary>
    public Task RemoveAsync(string id) => LockedAsync(async () =>
    {
        if (saved.Items.FirstOrDefault(v => v.Id == id) is not { } old)
            return;
        var leaving = CreateProvider(old);
        var active = Active == old;
        if (active)
            await StopAsync().ConfigureAwait(false);
        SavedVpn[] rest = [.. saved.Items.Where(v => v.Id != id)];
        Store(new SavedVpns(active ? rest.FirstOrDefault()?.Id : saved.ActiveId, rest));
        if (active)
            provider = Active is { } next ? CreateProvider(next) : null;
        if (rest.Length == 0)
        {
            var tunnel = Tunnel;
            Tunnel = null;
            Publish(VpnState.SignedOut);
            TunnelReplaced?.Invoke();
            tunnel?.Dispose();
        }
        else if (active)
            PublishIdle();
        else
            StatusChanged?.Invoke(Status);
        if (await leaving.ForgetAsync().ConfigureAwait(false) is { } warning)
            Publish(Status.State, warning, Status.Server, Status.Exit);
    });

    /// <summary>Lists the devices of a Mullvad account that is full, so that the user can choose one to remove.</summary>
    public Task<IReadOnlyList<MullvadDevice>> GetDevicesAsync(string account, CancellationToken token = default)
        => mullvad.GetDevicesAsync(MullvadApi.NormalizeAccount(account), token);

    public Task RemoveDeviceAsync(string account, string deviceId, CancellationToken token = default)
        => mullvad.RemoveDeviceAsync(MullvadApi.NormalizeAccount(account), deviceId, token);

    public async Task RefreshAccountAsync(CancellationToken token = default)
    {
        if (provider is null)
            return;
        await provider.RefreshAsync(token).ConfigureAwait(false);
        StatusChanged?.Invoke(Status);
    }

    // ---- Servers ----------------------------------------------------------------------------------------------

    public Task<IReadOnlyList<VpnServer>> GetServersAsync(CancellationToken token = default)
        => provider?.GetServersAsync(token) ?? Task.FromResult<IReadOnlyList<VpnServer>>([]);

    internal static VpnServer PickServer(IReadOnlyList<VpnServer> all, string location, VpnServer? avoid)
    {
        var wanted = location.Length > 0 ? location : RegionInfo.CurrentRegion.TwoLetterISORegionName.ToLowerInvariant();
        var matches = all.Where(r => r.Id == wanted || r.CityCode == wanted || r.CountryCode == wanted).ToList();
        if (matches.Count == 0)
        {
            // An explicit choice is never silently replaced by another country; only the automatic one may fall back.
            if (location.Length > 0)
                throw new VpnException("NO_SERVER", $"No server is available for \"{location}\". Choose another location.");
            matches = [.. all];
        }
        if (matches.Count == 0)
            throw new VpnException("NO_SERVER", "Your VPN provider lists no servers right now.");
        if (matches.Count > 1)
            matches.RemoveAll(r => r.Id == avoid?.Id);
        var pick = Random.Shared.Next(matches.Sum(r => Math.Max(1, r.Weight)));
        foreach (var server in matches)
            if ((pick -= Math.Max(1, server.Weight)) < 0)
                return server;
        return matches[^1];
    }

    // ---- Connection -------------------------------------------------------------------------------------------

    async Task LockedAsync(Func<Task> work)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task ConnectAsync() => LockedAsync(async () =>
    {
        await StopAsync().ConfigureAwait(false);
        Start();
    });

    public Task DisconnectAsync() => LockedAsync(async () =>
    {
        if (await StopAsync().ConfigureAwait(false))
            PublishIdle();
    });

    void Start()
    {
        if (provider is not { } through || Tunnel is not { } tunnel)
            throw new VpnException("SIGNED_OUT", "Set up a VPN first.");
        if (through.Unusable is not null)
        {
            PublishIdle();
            return;
        }
        var next = session = new CancellationTokenSource();
        Publish(VpnState.Connecting);
        supervisor = Task.Run(() => SuperviseAsync(through, tunnel, next.Token));
    }

    async Task<bool> StopAsync()
    {
        var old = Interlocked.Exchange(ref session, null);
        if (old is null)
            return false;
        await old.CancelAsync().ConfigureAwait(false);
        await supervisor.ConfigureAwait(false);
        old.Dispose();
        Tunnel?.Disconnect();
        return true;
    }

    async Task SuperviseAsync(VpnProvider through, TunnelNetwork tunnel, CancellationToken token)
    {
        VpnServer? server = null;
        int failures = 0, rejections = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                server = PickServer(await through.GetServersAsync(token).ConfigureAwait(false), through.Saved.Location, server);
                Publish(failures == 0 && Status.State == VpnState.Connecting ? VpnState.Connecting : VpnState.Reconnecting, Status.Message, server);
                await tunnel.ConnectAsync(await through.CreateLinkAsync(server, failures, token).ConfigureAwait(false), through.Timeout, token).ConfigureAwait(false);

                failures = rejections = 0;
                Publish(VpnState.Connected, null, server);
                _ = CheckExitAsync(through, tunnel, server, token);
                // Keys renew all the time and expire if that fails, at which point the tunnel reports that it is not ready.
                while (tunnel.IsReady)
                    await Task.Delay(1000, token).ConfigureAwait(false);
                Publish(VpnState.Reconnecting, "The VPN server stopped answering. Torrent traffic is blocked until it reconnects.", server);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failures++;
                rejections = ex is VpnException { IsFinal: true } ? rejections + 1 : 0;
                if (rejections >= GiveUpAfterRejections)
                {
                    // More attempts with a wrong password could lock the account. Torrents stay blocked.
                    Publish(VpnState.Disconnected, ex.Message);
                    return;
                }
                var reason = ex is TimeoutException ? await ExplainSilenceAsync(through, token).ConfigureAwait(false) : ex.Message;
                Publish(VpnState.Reconnecting, reason, server);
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

    static async Task<string> ExplainSilenceAsync(VpnProvider through, CancellationToken token)
    {
        try
        {
            if (await through.ExplainSilenceAsync(token).ConfigureAwait(false) is { } reason)
                return reason;
        }
        catch (Exception ex) when (ex is VpnException or HttpRequestException or OperationCanceledException)
        {
        }
        return "The VPN server did not answer. Trying again.";
    }

    async Task CheckExitAsync(VpnProvider through, TunnelNetwork tunnel, VpnServer server, CancellationToken token)
    {
        ExitInfo exit;
        try
        {
            using var web = tunnel.CreateHttpClient(AddressFamily.InterNetwork);
            exit = await through.CheckExitAsync(web, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException or SocketException or FormatException)
        {
            // Informational only. The tunnel is judged by whether its server answers, not by a web page.
            exit = new ExitInfo("", null, null, null);
        }
        if (!token.IsCancellationRequested && Status is { State: VpnState.Connected } && ReferenceEquals(Status.Server, server))
            Publish(VpnState.Connected, null, server, exit);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        Tunnel?.Dispose();
        mullvad.Dispose();
        http.Dispose();
    }
}
