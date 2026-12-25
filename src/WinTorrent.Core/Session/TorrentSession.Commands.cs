using System.Net;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.Trackers;
using WinTorrent.Network;

namespace WinTorrent.Core.Session;

public enum QueueMove { Up, Down, Top, Bottom }

public sealed partial class TorrentSession
{
    TorrentItem Get(string id) => items.TryGetValue(id, out var item) ? item : throw new KeyNotFoundException("That torrent is no longer in the list.");

    /// <summary>Changes a torrent while nothing else can touch its engine state.</summary>
    async Task ChangeAsync(string id, Func<TorrentItem, TorrentManager?, Task> change)
    {
        var item = Get(id);
        await item.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await change(item, item.Manager).ConfigureAwait(false);
            Save(item);
        }
        finally
        {
            item.Gate.Release();
        }
        Refresh(item);
    }

    // ---- Running ----------------------------------------------------------------------------------------------

    public void Start(string id, bool force = false)
    {
        var item = Get(id);
        item.Record.Stopped = false;
        item.Record.Forced = force;
        item.Problem = null;
        if (item.MissingFiles)
        {
            item.MissingFiles = false;
            Run(() => RecheckAsync(id));
        }
        Save(item);
        Refresh(item);
    }

    public void Stop(string id)
    {
        var item = Get(id);
        item.Record.Stopped = true;
        item.Record.Forced = false;
        Save(item);
        Refresh(item);
    }

    /// <summary>Halts every torrent without changing which ones are meant to be running.</summary>
    public void SetPaused(bool value)
    {
        paused = value;
        Log.Info(value ? "Session paused" : "Session resumed");
    }

    public Task RecheckAsync(string id) => ChangeAsync(id, async (item, manager) =>
    {
        if (manager is not { HasMetadata: true })
            return;
        item.Checking = true;
        item.MissingFiles = false;
        item.Problem = null;
        try
        {
            await StopKeepingPeersAsync(item, manager).ConfigureAwait(false);
            await manager.HashCheckAsync(autoStart: false).ConfigureAwait(false);
        }
        finally
        {
            item.Checking = false;
        }
        Log.Info($"Rechecked \"{item.Record.Name}\": {manager.PartialProgress:F1}% present");
    });

    public async Task ReannounceAsync(string id)
    {
        if (Get(id).Manager is not { } manager || !IsTransferring(manager))
            return;
        await manager.TrackerManager.AnnounceAsync(CancellationToken.None);
        if (manager.CanUseDht)
            await manager.DhtAnnounceAsync();
    }

    public async Task RemoveAsync(string id, bool deleteContent)
    {
        await structure.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!items.TryRemove(id, out var item))
                return;
            await item.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                item.Removed = true;
                List<string> files = [];
                if (item.Manager is { } manager)
                {
                    if (deleteContent && manager.HasMetadata)
                        files = manager.Files.SelectMany(f => new[] { f.DownloadCompleteFullPath, f.DownloadIncompleteFullPath }).Distinct().ToList();
                    await StopManagerAsync(manager).ConfigureAwait(false);
                    await engine!.RemoveAsync(manager, RemoveMode.CacheDataOnly).ConfigureAwait(false);
                }
                foreach (var path in (string[])[RecordPath(id), RecordPath(id) + ".bak", MetadataPath(id)])
                    File.Delete(path);
                if (deleteContent)
                    DeleteContent(files, BaseFolder(item.Record), Settings.UseRecycleBin);
                Log.Info($"Removed \"{item.Record.Name}\"{(deleteContent ? " and its files" : "")}");
            }
            finally
            {
                item.Gate.Release();
            }
            Renumber();
        }
        finally
        {
            structure.Release();
        }
    }

    /// <summary>Deletes exactly the torrent's own files, then any folders that became empty, never the save folder itself.</summary>
    static void DeleteContent(IEnumerable<string> files, string stopAt, bool recycle)
    {
        var boundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopAt)) + Path.DirectorySeparatorChar;
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            try
            {
                if (File.Exists(file))
                {
                    if (recycle)
                        Services.ContentFiles.Recycle(file);
                    else
                        File.Delete(file);
                }
                for (var folder = Path.GetDirectoryName(file); folder is not null && folder.StartsWith(boundary, StringComparison.OrdinalIgnoreCase); folder = Path.GetDirectoryName(folder))
                    folders.Add(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Could not delete {file}: {ex.Message}");
            }
        }
        foreach (var folder in folders.OrderByDescending(f => f.Length))
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    // ---- Queue ------------------------------------------------------------------------------------------------

    public void Reorder(IReadOnlyCollection<string> ids, QueueMove move)
    {
        var order = items.Values.OrderBy(i => i.Record.QueuePosition).ToList();
        var chosen = order.Where(i => ids.Contains(i.Record.Id)).ToList();
        switch (move)
        {
            case QueueMove.Top:
                order = [.. chosen, .. order.Except(chosen)];
                break;
            case QueueMove.Bottom:
                order = [.. order.Except(chosen), .. chosen];
                break;
            case QueueMove.Up:
                for (var i = 1; i < order.Count; i++)
                    if (chosen.Contains(order[i]) && !chosen.Contains(order[i - 1]))
                        (order[i - 1], order[i]) = (order[i], order[i - 1]);
                break;
            case QueueMove.Down:
                for (var i = order.Count - 2; i >= 0; i--)
                    if (chosen.Contains(order[i]) && !chosen.Contains(order[i + 1]))
                        (order[i + 1], order[i]) = (order[i], order[i + 1]);
                break;
        }
        Number(order);
    }

    void Renumber() => Number(items.Values.OrderBy(i => i.Record.QueuePosition).ToList());

    static void Number(List<TorrentItem> order)
    {
        for (var i = 0; i < order.Count; i++)
        {
            if (order[i].Record.QueuePosition == i)
                continue;
            order[i].Record.QueuePosition = i;
            order[i].Dirty = true;
        }
    }

    // ---- Per-torrent options ----------------------------------------------------------------------------------

    public Task SetLimitsAsync(string id, int? download, int? upload) => ChangeAsync(id, async (item, manager) =>
    {
        item.Record.DownloadLimit = Math.Max(0, download ?? item.Record.DownloadLimit);
        item.Record.UploadLimit = Math.Max(0, upload ?? item.Record.UploadLimit);
        if (manager is not null)
            await manager.UpdateSettingsAsync(BuildTorrentSettings(item.Record)).ConfigureAwait(false);
    });

    public Task SetShareLimitsAsync(string id, double? ratio, int? minutes, int? inactive, ShareLimitAction? action) => ChangeAsync(id, (item, _) =>
    {
        (item.Record.RatioLimit, item.Record.SeedingMinutesLimit, item.Record.InactiveMinutesLimit, item.Record.ShareAction) = (ratio, minutes, inactive, action);
        return Task.CompletedTask;
    });

    public Task SetSuperSeedingAsync(string id, bool value) => ChangeAsync(id, async (item, manager) =>
    {
        item.Record.SuperSeeding = value;
        if (manager is null)
            return;
        // The engine picks its seeding mode when a torrent starts, so stop it and let the queue start it again.
        await StopKeepingPeersAsync(item, manager).ConfigureAwait(false);
        await manager.UpdateSettingsAsync(BuildTorrentSettings(item.Record)).ConfigureAwait(false);
    });

    public Task SetOrderAsync(string id, bool? sequential, bool? edgesFirst) => ChangeAsync(id, async (item, manager) =>
    {
        item.Record.Sequential = sequential ?? item.Record.Sequential;
        item.Record.EdgesFirst = edgesFirst ?? item.Record.EdgesFirst;
        if (manager is null)
            return;
        await StopKeepingPeersAsync(item, manager).ConfigureAwait(false);
        await manager.ChangePickerAsync(new Engine.OrderedPieceRequester(item.Record.Sequential, item.Record.EdgesFirst)).ConfigureAwait(false);
    });

    public Task RenameAsync(string id, string name) => ChangeAsync(id, (item, _) =>
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("The name cannot be empty.");
        item.Record.Name = name.Trim();
        return Task.CompletedTask;
    });

    public Task SetCommentAsync(string id, string comment) => ChangeAsync(id, (item, _) =>
    {
        item.Record.Comment = comment;
        return Task.CompletedTask;
    });

    // ---- Files ------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<FileRow>> GetFilesAsync(string id)
    {
        var item = Get(id);
        if (item.Manager is not { HasMetadata: true } manager)
            return [];
        var counts = manager.State == TorrentState.Downloading
            ? CountPieces(manager, await manager.GetPeersAsync().ConfigureAwait(false)) : null;
        return manager.Files.Select((f, i) => new FileRow(
            i,
            Path.Combine(item.Record.RootFolder, item.Record.RenamedFiles.GetValueOrDefault(i, f.Path)),
            f.Length,
            f.Length == 0 ? 1 : f.BitField.PercentComplete / 100,
            item.Record.Priorities.GetValueOrDefault(i, FilePriority.Normal),
            counts is null || f.Length == 0 ? 0 : counts.Skip(f.StartPieceIndex).Take(f.PieceCount).Average())).ToList();
    }

    public Task SetPrioritiesAsync(string id, IEnumerable<int> indexes, FilePriority priority) => ChangeAsync(id, async (item, manager) =>
    {
        foreach (var index in indexes)
        {
            if (manager is not { HasMetadata: true } || index < 0 || index >= manager.Files.Count)
                continue;
            item.Record.Priorities[index] = priority;
            await manager.SetFilePriorityAsync(manager.Files[index], ToEngine(priority));
        }
    });

    /// <summary>Renames a file, given as a path relative to the save folder's content.</summary>
    public Task RenameFileAsync(string id, int index, string newPath) => ChangeAsync(id, async (item, manager) =>
    {
        if (manager is not { HasMetadata: true } || index < 0 || index >= manager.Files.Count)
            throw new KeyNotFoundException("That file does not exist.");
        await RenameLockedAsync(item, manager, new Dictionary<int, string> { [index] = newPath }).ConfigureAwait(false);
    });

    public Task RenameFolderAsync(string id, string oldPath, string newPath) => ChangeAsync(id, async (item, manager) =>
    {
        if (manager is not { HasMetadata: true })
            throw new KeyNotFoundException("The file list is not known yet.");
        var prefix = Normalize(oldPath) + Path.DirectorySeparatorChar;
        var changes = new Dictionary<int, string>();
        for (var i = 0; i < manager.Files.Count; i++)
        {
            var current = item.Record.RenamedFiles.GetValueOrDefault(i, manager.Files[i].Path);
            if (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                changes[i] = Path.Combine(Normalize(newPath), current[prefix.Length..]);
        }
        await RenameLockedAsync(item, manager, changes).ConfigureAwait(false);
    });

    static string Normalize(string path) => path.Replace('/', Path.DirectorySeparatorChar).Trim(Path.DirectorySeparatorChar);

    async Task RenameLockedAsync(TorrentItem item, TorrentManager manager, Dictionary<int, string> changes)
    {
        var r = item.Record;
        var root = Path.GetFullPath(ContentRoot(r)) + Path.DirectorySeparatorChar;
        var taken = manager.Files.Select((f, i) => (Path: r.RenamedFiles.GetValueOrDefault(i, f.Path), i))
            .Where(f => !changes.ContainsKey(f.i)).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, name) in changes)
        {
            var wanted = Normalize(name);
            // A path that climbs out of the torrent's folder could overwrite anything.
            if (wanted.Length == 0 || Path.IsPathRooted(wanted) || !Path.GetFullPath(Path.Combine(root, wanted)).StartsWith(root, StringComparison.OrdinalIgnoreCase)
                || wanted.Split(Path.DirectorySeparatorChar).Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new ArgumentException("That name is not valid.");
            if (!taken.Add(wanted))
                throw new ArgumentException($"\"{wanted}\" already exists in this torrent.");
        }
        await engine!.DiskManager.FlushAsync(manager).ConfigureAwait(false);
        foreach (var (index, name) in changes)
        {
            await manager.MoveFileAsync(manager.Files[index], Path.GetFullPath(Path.Combine(root, Normalize(name)))).ConfigureAwait(false);
            r.RenamedFiles[index] = Normalize(name);
        }
    }

    // ---- Location ---------------------------------------------------------------------------------------------

    /// <summary>Moves a torrent's data. Setting a location by hand turns automatic management off.</summary>
    public async Task SetLocationAsync(string id, string folder)
    {
        var item = Get(id);
        Directory.CreateDirectory(folder);
        item.Record.AutoManaged = false;
        await RelocateAsync(item, Path.GetFullPath(folder), item.Finished ? null : item.Record.IncompletePath).ConfigureAwait(false);
    }

    async Task RelocateAsync(TorrentItem item, string savePath, string? incomplete)
    {
        await item.Gate.WaitAsync().ConfigureAwait(false);
        var r = item.Record;
        var previous = (r.SavePath, r.IncompletePath);
        var oldRoot = BaseFolder(r);
        try
        {
            item.Moving = true;
            Refresh(item);
            (r.SavePath, r.IncompletePath) = (savePath, incomplete);
            if (item.Manager is { } manager && !string.Equals(oldRoot, BaseFolder(r), StringComparison.OrdinalIgnoreCase))
            {
                await StopKeepingPeersAsync(item, manager).ConfigureAwait(false);
                if (manager.HasMetadata)
                {
                    var old = manager.Files.Select(f => f.FullPath).ToList();
                    await ApplyFileStateAsync(item, manager).ConfigureAwait(false);
                    DeleteContent(old.Where(p => !File.Exists(p)), oldRoot, recycle: false);
                    Log.Info($"Moved \"{r.Name}\" to {BaseFolder(r)}");
                }
                else
                {
                    // Nothing is on disk yet; only the engine's idea of the folder has to change.
                    await engine!.RemoveAsync(manager, RemoveMode.KeepAllData).ConfigureAwait(false);
                    await LoadIntoEngineAsync(item).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            (r.SavePath, r.IncompletePath) = previous;
            item.Problem = $"The files could not be moved: {ex.Message}";
            Log.Error($"\"{r.Name}\": {item.Problem}");
        }
        finally
        {
            item.Moving = false;
            Save(item);
            item.Gate.Release();
        }
        Refresh(item);
    }

    async Task ApplyManagedPathAsync(TorrentItem item)
    {
        var (save, incomplete) = ResolvePaths(item.Record.Category);
        if (item.Finished)
            incomplete = null;
        if (save != item.Record.SavePath || incomplete != item.Record.IncompletePath)
            await RelocateAsync(item, save, incomplete).ConfigureAwait(false);
    }

    public async Task SetAutoManagedAsync(string id, bool value)
    {
        var item = Get(id);
        item.Record.AutoManaged = value;
        Save(item);
        if (value)
            await ApplyManagedPathAsync(item).ConfigureAwait(false);
        Refresh(item);
    }

    // ---- Categories and tags ----------------------------------------------------------------------------------

    void EnsureCategory(string name)
    {
        lock (organisation)
        {
            if (organisation.Categories.TryAdd(name, new CategoryInfo()))
                JsonStore.Save(OrganisationPath, organisation);
        }
    }

    public void SetCategory(string name, CategoryInfo info)
    {
        name = name.Trim().Trim('/');
        if (name.Length == 0 || name.Contains('\\') || name.Contains("//"))
            throw new ArgumentException("That category name is not valid.");
        lock (organisation)
        {
            organisation.Categories[name] = info;
            JsonStore.Save(OrganisationPath, organisation);
        }
        foreach (var item in items.Values.Where(i => i.Record.AutoManaged && i.Record.Category.Equals(name, StringComparison.OrdinalIgnoreCase)))
            Run(() => ApplyManagedPathAsync(item));
    }

    public void RemoveCategory(string name)
    {
        lock (organisation)
        {
            organisation.Categories.Remove(name);
            JsonStore.Save(OrganisationPath, organisation);
        }
        foreach (var item in items.Values.Where(i => i.Record.Category.Equals(name, StringComparison.OrdinalIgnoreCase)))
            Run(() => AssignCategoryAsync(item.Record.Id, ""));
    }

    public async Task AssignCategoryAsync(string id, string category)
    {
        var item = Get(id);
        item.Record.Category = category;
        if (category.Length > 0)
            EnsureCategory(category);
        Save(item);
        if (item.Record.AutoManaged)
            await ApplyManagedPathAsync(item).ConfigureAwait(false);
        Refresh(item);
    }

    public void CreateTag(string tag)
    {
        tag = tag.Trim();
        if (tag.Length == 0 || tag.Contains(','))
            return;
        lock (organisation)
        {
            if (organisation.Tags.Contains(tag))
                return;
            organisation.Tags.Add(tag);
            organisation.Tags.Sort(StringComparer.CurrentCultureIgnoreCase);
            JsonStore.Save(OrganisationPath, organisation);
        }
    }

    public void DeleteTag(string tag)
    {
        lock (organisation)
        {
            organisation.Tags.Remove(tag);
            JsonStore.Save(OrganisationPath, organisation);
        }
        foreach (var item in items.Values)
            if (item.Record.Tags.Contains(tag))
                SetTag(item.Record.Id, tag, false);
    }

    public void SetTag(string id, string tag, bool present)
    {
        var item = Get(id);
        tag = tag.Trim();
        if (tag.Length == 0)
            return;
        // Replaced rather than edited, because snapshots read this list from another thread.
        var others = item.Record.Tags.Where(t => t != tag);
        item.Record.Tags = present ? [.. others, tag] : [.. others];
        if (present)
            CreateTag(tag);
        Save(item);
        Refresh(item);
    }

    // ---- Trackers and peers -----------------------------------------------------------------------------------

    public IReadOnlyList<TrackerInfo> GetTrackers(string id)
    {
        if (Get(id).Manager is not { } manager)
            return [];
        var rows = new List<TrackerInfo>();
        foreach (var (tier, number) in manager.TrackerManager.Tiers.Select((t, i) => (t, i)))
            foreach (var tracker in tier.Trackers)
            {
                var scrape = tier.ActiveTracker == tracker ? tier.ScrapeInfo.Values.ToList() : [];
                var status = tracker.Status switch
                {
                    TrackerState.Ok => "Working",
                    TrackerState.Connecting => "Contacting",
                    TrackerState.Offline => "Not reachable",
                    TrackerState.InvalidResponse => "Error",
                    _ => "Not contacted yet",
                };
                TimeSpan? next = tracker.Status == TrackerState.Ok ? tracker.UpdateInterval - tracker.TimeSinceLastAnnounce : null;
                rows.Add(new TrackerInfo(tracker.Uri.OriginalString, number, status,
                    scrape.Count > 0 ? scrape.Max(s => s.Complete) : -1, scrape.Count > 0 ? scrape.Max(s => s.Incomplete) : -1,
                    scrape.Count > 0 ? scrape.Max(s => s.Downloaded) : -1,
                    tracker.FailureMessage.Length > 0 ? tracker.FailureMessage : tracker.WarningMessage,
                    next > TimeSpan.Zero ? next : null));
            }
        return rows;
    }

    public Task AddTrackersAsync(string id, IEnumerable<string> urls) => ChangeAsync(id, async (item, manager) =>
    {
        if (manager is null)
            return;
        var present = manager.TrackerManager.Tiers.SelectMany(t => t.Trackers).Select(t => t.Uri.OriginalString).ToHashSet();
        foreach (var url in urls.Select(u => u.Trim()).Where(u => u.Length > 0 && !present.Contains(u)))
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "udp")
                await manager.TrackerManager.AddTrackerAsync(uri!);
        RememberTrackers(item, manager);
    });

    public Task RemoveTrackersAsync(string id, IReadOnlyCollection<string> urls) => ChangeAsync(id, async (item, manager) =>
    {
        if (manager is null)
            return;
        foreach (var tracker in manager.TrackerManager.Tiers.SelectMany(t => t.Trackers).Where(t => urls.Contains(t.Uri.OriginalString)).ToList())
            await manager.TrackerManager.RemoveTrackerAsync(tracker);
        RememberTrackers(item, manager);
    });

    static void RememberTrackers(TorrentItem item, TorrentManager manager)
        => item.Record.Trackers = manager.TrackerManager.Tiers.SelectMany(t => t.Trackers).Select(t => t.Uri.OriginalString).ToList();

    public async Task<IReadOnlyList<PeerRow>> GetPeersAsync(string id)
    {
        if (Get(id).Manager is not { } manager)
            return [];
        var peers = await manager.GetPeersAsync().ConfigureAwait(false);
        return peers.Select(p =>
        {
            var flags = string.Concat(
                p.AmInterested ? p.IsChoking ? "d" : "D" : "",
                p.IsInterested ? p.AmChoking ? "u" : "U" : "",
                p.ConnectionDirection == Direction.Incoming ? "I" : "",
                p.EncryptionType != EncryptionType.PlainText ? "E" : "");
            return new PeerRow(p.Uri.Host.Trim('[', ']'), p.Uri.Port, p.ClientApp.ShortId.StartsWith("-WN") || p.ClientApp.ShortId.StartsWith("WN") ? "WinTorrent" : p.ClientApp.Client.ToString(), flags,
                p.EncryptionType == EncryptionType.PlainText ? "Plain" : "Encrypted",
                p.IsSeeder ? 1 : p.BitField.PercentComplete / 100,
                p.Monitor.DownloadRate, p.Monitor.UploadRate, p.Monitor.DataBytesReceived, p.Monitor.DataBytesSent, IPAddress.TryParse(p.Uri.Host.Trim('[', ']'), out var address) ? CountryOf(address) : "", address is null ? "" : HostNameOf(address));
        }).ToList();
    }

    /// <summary>Answers at once with what is known. The lookup runs behind it, so the name appears a moment later.</summary>
    string HostNameOf(IPAddress address)
    {
        if (!Settings.ShowHostNames)
            return "";
        if (hostNames.Count > 5000)
            hostNames.Clear();
        var lookup = hostNames.GetOrAdd(address, a => LookUpAsync(network, a));
        return lookup.IsCompletedSuccessfully ? lookup.Result : "";

        async Task<string> LookUpAsync(ITorrentNetwork through, IPAddress a)
        {
            await nameLookups.WaitAsync().ConfigureAwait(false);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                limit.CancelAfter(TimeSpan.FromSeconds(8));
                return await through.ResolveNameAsync(a, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException or ObjectDisposedException)
            {
                return "";
            }
            finally
            {
                nameLookups.Release();
            }
        }
    }

    public async Task<int> AddPeersAsync(string id, IEnumerable<string> addresses)
    {
        if (Get(id).Manager is not { } manager)
            return 0;
        var added = 0;
        foreach (var text in addresses)
            if (IPEndPoint.TryParse(text.Trim(), out var endpoint) && endpoint.Port > 0)
            {
                var scheme = endpoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? "ipv4" : "ipv6";
                if (await manager.AddPeerAsync(new PeerInfo(new Uri($"{scheme}://{endpoint}"))).ConfigureAwait(false))
                    added++;
            }
        return added;
    }

    public void BanPeer(string address)
    {
        if (!IPAddress.TryParse(address, out _) || Settings.BannedPeers.Contains(address))
            return;
        Settings.BannedPeers = [.. Settings.BannedPeers, address];
        filter.SetManual(Settings.BannedPeers);
        SettingsChanged?.Invoke();
        Log.Info($"Banned peer {address}");
    }

    public IReadOnlyList<string> GetWebSeeds(string id) => Get(id).Manager?.Torrent?.HttpSeeds.Select(u => u.ToString()).ToList() ?? [];

    /// <summary>For each piece: 0 missing, 1 being downloaded, 2 present.</summary>
    public byte[] GetPieces(string id)
    {
        if (Get(id).Manager is not { HasMetadata: true } manager)
            return [];
        var bits = manager.Bitfield;
        var states = new byte[bits.Length];
        for (var i = 0; i < states.Length; i++)
            states[i] = bits[i] ? (byte)2 : (byte)0;
        return states;
    }

    public async Task<int[]> GetAvailabilityAsync(string id)
        => Get(id).Manager is { HasMetadata: true } manager ? CountPieces(manager, await manager.GetPeersAsync().ConfigureAwait(false)) : [];

    /// <summary>The .torrent file, with the current trackers and comment written into it.</summary>
    public byte[] Export(string id)
    {
        var item = Get(id);
        if (!File.Exists(MetadataPath(id)))
            throw new InvalidOperationException("The metadata of this torrent has not been downloaded yet.");
        var bytes = File.ReadAllBytes(MetadataPath(id));
        if (item.Record.Trackers is null && item.Record.Comment is null)
            return bytes;
        var dictionary = BEncodedValue.Decode<BEncodedDictionary>(bytes);
        if (item.Record.Trackers is { } trackers)
        {
            dictionary.Remove("announce");
            dictionary.Remove("announce-list");
            if (trackers.Count > 0)
            {
                dictionary["announce"] = new BEncodedString(trackers[0]);
                dictionary["announce-list"] = new BEncodedList(trackers.Select(t => (BEncodedValue)new BEncodedList { new BEncodedString(t) }));
            }
        }
        if (item.Record.Comment is { } comment)
            dictionary["comment"] = new BEncodedString(comment);
        return dictionary.Encode();
    }
}
