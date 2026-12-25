using WinTorrent.Core.Session;

namespace WinTorrent.Core.Rss;

public sealed class RssFeed
{
    /// <summary>Folders and name, separated by backslashes.</summary>
    public string Path { get; set; } = "";
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Zero follows the general setting.</summary>
    public int RefreshMinutes { get; set; }
    public DateTimeOffset? Updated { get; set; }
    public List<RssArticle> Articles { get; set; } = [];

    [System.Text.Json.Serialization.JsonIgnore] public string? Error { get; internal set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Loading { get; internal set; }
    [System.Text.Json.Serialization.JsonIgnore] internal DateTimeOffset NextAttempt { get; set; }
    public string Name => Path[(Path.LastIndexOf('\\') + 1)..];
    [System.Text.Json.Serialization.JsonIgnore] public int Unread => Articles.Count(a => !a.Read);
}

sealed class RssState
{
    public List<RssFeed> Feeds { get; set; } = [];
    public List<string> Folders { get; set; } = [];
    public List<RssRule> Rules { get; set; } = [];
}

/// <summary>Fetches feeds through the torrent network and applies the download rules to what is new.</summary>
public sealed class RssService : IAsyncDisposable
{
    readonly TorrentSession session;
    readonly string path;
    readonly RssState state;
    readonly Lock gate = new();
    readonly SemaphoreSlim fetching = new(4, 4);
    readonly CancellationTokenSource stop = new();
    Task loop = Task.CompletedTask;

    public RssService(TorrentSession session, string dataDirectory)
    {
        this.session = session;
        path = System.IO.Path.Combine(dataDirectory, "rss.json");
        state = JsonStore.Load<RssState>(path);
    }

    /// <summary>Raised on a worker thread whenever feeds, articles or rules change.</summary>
    public event Action? Changed;

    public IReadOnlyList<RssFeed> Feeds { get { lock (gate) return [.. state.Feeds]; } }
    public IReadOnlyList<string> Folders { get { lock (gate) return [.. state.Folders]; } }
    public IReadOnlyList<RssRule> Rules { get { lock (gate) return [.. state.Rules.OrderBy(r => r.Priority).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)]; } }
    public IReadOnlyList<RssArticle> ArticlesOf(RssFeed feed) { lock (gate) return [.. feed.Articles]; }

    public void Start() => loop = LoopAsync();

    async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            do
            {
                if (!session.Settings.RssEnabled || !session.Network.IsReady)
                    continue;
                var now = DateTimeOffset.Now;
                foreach (var feed in Feeds)
                {
                    var minutes = Math.Max(1, feed.RefreshMinutes > 0 ? feed.RefreshMinutes : session.Settings.RssRefreshMinutes);
                    if (now >= feed.NextAttempt && (feed.Updated is null || now >= feed.Updated.Value.AddMinutes(minutes)))
                        _ = RefreshAsync(feed);
                }
            }
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task RefreshAsync(RssFeed feed)
    {
        lock (gate)
        {
            if (feed.Loading)
                return;
            feed.Loading = true;
        }
        Changed?.Invoke();
        try
        {
            await fetching.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                var (title, articles) = FeedParser.Parse(await session.FetchAsync(feed.Url, stop.Token).ConfigureAwait(false));
                Merge(feed, title, articles);
                feed.Error = null;
            }
            finally
            {
                fetching.Release();
            }
            await ApplyRulesAsync(feed).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            feed.Error = ex.Message;
            feed.NextAttempt = DateTimeOffset.Now.AddMinutes(5);
            Log.Warn($"Feed \"{feed.Name}\" could not be read: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            feed.Loading = false;
        }
        Save();
    }

    public Task RefreshAllAsync() => Task.WhenAll(Feeds.Select(RefreshAsync));

    void Merge(RssFeed feed, string title, List<RssArticle> articles)
    {
        lock (gate)
        {
            if (title.Length > 0)
                feed.Title = title;
            feed.Updated = DateTimeOffset.Now;
            var known = feed.Articles.Select(a => a.Id).ToHashSet();
            feed.Articles.AddRange(articles.Where(a => known.Add(a.Id)));
            feed.Articles = [.. feed.Articles.OrderByDescending(a => a.Date).Take(Math.Max(1, session.Settings.RssMaxArticles))];
        }
    }

    async Task ApplyRulesAsync(RssFeed feed)
    {
        if (!session.Settings.RssAutoDownload)
            return;
        List<(RssArticle Article, RssRule Rule)> accepted = [];
        lock (gate)
        {
            var rules = state.Rules.Where(r => r.Enabled && r.Feeds.Contains(feed.Url)).OrderBy(r => r.Priority).ToList();
            foreach (var article in feed.Articles.Where(a => !a.Read).OrderBy(a => a.Date))
            {
                if (rules.Find(r => r.Accept(article, session.Settings.RssDownloadRepacks)) is not { } rule)
                    continue;
                article.Read = true;
                accepted.Add((article, rule));
            }
        }
        foreach (var (article, rule) in accepted)
        {
            try
            {
                await DownloadAsync(article, rule).ConfigureAwait(false);
                Log.Info($"Rule \"{rule.Name}\" added \"{article.Title}\"");
            }
            catch (DuplicateTorrentException)
            {
            }
            catch (Exception ex)
            {
                article.Read = false; // try again at the next refresh
                lock (gate)
                    if (rule.SmartFilter && RssRule.EpisodeOf(article.Title) is { } episode)
                        rule.SeenEpisodes.RemoveAll(e => e == episode || e == episode + "-REPACK");
                Log.Warn($"Rule \"{rule.Name}\" could not add \"{article.Title}\": {ex.Message}");
            }
        }
    }

    public async Task DownloadAsync(RssArticle article, RssRule? rule = null)
    {
        await session.AddAnyAsync(article.TorrentUrl, rule is null ? null : new AddOptions
        {
            Category = rule.Category,
            Tags = rule.Tags,
            SavePath = rule.SavePath.Length > 0 ? rule.SavePath : null,
            Stopped = rule.AddStopped,
            Layout = rule.Layout,
        }, stop.Token).ConfigureAwait(false);
        article.Read = true;
        Save();
    }

    // ---- Editing ----------------------------------------------------------------------------------------------

    public RssFeed AddFeed(string url, string path, int refreshMinutes = 0)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("Enter a full web address for the feed.");
        path = Clean(path.Length > 0 ? path : uri.Host);
        RssFeed feed;
        lock (gate)
        {
            if (state.Feeds.Any(f => f.Url == url))
                throw new ArgumentException("That feed is already in the list.");
            ThrowIfTaken(path);
            feed = new RssFeed { Url = url, Path = path, RefreshMinutes = refreshMinutes };
            state.Feeds.Add(feed);
        }
        Save();
        if (session.Settings.RssEnabled)
            _ = RefreshAsync(feed);
        return feed;
    }

    public void AddFolder(string path)
    {
        path = Clean(path);
        lock (gate)
        {
            ThrowIfTaken(path);
            state.Folders.Add(path);
        }
        Save();
    }

    public void SetUrl(string path, string url)
    {
        lock (gate)
        {
            var feed = state.Feeds.Find(f => Same(f.Path, path)) ?? throw new KeyNotFoundException("That feed does not exist.");
            foreach (var rule in state.Rules.Where(r => r.Feeds.Remove(feed.Url)))
                rule.Feeds.Add(url);
            (feed.Url, feed.Updated) = (url, null);
        }
        Save();
    }

    public void SetRefresh(string path, int minutes)
    {
        lock (gate)
            (state.Feeds.Find(f => Same(f.Path, path)) ?? throw new KeyNotFoundException("That feed does not exist.")).RefreshMinutes = Math.Max(0, minutes);
        Save();
    }

    public void Remove(string path)
    {
        lock (gate)
        {
            if (state.Feeds.RemoveAll(f => Same(f.Path, path) || Below(f.Path, path)) + state.Folders.RemoveAll(f => Same(f, path) || Below(f, path)) == 0)
                throw new KeyNotFoundException("That feed or folder does not exist.");
        }
        Save();
    }

    public void Move(string from, string to)
    {
        to = Clean(to);
        lock (gate)
        {
            if (Same(from, to) && from == to)
                return;
            if (Below(to, from))
                throw new ArgumentException("A folder cannot be moved into itself.");
            if (!Same(from, to))
                ThrowIfTaken(to);
            foreach (var feed in state.Feeds.Where(f => Same(f.Path, from) || Below(f.Path, from)))
                feed.Path = to + feed.Path[from.Length..];
            state.Folders = [.. state.Folders.Select(f => Same(f, from) || Below(f, from) ? to + f[from.Length..] : f)];
        }
        Save();
    }

    /// <summary>Marks one article, or everything in a feed or folder. An empty path means every feed.</summary>
    public void MarkRead(string path, string? articleId = null, bool read = true)
    {
        lock (gate)
        {
            foreach (var article in state.Feeds.Where(f => path.Length == 0 || Same(f.Path, path) || Below(f.Path, path)).SelectMany(f => f.Articles))
            {
                if (articleId is null || article.Id == articleId)
                    article.Read = read;
            }
        }
        Save();
    }

    public void SetRule(RssRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Name))
            throw new ArgumentException("The rule needs a name.");
        lock (gate)
        {
            state.Rules.RemoveAll(r => Same(r.Name, rule.Name));
            state.Rules.Add(rule);
        }
        Save();
        if (rule.Enabled)
            _ = Task.WhenAll(Feeds.Where(f => rule.Feeds.Contains(f.Url)).Select(ApplyRulesAsync));
    }

    public void RenameRule(string from, string to)
    {
        lock (gate)
        {
            if (state.Rules.Exists(r => Same(r.Name, to) && !Same(from, to)))
                throw new ArgumentException("Another rule already has that name.");
            (state.Rules.Find(r => Same(r.Name, from)) ?? throw new KeyNotFoundException("That rule does not exist.")).Name = to;
        }
        Save();
    }

    public void RemoveRule(string name)
    {
        lock (gate)
            state.Rules.RemoveAll(r => Same(r.Name, name));
        Save();
    }

    /// <summary>Articles a rule would pick, for the preview, by feed.</summary>
    public IReadOnlyList<(RssFeed Feed, IReadOnlyList<RssArticle> Articles)> Preview(RssRule rule)
    {
        lock (gate)
            return [.. state.Feeds.Where(f => rule.Feeds.Contains(f.Url)).Select(f => (f, (IReadOnlyList<RssArticle>)[.. f.Articles.Where(a => rule.Matches(a.Title))])).Where(f => f.Item2.Count > 0)];
    }

    static string Clean(string path)
    {
        var parts = path.Split('\\', StringSplitOptions.TrimEntries);
        if (parts.Any(p => p.Length == 0))
            throw new ArgumentException("That name is not valid.");
        return string.Join('\\', parts);
    }

    void ThrowIfTaken(string path)
    {
        if (state.Feeds.Any(f => Same(f.Path, path)) || state.Folders.Any(f => Same(f, path)))
            throw new ArgumentException("Something with that name already exists.");
        var parent = path.LastIndexOf('\\');
        if (parent > 0 && !state.Folders.Any(f => Same(f, path[..parent])))
            throw new ArgumentException("The folder does not exist.");
    }

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static bool Below(string item, string folder) => item.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

    void Save()
    {
        try
        {
            lock (gate)
                JsonStore.Save(path, state);
        }
        catch (IOException ex)
        {
            Log.Error($"Could not save the feeds: {ex.Message}");
        }
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
    }
}
