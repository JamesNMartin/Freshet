using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Trackers;

namespace WinTorrent.Core.Session;

public sealed partial class TorrentSession
{
    async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                try
                {
                    tick++;
                    foreach (var item in items.Values)
                        Account(item);
                    ApplySchedule();
                    await DetectChangesAsync().ConfigureAwait(false);
                    EnforceShareLimits();
                    Reconcile();
                    if (tick % 5 == 0)
                        await MeasureAvailabilityAsync().ConfigureAwait(false);
                    Refresh();
                    if (tick % Math.Clamp(Settings.SaveSeconds, 5, 3600) == 0)
                    {
                        foreach (var item in items.Values.Where(i => i.Dirty))
                            Save(item);
                        JsonStore.Save(TotalsPath, totals);
                    }
                    Updated?.Invoke();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Error($"Session update failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Folds the engine's per-run counters into the totals that persist.</summary>
    void Account(TorrentItem item)
    {
        if (item.Manager is not { } manager)
            return;
        var received = manager.Monitor.DataBytesReceived;
        var sent = manager.Monitor.DataBytesSent;
        var down = received >= item.LastReceived ? received - item.LastReceived : received;
        var up = sent >= item.LastSent ? sent - item.LastSent : sent;
        (item.LastReceived, item.LastSent) = (received, sent);
        var r = item.Record;
        r.Downloaded += down;
        r.Uploaded += up;
        item.SessionReceived += down;
        item.SessionSent += up;
        sessionDownloaded += down;
        sessionUploaded += up;
        totals.Downloaded += down;
        totals.Uploaded += up;
        if (down + up > 0)
        {
            r.LastActivity = DateTimeOffset.Now;
            item.Dirty = true;
        }
        if (manager.State is TorrentState.Downloading or TorrentState.Seeding or TorrentState.Metadata)
        {
            r.ActiveSeconds++;
            if (item.Finished)
                r.SeedingSeconds++;
            item.Dirty = true;
        }

        var speed = item.Finished ? manager.Monitor.UploadRate : manager.Monitor.DownloadRate;
        var threshold = (item.Finished ? Settings.SlowUploadRate : Settings.SlowDownloadRate) * 1024L;
        if (speed >= threshold || !IsTransferring(manager))
            item.SlowSince = 0;
        else if (item.SlowSince == 0)
            item.SlowSince = Environment.TickCount64;
        item.SmoothedSpeed += (manager.Monitor.DownloadRate - item.SmoothedSpeed) * 0.1;
    }

    static bool IsTransferring(TorrentManager m) => m.State is TorrentState.Downloading or TorrentState.Seeding or TorrentState.Metadata;

    // ---- Completion and metadata ------------------------------------------------------------------------------

    async Task DetectChangesAsync()
    {
        foreach (var item in items.Values)
        {
            if (item.Manager is not { } manager || item.Moving)
                continue;
            if (!item.SawMetadata && manager.HasMetadata)
            {
                item.SawMetadata = true;
                Run(() => OnMetadataAsync(item, manager));
                continue;
            }
            var complete = manager.HasMetadata && manager.HashChecked && manager.State != TorrentState.Hashing && item.Complete;
            if (complete && !item.Finished)
            {
                item.Finished = true;
                Run(() => OnFinishedAsync(item));
            }
            else if (!complete && item.Finished && manager.HashChecked && manager.State != TorrentState.Hashing)
            {
                item.Finished = false; // more files were selected, or a recheck found damage
            }
            if (item.Record.StopCondition == StopCondition.FilesChecked && manager.HashChecked && manager.HasMetadata)
            {
                item.Record.StopCondition = StopCondition.None;
                if (!item.Finished)
                    item.Record.Stopped = true;
                item.Dirty = true;
            }
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>A magnet link has turned into a full torrent. Save it and apply everything that needed the file list.</summary>
    async Task OnMetadataAsync(TorrentItem item, TorrentManager manager)
    {
        await item.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var r = item.Record;
            var torrent = manager.Torrent!;
            var bytes = await File.ReadAllBytesAsync(manager.MetadataPath).ConfigureAwait(false);
            await File.WriteAllBytesAsync(MetadataPath(r.Id), bytes).ConfigureAwait(false);
            if (r.Name.Equals(r.Id, StringComparison.OrdinalIgnoreCase) || r.Name.Length == 0)
                r.Name = torrent.Name;
            r.RootFolder = RootFolderFor(torrent, r.Layout);
            ApplyExclusions(r, torrent);
            // The engine has only just checked the bare save path. If this data is already in the torrent's own folder, it has
            // to look again there; otherwise the files can move without interrupting the peers that sent the metadata.
            var existing = manager.Files.Where((f, i) => f.Length > 0 && File.Exists(FilePath(r, i, f)) && !string.Equals(f.FullPath, FilePath(r, i, f), StringComparison.OrdinalIgnoreCase)).Any();
            if (existing)
                await StopKeepingPeersAsync(item, manager).ConfigureAwait(false);
            await ApplyFileStateAsync(item, manager).ConfigureAwait(false);
            if (existing)
                await manager.HashCheckAsync(autoStart: false).ConfigureAwait(false);
            await ApplyPickerAsync(item, manager).ConfigureAwait(false);
            if (r.StopCondition == StopCondition.MetadataReceived)
            {
                r.StopCondition = StopCondition.None;
                r.Stopped = true;
            }
            Save(item);
            BackupMetadata(r, bytes);
            Log.Info($"Metadata received for \"{r.Name}\"");
        }
        finally
        {
            item.Gate.Release();
        }
    }

    async Task OnFinishedAsync(TorrentItem item)
    {
        var r = item.Record;
        var first = r.CompletedOn is null && r.Downloaded > 0;
        if (item.Manager is { } manager)
            await engine!.DiskManager.FlushAsync(manager).ConfigureAwait(false); // before anything is told the file is ready
        if (first && Settings.RecheckOnFinish)
        {
            await RecheckAsync(r.Id).ConfigureAwait(false);
            if (!item.Complete)
            {
                item.Finished = false;
                Log.Warn($"\"{r.Name}\" failed its final check. The damaged parts are downloaded again.");
                return;
            }
        }
        r.CompletedOn ??= DateTimeOffset.Now;
        if (r.IncompletePath is not null)
            await RelocateAsync(item, r.SavePath, null).ConfigureAwait(false);
        Save(item);
        Refresh(item);
        if (!first)
            return; // the data was already there when the torrent was added
        if (Settings.MarkDownloads && item.Manager is { } done)
            foreach (var file in done.Files.Where(f => f.Priority != Priority.DoNotDownload))
                Services.ContentFiles.MarkAsDownloaded(file.FullPath);
        Log.Info($"Finished downloading \"{r.Name}\"");
        TorrentFinished?.Invoke(item.Snapshot);
        if (Settings.AddNestedTorrents)
            await AddNestedAsync(item).ConfigureAwait(false);
        if (items.Values.All(i => i.Finished || i.Record.Stopped))
            AllFinished?.Invoke();
    }

    /// <summary>Some torrents only carry other .torrent files. Adds those next to them.</summary>
    async Task AddNestedAsync(TorrentItem item)
    {
        foreach (var file in item.Manager?.Files.Where(f => f.Path.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) && f.Length < 64 << 20 && f.Priority != Priority.DoNotDownload).ToList() ?? [])
        {
            try
            {
                await AddFileAsync(await File.ReadAllBytesAsync(file.FullPath).ConfigureAwait(false), new AddOptions { SavePath = item.Record.SavePath, Category = item.Record.Category }).ConfigureAwait(false);
            }
            catch (DuplicateTorrentException)
            {
            }
            catch (Exception ex) when (ex is TorrentException or IOException or UnauthorizedAccessException or MonoTorrent.BEncoding.BEncodingException)
            {
                Log.Warn($"\"{file.Path}\" could not be added: {ex.Message}");
            }
        }
    }

    // ---- Queueing ---------------------------------------------------------------------------------------------

    /// <summary>Decides which torrents may run, then nudges the engine towards that.</summary>
    void Reconcile()
    {
        var s = Settings;
        int downloads = 0, seeds = 0, active = 0;
        foreach (var item in items.Values.OrderBy(i => i.Finished).ThenBy(i => i.Record.QueuePosition))
        {
            var r = item.Record;
            if (item.Manager is not { } manager || item.Moving || item.Checking)
                continue;
            var wants = !r.Stopped && !item.MissingFiles && !paused && item.Problem is null;
            var run = wants;
            if (wants && s.QueueingEnabled && !r.Forced)
            {
                var slow = s.IgnoreSlowTorrents && item.SlowSince != 0 && Environment.TickCount64 - item.SlowSince > s.SlowSeconds * 1000L;
                var fits = (s.MaxActiveTorrents <= 0 || active < s.MaxActiveTorrents)
                    && (item.Finished ? s.MaxActiveSeeds <= 0 || seeds < s.MaxActiveSeeds : s.MaxActiveDownloads <= 0 || downloads < s.MaxActiveDownloads);
                run = fits || (slow && IsTransferring(manager));
                if (run && !slow)
                {
                    active++;
                    if (item.Finished)
                        seeds++;
                    else
                        downloads++;
                }
            }
            item.Queued = wants && !run;

            var state = manager.State;
            if (state == TorrentState.Error)
            {
                item.Problem = manager.Error?.Exception?.Message ?? "Unknown error";
                Log.Error($"\"{r.Name}\" stopped: {item.Problem}");
                TorrentFailed?.Invoke(item.Snapshot);
                run = false;
            }
            var running = state is not (TorrentState.Stopped or TorrentState.Stopping or TorrentState.Error);
            if (run && state == TorrentState.Stopped)
                Attempt(item, manager, m => StartManagerAsync(item, m));
            else if (!run && running)
                Attempt(item, manager, StopManagerAsync);
        }
    }

    void Attempt(TorrentItem item, TorrentManager manager, Func<TorrentManager, Task> change)
    {
        if (!item.Gate.Wait(0))
            return; // busy; the next tick looks again
        Run(async () =>
        {
            try
            {
                if (ReferenceEquals(item.Manager, manager) && !item.Removed)
                    await change(manager).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TorrentException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine(ex); // lost a race with another state change
            }
            finally
            {
                item.Gate.Release();
            }
        });
    }

    /// <summary>For stops that are only a pause in our own work. A small swarm may have no other way to find those peers again.</summary>
    static async Task StopKeepingPeersAsync(TorrentItem item, TorrentManager manager)
    {
        if (manager.State == TorrentState.Stopped)
            return;
        item.PeersToRestore = (await manager.GetPeersAsync().ConfigureAwait(false))
            .Where(p => p.ConnectionDirection == Direction.Outgoing).Select(p => new PeerInfo(p.Uri)).ToList();
        await StopManagerAsync(manager).ConfigureAwait(false);
    }

    static async Task StartManagerAsync(TorrentItem item, TorrentManager manager)
    {
        await manager.StartAsync().ConfigureAwait(false);
        var peers = item.PeersToRestore;
        item.PeersToRestore = [];
        if (peers.Count > 0)
            await manager.AddPeersAsync(peers).ConfigureAwait(false);
    }

    static async Task StopManagerAsync(TorrentManager manager)
    {
        if (manager.State == TorrentState.Stopped)
            return;
        if (manager.State != TorrentState.Stopping)
            await manager.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        for (var i = 0; i < 100 && manager.State != TorrentState.Stopped; i++)
            await Task.Delay(50).ConfigureAwait(false);
    }

    // ---- Limits -----------------------------------------------------------------------------------------------

    bool? scheduled;

    internal static bool InSchedule(AppSettings s, DateTime now)
    {
        var day = now.DayOfWeek;
        var time = TimeOnly.FromDateTime(now);
        // After midnight, an overnight window still belongs to the day on which it began.
        if (s.ScheduleFrom > s.ScheduleTo && time < s.ScheduleTo)
            day = now.AddDays(-1).DayOfWeek;
        var weekend = day is DayOfWeek.Saturday or DayOfWeek.Sunday;
        if (s.ScheduleDays == ScheduleDays.Weekdays && weekend || s.ScheduleDays == ScheduleDays.Weekends && !weekend)
            return false;
        return time.IsBetween(s.ScheduleFrom, s.ScheduleTo);
    }

    void ApplySchedule()
    {
        if (!Settings.ScheduleEnabled)
        {
            scheduled = null;
            return;
        }
        // Acts only at a boundary, so that switching by hand in between is respected.
        var inside = InSchedule(Settings, DateTime.Now);
        if (inside == scheduled)
            return;
        scheduled = inside;
        Run(() => SetAltSpeedAsync(inside));
    }

    (int Down, int Up) EffectiveLimits()
        => Settings.AltSpeedEnabled ? (Settings.AltDownloadLimit, Settings.AltUploadLimit) : (Settings.DownloadLimit, Settings.UploadLimit);

    public async Task SetAltSpeedAsync(bool enabled)
    {
        if (Settings.AltSpeedEnabled == enabled)
            return;
        Settings.AltSpeedEnabled = enabled;
        if (engine is { } current)
            await current.UpdateSettingsAsync(BuildEngineSettings()).ConfigureAwait(false);
        Log.Info(enabled ? "Alternative speed limits are on" : "Alternative speed limits are off");
        SettingsChanged?.Invoke();
    }

    /// <summary>Raised when the session itself changes something in <see cref="Settings"/> that should be saved.</summary>
    public event Action? SettingsChanged;

    void EnforceShareLimits()
    {
        foreach (var item in items.Values)
        {
            var r = item.Record;
            if (!item.Finished || r.Stopped || item.Moving || item.Manager is not { State: TorrentState.Seeding })
                continue;
            var ratio = r.RatioLimit ?? Settings.RatioLimit;
            var minutes = r.SeedingMinutesLimit ?? Settings.SeedingMinutesLimit;
            var idle = r.InactiveMinutesLimit ?? Settings.InactiveSeedingMinutesLimit;
            var quietSince = new[] { r.LastActivity ?? r.AddedOn, r.CompletedOn ?? r.AddedOn }.Max();
            var reached = ratio >= 0 && Ratio(item) >= ratio ? "share ratio"
                : minutes >= 0 && r.SeedingSeconds >= minutes * 60L ? "seeding time"
                : idle >= 0 && DateTimeOffset.Now - quietSince >= TimeSpan.FromMinutes(idle) ? "inactive seeding time" : null;
            if (reached is null)
                continue;
            var action = r.ShareAction ?? Settings.ShareAction;
            if (action == ShareLimitAction.SuperSeed && r.SuperSeeding)
                continue;
            Log.Info($"\"{r.Name}\" reached its {reached} limit");
            switch (action)
            {
                case ShareLimitAction.Remove:
                case ShareLimitAction.RemoveWithContent:
                    Run(() => RemoveAsync(r.Id, action == ShareLimitAction.RemoveWithContent));
                    break;
                case ShareLimitAction.SuperSeed:
                    Run(() => SetSuperSeedingAsync(r.Id, true));
                    break;
                default:
                    r.Stopped = true;
                    Save(item);
                    break;
            }
        }
    }

    static double Ratio(TorrentItem item)
    {
        var r = item.Record;
        // Data that was already on disk was never downloaded here, so measure sharing against the size instead.
        var basis = r.Downloaded > 0 ? r.Downloaded : item.Manager?.Torrent?.Size ?? 0;
        return basis > 0 ? (double)r.Uploaded / basis : 0;
    }

    // ---- Snapshots --------------------------------------------------------------------------------------------

    async Task MeasureAvailabilityAsync()
    {
        foreach (var item in items.Values)
        {
            if (item.Manager is not { HasMetadata: true, State: TorrentState.Downloading } manager)
            {
                item.Availability = 0;
                continue;
            }
            var peers = await manager.GetPeersAsync().ConfigureAwait(false);
            var counts = CountPieces(manager, peers);
            var least = counts.Min();
            item.Availability = least + (double)counts.Count(c => c > least) / counts.Length;
            if (peers.Any(p => p.IsSeeder))
                item.Record.LastSeenComplete = DateTimeOffset.Now;
        }
    }

    static int[] CountPieces(TorrentManager manager, IEnumerable<PeerId> peers)
    {
        var counts = new int[manager.Torrent!.PieceCount];
        foreach (var bits in peers.Select(p => p.BitField).Append(manager.Bitfield))
            if (bits.Length == counts.Length)
                for (var i = 0; i < counts.Length; i++)
                    if (bits[i])
                        counts[i]++;
        return counts;
    }

    void Refresh()
    {
        foreach (var item in items.Values)
            Refresh(item);
        long free = 0;
        try
        {
            free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Settings.SavePath))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
        }
        var current = engine;
        Totals = new SessionSnapshot(
            current?.TotalDownloadRate ?? 0, current?.TotalUploadRate ?? 0, sessionDownloaded, sessionUploaded, totals.Downloaded, totals.Uploaded,
            current?.Dht.NodeCount ?? 0, current?.ConnectionManager.OpenConnections ?? 0, free, Settings.AltSpeedEnabled,
            current?.ListenerBundle.BoundEndPoints.Length > 0, network.Name, network.IsReady,
            current?.DiskManager.ReadRate ?? 0, current?.DiskManager.WriteRate ?? 0);
    }

    void Refresh(TorrentItem item)
    {
        var r = item.Record;
        var manager = item.Manager;
        var torrent = manager?.Torrent;
        long total = torrent?.Size ?? 0, wanted = 0;
        if (torrent is not null)
            wanted = manager!.Files.Where(f => f.Priority != Priority.DoNotDownload).Sum(f => f.Length);
        var progress = torrent is null ? 0 : manager!.State == TorrentState.Hashing ? manager.Progress / 100 : wanted == 0 ? 1 : manager.PartialProgress / 100;
        var remaining = (long)(wanted * (1 - Math.Clamp(progress, 0, 1)));
        var monitor = manager?.Monitor;
        var trackers = manager?.TrackerManager.Tiers.SelectMany(t => t.Trackers).ToList() ?? [];
        var scrape = manager?.TrackerManager.Tiers.SelectMany(t => t.ScrapeInfo.Values).ToList() ?? [];
        var status = StatusOf(item, manager);
        long down = monitor?.DownloadRate ?? 0, up = monitor?.UploadRate ?? 0;

        item.Snapshot = new TorrentSnapshot
        {
            Id = r.Id,
            Name = r.Name,
            HashV1 = manager?.InfoHashes.V1?.ToHex().ToLowerInvariant(),
            HashV2 = manager?.InfoHashes.V2?.ToHex().ToLowerInvariant(),
            Status = status,
            Forced = r.Forced && !r.Stopped,
            Error = item.Problem,
            Size = wanted,
            TotalSize = total,
            Progress = progress,
            Remaining = remaining,
            DownloadSpeed = down,
            UploadSpeed = up,
            Downloaded = r.Downloaded,
            Uploaded = r.Uploaded,
            SessionDownloaded = item.SessionReceived,
            SessionUploaded = item.SessionSent,
            Seeds = manager?.Peers.Seeds ?? 0,
            Leeches = manager?.Peers.Leechs ?? 0,
            SwarmSeeds = scrape.Count > 0 ? scrape.Max(s => s.Complete) : 0,
            SwarmLeeches = scrape.Count > 0 ? scrape.Max(s => s.Incomplete) : 0,
            Ratio = Ratio(item),
            Availability = item.Availability,
            Eta = remaining > 0 && item.SmoothedSpeed > 100 && status == TorrentStatus.Downloading ? TimeSpan.FromSeconds(Math.Min(remaining / item.SmoothedSpeed, 8_640_000)) : null,
            QueuePosition = r.QueuePosition + 1,
            Category = r.Category,
            Tags = [.. r.Tags],
            AddedOn = r.AddedOn,
            CompletedOn = r.CompletedOn,
            LastActivity = r.LastActivity,
            LastSeenComplete = r.LastSeenComplete,
            CreatedOn = torrent is not null && torrent.CreationDate > DateTime.UnixEpoch ? torrent.CreationDate : null,
            Tracker = (trackers.FirstOrDefault(t => t.Status == TrackerState.Ok) ?? trackers.FirstOrDefault())?.Uri.OriginalString ?? "",
            TrackerHosts = trackers.Select(t => t.Uri.Host).Distinct().ToList(),
            TrackerFailed = trackers.Count > 0 && trackers.All(t => t.Status is TrackerState.Offline or TrackerState.InvalidResponse),
            TrackerWarned = trackers.Any(t => t.WarningMessage.Length > 0),
            DownloadLimit = r.DownloadLimit,
            UploadLimit = r.UploadLimit,
            RatioLimit = r.RatioLimit,
            SeedingMinutesLimit = r.SeedingMinutesLimit,
            InactiveMinutesLimit = r.InactiveMinutesLimit,
            ShareAction = r.ShareAction,
            ActiveTime = TimeSpan.FromSeconds(r.ActiveSeconds),
            SeedingTime = TimeSpan.FromSeconds(r.SeedingSeconds),
            SavePath = r.SavePath,
            IncompletePath = r.IncompletePath,
            ContentPath = torrent is null ? BaseFolder(r) : manager!.Files.Count == 1 ? manager.Files[0].DownloadCompleteFullPath : ContentRoot(r),
            Comment = r.Comment ?? torrent?.Comment ?? "",
            CreatedBy = torrent?.CreatedBy ?? "",
            Private = torrent?.IsPrivate ?? false,
            HasMetadata = torrent is not null,
            Sequential = r.Sequential,
            EdgesFirst = r.EdgesFirst,
            SuperSeeding = r.SuperSeeding,
            AutoManaged = r.AutoManaged,
            PieceCount = torrent?.PieceCount ?? 0,
            PieceSize = torrent?.PieceLength ?? 0,
            PiecesHave = torrent is null ? 0 : manager!.Bitfield.TrueCount,
            HashFails = manager?.HashFails ?? 0,
            Connections = manager?.OpenConnections ?? 0,
            Magnet = r.Magnet ?? (manager is null ? "" : new MagnetLink(manager.InfoHashes, r.Name, trackers.Select(t => t.Uri.OriginalString).ToList()).ToV1StringOrEmpty()),
        };
    }

    TorrentStatus StatusOf(TorrentItem item, TorrentManager? manager)
    {
        if (item.Moving)
            return TorrentStatus.Moving;
        if (item.Problem is not null || manager is null)
            return TorrentStatus.Errored;
        if (item.MissingFiles)
            return TorrentStatus.MissingFiles;
        if (item.Checking || manager.State is TorrentState.Hashing or TorrentState.HashingPaused or TorrentState.FetchingHashes)
            return TorrentStatus.Checking;
        if (item.Record.Stopped || paused)
            return item.Finished ? TorrentStatus.Completed : TorrentStatus.Stopped;
        if (item.Queued)
            return item.Finished ? TorrentStatus.QueuedSeeding : TorrentStatus.QueuedDownload;
        if (!network.IsReady)
            return TorrentStatus.Blocked;
        if (!manager.HasMetadata)
            return TorrentStatus.FetchingMetadata;
        if (item.Finished)
            return manager.Monitor.UploadRate > 0 ? TorrentStatus.Seeding : TorrentStatus.StalledSeeding;
        return manager.Monitor.DownloadRate > 0 ? TorrentStatus.Downloading : TorrentStatus.StalledDownloading;
    }
}

static class MagnetExtensions
{
    /// <summary>The engine can only format v1 links; v2-only torrents get a hand-built one.</summary>
    public static string ToV1StringOrEmpty(this MagnetLink link)
        => link.InfoHashes.V1 is not null ? link.ToV1String() : $"magnet:?xt=urn:btmh:1220{link.InfoHashes.V2!.ToHex().ToLowerInvariant()}&dn={Uri.EscapeDataString(link.Name ?? "")}";
}
