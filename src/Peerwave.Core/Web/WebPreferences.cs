using System.Text.Json;
using System.Text.Json.Nodes;

namespace Peerwave.Core.Web;

/// <summary>
/// Translates settings to and from the names remotes expect. Commands to run, the web password and anything secret are left
/// out on purpose: a leaked web password must not become a way to run programs on this computer.
/// </summary>
static class WebPreferences
{
    sealed record Entry(Func<AppSettings, JsonNode?> Get, Action<AppSettings, JsonElement>? Set);

    static Entry Flag(Func<AppSettings, bool> get, Action<AppSettings, bool> set) => new(s => get(s), (s, v) => set(s, v.GetBoolean()));
    static Entry Int(Func<AppSettings, int> get, Action<AppSettings, int> set, int min, int max) => new(s => get(s), (s, v) => set(s, Math.Clamp(v.GetInt32(), min, max)));
    /// <summary>KiB/s here, bytes per second there.</summary>
    static Entry Speed(Func<AppSettings, int> get, Action<AppSettings, int> set) => new(s => get(s) * 1024L, (s, v) => set(s, (int)Math.Clamp((v.GetInt64() + 1023) / 1024, 0, int.MaxValue / 1024)));
    static Entry Text(Func<AppSettings, string> get, Action<AppSettings, string> set) => new(s => get(s), (s, v) => set(s, v.GetString() ?? ""));
    static Entry Fixed(JsonNode? value) => new(_ => value?.DeepClone(), null);

    static readonly Dictionary<string, Entry> Map = new()
    {
        ["save_path"] = Text(s => s.SavePath, (s, v) => s.SavePath = Folder(v)),
        ["temp_path_enabled"] = Flag(s => s.UseIncompletePath, (s, v) => s.UseIncompletePath = v),
        ["temp_path"] = Text(s => s.IncompletePath, (s, v) => s.IncompletePath = v.Length == 0 ? "" : Folder(v)),
        ["add_stopped_enabled"] = Flag(s => s.AddStopped, (s, v) => s.AddStopped = v),
        ["add_to_top_of_queue"] = Flag(s => s.AddToTopOfQueue, (s, v) => s.AddToTopOfQueue = v),
        ["auto_tmm_enabled"] = Flag(s => s.AutomaticManagement, (s, v) => s.AutomaticManagement = v),
        ["preallocate_all"] = Flag(s => s.Preallocate, (s, v) => s.Preallocate = v),
        ["incomplete_files_ext"] = Flag(s => s.PartialSuffix, (s, v) => s.PartialSuffix = v),
        ["torrent_content_layout"] = new(s => s.Layout.ToString(), (s, v) => s.Layout = Enum.Parse<ContentLayout>(v.GetString()!, true)),
        ["torrent_stop_condition"] = new(s => s.AddStopCondition.ToString(), (s, v) => s.AddStopCondition = Enum.Parse<StopCondition>(v.GetString()!, true)),
        ["torrent_content_remove_option"] = new(s => s.UseRecycleBin ? "MoveToTrash" : "Delete", (s, v) => s.UseRecycleBin = v.GetString() == "MoveToTrash"),
        ["mark_of_the_web"] = Flag(s => s.MarkDownloads, (s, v) => s.MarkDownloads = v),
        ["recheck_completed_torrents"] = Flag(s => s.RecheckOnFinish, (s, v) => s.RecheckOnFinish = v),
        ["resolve_peer_countries"] = Flag(s => s.ShowCountries, (s, v) => s.ShowCountries = v),
        ["block_peers_on_privileged_ports"] = Flag(s => s.BlockPrivilegedPorts, (s, v) => s.BlockPrivilegedPorts = v),
        ["enable_embedded_tracker"] = Flag(s => s.TrackerEnabled, (s, v) => s.TrackerEnabled = v),
        ["embedded_tracker_port"] = Int(s => s.TrackerPort, (s, v) => s.TrackerPort = v, 1, 65535),
        ["dht_bootstrap_nodes"] = new(s => string.Join(", ", s.DhtNodes), (s, v) => s.DhtNodes = [.. (v.GetString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]),
        ["add_trackers_url"] = Text(s => s.ExtraTrackersUrl, (s, v) => s.ExtraTrackersUrl = v),
        ["resolve_peer_host_names"] = Flag(s => s.ShowHostNames, (s, v) => s.ShowHostNames = v),
        ["announce_port"] = Int(s => s.ReportedPort, (s, v) => s.ReportedPort = v, 0, 65535),
        ["save_resume_data_interval"] = new(s => Math.Max(1, s.SaveSeconds / 60), (s, v) => s.SaveSeconds = Math.Clamp(v.GetInt32(), 1, 60) * 60),
        ["use_subcategories"] = Fixed(true),
        ["merge_trackers"] = Flag(s => s.MergeTrackersOnDuplicate, (s, v) => s.MergeTrackersOnDuplicate = v),
        ["excluded_file_names"] = new(s => string.Join('\n', s.ExcludedFileNames), (s, v) => s.ExcludedFileNames = Lines(v)),
        ["listen_port"] = Int(s => s.ListenPort, (s, v) => s.ListenPort = v, 0, 65535),
        ["upnp"] = Flag(s => s.PortForwarding, (s, v) => s.PortForwarding = v),
        ["max_connec"] = Int(s => s.MaxConnections, (s, v) => s.MaxConnections = v, 1, 10000),
        ["max_connec_per_torrent"] = Int(s => s.MaxConnectionsPerTorrent, (s, v) => s.MaxConnectionsPerTorrent = v, 1, 10000),
        ["max_uploads_per_torrent"] = Int(s => s.MaxUploadSlotsPerTorrent, (s, v) => s.MaxUploadSlotsPerTorrent = v, 1, 1000),
        ["ip_filter_enabled"] = Flag(s => s.IpFilterEnabled, (s, v) => s.IpFilterEnabled = v),
        ["banned_IPs"] = new(s => string.Join('\n', s.BannedPeers), (s, v) => s.BannedPeers = Lines(v)),
        ["dl_limit"] = Speed(s => s.DownloadLimit, (s, v) => s.DownloadLimit = v),
        ["up_limit"] = Speed(s => s.UploadLimit, (s, v) => s.UploadLimit = v),
        ["alt_dl_limit"] = Speed(s => s.AltDownloadLimit, (s, v) => s.AltDownloadLimit = v),
        ["alt_up_limit"] = Speed(s => s.AltUploadLimit, (s, v) => s.AltUploadLimit = v),
        ["scheduler_enabled"] = Flag(s => s.ScheduleEnabled, (s, v) => s.ScheduleEnabled = v),
        ["schedule_from_hour"] = Int(s => s.ScheduleFrom.Hour, (s, v) => s.ScheduleFrom = new(v, s.ScheduleFrom.Minute), 0, 23),
        ["schedule_from_min"] = Int(s => s.ScheduleFrom.Minute, (s, v) => s.ScheduleFrom = new(s.ScheduleFrom.Hour, v), 0, 59),
        ["schedule_to_hour"] = Int(s => s.ScheduleTo.Hour, (s, v) => s.ScheduleTo = new(v, s.ScheduleTo.Minute), 0, 23),
        ["schedule_to_min"] = Int(s => s.ScheduleTo.Minute, (s, v) => s.ScheduleTo = new(s.ScheduleTo.Hour, v), 0, 59),
        ["scheduler_days"] = Int(s => (int)s.ScheduleDays, (s, v) => s.ScheduleDays = (ScheduleDays)v, 0, 2),
        ["dht"] = Flag(s => s.Dht, (s, v) => s.Dht = v),
        ["pex"] = Flag(s => s.PeerExchange, (s, v) => s.PeerExchange = v),
        ["lsd"] = Flag(s => s.LocalDiscovery, (s, v) => s.LocalDiscovery = v),
        ["encryption"] = Int(s => (int)s.Encryption, (s, v) => s.Encryption = (EncryptionMode)v, 0, 2),
        ["bittorrent_protocol"] = Int(s => (int)s.Transport, (s, v) => s.Transport = (TransportMode)v, 0, 2),
        ["queueing_enabled"] = Flag(s => s.QueueingEnabled, (s, v) => s.QueueingEnabled = v),
        ["max_active_downloads"] = Int(s => s.MaxActiveDownloads, (s, v) => s.MaxActiveDownloads = v, -1, 10000),
        ["max_active_uploads"] = Int(s => s.MaxActiveSeeds, (s, v) => s.MaxActiveSeeds = v, -1, 10000),
        ["max_active_torrents"] = Int(s => s.MaxActiveTorrents, (s, v) => s.MaxActiveTorrents = v, -1, 10000),
        ["dont_count_slow_torrents"] = Flag(s => s.IgnoreSlowTorrents, (s, v) => s.IgnoreSlowTorrents = v),
        ["slow_torrent_dl_rate_threshold"] = Int(s => s.SlowDownloadRate, (s, v) => s.SlowDownloadRate = v, 1, 100000),
        ["slow_torrent_ul_rate_threshold"] = Int(s => s.SlowUploadRate, (s, v) => s.SlowUploadRate = v, 1, 100000),
        ["slow_torrent_inactive_timer"] = Int(s => s.SlowSeconds, (s, v) => s.SlowSeconds = v, 1, 100000),
        ["max_ratio_enabled"] = new(s => s.RatioLimit >= 0, (s, v) => s.RatioLimit = v.GetBoolean() ? Math.Max(s.RatioLimit, 0) : -1),
        ["max_ratio"] = new(s => s.RatioLimit, (s, v) => s.RatioLimit = v.GetDouble()),
        ["max_seeding_time_enabled"] = new(s => s.SeedingMinutesLimit >= 0, (s, v) => s.SeedingMinutesLimit = v.GetBoolean() ? Math.Max(s.SeedingMinutesLimit, 0) : -1),
        ["max_seeding_time"] = Int(s => s.SeedingMinutesLimit, (s, v) => s.SeedingMinutesLimit = v, -1, int.MaxValue),
        ["max_inactive_seeding_time_enabled"] = new(s => s.InactiveSeedingMinutesLimit >= 0, (s, v) => s.InactiveSeedingMinutesLimit = v.GetBoolean() ? Math.Max(s.InactiveSeedingMinutesLimit, 0) : -1),
        ["max_inactive_seeding_time"] = Int(s => s.InactiveSeedingMinutesLimit, (s, v) => s.InactiveSeedingMinutesLimit = v, -1, int.MaxValue),
        ["max_ratio_act"] = new(s => ToAction(s.ShareAction), (s, v) => s.ShareAction = FromAction(v.GetInt32())),
        ["add_trackers_enabled"] = new(s => s.ExtraTrackers.Count > 0, (s, v) => { if (!v.GetBoolean()) s.ExtraTrackers = []; }),
        ["add_trackers"] = new(s => string.Join('\n', s.ExtraTrackers), (s, v) => s.ExtraTrackers = Lines(v)),
        ["disk_cache"] = Int(s => s.DiskCacheMiB, (s, v) => s.DiskCacheMiB = v, 0, 1024),
        ["file_pool_size"] = Int(s => s.MaxOpenFiles, (s, v) => s.MaxOpenFiles = v, 1, 10000),
        ["rss_processing_enabled"] = Flag(s => s.RssEnabled, (s, v) => s.RssEnabled = v),
        ["rss_refresh_interval"] = Int(s => s.RssRefreshMinutes, (s, v) => s.RssRefreshMinutes = v, 1, 100000),
        ["rss_max_articles_per_feed"] = Int(s => s.RssMaxArticles, (s, v) => s.RssMaxArticles = v, 1, 10000),
        ["rss_auto_downloading_enabled"] = Flag(s => s.RssAutoDownload, (s, v) => s.RssAutoDownload = v),
        ["rss_download_repack_proper_episodes"] = Flag(s => s.RssDownloadRepacks, (s, v) => s.RssDownloadRepacks = v),
        ["web_ui_port"] = new(s => s.WebPort, null),
        ["web_ui_address"] = new(s => s.WebAddress, null),
        ["web_ui_username"] = new(s => s.WebUser, null),
        ["bypass_local_auth"] = new(s => s.WebBypassLocalhost, null),
        ["web_ui_session_timeout"] = Int(s => s.WebSessionSeconds, (s, v) => s.WebSessionSeconds = v, 60, 31_536_000),
        ["category_changed_tmm_enabled"] = Fixed(true),
        ["save_path_changed_tmm_enabled"] = Fixed(true),
        ["use_category_paths_in_manual_mode"] = Fixed(true),
        ["autorun_enabled"] = Fixed(false),
        ["locale"] = Fixed("en"),
    };

    public static JsonObject Read(AppSettings settings)
    {
        var json = new JsonObject();
        foreach (var (name, entry) in Map)
            json[name] = entry.Get(settings);
        return json;
    }

    /// <param name="approved">The folders that may be chosen, see <see cref="Approve"/>.</param>
    public static AppSettings Apply(AppSettings current, string json, IReadOnlyCollection<string> approved)
    {
        var next = current.Clone();
        using var document = JsonDocument.Parse(json);
        try
        {
            foreach (var property in document.RootElement.EnumerateObject())
                Map.GetValueOrDefault(property.Name)?.Set?.Invoke(next, property.Value);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new ArgumentException("A preference has the wrong type.", ex);
        }
        // Checked against the folders as they were, so one request cannot approve a folder for itself.
        if (next.SavePath != current.SavePath)
            Approve(next.SavePath, approved);
        if (next.IncompletePath != current.IncompletePath && next.IncompletePath.Length > 0)
            Approve(next.IncompletePath, approved);
        return next;
    }

    /// <summary>The API numbers these differently from the order used here.</summary>
    public static int ToAction(ShareLimitAction action) => action switch
    {
        ShareLimitAction.Remove => 1, ShareLimitAction.SuperSeed => 2, ShareLimitAction.RemoveWithContent => 3, _ => 0,
    };

    public static ShareLimitAction FromAction(int number) => number switch
    {
        1 => ShareLimitAction.Remove, 2 => ShareLimitAction.SuperSeed, 3 => ShareLimitAction.RemoveWithContent, _ => ShareLimitAction.Stop,
    };

    static List<string> Lines(JsonElement value) => [.. (value.GetString() ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    /// <summary>
    /// Remote users may not name a network share: opening one would contact that server outside the tunnel and offer it this
    /// user's Windows credentials.
    /// </summary>
    public static string Folder(string path)
    {
        path = path.Replace('/', '\\').Trim();
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new ArgumentException("Enter a full path to a local folder, such as D:\\Downloads.");
        return Path.GetFullPath(path);
    }

    /// <summary>
    /// Remote users may only save inside folders that were chosen in the app. Anywhere else, such as the Startup folder, a
    /// download could become a program that Windows runs.
    /// </summary>
    public static string Approve(string path, IEnumerable<string> approved)
    {
        static string Closed(string folder) => Path.GetFullPath(folder).Replace('/', '\\').TrimEnd('\\') + '\\';
        if (!approved.Any(a => a.Length > 0 && Closed(path).StartsWith(Closed(a), StringComparison.OrdinalIgnoreCase)))
        {
            Log.Warn($"The web interface was asked to save in \"{path}\", which is not an approved folder. It can be added in Settings, under Remote access.");
            throw new WebException(409, "That folder is not approved for the web interface. Add it in Peerwave on the computer itself: Settings, Remote access.");
        }
        return path;
    }
}
