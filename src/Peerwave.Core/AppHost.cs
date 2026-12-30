using System.Net;
using Peerwave.Core.Rss;
using Peerwave.Core.Search;
using Peerwave.Core.Services;
using Peerwave.Core.Session;
using Peerwave.Core.Web;
using Peerwave.Network;
using Peerwave.Network.Vpn;

namespace Peerwave.Core;

/// <summary>Owns every service and decides which network torrents use. The window is only a view of this.</summary>
public sealed class AppHost : IAsyncDisposable
{
    readonly string settingsPath;
    readonly SemaphoreSlim applying = new(1, 1);
    readonly WebServer web;
    readonly Upkeep upkeep;
    EmbeddedTracker? tracker;
    object? trackerKey;
    object? networkKey;
    bool started;

    public AppHost(string dataDirectory, VpnService? vpn = null)
    {
        DataDirectory = dataDirectory;
        settingsPath = Path.Combine(dataDirectory, "settings.json");
        Log.FilePath = Path.Combine(dataDirectory, "log.txt");
        var settings = JsonStore.Load<AppSettings>(settingsPath);
        Vpn = vpn ?? new VpnService(dataDirectory);
        Session = new TorrentSession(dataDirectory, settings, ChooseNetwork(settings));
        Rss = new RssService(Session, dataDirectory);
        Search = new SearchService(Session, dataDirectory);
        Automation = new Automation(Session);
        Updates = new UpdateCheck(Session);
        upkeep = new Upkeep(Session, dataDirectory, Updates);
        web = new WebServer(new WebContext(Session, Rss, Search, ApplySettingsAsync, () => ShutdownRequested?.Invoke(), () => new { state = Vpn.Status.State.ToString(), text = DescribeNetwork() }));
        Session.SettingsChanged += Save;
        Vpn.TunnelReplaced += () => _ = GuardAsync(() => ApplyNetworkAsync(), "The network could not be changed");
        Vpn.StatusChanged += OnVpnChanged;
    }

    public string DataDirectory { get; }
    public VpnService Vpn { get; }
    public TorrentSession Session { get; }
    public RssService Rss { get; }
    public SearchService Search { get; }
    public Automation Automation { get; }
    public UpdateCheck Updates { get; }
    public AppSettings Settings => Session.Settings;
    public string? WebAddress => web.Address;
    public string? WebError { get; private set; }
    public string? TrackerError { get; private set; }

    /// <summary>The web interface started, stopped or failed to start.</summary>
    public event Action? WebChanged;
    readonly SemaphoreSlim webGate = new(1, 1);

    /// <summary>A remote user asked the application to close.</summary>
    public event Action? ShutdownRequested;

    public async Task StartAsync()
    {
        await Session.StartAsync().ConfigureAwait(false);
        started = true;
        Rss.Start();
        Automation.Start();
        upkeep.Start();
        UpdateTracker();
        _ = GuardAsync(async () => await Search.LoadPluginsAsync().ConfigureAwait(false), "Search plugins could not be loaded");
        await UpdateWebAsync().ConfigureAwait(false);
        if (Settings.VpnLocation.Length > 0)
        {
            // Up to version 0.3 the location was a setting. Now every VPN remembers its own.
            if (Vpn.Active is { Location: "" })
                await GuardAsync(() => Vpn.SetLocationAsync(Settings.VpnLocation), "The VPN location could not be kept").ConfigureAwait(false);
            Settings.VpnLocation = "";
            Save();
        }
        if (Settings is { Network: NetworkMode.VpnOnly, VpnAutoConnect: true } && Vpn.IsSignedIn)
            await GuardAsync(Vpn.ConnectAsync, "The VPN could not connect").ConfigureAwait(false);
    }

    // ---- Network ----------------------------------------------------------------------------------------------

    /// <summary>
    /// The one place that picks a route. In VPN-only mode the answer is the tunnel or nothing: a missing login, a failed
    /// connection or a wrong setting never leads to the computer's own connection.
    /// </summary>
    ITorrentNetwork ChooseNetwork(AppSettings s)
    {
        ITorrentNetwork route;
        if (s.Network == NetworkMode.VpnOnly)
            route = Vpn.Tunnel ?? (ITorrentNetwork)new BlockedNetwork("Set up a VPN to use torrents.");
        else if (s.BindAddress.Length == 0)
            route = new DirectNetwork();
        else
            route = IPAddress.TryParse(s.BindAddress, out var address) ? new DirectNetwork(address) : new BlockedNetwork("The chosen network address is not valid.");
        networkKey = KeyOf(s);
        return s.Proxy == ProxyKind.None ? route : new ProxyNetwork(route, new ProxyServer(s.Proxy == ProxyKind.Socks5, s.ProxyHost, s.ProxyPort, s.ProxyUser, s.ProxyPassword));
    }

    object KeyOf(AppSettings s) => (s.Network, s.Network == NetworkMode.VpnOnly ? (object?)Vpn.Tunnel : s.BindAddress, s.Proxy,
        s.Proxy == ProxyKind.None ? null : (s.ProxyHost, s.ProxyPort, s.ProxyUser, s.ProxyPassword).ToString());

    async Task ApplyNetworkAsync()
    {
        await applying.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Equals(networkKey, KeyOf(Settings)))
                await Session.SwitchNetworkAsync(ChooseNetwork(Settings)).ConfigureAwait(false);
            UpdateTracker();
        }
        finally
        {
            applying.Release();
        }
    }

    /// <summary>One plain sentence about where torrent traffic goes right now.</summary>
    public string DescribeNetwork()
    {
        if (Settings.Network == NetworkMode.Direct)
            return "No VPN: torrents use your own connection";
        var status = Vpn.Status;
        return status.State switch
        {
            VpnState.Connected => $"VPN on: {status.Server?.Label}",
            VpnState.Connecting => "VPN connecting. Torrents are on hold",
            VpnState.Reconnecting => "VPN reconnecting. Torrents are on hold",
            VpnState.SignedOut => "No VPN is set up. Torrents are blocked",
            _ => "VPN off. Torrents are blocked",
        };
    }

    VpnState lastState = VpnState.SignedOut;

    void OnVpnChanged(VpnStatus status)
    {
        if (status.State == lastState)
            return;
        lastState = status.State;
        Log.Info(status.Message is { Length: > 0 } message ? $"VPN: {message}" : $"VPN: {status.State}{(status.Server is { } r ? $" ({r.Id})" : "")}");
        if (status.State == VpnState.Connected && Settings.Network == NetworkMode.VpnOnly)
            foreach (var torrent in Session.Torrents.Where(t => t.IsRunning))
                _ = GuardAsync(() => Session.ReannounceAsync(torrent.Id), "Could not contact the trackers");
    }

    // ---- Settings ---------------------------------------------------------------------------------------------

    void Save()
    {
        try
        {
            lock (settingsPath)
                JsonStore.Save(settingsPath, Settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error($"The settings could not be saved: {ex.Message}");
        }
    }

    public async Task ApplySettingsAsync(AppSettings next)
    {
        var old = Settings;
        await applying.WaitAsync().ConfigureAwait(false);
        try
        {
            await Session.ApplySettingsAsync(next).ConfigureAwait(false);
            Save();
        }
        finally
        {
            applying.Release();
        }
        await ApplyNetworkAsync().ConfigureAwait(false);
        if (old.StartWithWindows != next.StartWithWindows)
            WindowsIntegration.StartsWithWindows = next.StartWithWindows;
        static object WebKey(AppSettings s) => (s.WebEnabled, s.WebAddress, s.WebPort, s.WebCertificatePath, s.WebCertificatePassword, s.WebUser, s.WebPasswordHash);
        if (!WebKey(old).Equals(WebKey(next)))
            _ = UpdateWebAsync(); // not awaited: the request that changed the settings may be running on this server
        if (!old.Indexers.SequenceEqual(next.Indexers) || old.PythonPath != next.PythonPath)
            _ = GuardAsync(async () => await Search.LoadPluginsAsync().ConfigureAwait(false), "Search plugins could not be loaded");
    }

    /// <summary>The tracker listens on the torrent network, so in VPN mode it is never open on this computer's own connection.</summary>
    void UpdateTracker()
    {
        var key = !started || !Settings.TrackerEnabled ? null : (object)(Session.Network, Settings.TrackerPort);
        if (Equals(key, trackerKey))
            return;
        tracker?.Dispose();
        (tracker, trackerKey, TrackerError) = (null, key, null);
        if (key is null)
            return;
        try
        {
            tracker = new EmbeddedTracker(Session.Network, Settings.TrackerPort);
            Log.Info($"The built-in tracker listens on port {tracker.Port}");
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            (trackerKey, TrackerError) = (null, ex.Message);
            Log.Error($"The built-in tracker could not start: {ex.Message}");
        }
    }

    async Task UpdateWebAsync()
    {
        await webGate.WaitAsync().ConfigureAwait(false);
        try
        {
            WebError = null;
            await web.StopAsync().ConfigureAwait(false);
            if (Settings.WebEnabled && started)
                await web.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WebError = ex.Message;
            Log.Error($"The web interface could not start: {ex.Message}");
        }
        finally
        {
            webGate.Release();
        }
        WebChanged?.Invoke();
    }

    static async Task GuardAsync(Func<Task> work, string problem)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"{problem}: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        Vpn.StatusChanged -= OnVpnChanged;
        tracker?.Dispose();
        await upkeep.DisposeAsync().ConfigureAwait(false);
        await web.DisposeAsync().ConfigureAwait(false);
        await Rss.DisposeAsync().ConfigureAwait(false);
        await Automation.DisposeAsync().ConfigureAwait(false);
        await Session.DisposeAsync().ConfigureAwait(false); // while the tunnel is still up, so trackers hear that we left
        await Vpn.DisposeAsync().ConfigureAwait(false);
        Save();
    }
}
