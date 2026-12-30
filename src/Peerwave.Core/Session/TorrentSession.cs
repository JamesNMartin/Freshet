using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using MonoTorrent.PieceWriter;
using Peerwave.Core.Engine;
using Peerwave.Network;

namespace Peerwave.Core.Session;

public sealed class CategoryInfo
{
    public string SavePath { get; set; } = "";
    public string IncompletePath { get; set; } = "";
}

/// <summary>How to add a torrent. Anything left null follows the settings.</summary>
public sealed record AddOptions
{
    public string? SavePath { get; init; }
    public string? IncompletePath { get; init; }
    public string Category { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool? Stopped { get; init; }
    public bool Forced { get; init; }
    public bool? TopOfQueue { get; init; }
    public bool SkipCheck { get; init; }
    public bool Sequential { get; init; }
    public bool EdgesFirst { get; init; }
    public bool? AutoManaged { get; init; }
    public ContentLayout? Layout { get; init; }
    public StopCondition? StopCondition { get; init; }
    public string? Name { get; init; }
    public int DownloadLimit { get; init; }
    public int UploadLimit { get; init; }
    public double? RatioLimit { get; init; }
    public int? SeedingMinutesLimit { get; init; }
    public IReadOnlyDictionary<int, FilePriority>? Priorities { get; init; }
}

public sealed record SessionSnapshot(
    long DownloadSpeed, long UploadSpeed, long SessionDownloaded, long SessionUploaded, long TotalDownloaded, long TotalUploaded,
    int DhtNodes, int Connections, long FreeSpace, bool AltSpeed, bool Listening, string NetworkName, bool NetworkReady, long DiskRead, long DiskWrite);

sealed class SessionTotals
{
    public long Downloaded { get; set; }
    public long Uploaded { get; set; }
}

sealed class Organisation
{
    public Dictionary<string, CategoryInfo> Categories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Tags { get; set; } = [];
}

/// <summary>The set of torrents and the rules that govern them: queueing, limits, relocation and completion.</summary>
public sealed partial class TorrentSession : IAsyncDisposable
{
    readonly string dataDirectory;
    readonly ConcurrentDictionary<string, TorrentItem> items = new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim structure = new(1, 1);
    readonly CancellationTokenSource stop = new();
    readonly IpFilter filter = new();
    readonly Organisation organisation;
    readonly SessionTotals totals;
    readonly ConcurrentDictionary<Task, byte> background = new();
    ClientEngine? engine;
    ITorrentNetwork network;
    Task loop = Task.CompletedTask;
    readonly ConcurrentDictionary<IPAddress, Task<string>> hostNames = new();
    readonly SemaphoreSlim nameLookups = new(8, 8);
    long sessionDownloaded, sessionUploaded;
    int tick;
    bool paused;

    public TorrentSession(string dataDirectory, AppSettings settings, ITorrentNetwork network)
    {
        this.dataDirectory = dataDirectory;
        this.network = network;
        Settings = settings;
        organisation = JsonStore.Load<Organisation>(OrganisationPath);
        totals = JsonStore.Load<SessionTotals>(TotalsPath);
        Directory.CreateDirectory(TorrentDirectory);
    }

    string OrganisationPath => Path.Combine(dataDirectory, "categories.json");
    string TotalsPath => Path.Combine(dataDirectory, "statistics.json");
    string TorrentDirectory => Path.Combine(dataDirectory, "torrents");
    string RecordPath(string id) => Path.Combine(TorrentDirectory, id + ".json");
    string MetadataPath(string id) => Path.Combine(TorrentDirectory, id + ".torrent");

    public AppSettings Settings { get; private set; }
    public SessionSnapshot Totals { get; private set; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, false, false, "", false, 0, 0);
    public ITorrentNetwork Network => network;
    public bool Paused => paused;
    /// <summary>Gives the country code of an address, or an empty string.</summary>
    public Func<IPAddress, string> CountryOf { get; set; } = _ => "";
    /// <summary>Trackers from the list the user pointed to, added to new torrents like those typed in.</summary>
    public IReadOnlyList<string> DownloadedTrackers { get; set; } = [];

    /// <summary>Raised on a worker thread after every refresh, once a second.</summary>
    public event Action? Updated;
    public event Action<TorrentSnapshot>? TorrentAdded;
    public event Action<TorrentSnapshot>? TorrentFinished;
    public event Action<TorrentSnapshot>? TorrentFailed;
    /// <summary>Raised when the last unfinished torrent completes.</summary>
    public event Action? AllFinished;

    public IReadOnlyList<TorrentSnapshot> Torrents => items.Values.Select(i => i.Snapshot).ToList();
    public TorrentSnapshot? Find(string id) => items.TryGetValue(id, out var item) ? item.Snapshot : null;
    public IReadOnlyDictionary<string, CategoryInfo> Categories
    {
        get
        {
            lock (organisation)
                return new Dictionary<string, CategoryInfo>(organisation.Categories, StringComparer.OrdinalIgnoreCase);
        }
    }

    public IReadOnlyList<string> Tags
    {
        get
        {
            lock (organisation)
                return [.. organisation.Tags];
        }
    }

    // ---- Lifetime ---------------------------------------------------------------------------------------------

    public async Task StartAsync()
    {
        ReloadFilter();
        engine = CreateEngine();
        foreach (var path in Directory.EnumerateFiles(TorrentDirectory, "*.json"))
        {
            var record = JsonStore.Load<TorrentRecord>(path);
            if (record.Id.Length == 0)
                continue;
            var item = new TorrentItem(record);
            items[record.Id] = item;
            await LoadIntoEngineAsync(item).ConfigureAwait(false);
        }
        Refresh();
        loop = Task.Run(LoopAsync);
        Log.Info($"Session started with {items.Count} torrents over: {network.Name}");
    }

    EngineSettings BuildEngineSettings()
    {
        var s = Settings;
        // A proxy carries no datagrams and accepts no connections, so do not ask the engine to try.
        var proxied = network is ProxyNetwork;
        var blocked = network is BlockedNetwork;
        ImmutableArray<PeerTransport> transports = (proxied || blocked ? TransportMode.TcpOnly : s.Transport) switch
        {
            TransportMode.TcpOnly => [PeerTransport.Tcp],
            TransportMode.UtpOnly => [PeerTransport.Utp],
            _ => [PeerTransport.Tcp, PeerTransport.Utp],
        };
        ImmutableArray<EncryptionType> encryption = s.Encryption switch
        {
            EncryptionMode.Require => [EncryptionType.RC4Full, EncryptionType.RC4Header],
            EncryptionMode.Disable => [EncryptionType.PlainText],
            _ => [EncryptionType.RC4Header, EncryptionType.RC4Full, EncryptionType.PlainText],
        };
        var endpoints = ImmutableDictionary<string, IPEndPoint>.Empty;
        if (!proxied && !blocked)
        {
            endpoints = endpoints.Add("ipv4", new IPEndPoint(IPAddress.Any, s.ListenPort));
            // A tunnel may gain or lose IPv6 when it changes server. Without it, this listener stays silent.
            endpoints = endpoints.Add("ipv6", new IPEndPoint(IPAddress.IPv6Any, s.ListenPort));
        }
        var (down, up) = EffectiveLimits();
        var nodes = s.DhtNodes.Select(n => (Text: n, Colon: n.LastIndexOf(':'))).Where(n => n.Colon > 0 && ushort.TryParse(n.Text[(n.Colon + 1)..], out _))
            .Select(n => new MonoTorrent.Dht.BootstrapRouter(n.Text[..n.Colon].Trim('[', ']'), ushort.Parse(n.Text[(n.Colon + 1)..]))).ToImmutableArray();
        return new EngineSettings
        {
            ReportedListenEndPoints = s.ReportedPort > 0 ? endpoints.ToImmutableDictionary(e => e.Key, e => new IPEndPoint(e.Value.Address, s.ReportedPort)) : ImmutableDictionary<string, IPEndPoint>.Empty,
            DiskCachePolicy = s.CacheReads ? CachePolicy.ReadsAndWrites : CachePolicy.WritesOnly,
            MaximumDiskReadRate = Math.Clamp(s.DiskReadLimit, 0, 2000) << 20,
            MaximumDiskWriteRate = Math.Clamp(s.DiskWriteLimit, 0, 2000) << 20,
            StaleRequestTimeout = TimeSpan.FromSeconds(Math.Clamp(s.RequestTimeoutSeconds, 5, 600)),
            DhtBootstrapRouters = nodes.IsEmpty ? new EngineSettings().DhtBootstrapRouters : nodes,
            CacheDirectory = Path.Combine(dataDirectory, "engine"),
            AllowedEncryption = encryption,
            AllowedTransports = transports,
            AllowLocalPeerDiscovery = s.LocalDiscovery && !network.IsTunnel,
            AllowPortForwarding = s.PortForwarding && !network.IsTunnel,
            EnableDht = s.Dht && !proxied && !blocked,
            ListenEndPoints = endpoints,
            MaximumConnections = Math.Max(1, s.MaxConnections == 0 ? 10000 : s.MaxConnections),
            MaximumHalfOpenConnections = Math.Max(1, s.MaxHalfOpen),
            MaximumDownloadRate = down * 1024,
            MaximumUploadRate = up * 1024,
            MaximumOpenFiles = Math.Max(8, s.MaxOpenFiles),
            DiskCacheBytes = Math.Clamp(s.DiskCacheMiB, 0, 1024) << 20,
            UsePartialFiles = s.PartialSuffix,
            FileCreationOptions = s.Preallocate ? FileCreationOptions.PreferPreallocation : FileCreationOptions.PreferSparse,
            AutoSaveLoadFastResume = true,
            FastResumeMode = FastResumeMode.BestEffort,
        };
    }

    ClientEngine CreateEngine()
    {
        var created = new ClientEngine(BuildEngineSettings(), EngineNetwork.CreateFactories(network));
        created.ConnectionManager.BanPeer += (_, e) =>
        {
            if ((IPAddress.TryParse(e.Peer.ConnectionUri.Host, out var address) && filter.IsBlocked(address)) || (Settings.BlockPrivilegedPorts && e.Peer.ConnectionUri.Port is > 0 and < 1024))
                e.BanPeer = true;
        };
        created.CriticalException += (_, e) => Log.Error($"Engine error: {e.Exception.Message}");
        return created;
    }

    /// <summary>Rebuilds the engine on another network. Nothing carries over that could keep using the old one.</summary>
    public async Task SwitchNetworkAsync(ITorrentNetwork next)
    {
        await structure.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(next, network))
                return;
            network = next;
            hostNames.Clear();
            await RestartEngineAsync().ConfigureAwait(false);
            Log.Info($"Torrent traffic now uses: {next.Name}");
        }
        finally
        {
            structure.Release();
        }
    }

    async Task RestartEngineAsync()
    {
        var old = engine;
        if (old is null)
            return;
        var held = items.Values.ToList();
        foreach (var item in held)
            await item.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await old.StopAllAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            foreach (var item in held)
                item.Manager = null;
            old.Dispose();
            engine = CreateEngine();
            foreach (var item in held)
                await LoadIntoEngineAsync(item).ConfigureAwait(false);
        }
        finally
        {
            foreach (var item in held)
                item.Gate.Release();
        }
    }

    public async Task ApplySettingsAsync(AppSettings next)
    {
        await structure.WaitAsync().ConfigureAwait(false);
        try
        {
            var old = Settings;
            Settings = next;
            if (old.IpFilterEnabled != next.IpFilterEnabled || old.IpFilterPath != next.IpFilterPath || !old.BannedPeers.SequenceEqual(next.BannedPeers))
                ReloadFilter();
            if (engine is not null)
                await engine.UpdateSettingsAsync(BuildEngineSettings()).ConfigureAwait(false);
            foreach (var item in items.Values)
                if (item.Manager is { } manager)
                    await manager.UpdateSettingsAsync(BuildTorrentSettings(item.Record)).ConfigureAwait(false);
        }
        finally
        {
            structure.Release();
        }
        if (Settings.SavePath != null)
            foreach (var item in items.Values.Where(i => i.Record.AutoManaged))
                Run(() => ApplyManagedPathAsync(item));
    }

    public void ReloadFilter()
    {
        filter.SetManual(Settings.BannedPeers);
        if (!Settings.IpFilterEnabled || Settings.IpFilterPath.Length == 0)
        {
            filter.Clear();
            return;
        }
        try
        {
            filter.LoadFile(Settings.IpFilterPath);
            if (filter.RangeCount == 0)
                Log.Warn("The IP filter file has no address ranges in it, so it blocks nobody.");
            else
                Log.Info($"IP filter loaded: {filter.RangeCount} ranges");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            Log.Error($"Could not load the IP filter: {ex.Message}");
        }
    }

    TorrentSettings BuildTorrentSettings(TorrentRecord r) => new()
    {
        AllowDht = Settings.Dht,
        AllowPeerExchange = Settings.PeerExchange,
        AllowInitialSeeding = r.SuperSeeding,
        CreateContainingDirectory = false, // the wrapping folder is part of the path we pass
        MaximumConnections = Math.Max(1, Settings.MaxConnectionsPerTorrent == 0 ? 10000 : Settings.MaxConnectionsPerTorrent),
        MaximumDownloadRate = r.DownloadLimit * 1024,
        MaximumUploadRate = r.UploadLimit * 1024,
        UploadSlots = Math.Max(1, Settings.MaxUploadSlotsPerTorrent == 0 ? 1000 : Settings.MaxUploadSlotsPerTorrent),
    };

    /// <summary>Runs work that nobody awaits, but that shutdown must wait for.</summary>
    void Run(Func<Task> work)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex.Message);
            }
        });
        background[task] = 0;
        _ = task.ContinueWith(t => background.TryRemove(t, out _), TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
        await Task.WhenAll(background.Keys).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (engine is not null)
        {
            await engine.StopAllAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            engine.Dispose();
        }
        foreach (var item in items.Values)
            Save(item);
        JsonStore.Save(TotalsPath, totals);
    }

    // ---- Loading ----------------------------------------------------------------------------------------------

    static string SafeName(string name)
    {
        var clean = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).TrimEnd(' ', '.');
        return clean.Length == 0 ? "torrent" : clean;
    }

    static string RootFolderFor(Torrent torrent, ContentLayout layout) => layout switch
    {
        ContentLayout.NoSubfolder => "",
        ContentLayout.Subfolder => SafeName(torrent.Files.Count == 1 ? Path.GetFileNameWithoutExtension(torrent.Name) : torrent.Name),
        _ => torrent.Files.Count == 1 ? "" : SafeName(torrent.Name),
    };

    static string BaseFolder(TorrentRecord r) => r.IncompletePath is { Length: > 0 } incomplete ? incomplete : r.SavePath;
    static string ContentRoot(TorrentRecord r) => Path.Combine(BaseFolder(r), r.RootFolder);

    async Task LoadIntoEngineAsync(TorrentItem item)
    {
        var r = item.Record;
        try
        {
            Torrent? torrent = null;
            if (File.Exists(MetadataPath(r.Id)))
                torrent = await Torrent.LoadAsync(MetadataPath(r.Id)).ConfigureAwait(false);
            TorrentManager manager;
            if (torrent is not null)
                manager = await engine!.AddAsync(torrent, ContentRoot(r), BuildTorrentSettings(r)).ConfigureAwait(false);
            else if (r.Magnet is not null)
                manager = await engine!.AddAsync(MagnetLink.Parse(r.Magnet), ContentRoot(r), BuildTorrentSettings(r)).ConfigureAwait(false);
            else
                throw new InvalidDataException("The saved .torrent file is missing.");
            await AttachAsync(item, manager).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            item.Problem = ex.Message;
            Log.Error($"Could not load \"{r.Name}\": {ex.Message}");
        }
    }

    async Task AttachAsync(TorrentItem item, TorrentManager manager)
    {
        var r = item.Record;
        item.LastReceived = item.LastSent = 0;
        if (r.Trackers is not null)
        {
            foreach (var tracker in manager.TrackerManager.Tiers.SelectMany(t => t.Trackers).ToList())
                if (!r.Trackers.Contains(tracker.Uri.OriginalString))
                    await manager.TrackerManager.RemoveTrackerAsync(tracker);
            var present = manager.TrackerManager.Tiers.SelectMany(t => t.Trackers).Select(t => t.Uri.OriginalString).ToHashSet();
            foreach (var url in r.Trackers.Where(u => !present.Contains(u)))
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    await manager.TrackerManager.AddTrackerAsync(uri);
        }
        if (manager.HasMetadata)
        {
            item.SawMetadata = true;
            await ApplyFileStateAsync(item, manager).ConfigureAwait(false);
            item.Finished = manager.PartialProgress >= 100;
            // Finished data that has vanished must be reported, not quietly downloaded again.
            item.MissingFiles = item.Finished && r.CompletedOn is not null
                && manager.Files.Any(f => f.Length > 0 && f.Priority != Priority.DoNotDownload && !File.Exists(f.FullPath));
        }
        await ApplyPickerAsync(item, manager).ConfigureAwait(false);
        item.Manager = manager;
    }

    static Task ApplyPickerAsync(TorrentItem item, TorrentManager manager)
        => item.Record.Sequential || item.Record.EdgesFirst
            ? manager.ChangePickerAsync(new OrderedPieceRequester(item.Record.Sequential, item.Record.EdgesFirst))
            : Task.CompletedTask;

    /// <summary>Makes the engine's file priorities and locations match the record.</summary>
    async Task ApplyFileStateAsync(TorrentItem item, TorrentManager manager)
    {
        var r = item.Record;
        // Blocks still in the write cache would otherwise miss a file that has moved, leaving holes in it.
        await engine!.DiskManager.FlushAsync(manager).ConfigureAwait(false);
        for (var i = 0; i < manager.Files.Count; i++)
        {
            var file = manager.Files[i];
            var wanted = ToEngine(r.Priorities.GetValueOrDefault(i, FilePriority.Normal));
            if (file.Priority != wanted)
                await manager.SetFilePriorityAsync(file, wanted);
            var target = FilePath(r, i, file);
            if (!string.Equals(file.DownloadCompleteFullPath, target, StringComparison.OrdinalIgnoreCase))
                await manager.MoveFileAsync(file, target).ConfigureAwait(false);
        }
    }

    static string FilePath(TorrentRecord r, int index, ITorrentManagerFile file)
        => PathInside(ContentRoot(r), r.RenamedFiles.GetValueOrDefault(index, file.Path));

    /// <summary>The names in a torrent are somebody else's choice, so the result must never be outside the torrent's folder.</summary>
    internal static string PathInside(string folder, string path)
    {
        var root = Path.GetFullPath(folder);
        if (!Path.EndsInDirectorySeparator(root))
            root += Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, path));
        return full.Length > root.Length && full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : throw new InvalidDataException($"The file name \"{path}\" points outside the torrent's folder.");
    }

    static Priority ToEngine(FilePriority p) => p switch
    {
        FilePriority.Skip => Priority.DoNotDownload,
        FilePriority.Low => Priority.Low,
        FilePriority.High => Priority.High,
        FilePriority.Maximum => Priority.Highest,
        _ => Priority.Normal,
    };

    void Save(TorrentItem item)
    {
        if (item.Removed)
            return;
        try
        {
            JsonStore.Save(RecordPath(item.Record.Id), item.Record);
            item.Dirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error($"Could not save the state of \"{item.Record.Name}\": {ex.Message}");
        }
    }

    // ---- Adding -----------------------------------------------------------------------------------------------

    public Task<TorrentSnapshot> AddMagnetAsync(string uri, AddOptions? options = null)
    {
        if (!MagnetLink.TryParse(uri, out var magnet))
            throw new FormatException("That is not a valid magnet link.");
        return AddAsync(magnet.InfoHashes, magnet.Name ?? magnet.InfoHashes.V1OrV2.ToHex(), null, null, uri, options ?? new AddOptions());
    }

    public Task<TorrentSnapshot> AddFileAsync(byte[] metadata, AddOptions? options = null)
    {
        var torrent = Torrent.Load(metadata.AsSpan());
        return AddAsync(torrent.InfoHashes, torrent.Name, torrent, metadata, null, options ?? new AddOptions());
    }

    /// <summary>
    /// Accepts a magnet link, a bare info hash or a web address, and a local path when <paramref name="allowLocal"/> is set.
    /// Text that came from a feed, a search result or a remote user must not name a path: opening "\\host\share" makes
    /// Windows contact that host outside the tunnel.
    /// </summary>
    public async Task<TorrentSnapshot> AddAnyAsync(string source, AddOptions? options = null, CancellationToken token = default, bool allowLocal = false, ITorrentNetwork? through = null)
    {
        source = source.Trim();
        if (source.Length is 40 or 32 && source.All(char.IsAsciiLetterOrDigit))
            source = "magnet:?xt=urn:btih:" + source;
        var (magnet, content) = await ResolveSourceAsync(source, token, allowLocal, through).ConfigureAwait(false);
        return magnet is not null ? await AddMagnetAsync(magnet, options).ConfigureAwait(false) : await AddFileAsync(content!, options).ConfigureAwait(false);
    }

    /// <summary>Follows a source to either a magnet link or the content of a .torrent file. Indexers often redirect to a magnet.</summary>
    public async Task<(string? Magnet, byte[]? Content)> ResolveSourceAsync(string source, CancellationToken token = default, bool allowLocal = false, ITorrentNetwork? through = null)
    {
        if (IsMagnet(source))
            return (source, null);
        if (!IsWebAddress(source, out var uri))
            return allowLocal ? (null, await File.ReadAllBytesAsync(source, token).ConfigureAwait(false)) : throw new FormatException("That is not a magnet link or web address.");
        using var http = CreateClient(through);
        using var response = await http.GetAsync(uri, token).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location?.OriginalString is { } target && IsMagnet(target))
            return (target, null);
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        return content.AsSpan().StartsWith("magnet:?"u8) ? (System.Text.Encoding.UTF8.GetString(content).Trim(), null) : (null, content);
    }

    /// <summary>Downloads a web address over the torrent network.</summary>
    public async Task<byte[]> FetchAsync(string source, CancellationToken token = default, ITorrentNetwork? through = null, System.Net.Http.Headers.AuthenticationHeaderValue? login = null)
    {
        if (!IsWebAddress(source, out var uri))
            throw new FormatException("That is not a web address.");
        using var http = CreateClient(through);
        http.DefaultRequestHeaders.Authorization = login;
        return await http.GetByteArrayAsync(uri, token).ConfigureAwait(false);
    }

    HttpClient CreateClient(ITorrentNetwork? through)
    {
        var http = (through ?? network).CreateHttpClient(cookies: ReadCookies(Settings.Cookies));
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Peerwave/0.1");
        http.MaxResponseContentBufferSize = 64 << 20;
        return http;
    }

    /// <summary>Each line names a site and one cookie for it. The site's subdomains get it too, and nobody else.</summary>
    internal static CookieContainer ReadCookies(string text)
    {
        var cookies = new CookieContainer();
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Split((char[])[' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is not [var site, var pair] || pair.IndexOf('=') is not (var at and > 0))
                continue;
            try
            {
                cookies.Add(new Cookie(pair[..at].Trim(), pair[(at + 1)..].Trim(), "/", "." + site.TrimStart('.').ToLowerInvariant()));
            }
            catch (CookieException ex)
            {
                Log.Warn($"The cookie for {site} is not valid: {ex.Message}");
            }
        }
        return cookies;
    }

    static bool IsMagnet(string text) => text.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase);

    static bool IsWebAddress(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri)
        => Uri.TryCreate(text, UriKind.Absolute, out uri) && uri.Scheme is ("http" or "https");

    async Task<TorrentSnapshot> AddAsync(InfoHashes hashes, string name, Torrent? torrent, byte[]? metadata, string? magnet, AddOptions options)
    {
        var id = (hashes.V1 ?? hashes.V2!.Truncate()).ToHex().ToLowerInvariant();
        await structure.WaitAsync().ConfigureAwait(false);
        TorrentItem item;
        try
        {
            if (engine is null)
                throw new InvalidOperationException("The session has not started.");
            if (items.TryGetValue(id, out var existing))
            {
                var trackers = torrent?.AnnounceUrls.SelectMany(t => t) ?? MagnetLink.Parse(magnet!).AnnounceUrls ?? [];
                if (Settings.MergeTrackersOnDuplicate && !existing.Snapshot.Private && torrent is not { IsPrivate: true })
                    await AddTrackersAsync(id, trackers).ConfigureAwait(false);
                throw new DuplicateTorrentException(existing.Snapshot);
            }

            var auto = options.AutoManaged ?? (Settings.AutomaticManagement && options.SavePath is null);
            var (savePath, incomplete) = ResolvePaths(auto || options.SavePath is null ? options.Category : "", options);
            var layout = options.Layout ?? Settings.Layout;
            var record = new TorrentRecord
            {
                Id = id,
                Name = options.Name is { Length: > 0 } given ? given : name,
                Magnet = magnet,
                SavePath = savePath,
                IncompletePath = incomplete,
                Layout = layout,
                RootFolder = torrent is null ? "" : RootFolderFor(torrent, layout),
                Category = options.Category,
                Tags = [.. options.Tags],
                Stopped = options.Stopped ?? Settings.AddStopped,
                Forced = options.Forced,
                Sequential = options.Sequential,
                EdgesFirst = options.EdgesFirst,
                AutoManaged = auto,
                StopCondition = options.StopCondition ?? Settings.AddStopCondition,
                QueuePosition = items.Count,
                DownloadLimit = options.DownloadLimit,
                UploadLimit = options.UploadLimit,
                RatioLimit = options.RatioLimit,
                SeedingMinutesLimit = options.SeedingMinutesLimit,
            };
            if (options.Priorities is not null)
                record.Priorities = new Dictionary<int, FilePriority>(options.Priorities);
            if (torrent is not null)
                ApplyExclusions(record, torrent);
            if (metadata is not null)
                await File.WriteAllBytesAsync(MetadataPath(id), metadata).ConfigureAwait(false);

            item = new TorrentItem(record);
            TorrentManager manager;
            try
            {
                manager = torrent is not null
                    ? await engine.AddAsync(torrent, ContentRoot(record), BuildTorrentSettings(record)).ConfigureAwait(false)
                    : await engine.AddAsync(MagnetLink.Parse(magnet!), ContentRoot(record), BuildTorrentSettings(record)).ConfigureAwait(false);
                if (options.SkipCheck && manager.HasMetadata)
                    await manager.LoadFastResumeAsync(new FastResume(manager.InfoHashes,
                        new BitField(torrent!.PieceCount).SetAll(true), new BitField(torrent.PieceCount))).ConfigureAwait(false);
                await AttachAsync(item, manager).ConfigureAwait(false);
            }
            catch
            {
                File.Delete(MetadataPath(id));
                throw;
            }
            items[id] = item;
            if (options.TopOfQueue ?? Settings.AddToTopOfQueue)
                Reorder([id], QueueMove.Top);
            if (options.Category.Length > 0)
                EnsureCategory(options.Category);
            foreach (var tag in options.Tags)
                CreateTag(tag);
            Save(item);
            Refresh(item);
        }
        finally
        {
            structure.Release();
        }
        if (torrent is not { IsPrivate: true } && Settings.ExtraTrackers.Count + DownloadedTrackers.Count > 0)
            await AddTrackersAsync(id, [.. Settings.ExtraTrackers, .. DownloadedTrackers]).ConfigureAwait(false);
        BackupMetadata(item.Record, metadata);
        Log.Info($"Added \"{item.Record.Name}\"");
        TorrentAdded?.Invoke(item.Snapshot);
        return item.Snapshot;
    }

    void ApplyExclusions(TorrentRecord record, Torrent torrent)
    {
        if (Settings.ExcludedFileNames.Count == 0)
            return;
        for (var i = 0; i < torrent.Files.Count; i++)
        {
            var name = Path.GetFileName(torrent.Files[i].Path);
            if (Settings.ExcludedFileNames.Any(p => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(p, name)))
                record.Priorities.TryAdd(i, FilePriority.Skip);
        }
    }

    void BackupMetadata(TorrentRecord record, byte[]? metadata)
    {
        if (metadata is null || Settings.BackupTorrentFolder.Length == 0)
            return;
        try
        {
            Directory.CreateDirectory(Settings.BackupTorrentFolder);
            File.WriteAllBytes(Path.Combine(Settings.BackupTorrentFolder, SafeName(record.Name) + ".torrent"), metadata);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not back up the .torrent file: {ex.Message}");
        }
    }

    (string SavePath, string? Incomplete) ResolvePaths(string category, AddOptions? options = null)
    {
        CategoryInfo? info;
        lock (organisation)
            organisation.Categories.TryGetValue(category, out info);
        var save = options?.SavePath is { Length: > 0 } chosen ? chosen : CategoryFolder(category);
        var incomplete = options?.IncompletePath ?? (info?.IncompletePath is { Length: > 0 } other ? other
            : Settings.UseIncompletePath && Settings.IncompletePath.Length > 0 ? Settings.IncompletePath : null);
        return (Path.GetFullPath(save), string.IsNullOrEmpty(incomplete) ? null : Path.GetFullPath(incomplete));
    }

    /// <summary>"films/old" is a category inside "films". Without a folder of its own it gets one inside its parent's.</summary>
    internal string CategoryFolder(string category)
    {
        if (category.Length == 0)
            return Settings.SavePath;
        CategoryInfo? info;
        lock (organisation)
            organisation.Categories.TryGetValue(category, out info);
        if (info?.SavePath is { Length: > 0 } own)
            return Path.Combine(Settings.SavePath, own);
        var slash = category.LastIndexOf('/');
        var parent = CategoryFolder(slash > 0 ? category[..slash] : "");
        return Settings.AutomaticManagement || (slash > 0 && !parent.Equals(Settings.SavePath, StringComparison.OrdinalIgnoreCase)) ? Path.Combine(parent, SafeName(category[(slash + 1)..])) : parent;
    }
}

public sealed class DuplicateTorrentException(TorrentSnapshot existing) : Exception($"\"{existing.Name}\" is already in the list.")
{
    public TorrentSnapshot Existing { get; } = existing;
}
