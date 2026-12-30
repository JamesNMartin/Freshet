using System.Text.Json;
using System.Text.Json.Nodes;
using Peerwave.Core.Rss;
using Peerwave.Core.Search;
using Peerwave.Core.Session;

namespace Peerwave.Core.Web;

/// <summary>The API's actions. Names and shapes are fixed by the clients that already use them.</summary>
sealed class WebApi(WebContext context)
{
    const long Forever = 8640000;
    static readonly HashSet<string> ReadOnly =
    [
        "app/version", "app/webapiVersion", "app/buildInfo", "app/preferences", "app/defaultSavePath", "app/networkInterfaceList", "app/networkInterfaceAddressList",
        "log/main", "log/peers", "sync/maindata", "sync/torrentPeers", "transfer/info", "transfer/speedLimitsMode", "transfer/downloadLimit", "transfer/uploadLimit",
        "torrents/info", "torrents/count", "torrents/properties", "torrents/trackers", "torrents/webseeds", "torrents/files", "torrents/pieceStates",
        "torrents/pieceAvailability", "torrents/categories", "torrents/tags", "torrents/export", "rss/items", "rss/rules", "rss/matchingArticles",
        "search/status", "search/results", "search/plugins", "peerwave/vpn",
    ];

    TorrentSession Session => context.Session;

    public static bool Changes(string action) => !ReadOnly.Contains(action) && action is not ("torrents/downloadLimit" or "torrents/uploadLimit");

    public Task<object?> RunAsync(string action, WebParameters p, WebSession web)
    {
        var slash = action.IndexOf('/');
        return (slash < 0 ? "" : action[..slash]) switch
        {
            "app" => App(action, p),
            "log" => Value(LogEntries(action, p)),
            "sync" => Sync(action, p, web),
            "transfer" => Transfer(action, p),
            "torrents" => Torrents(action, p),
            "rss" => Rss(action, p),
            "search" => Search(action, p, web),
            "peerwave" when action == "peerwave/vpn" => Value(JsonSerializer.SerializeToNode(context.Vpn())),
            _ => throw Unknown(),
        };
    }

    static Task<object?> Value(object? value) => Task.FromResult(value);
    static WebException Unknown() => new(404, "Not Found");

    // ---- Application ------------------------------------------------------------------------------------------

    async Task<object?> App(string action, WebParameters p)
    {
        switch (action)
        {
            case "app/version": return "v" + typeof(WebApi).Assembly.GetName().Version!.ToString(3);
            case "app/webapiVersion": return "2.11.4";
            case "app/buildInfo": return new JsonObject { ["bitness"] = 64, ["platform"] = "windows", ["libtorrent"] = "MonoTorrent", ["dotnet"] = Environment.Version.ToString() };
            case "app/preferences": return WebPreferences.Read(Session.Settings);
            case "app/defaultSavePath": return Session.Settings.SavePath;
            case "app/networkInterfaceList" or "app/networkInterfaceAddressList": return new JsonArray();
            case "app/setPreferences": await context.ApplySettings(WebPreferences.Apply(Session.Settings, p.Need("json"), ApprovedFolders())).ConfigureAwait(false); return null;
            case "app/shutdown": context.Shutdown(); return null;
            default: throw Unknown();
        }
    }

    static JsonArray LogEntries(string action, WebParameters p)
    {
        if (action != "log/main")
            return [];
        var last = p.Number("last_known_id", -1);
        bool Wanted(LogLevel l) => l switch
        {
            LogLevel.Info => p.Maybe("info") ?? p.Maybe("normal") ?? true, LogLevel.Warning => p.Maybe("warning") ?? true, _ => p.Maybe("critical") ?? true,
        };
        return [.. Log.Entries.Where(e => e.Id > last && Wanted(e.Level)).Select(e => new JsonObject
        {
            ["id"] = e.Id, ["message"] = e.Message, ["timestamp"] = e.Time.ToUnixTimeSeconds(), ["type"] = e.Level switch { LogLevel.Info => 2, LogLevel.Warning => 4, _ => 8 },
        })];
    }

    // ---- Transfer ---------------------------------------------------------------------------------------------

    JsonObject ServerState()
    {
        var t = Session.Totals;
        var s = Session.Settings;
        return new JsonObject
        {
            ["alltime_dl"] = t.TotalDownloaded, ["alltime_ul"] = t.TotalUploaded, ["connection_status"] = !t.NetworkReady ? "disconnected" : t.Listening && !Session.Network.IsTunnel ? "connected" : "firewalled",
            ["dht_nodes"] = t.DhtNodes, ["dl_info_data"] = t.SessionDownloaded, ["dl_info_speed"] = t.DownloadSpeed, ["dl_rate_limit"] = (t.AltSpeed ? s.AltDownloadLimit : s.DownloadLimit) * 1024L,
            ["up_info_data"] = t.SessionUploaded, ["up_info_speed"] = t.UploadSpeed, ["up_rate_limit"] = (t.AltSpeed ? s.AltUploadLimit : s.UploadLimit) * 1024L,
            ["free_space_on_disk"] = t.FreeSpace, ["global_ratio"] = t.TotalDownloaded > 0 ? ((double)t.TotalUploaded / t.TotalDownloaded).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "0.00",
            ["queueing"] = s.QueueingEnabled, ["use_alt_speed_limits"] = t.AltSpeed, ["refresh_interval"] = 1500, ["total_peer_connections"] = t.Connections,
            ["use_subcategories"] = false,
        };
    }

    async Task<object?> Transfer(string action, WebParameters p)
    {
        var s = Session.Settings;
        switch (action)
        {
            case "transfer/info": return ServerState();
            case "transfer/speedLimitsMode": return s.AltSpeedEnabled ? "1" : "0";
            case "transfer/toggleSpeedLimitsMode": await Session.SetAltSpeedAsync(!s.AltSpeedEnabled).ConfigureAwait(false); return null;
            case "transfer/setSpeedLimitsMode": await Session.SetAltSpeedAsync(p.Need("mode") == "1").ConfigureAwait(false); return null;
            case "transfer/downloadLimit": return ((s.AltSpeedEnabled ? s.AltDownloadLimit : s.DownloadLimit) * 1024L).ToString();
            case "transfer/uploadLimit": return ((s.AltSpeedEnabled ? s.AltUploadLimit : s.UploadLimit) * 1024L).ToString();
            case "transfer/setDownloadLimit" or "transfer/setUploadLimit":
                var down = action == "transfer/setDownloadLimit";
                var name = (s.AltSpeedEnabled ? "alt_" : "") + (down ? "dl_limit" : "up_limit");
                await context.ApplySettings(WebPreferences.Apply(s, new JsonObject { [name] = Kibibytes(p.Need("limit")) * 1024L }.ToJsonString(), [])).ConfigureAwait(false);
                return null;
            case "transfer/banPeers":
                foreach (var peer in p.List("peers"))
                    Session.BanPeer(System.Net.IPEndPoint.TryParse(peer, out var end) ? end.Address.ToString() : peer);
                return null;
            default: throw Unknown();
        }
    }

    static int Kibibytes(string bytes) => long.TryParse(bytes, out var n) && n > 0 ? (int)Math.Min((n + 1023) / 1024, int.MaxValue / 1024) : 0;

    // ---- Synchronisation --------------------------------------------------------------------------------------

    async Task<object?> Sync(string action, WebParameters p, WebSession web)
    {
        if (action == "sync/torrentPeers")
        {
            var peers = new JsonObject();
            foreach (var peer in await Session.GetPeersAsync(Known(p.Need("hash"))).ConfigureAwait(false))
                peers[$"{peer.Address}:{peer.Port}"] = new JsonObject
                {
                    ["ip"] = peer.Address, ["host_name"] = peer.HostName, ["port"] = peer.Port, ["client"] = peer.Client, ["flags"] = peer.Flags, ["connection"] = peer.Connection, ["progress"] = peer.Progress,
                    ["dl_speed"] = peer.DownloadSpeed, ["up_speed"] = peer.UploadSpeed, ["downloaded"] = peer.Downloaded, ["uploaded"] = peer.Uploaded, ["country"] = peer.CountryName, ["country_code"] = peer.Country.ToLowerInvariant(),
                };
            return new JsonObject { ["full_update"] = true, ["rid"] = p.Number("rid") + 1, ["show_flags"] = Session.Settings.ShowCountries, ["peers"] = peers };
        }
        if (action != "sync/maindata")
            throw Unknown();

        var state = new JsonObject
        {
            ["torrents"] = new JsonObject(Session.Torrents.Select(t => KeyValuePair.Create(t.Id, (JsonNode?)Describe(t, withHash: false)))),
            ["categories"] = Categories(),
            ["tags"] = Strings(Session.Tags),
            ["trackers"] = new JsonObject(Session.Torrents.SelectMany(t => t.TrackerHosts.Select(h => (h, t.Id))).GroupBy(x => x.h).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)Strings(g.Select(x => x.Id))))),
            ["server_state"] = ServerState(),
        };
        lock (web)
        {
            var (rid, previous) = web.Main;
            var next = rid % 100_000 + 1;
            var known = p.Number("rid") == rid && rid != 0;
            web.Main = (next, state);
            JsonObject answer;
            if (known)
            {
                answer = [];
                foreach (var name in (string[])["torrents", "categories", "trackers", "server_state"])
                    Difference(answer, name, previous[name]!.AsObject(), state[name]!.AsObject());
                var before = previous["tags"]!.AsArray().Select(t => (string)t!).ToList();
                var now = Session.Tags;
                if (now.Except(before).ToList() is { Count: > 0 } added)
                    answer["tags"] = Strings(added);
                if (before.Except(now).ToList() is { Count: > 0 } gone)
                    answer["tags_removed"] = Strings(gone);
            }
            else
            {
                answer = state.DeepClone().AsObject();
                answer["full_update"] = true;
            }
            answer["rid"] = next;
            return answer;
        }
    }

    static void Difference(JsonObject answer, string name, JsonObject before, JsonObject now)
    {
        var changes = new JsonObject();
        foreach (var (key, value) in now)
        {
            before.TryGetPropertyValue(key, out var old);
            if (value is JsonObject current && old is JsonObject last)
            {
                var fields = new JsonObject(current.Where(f => !last.TryGetPropertyValue(f.Key, out var o) || !JsonNode.DeepEquals(o, f.Value)).Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone())));
                if (fields.Count > 0)
                    changes[key] = fields;
            }
            else if (!JsonNode.DeepEquals(value, old))
            {
                changes[key] = value?.DeepClone();
            }
        }
        if (changes.Count > 0)
            answer[name] = changes;
        var removed = before.Select(b => b.Key).Where(k => !now.ContainsKey(k)).ToList();
        if (removed.Count > 0)
            answer[name + "_removed"] = Strings(removed);
    }

    static JsonArray Strings(IEnumerable<string> values) => [.. values.Select(v => (JsonNode)JsonValue.Create(v))];

    JsonObject Categories() => new(Session.Categories.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)new JsonObject
    {
        ["name"] = c.Key, ["savePath"] = c.Value.SavePath, ["download_path"] = c.Value.IncompletePath.Length > 0 ? c.Value.IncompletePath : null,
    })));

    // ---- Torrents ---------------------------------------------------------------------------------------------

    static string StateOf(TorrentSnapshot t) => t.Status switch
    {
        TorrentStatus.FetchingMetadata => t.Forced ? "forcedMetaDL" : "metaDL",
        TorrentStatus.Downloading => t.Forced ? "forcedDL" : "downloading",
        TorrentStatus.StalledDownloading => t.Forced ? "forcedDL" : "stalledDL",
        TorrentStatus.QueuedDownload => "queuedDL",
        TorrentStatus.Seeding => t.Forced ? "forcedUP" : "uploading",
        TorrentStatus.StalledSeeding => t.Forced ? "forcedUP" : "stalledUP",
        TorrentStatus.QueuedSeeding => "queuedUP",
        TorrentStatus.Checking => t.IsComplete ? "checkingUP" : "checkingDL",
        TorrentStatus.Moving => "moving",
        TorrentStatus.Completed => "stoppedUP",
        TorrentStatus.Stopped => t.IsComplete ? "stoppedUP" : "stoppedDL",
        TorrentStatus.Blocked => t.IsComplete ? "stalledUP" : "stalledDL",
        TorrentStatus.MissingFiles => "missingFiles",
        _ => "error",
    };

    static double Finite(double value) => double.IsFinite(value) ? value : -1;
    static long Unix(DateTimeOffset? time) => time?.ToUnixTimeSeconds() ?? -1;

    JsonObject Describe(TorrentSnapshot t, bool withHash = true)
    {
        var s = Session.Settings;
        var json = new JsonObject
        {
            ["added_on"] = Unix(t.AddedOn), ["amount_left"] = t.Remaining, ["auto_tmm"] = t.AutoManaged, ["availability"] = Finite(t.Availability), ["category"] = t.Category,
            ["comment"] = t.Comment, ["completed"] = Math.Max(0, t.Size - t.Remaining), ["completion_on"] = Unix(t.CompletedOn), ["content_path"] = t.ContentPath,
            ["dl_limit"] = t.DownloadLimit * 1024L, ["dlspeed"] = t.DownloadSpeed, ["download_path"] = t.IncompletePath ?? "", ["downloaded"] = t.Downloaded, ["downloaded_session"] = t.SessionDownloaded,
            ["eta"] = t.Eta is { } eta ? Math.Min(Forever, (long)eta.TotalSeconds) : Forever, ["f_l_piece_prio"] = t.EdgesFirst, ["force_start"] = t.Forced, ["has_metadata"] = t.HasMetadata,
            ["inactive_seeding_time_limit"] = t.InactiveMinutesLimit ?? -2, ["infohash_v1"] = t.HashV1 ?? "", ["infohash_v2"] = t.HashV2 ?? "", ["last_activity"] = Unix(t.LastActivity),
            ["magnet_uri"] = t.Magnet, ["max_inactive_seeding_time"] = t.InactiveMinutesLimit ?? s.InactiveSeedingMinutesLimit, ["max_ratio"] = t.RatioLimit ?? s.RatioLimit,
            ["max_seeding_time"] = t.SeedingMinutesLimit ?? s.SeedingMinutesLimit, ["name"] = t.Name, ["num_complete"] = t.SwarmSeeds, ["num_incomplete"] = t.SwarmLeeches,
            ["num_leechs"] = t.Leeches, ["num_seeds"] = t.Seeds, ["priority"] = t.QueuePosition, ["private"] = t.Private, ["progress"] = Finite(t.Progress), ["ratio"] = Finite(t.Ratio),
            ["ratio_limit"] = t.RatioLimit ?? -2, ["root_path"] = t.ContentPath, ["save_path"] = t.SavePath, ["seeding_time"] = (long)t.SeedingTime.TotalSeconds,
            ["seeding_time_limit"] = t.SeedingMinutesLimit ?? -2, ["seen_complete"] = Unix(t.LastSeenComplete), ["seq_dl"] = t.Sequential, ["size"] = t.Size, ["state"] = StateOf(t),
            ["super_seeding"] = t.SuperSeeding, ["tags"] = string.Join(", ", t.Tags), ["time_active"] = (long)t.ActiveTime.TotalSeconds, ["total_size"] = t.TotalSize, ["tracker"] = t.Tracker,
            ["trackers_count"] = t.TrackerHosts.Count, ["up_limit"] = t.UploadLimit * 1024L, ["uploaded"] = t.Uploaded, ["uploaded_session"] = t.SessionUploaded, ["upspeed"] = t.UploadSpeed,
        };
        if (withHash)
            json["hash"] = t.Id;
        return json;
    }

    string Known(string hash) => Session.Find(hash)?.Id ?? throw new WebException(404, "That torrent is not in the list.");

    List<string> Hashes(WebParameters p) => p.Need("hashes") == "all" ? [.. Session.Torrents.Select(t => t.Id)] : [.. p.List("hashes").Where(h => Session.Find(h) is not null)];

    static bool Filter(TorrentSnapshot t, string filter) => filter switch
    {
        "" or "all" => true,
        "downloading" => !t.IsComplete && t.IsRunning,
        "seeding" => t.IsComplete && t.IsRunning,
        "completed" => t.IsComplete,
        "running" or "resumed" => t.IsRunning,
        "stopped" or "paused" => !t.IsRunning,
        "active" => t.IsActive,
        "inactive" => !t.IsActive,
        "stalled" => t.Status is TorrentStatus.StalledDownloading or TorrentStatus.StalledSeeding,
        "stalled_uploading" => t.Status is TorrentStatus.StalledSeeding,
        "stalled_downloading" => t.Status is TorrentStatus.StalledDownloading,
        "checking" => t.Status is TorrentStatus.Checking,
        "moving" => t.Status is TorrentStatus.Moving,
        "errored" => t.Status is TorrentStatus.Errored or TorrentStatus.MissingFiles,
        _ => true,
    };

    JsonArray Info(WebParameters p)
    {
        var chosen = p.List("hashes");
        var list = Session.Torrents.Where(t => (chosen.Length == 0 || chosen.Contains(t.Id, StringComparer.OrdinalIgnoreCase)) && Filter(t, p["filter"])
            && (!p.Has("category") || t.Category.Equals(p["category"], StringComparison.OrdinalIgnoreCase))
            && (!p.Has("tag") || (p["tag"].Length == 0 ? t.Tags.Count == 0 : t.Tags.Contains(p["tag"])))).Select(t => Describe(t)).ToList();
        if (p["sort"] is { Length: > 0 } sort)
            list = [.. list.OrderBy(j => j[sort]?.GetValueKind() is JsonValueKind.Number ? j[sort]!.GetValue<object>() is IConvertible n ? n.ToDouble(null) : 0 : 0).ThenBy(j => j[sort]?.ToString(), StringComparer.OrdinalIgnoreCase)];
        if (p.Flag("reverse"))
            list.Reverse();
        var offset = p.Number("offset");
        IEnumerable<JsonObject> page = list.Skip(offset < 0 ? Math.Max(0, list.Count + offset) : offset);
        return [.. p.Number("limit") is > 0 and var limit ? page.Take(limit) : page];
    }

    async Task<object?> Torrents(string action, WebParameters p)
    {
        async Task<object?> Each(Func<string, Task> run)
        {
            foreach (var hash in Hashes(p))
                await run(hash).ConfigureAwait(false);
            return null;
        }
        Task<object?> EachNow(Action<string> run) => Each(h => { run(h); return Task.CompletedTask; });

        switch (action)
        {
            case "torrents/info": return Info(p);
            case "torrents/count": return Session.Torrents.Count.ToString();
            case "torrents/properties": return Properties(Session.Find(Known(p.Need("hash")))!);
            case "torrents/trackers":
                return new JsonArray([.. Session.GetTrackers(Known(p.Need("hash"))).Select(t => new JsonObject
                {
                    ["url"] = t.Url, ["tier"] = t.Tier, ["status"] = t.Status switch { "Working" => 2, "Updating" => 3, "Not contacted yet" => 1, _ => 4 }, ["num_seeds"] = t.Seeds,
                    ["num_leeches"] = t.Leeches, ["num_peers"] = t.Seeds < 0 && t.Leeches < 0 ? -1 : Math.Max(0, t.Seeds) + Math.Max(0, t.Leeches), ["num_downloaded"] = t.Downloads, ["msg"] = t.Message,
                })]);
            case "torrents/webseeds": return new JsonArray([.. Session.GetWebSeeds(Known(p.Need("hash"))).Select(u => new JsonObject { ["url"] = u })]);
            case "torrents/files":
                var files = await Session.GetFilesAsync(Known(p.Need("hash"))).ConfigureAwait(false);
                return new JsonArray([.. files.Select(f => new JsonObject
                {
                    ["index"] = f.Index, ["name"] = f.Path.Replace('\\', '/'), ["size"] = f.Size, ["progress"] = Finite(f.Progress), ["priority"] = f.Priority switch { FilePriority.Low => 1, var x => (int)x is 4 ? 1 : (int)x },
                    ["availability"] = Finite(f.Availability), ["is_seed"] = f.Progress >= 1,
                })]);
            case "torrents/pieceStates": return new JsonArray([.. Session.GetPieces(Known(p.Need("hash"))).Select(b => (JsonNode)(int)b)]);
            case "torrents/pieceAvailability": return new JsonArray([.. (await Session.GetAvailabilityAsync(Known(p.Need("hash"))).ConfigureAwait(false)).Select(b => (JsonNode)b)]);
            case "torrents/export": return Session.Export(Known(p.Need("hash")));
            case "torrents/add": return await AddAsync(p).ConfigureAwait(false);
            case "torrents/start" or "torrents/resume": return await EachNow(h => Session.Start(h)).ConfigureAwait(false);
            case "torrents/stop" or "torrents/pause": return await EachNow(Session.Stop).ConfigureAwait(false);
            case "torrents/setForceStart": return await EachNow(h => Session.Start(h, p.Flag("value"))).ConfigureAwait(false);
            case "torrents/delete": return await Each(h => Session.RemoveAsync(h, p.Flag("deleteFiles"))).ConfigureAwait(false);
            case "torrents/recheck": return await Each(Session.RecheckAsync).ConfigureAwait(false);
            case "torrents/reannounce": return await Each(Session.ReannounceAsync).ConfigureAwait(false);
            case "torrents/increasePrio": Session.Reorder(Hashes(p), QueueMove.Up); return null;
            case "torrents/decreasePrio": Session.Reorder(Hashes(p), QueueMove.Down); return null;
            case "torrents/topPrio": Session.Reorder(Hashes(p), QueueMove.Top); return null;
            case "torrents/bottomPrio": Session.Reorder(Hashes(p), QueueMove.Bottom); return null;
            case "torrents/downloadLimit" or "torrents/uploadLimit":
                return new JsonObject(Hashes(p).Select(h => KeyValuePair.Create(h, (JsonNode?)((action == "torrents/downloadLimit" ? Session.Find(h)!.DownloadLimit : Session.Find(h)!.UploadLimit) * 1024L))));
            case "torrents/setDownloadLimit": return await Each(h => Session.SetLimitsAsync(h, Kibibytes(p.Need("limit")), null)).ConfigureAwait(false);
            case "torrents/setUploadLimit": return await Each(h => Session.SetLimitsAsync(h, null, Kibibytes(p.Need("limit")))).ConfigureAwait(false);
            case "torrents/setShareLimits":
                double? ratio = double.TryParse(p.Need("ratioLimit"), System.Globalization.CultureInfo.InvariantCulture, out var r) && r > -2 ? r : null;
                int? Minutes(string name) => p.Number(name, -2) is > -2 and var m ? m : null;
                return await Each(h => Session.SetShareLimitsAsync(h, ratio, Minutes("seedingTimeLimit"), Minutes("inactiveSeedingTimeLimit"), null)).ConfigureAwait(false);
            case "torrents/setLocation":
                var location = Folder(p.Need("location"));
                return await Each(h => Session.SetLocationAsync(h, location)).ConfigureAwait(false);
            case "torrents/setAutoManagement": return await Each(h => Session.SetAutoManagedAsync(h, p.Flag("enable"))).ConfigureAwait(false);
            case "torrents/setSuperSeeding": return await Each(h => Session.SetSuperSeedingAsync(h, p.Flag("value"))).ConfigureAwait(false);
            case "torrents/toggleSequentialDownload": return await Each(h => Session.SetOrderAsync(h, !Session.Find(h)!.Sequential, null)).ConfigureAwait(false);
            case "torrents/toggleFirstLastPiecePrio": return await Each(h => Session.SetOrderAsync(h, null, !Session.Find(h)!.EdgesFirst)).ConfigureAwait(false);
            case "torrents/rename": await Session.RenameAsync(Known(p.Need("hash")), p.Need("name")).ConfigureAwait(false); return null;
            case "torrents/setComment": return await Each(h => Session.SetCommentAsync(h, p.Need("comment"))).ConfigureAwait(false);
            case "torrents/addTrackers": await Session.AddTrackersAsync(Known(p.Need("hash")), p.Need("urls").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ConfigureAwait(false); return null;
            case "torrents/removeTrackers": await Session.RemoveTrackersAsync(Known(p.Need("hash")), p.List("urls")).ConfigureAwait(false); return null;
            case "torrents/editTracker":
                var id = Known(p.Need("hash"));
                await Session.AddTrackersAsync(id, [p.Need("newUrl")]).ConfigureAwait(false);
                await Session.RemoveTrackersAsync(id, [p.Need("origUrl")]).ConfigureAwait(false);
                return null;
            case "torrents/addPeers": return await Each(h => Session.AddPeersAsync(h, p.List("peers"))).ConfigureAwait(false);
            case "torrents/filePrio":
                var priority = p.Need("priority") switch { "0" => FilePriority.Skip, "1" => FilePriority.Normal, "6" => FilePriority.High, "7" => FilePriority.Maximum, _ => throw new ArgumentException("That priority does not exist.") };
                await Session.SetPrioritiesAsync(Known(p.Need("hash")), p.List("id").Select(int.Parse), priority).ConfigureAwait(false);
                return null;
            case "torrents/renameFile":
                var target = Known(p.Need("hash"));
                var old = p.Need("oldPath").Replace('/', '\\');
                var file = (await Session.GetFilesAsync(target).ConfigureAwait(false)).FirstOrDefault(f => f.Path.Equals(old, StringComparison.OrdinalIgnoreCase)) ?? throw new WebException(409, "That file does not exist.");
                await Session.RenameFileAsync(target, file.Index, p.Need("newPath")).ConfigureAwait(false);
                return null;
            case "torrents/renameFolder": await Session.RenameFolderAsync(Known(p.Need("hash")), p.Need("oldPath"), p.Need("newPath")).ConfigureAwait(false); return null;
            case "torrents/categories": return Categories();
            case "torrents/createCategory" or "torrents/editCategory":
                Session.SetCategory(p.Need("category"), new CategoryInfo { SavePath = Optional(p["savePath"]), IncompletePath = Optional(p["downloadPath"]) });
                return null;
            case "torrents/removeCategories":
                foreach (var name in p.Need("categories").Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    Session.RemoveCategory(name);
                return null;
            case "torrents/setCategory":
                if (p.Need("category") is { Length: > 0 } wanted && !Session.Categories.ContainsKey(wanted))
                    throw new WebException(409, "That category does not exist.");
                return await Each(h => Session.AssignCategoryAsync(h, p["category"])).ConfigureAwait(false);
            case "torrents/tags": return Strings(Session.Tags);
            case "torrents/createTags": foreach (var tag in p.List("tags", ',')) Session.CreateTag(tag); return null;
            case "torrents/deleteTags": foreach (var tag in p.List("tags", ',')) Session.DeleteTag(tag); return null;
            case "torrents/addTags": return await EachNow(h => { foreach (var tag in p.List("tags", ',')) Session.SetTag(h, tag, true); }).ConfigureAwait(false);
            case "torrents/removeTags": return await EachNow(h => { foreach (var tag in p["tags"].Length > 0 ? p.List("tags", ',') : [.. Session.Find(h)!.Tags]) Session.SetTag(h, tag, false); }).ConfigureAwait(false);
            default: throw Unknown();
        }
    }

    /// <summary>Remote users may save in these and in what is below them. All of them were chosen in the app, or are inside one that was.</summary>
    List<string> ApprovedFolders()
    {
        var s = Session.Settings;
        return [s.SavePath, s.IncompletePath, .. s.WebSaveFolders, .. s.WatchFolders.Select(w => w.SavePath), .. context.Rss.Rules.Select(r => r.SavePath),
            .. Session.Categories.Values.SelectMany(c => (string[])[c.SavePath, c.IncompletePath]).Where(f => f.Length > 0).Select(f => Path.Combine(s.SavePath, f))];
    }

    string Folder(string path) => WebPreferences.Approve(WebPreferences.Folder(path), ApprovedFolders());
    string Optional(string path) => path.Length == 0 ? "" : Folder(path);

    async Task<object?> AddAsync(WebParameters p)
    {
        var options = new AddOptions
        {
            SavePath = p["savepath"].Length > 0 ? Folder(p["savepath"]) : null,
            IncompletePath = p.Flag("useDownloadPath") && p["downloadPath"].Length > 0 ? Folder(p["downloadPath"]) : null,
            Category = p["category"], Tags = p.List("tags", ','), Stopped = p.Maybe("stopped") ?? p.Maybe("paused"), SkipCheck = p.Flag("skip_checking"), Sequential = p.Flag("sequentialDownload"),
            EdgesFirst = p.Flag("firstLastPiecePrio"), AutoManaged = p.Maybe("autoTMM"), Name = p["rename"], TopOfQueue = p.Maybe("addToTopOfQueue"), Forced = p.Flag("forced"),
            DownloadLimit = Kibibytes(p["dlLimit"]), UploadLimit = Kibibytes(p["upLimit"]),
            RatioLimit = double.TryParse(p["ratioLimit"], System.Globalization.CultureInfo.InvariantCulture, out var ratio) && ratio > -2 ? ratio : null,
            SeedingMinutesLimit = p.Number("seedingTimeLimit", -2) is > -2 and var minutes ? minutes : null,
            Layout = Enum.TryParse<ContentLayout>(p["contentLayout"], true, out var layout) ? layout : null,
            StopCondition = Enum.TryParse<StopCondition>(p["stopCondition"], true, out var condition) ? condition : null,
        };
        var added = 0;
        var problems = new List<string>();
        foreach (var file in p.Files)
            await TryAsync(() => Session.AddFileAsync(file, options)).ConfigureAwait(false);
        foreach (var url in p["urls"].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await TryAsync(() => Session.AddAnyAsync(url, options)).ConfigureAwait(false);
        return added > 0 ? "Ok." : throw new WebException(problems.Count == 0 ? 400 : 415, problems.Count == 0 ? "Nothing to add." : "Fails.");

        async Task TryAsync(Func<Task<TorrentSnapshot>> add)
        {
            try
            {
                await add().ConfigureAwait(false);
                added++;
            }
            catch (Exception ex)
            {
                problems.Add(ex.Message);
                Log.Warn($"A torrent sent through the web interface was not added: {ex.Message}");
            }
        }
    }

    static JsonObject Properties(TorrentSnapshot t) => new()
    {
        ["addition_date"] = Unix(t.AddedOn), ["comment"] = t.Comment, ["completion_date"] = Unix(t.CompletedOn), ["created_by"] = t.CreatedBy,
        ["creation_date"] = t.CreatedOn is { } c ? new DateTimeOffset(c).ToUnixTimeSeconds() : -1, ["dl_limit"] = t.DownloadLimit > 0 ? t.DownloadLimit * 1024L : -1, ["dl_speed"] = t.DownloadSpeed,
        ["dl_speed_avg"] = t.ActiveTime.TotalSeconds >= 1 ? (long)(t.Downloaded / t.ActiveTime.TotalSeconds) : 0, ["download_path"] = t.IncompletePath ?? "", ["eta"] = t.Eta is { } e ? (long)Math.Min(Forever, e.TotalSeconds) : Forever,
        ["has_metadata"] = t.HasMetadata, ["hash"] = t.Id, ["infohash_v1"] = t.HashV1 ?? "", ["infohash_v2"] = t.HashV2 ?? "", ["is_private"] = t.Private, ["last_seen"] = Unix(t.LastSeenComplete), ["name"] = t.Name,
        ["nb_connections"] = t.Connections, ["nb_connections_limit"] = -1, ["peers"] = t.Leeches, ["peers_total"] = t.SwarmLeeches, ["piece_size"] = t.PieceSize, ["pieces_have"] = t.PiecesHave,
        ["pieces_num"] = t.PieceCount, ["popularity"] = 0, ["private"] = t.Private, ["reannounce"] = 0, ["save_path"] = t.SavePath, ["seeding_time"] = (long)t.SeedingTime.TotalSeconds, ["seeds"] = t.Seeds,
        ["seeds_total"] = t.SwarmSeeds, ["share_ratio"] = Finite(t.Ratio), ["time_elapsed"] = (long)t.ActiveTime.TotalSeconds, ["total_downloaded"] = t.Downloaded, ["total_downloaded_session"] = t.SessionDownloaded,
        ["total_size"] = t.TotalSize, ["total_uploaded"] = t.Uploaded, ["total_uploaded_session"] = t.SessionUploaded, ["total_wasted"] = t.HashFails * (long)t.PieceSize,
        ["up_limit"] = t.UploadLimit > 0 ? t.UploadLimit * 1024L : -1, ["up_speed"] = t.UploadSpeed, ["up_speed_avg"] = t.ActiveTime.TotalSeconds >= 1 ? (long)(t.Uploaded / t.ActiveTime.TotalSeconds) : 0,
    };

    // ---- RSS --------------------------------------------------------------------------------------------------

    async Task<object?> Rss(string action, WebParameters p)
    {
        var rss = context.Rss;
        switch (action)
        {
            case "rss/items": return Items(rss, p.Flag("withData"));
            case "rss/addFeed": rss.AddFeed(p.Need("url"), p["path"], p.Number("refreshInterval") / 60); return null;
            case "rss/addFolder": rss.AddFolder(p.Need("path")); return null;
            case "rss/removeItem": rss.Remove(p.Need("path")); return null;
            case "rss/moveItem": rss.Move(p.Need("itemPath"), p.Need("destPath")); return null;
            case "rss/setFeedURL": rss.SetUrl(p.Need("path"), p.Need("url")); return null;
            case "rss/setFeedRefreshInterval": rss.SetRefresh(p.Need("path"), p.Number("refreshInterval") / 60); return null;
            case "rss/markAsRead": rss.MarkRead(p.Need("itemPath"), p.Has("articleId") ? p["articleId"] : null); return null;
            case "rss/refreshItem":
                var path = p.Need("itemPath");
                foreach (var feed in rss.Feeds.Where(f => path.Length == 0 || f.Path == path || f.Path.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)))
                    _ = rss.RefreshAsync(feed);
                return null;
            case "rss/rules": return new JsonObject(rss.Rules.Select(r => KeyValuePair.Create(r.Name, (JsonNode?)RuleToJson(r))));
            case "rss/setRule": rss.SetRule(RuleFromJson(p.Need("ruleName"), p.Need("ruleDef"), rss.Rules.FirstOrDefault(r => r.Name == p["ruleName"]))); return null;
            case "rss/renameRule": rss.RenameRule(p.Need("ruleName"), p.Need("newRuleName")); return null;
            case "rss/removeRule": rss.RemoveRule(p.Need("ruleName")); return null;
            case "rss/matchingArticles":
                var rule = rss.Rules.FirstOrDefault(r => r.Name == p.Need("ruleName")) ?? throw new KeyNotFoundException("That rule does not exist.");
                return new JsonObject(rss.Preview(rule).Select(f => KeyValuePair.Create(f.Feed.Name, (JsonNode?)Strings(f.Articles.Select(a => a.Title)))));
            default: await Task.CompletedTask.ConfigureAwait(false); throw Unknown();
        }
    }

    static JsonObject Items(RssService rss, bool withData)
    {
        var root = new JsonObject();
        JsonObject Folder(string path)
        {
            var node = root;
            foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                node = (node[part] ??= new JsonObject()).AsObject();
            return node;
        }
        foreach (var folder in rss.Folders)
            Folder(folder);
        foreach (var feed in rss.Feeds)
        {
            var json = new JsonObject { ["uid"] = feed.Url, ["url"] = feed.Url, ["refreshInterval"] = feed.RefreshMinutes * 60 };
            if (withData)
            {
                (json["title"], json["lastBuildDate"], json["isLoading"], json["hasError"]) = (feed.Title, feed.Updated?.ToString("r") ?? "", feed.Loading, feed.Error is not null);
                json["articles"] = new JsonArray([.. rss.ArticlesOf(feed).Select(a => new JsonObject
                {
                    ["id"] = a.Id, ["title"] = a.Title, ["date"] = a.Date.ToString("r"), ["link"] = a.Link, ["torrentURL"] = a.TorrentUrl, ["description"] = a.Description, ["author"] = a.Author,
                    ["category"] = a.Category, ["isRead"] = a.Read,
                })]);
            }
            Folder(feed.Path.Length > feed.Name.Length ? feed.Path[..^(feed.Name.Length + 1)] : "")[feed.Name] = json;
        }
        return root;
    }

    static JsonObject RuleToJson(RssRule r) => new()
    {
        ["enabled"] = r.Enabled, ["priority"] = r.Priority, ["mustContain"] = r.MustContain, ["mustNotContain"] = r.MustNotContain, ["useRegex"] = r.UseRegex, ["episodeFilter"] = r.EpisodeFilter,
        ["smartFilter"] = r.SmartFilter, ["previouslyMatchedEpisodes"] = Strings(r.SeenEpisodes), ["affectedFeeds"] = Strings(r.Feeds), ["ignoreDays"] = r.IgnoreDays, ["lastMatch"] = r.LastMatch?.ToString("r") ?? "",
        ["addPaused"] = r.AddStopped, ["assignedCategory"] = r.Category, ["savePath"] = r.SavePath, ["torrentContentLayout"] = r.Layout?.ToString(),
        ["torrentParams"] = new JsonObject { ["category"] = r.Category, ["tags"] = Strings(r.Tags), ["save_path"] = r.SavePath, ["stopped"] = r.AddStopped, ["content_layout"] = r.Layout?.ToString() },
    };

    RssRule RuleFromJson(string name, string text, RssRule? existing)
    {
        var j = JsonNode.Parse(text)?.AsObject() ?? throw new ArgumentException("The rule could not be read.");
        var more = j["torrentParams"] as JsonObject ?? [];
        string Text(string key, string? other = null) => (string?)(other is not null && more[other] is { } m ? m : j[key]) ?? "";
        List<string> Many(JsonNode? node) => node is JsonArray a ? [.. a.Select(x => (string?)x ?? "").Where(x => x.Length > 0)] : [];
        return new RssRule
        {
            Name = name, Enabled = (bool?)j["enabled"] ?? true, Priority = (int?)j["priority"] ?? 0, MustContain = Text("mustContain"), MustNotContain = Text("mustNotContain"),
            UseRegex = (bool?)j["useRegex"] ?? false, EpisodeFilter = Text("episodeFilter"), SmartFilter = (bool?)j["smartFilter"] ?? false, Feeds = Many(j["affectedFeeds"]),
            IgnoreDays = (int?)j["ignoreDays"] ?? 0, LastMatch = existing?.LastMatch, Category = Text("assignedCategory", "category"), Tags = Many(more["tags"]),
            SavePath = Optional(Text("savePath", "save_path")), AddStopped = (bool?)(more["stopped"] ?? j["addPaused"]),
            Layout = Enum.TryParse<ContentLayout>(Text("torrentContentLayout", "content_layout"), out var layout) ? layout : null,
            SeenEpisodes = j["previouslyMatchedEpisodes"] is null ? existing?.SeenEpisodes ?? [] : Many(j["previouslyMatchedEpisodes"]),
        };
    }

    // ---- Search -----------------------------------------------------------------------------------------------

    int nextSearch;

    async Task<object?> Search(string action, WebParameters p, WebSession web)
    {
        SearchJob Job() => web.Searches.GetValueOrDefault(p.Number("id")) ?? throw new KeyNotFoundException("That search does not exist.");
        switch (action)
        {
            case "search/plugins":
                return new JsonArray([.. context.Search.Plugins.Select(x => new JsonObject
                {
                    ["name"] = x.Id, ["fullName"] = x.Name, ["url"] = x.Url, ["version"] = x.Version, ["enabled"] = !Session.Settings.DisabledSearchPlugins.Contains(x.Id),
                    ["supportedCategories"] = new JsonArray([.. x.Categories.Select(c => new JsonObject { ["id"] = c, ["name"] = c })]),
                }), .. Session.Settings.Indexers.Select(i => new JsonObject { ["name"] = SearchService.IndexerId(i), ["fullName"] = i.Name, ["url"] = i.Url, ["version"] = "", ["enabled"] = i.Enabled, ["supportedCategories"] = new JsonArray() })]);
            case "search/start":
                if (web.Searches.Values.Count(j => j.Running) >= 5)
                    throw new WebException(409, "Too many searches are running.");
                var job = new SearchJob();
                var id = Interlocked.Increment(ref nextSearch);
                web.Searches[id] = job;
                string[]? sources = p["plugins"] is "" or "all" or "enabled" ? null : p.List("plugins");
                var pattern = p.Need("pattern");
                var category = p["category"] is { Length: > 0 } c ? c : "all";
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var result in context.Search.SearchAsync(pattern, category, sources, null, job.Stop.Token).ConfigureAwait(false))
                            lock (job)
                                job.Results.Add(result);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    finally
                    {
                        job.Running = false;
                    }
                });
                return new JsonObject { ["id"] = id };
            case "search/stop": await Job().Stop.CancelAsync().ConfigureAwait(false); return null;
            case "search/delete": await Job().Stop.CancelAsync().ConfigureAwait(false); web.Searches.TryRemove(p.Number("id"), out _); return null;
            case "search/status":
                return new JsonArray([.. web.Searches.Where(s => !p.Has("id") || s.Key == p.Number("id")).Select(s => new JsonObject { ["id"] = s.Key, ["status"] = s.Value.Running ? "Running" : "Stopped", ["total"] = s.Value.Results.Count })]);
            case "search/results":
                var found = Job();
                lock (found)
                {
                    var page = found.Results.Skip(Math.Max(0, p.Number("offset")));
                    return new JsonObject
                    {
                        ["status"] = found.Running ? "Running" : "Stopped", ["total"] = found.Results.Count,
                        ["results"] = new JsonArray([.. (p.Number("limit") is > 0 and var n ? page.Take(n) : page).Select(r => new JsonObject
                        {
                            ["fileName"] = r.Name, ["fileUrl"] = r.Link, ["fileSize"] = r.Size, ["nbSeeders"] = r.Seeds, ["nbLeechers"] = r.Leeches, ["engineName"] = r.SourceId, ["siteUrl"] = r.Source,
                            ["descrLink"] = r.Page, ["pubDate"] = r.Published?.ToUnixTimeSeconds() ?? -1,
                        })]),
                    };
                }
            case "search/downloadTorrent":
                await context.Search.AddAsync(new SearchResult("", p.Need("torrentUrl"), -1, -1, -1, "", "", null) { SourceId = p["pluginName"] }).ConfigureAwait(false);
                return null;
            default: throw Unknown(); // installing plugins runs new code on this computer, so it is only offered in the app
        }
    }
}
