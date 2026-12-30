using System.Text.Json;
using System.Text.Json.Serialization;

namespace Peerwave.Core;

public enum NetworkMode
{
    /// <summary>Torrents use the in-app VPN tunnel or nothing at all.</summary>
    VpnOnly,
    Direct,
}

public enum EncryptionMode { Prefer, Require, Disable }
public enum TransportMode { TcpAndUtp, TcpOnly, UtpOnly }
public enum ContentLayout { Original, Subfolder, NoSubfolder }
public enum StopCondition { None, MetadataReceived, FilesChecked }
public enum ShareLimitAction { Stop, Remove, RemoveWithContent, SuperSeed }
public enum ProxyKind { None, Socks5, Http }
public enum ScheduleDays { Every, Weekdays, Weekends }
public enum DoubleClickAction { StartOrStop, OpenFolder, ShowOptions, Nothing }
public enum DynamicDnsProvider { None, DynDns, NoIp }
public enum AppTheme { System, Light, Dark }
public enum AppBackdrop { Mica, MicaAlt, Acrylic }

public sealed class TorznabIndexer
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    [JsonConverter(typeof(SecretConverter))] public string ApiKey { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class WatchFolder
{
    public string Path { get; set; } = "";
    public string Category { get; set; } = "";
    public string SavePath { get; set; } = "";
}

/// <summary>Everything the user can configure. Speeds are KiB/s and zero always means unlimited.</summary>
public sealed class AppSettings
{
    // Appearance and behaviour
    public AppTheme Theme { get; set; } = AppTheme.System;
    public AppBackdrop Backdrop { get; set; } = AppBackdrop.Mica;
    /// <summary>As #RRGGBB. Empty follows Windows.</summary>
    public string Accent { get; set; } = "";
    public bool ConfirmRemove { get; set; } = true;
    public bool ConfirmExit { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool MinimizeToTray { get; set; }
    public bool StartMinimized { get; set; }
    public bool StartWithWindows { get; set; }
    public bool SpeedInTitle { get; set; }
    public bool NotifyOnAdd { get; set; }
    public bool NotifyOnFinish { get; set; } = true;
    public bool CheckForUpdates { get; set; } = true;
    public bool PreventSleepDownloading { get; set; } = true;
    public bool PreventSleepSeeding { get; set; }
    public DoubleClickAction DoubleClick { get; set; } = DoubleClickAction.StartOrStop;
    public DoubleClickAction DoubleClickCompleted { get; set; } = DoubleClickAction.OpenFolder;
    /// <summary>In pixels that do not depend on the display scale. Zero until the window has been closed once.</summary>
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    public Dictionary<string, double> ColumnWidths { get; set; } = [];
    public List<string>? VisibleColumns { get; set; }
    public string LockPasswordHash { get; set; } = "";

    // Downloads
    public string SavePath { get; set; } = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public bool UseIncompletePath { get; set; }
    public string IncompletePath { get; set; } = "";
    public bool ShowAddDialog { get; set; } = true;
    public bool AddStopped { get; set; }
    public bool AddToTopOfQueue { get; set; }
    public StopCondition AddStopCondition { get; set; }
    public ContentLayout Layout { get; set; }
    public bool AutomaticManagement { get; set; }
    public bool Preallocate { get; set; }
    public bool PartialSuffix { get; set; } = true;
    public bool DeleteTorrentFileAfterAdd { get; set; }
    public string BackupTorrentFolder { get; set; } = "";
    public List<WatchFolder> WatchFolders { get; set; } = [];
    public List<string> ExcludedFileNames { get; set; } = [];
    public bool MergeTrackersOnDuplicate { get; set; }
    /// <summary>Files deleted together with a torrent go to the Recycle Bin.</summary>
    public bool UseRecycleBin { get; set; } = true;
    public bool MarkDownloads { get; set; } = true;
    public bool RecheckOnFinish { get; set; }
    public bool AddNestedTorrents { get; set; }
    /// <summary>One per line: a site, then name=value.</summary>
    [JsonConverter(typeof(SecretConverter))] public string Cookies { get; set; } = "";
    public string RunOnAdded { get; set; } = "";
    public string RunOnFinished { get; set; } = "";
    public bool MailEnabled { get; set; }
    public string MailServer { get; set; } = "";
    public int MailPort { get; set; } = 587;
    public bool MailTls { get; set; } = true;
    public string MailFrom { get; set; } = "";
    public string MailTo { get; set; } = "";
    public string MailUser { get; set; } = "";
    [JsonConverter(typeof(SecretConverter))] public string MailPassword { get; set; } = "";

    // Connection
    public NetworkMode Network { get; set; } = NetworkMode.VpnOnly;
    public bool VpnAutoConnect { get; set; } = true;
    /// <summary>Only read once, to move an older version's choice to where VPNs are kept now.</summary>
    public string VpnLocation { get; set; } = "";
    public string BindAddress { get; set; } = "";
    public TransportMode Transport { get; set; } = TransportMode.TcpAndUtp;
    public int ListenPort { get; set; } = Random.Shared.Next(20000, 60000);
    public bool PortForwarding { get; set; } = true;
    public int MaxConnections { get; set; } = 500;
    public int MaxConnectionsPerTorrent { get; set; } = 100;
    public int MaxUploadSlotsPerTorrent { get; set; } = 8;
    public ProxyKind Proxy { get; set; }
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; } = 1080;
    public string ProxyUser { get; set; } = "";
    [JsonConverter(typeof(SecretConverter))] public string ProxyPassword { get; set; } = "";
    public bool IpFilterEnabled { get; set; }
    public string IpFilterPath { get; set; } = "";
    public List<string> BannedPeers { get; set; } = [];
    public bool BlockPrivilegedPorts { get; set; }
    public DynamicDnsProvider DynamicDns { get; set; }
    public string DynamicDnsHost { get; set; } = "";
    public string DynamicDnsUser { get; set; } = "";
    [JsonConverter(typeof(SecretConverter))] public string DynamicDnsPassword { get; set; } = "";

    // Speed
    public int DownloadLimit { get; set; }
    public int UploadLimit { get; set; }
    public int AltDownloadLimit { get; set; } = 1024;
    public int AltUploadLimit { get; set; } = 256;
    public bool AltSpeedEnabled { get; set; }
    public bool ScheduleEnabled { get; set; }
    public TimeOnly ScheduleFrom { get; set; } = new(8, 0);
    public TimeOnly ScheduleTo { get; set; } = new(20, 0);
    public ScheduleDays ScheduleDays { get; set; }

    // BitTorrent
    public bool Dht { get; set; } = true;
    public bool PeerExchange { get; set; } = true;
    public bool LocalDiscovery { get; set; } = true;
    public EncryptionMode Encryption { get; set; }
    public bool QueueingEnabled { get; set; } = true;
    public int MaxActiveDownloads { get; set; } = 3;
    public int MaxActiveSeeds { get; set; } = 3;
    public int MaxActiveTorrents { get; set; } = 5;
    public bool IgnoreSlowTorrents { get; set; }
    public int SlowDownloadRate { get; set; } = 2;
    public int SlowUploadRate { get; set; } = 2;
    public int SlowSeconds { get; set; } = 60;
    /// <summary>Negative means no limit.</summary>
    public double RatioLimit { get; set; } = -1;
    public int SeedingMinutesLimit { get; set; } = -1;
    public int InactiveSeedingMinutesLimit { get; set; } = -1;
    public ShareLimitAction ShareAction { get; set; }
    public List<string> ExtraTrackers { get; set; } = [];
    public string ExtraTrackersUrl { get; set; } = "";
    public bool ShowCountries { get; set; } = true;
    public bool ShowHostNames { get; set; }
    /// <summary>The port told to trackers and peers. Zero means the one listened on.</summary>
    public int ReportedPort { get; set; }
    public bool CacheReads { get; set; }
    /// <summary>MiB/s.</summary>
    public int DiskReadLimit { get; set; }
    public int DiskWriteLimit { get; set; }
    public int RequestTimeoutSeconds { get; set; } = 40;
    public int SaveSeconds { get; set; } = 30;
    /// <summary>Host and port. Empty uses the built-in list.</summary>
    public List<string> DhtNodes { get; set; } = [];
    public bool TrackerEnabled { get; set; }
    public int TrackerPort { get; set; } = 9000;
    public int DiskCacheMiB { get; set; } = 64;
    public int MaxOpenFiles { get; set; } = 200;
    public int MaxHalfOpen { get; set; } = 50;

    // RSS
    public bool RssEnabled { get; set; }
    public int RssRefreshMinutes { get; set; } = 30;
    public int RssMaxArticles { get; set; } = 200;
    public bool RssAutoDownload { get; set; }
    public bool RssDownloadRepacks { get; set; } = true;

    // Search
    public string PythonPath { get; set; } = "";
    public List<TorznabIndexer> Indexers { get; set; } = [];
    public List<string> DisabledSearchPlugins { get; set; } = [];

    // Remote access
    public bool WebEnabled { get; set; }
    public string WebAddress { get; set; } = "127.0.0.1";
    public int WebPort { get; set; } = 8080;
    public string WebUser { get; set; } = "admin";
    public string WebPasswordHash { get; set; } = "";
    public string WebApiKeyHash { get; set; } = "";
    public bool WebBypassLocalhost { get; set; }
    public int WebMaxFailures { get; set; } = 5;
    public int WebBanSeconds { get; set; } = 3600;
    public int WebSessionSeconds { get; set; } = 3600;
    /// <summary>Host names the web interface answers to, besides addresses and this computer's own name.</summary>
    public List<string> WebHostNames { get; set; } = [];
    /// <summary>Address ranges, such as 192.168.1.0/24, that need no password.</summary>
    public List<string> WebTrustedNetworks { get; set; } = [];
    /// <summary>Reverse proxies whose X-Forwarded-For header is believed.</summary>
    public List<string> WebTrustedProxies { get; set; } = [];
    public List<string> WebHeaders { get; set; } = [];
    /// <summary>Folders the web interface may save in, besides those already chosen in the app.</summary>
    public List<string> WebSaveFolders { get; set; } = [];
    /// <summary>A folder with another web interface, holding "public" and optionally "private".</summary>
    public string WebFolder { get; set; } = "";
    public string WebCertificatePath { get; set; } = "";
    [JsonConverter(typeof(SecretConverter))] public string WebCertificatePassword { get; set; } = "";

    public AppSettings Clone() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonStore.Options), JsonStore.Options)!;
}

/// <summary>Atomic JSON files that survive a crash part way through a write.</summary>
public static class JsonStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T Load<T>(string path) where T : new()
    {
        foreach (var candidate in (string[])[path, path + ".bak"])
        {
            try
            {
                if (File.Exists(candidate) && JsonSerializer.Deserialize<T>(File.ReadAllText(candidate), Options) is { } value)
                    return value;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                Log.Warn($"Could not read {candidate}: {ex.Message}");
            }
        }
        return new T();
    }

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Options));
        if (File.Exists(path))
            File.Replace(temporary, path, path + ".bak");
        else
            File.Move(temporary, path);
    }
}
