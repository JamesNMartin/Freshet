using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Xml;
using System.Xml.Linq;
using Peerwave.Core.Rss;
using Peerwave.Core.Session;
using Peerwave.Network;

namespace Peerwave.Core.Search;

public sealed record SearchResult(string Name, string Link, long Size, int Seeds, int Leeches, string Source, string Page, DateTimeOffset? Published)
{
    /// <summary>The plugin or indexer that has to fetch the link, when it is not a magnet.</summary>
    internal string SourceId { get; init; } = "";
}

public sealed record SearchPlugin(string Id, string Name, string Url, string Version, IReadOnlyList<string> Categories, string? Problem);

/// <summary>Searches Torznab indexers directly and community search plugins through Python.</summary>
public sealed partial class SearchService(TorrentSession session, string dataDirectory)
{
    /// <summary>Category names used by plugins, with the matching Torznab number.</summary>
    public static readonly IReadOnlyDictionary<string, int> Categories = new Dictionary<string, int>
    {
        ["all"] = 0, ["movies"] = 2000, ["tv"] = 5000, ["music"] = 3000, ["games"] = 4050, ["anime"] = 5070, ["software"] = 4000, ["pictures"] = 7000, ["books"] = 7000,
    };

    readonly string engines = Path.Combine(dataDirectory, "search", "engines");
    readonly DirectNetwork direct = new();
    IReadOnlyList<SearchPlugin> plugins = [];

    /// <summary>What <see cref="LoadPluginsAsync"/> last found.</summary>
    public IReadOnlyList<SearchPlugin> Plugins => plugins;

    // ---- Searching --------------------------------------------------------------------------------------------

    public async IAsyncEnumerable<SearchResult> SearchAsync(string query, string category, IReadOnlyCollection<string>? sources, Action<string>? problem,
        [EnumeratorCancellation] CancellationToken token)
    {
        var results = Channel.CreateUnbounded<SearchResult>();
        bool Wanted(string id) => sources is null || sources.Contains(id);
        var work = session.Settings.Indexers.Where(i => i.Enabled && Wanted(IndexerId(i))).Select(i => Guard(i.Name, () => SearchIndexerAsync(i, query, category, results.Writer, token))).ToList();
        var chosen = plugins.Where(p => p.Problem is null && Wanted(p.Id) && (sources is not null || !session.Settings.DisabledSearchPlugins.Contains(p.Id))).ToList();
        if (chosen.Count > 0)
            work.Add(Guard("Plugins", () => SearchPluginsAsync(chosen, query, category, results.Writer, problem, token)));
        _ = Task.WhenAll(work).ContinueWith(_ => results.Writer.TryComplete(), TaskScheduler.Default);
        await foreach (var result in results.Reader.ReadAllAsync(token).ConfigureAwait(false))
            yield return result;

        async Task Guard(string name, Func<Task> run)
        {
            try
            {
                await run().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                problem?.Invoke($"{name}: {ex.Message}");
            }
        }
    }

    public static string IndexerId(TorznabIndexer indexer) => "torznab:" + indexer.Name;

    /// <summary>Adds a result, going back to the source that found it when the link needs special handling.</summary>
    public async Task<TorrentSnapshot> AddAsync(SearchResult result, AddOptions? options = null, CancellationToken token = default)
    {
        var (magnet, content) = await ResolveAsync(result, token).ConfigureAwait(false);
        return magnet is not null ? await session.AddMagnetAsync(magnet, options).ConfigureAwait(false) : await session.AddFileAsync(content!, options).ConfigureAwait(false);
    }

    public async Task<(string? Magnet, byte[]? Content)> ResolveAsync(SearchResult result, CancellationToken token = default)
    {
        if (result.Link.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            return (result.Link, null);
        if (session.Settings.Indexers.Find(i => IndexerId(i) == result.SourceId) is { } indexer)
        {
            // Only links back to the indexer itself may use its route.
            var same = Uri.TryCreate(result.Link, UriKind.Absolute, out var link) && Uri.TryCreate(indexer.Url, UriKind.Absolute, out var home) && link.Authority == home.Authority;
            return await session.ResolveSourceAsync(result.Link, token, through: same ? NetworkFor(indexer) : null).ConfigureAwait(false);
        }
        if (plugins.Any(p => p.Id == result.SourceId))
        {
            await foreach (var message in RunAsync(["download", engines, result.SourceId, result.Link], token).ConfigureAwait(false))
            {
                if (message.Kind == "magnet")
                    return (message.Link, null);
                if (message is { Kind: "file", Path: { } path } && Path.GetFullPath(path).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                {
                    var content = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                    File.Delete(path);
                    return (null, content);
                }
            }
            throw new IOException("The search plugin could not download this torrent.");
        }
        return await session.ResolveSourceAsync(result.Link, token).ConfigureAwait(false);
    }

    // ---- Torznab ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Indexer managers such as Jackett and Prowlarr usually run on this computer or the home network, which the tunnel cannot
    /// reach. Those use the ordinary network; anything on the internet uses the torrent network.
    /// </summary>
    ITorrentNetwork NetworkFor(TorznabIndexer indexer) => Uri.TryCreate(indexer.Url, UriKind.Absolute, out var uri) && IsLocal(uri.IdnHost) ? direct : session.Network;

    internal static bool IsLocal(string host)
    {
        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip))
            return host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        if (IPAddress.IsLoopback(ip) || ip.IsIPv6UniqueLocal || ip.IsIPv6LinkLocal)
            return true;
        var b = ip.GetAddressBytes();
        return ip.AddressFamily == AddressFamily.InterNetwork && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168));
    }

    async Task SearchIndexerAsync(TorznabIndexer indexer, string query, string category, ChannelWriter<SearchResult> output, CancellationToken token)
    {
        var url = $"{indexer.Url}{(indexer.Url.Contains('?') ? '&' : '?')}t=search&extended=1&q={Uri.EscapeDataString(query)}&apikey={Uri.EscapeDataString(indexer.ApiKey)}";
        if (Categories.GetValueOrDefault(category) is > 0 and var number)
            url += $"&cat={number}";
        foreach (var result in ParseTorznab(await session.FetchAsync(url, token, NetworkFor(indexer)).ConfigureAwait(false), indexer))
            await output.WriteAsync(result, token).ConfigureAwait(false);
    }

    internal static IEnumerable<SearchResult> ParseTorznab(byte[] content, TorznabIndexer indexer)
    {
        using var reader = XmlReader.Create(new MemoryStream(content), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var root = XDocument.Load(reader).Root!;
        if (root.Name.LocalName == "error")
            throw new IOException((string?)root.Attribute("description") ?? "The indexer reported an error.");
        foreach (var item in root.Descendants("item"))
        {
            var attributes = item.Elements().Where(e => e.Name.LocalName == "attr").GroupBy(e => (string?)e.Attribute("name") ?? "")
                .ToDictionary(g => g.Key, g => (string?)g.First().Attribute("value") ?? "", StringComparer.OrdinalIgnoreCase);
            int Count(string name) => attributes.TryGetValue(name, out var v) && int.TryParse(v, out var n) ? n : -1;
            var enclosure = item.Element("enclosure");
            var link = attributes.GetValueOrDefault("magneturl") is { Length: > 0 } magnet ? magnet : (string?)enclosure?.Attribute("url") ?? (string?)item.Element("link") ?? "";
            if (link.Length == 0)
                continue;
            var size = (string?)item.Element("size") ?? attributes.GetValueOrDefault("size") ?? (string?)enclosure?.Attribute("length");
            var seeds = Count("seeders");
            yield return new SearchResult((string?)item.Element("title") ?? "", link, long.TryParse(size, out var bytes) ? bytes : -1, seeds,
                Count("peers") is >= 0 and var peers && seeds >= 0 ? Math.Max(0, peers - seeds) : Count("leechers"), indexer.Name, (string?)item.Element("comments") ?? "",
                (string?)item.Element("pubDate") is { Length: > 0 } date ? FeedParser.ParseDate(date) : null) { SourceId = IndexerId(indexer) };
        }
    }

    // ---- Plugins ----------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<SearchPlugin>> LoadPluginsAsync(CancellationToken token = default)
    {
        Directory.CreateDirectory(engines);
        var found = new List<SearchPlugin>();
        if (Directory.EnumerateFiles(engines, "*.py").Any())
        {
            await foreach (var m in RunAsync(["list", engines], token).ConfigureAwait(false))
            {
                if (m.Id is not null)
                    found.Add(new SearchPlugin(m.Id, m.Name ?? m.Id, m.Url ?? "", VersionOf(File.ReadAllText(Path.Combine(engines, m.Id + ".py"))), m.Categories ?? ["all"], m.Message));
            }
        }
        return plugins = found;
    }

    /// <summary>A plugin is a program and runs with the user's rights, so callers must have asked the user first.</summary>
    public async Task<SearchPlugin> InstallPluginAsync(string source, CancellationToken token = default)
    {
        var web = Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
        if (web && uri!.Scheme != "https")
            throw new ArgumentException("Plugins are only downloaded from https addresses. With http, anyone along the way could replace the program.");
        var name = Path.GetFileNameWithoutExtension(web ? uri!.AbsolutePath : source);
        if (!PluginName().IsMatch(name))
            throw new ArgumentException("A search plugin is a .py file whose name is a single word.");
        var content = web ? await session.FetchAsync(source, token).ConfigureAwait(false) : await File.ReadAllBytesAsync(source, token).ConfigureAwait(false);
        if (!Encoding.UTF8.GetString(content).Contains("class " + name, StringComparison.Ordinal))
            throw new ArgumentException($"That file is not a search plugin: it has no class named \"{name}\".");
        Directory.CreateDirectory(engines);
        await File.WriteAllBytesAsync(Path.Combine(engines, name + ".py"), content, token).ConfigureAwait(false);
        var plugin = (await LoadPluginsAsync(token).ConfigureAwait(false)).First(p => p.Id == name);
        Log.Info($"Installed search plugin \"{plugin.Name}\" {plugin.Version}");
        return plugin;
    }

    public void RemovePlugin(string id)
    {
        if (!PluginName().IsMatch(id))
            throw new ArgumentException("That is not a plugin.");
        File.Delete(Path.Combine(engines, id + ".py"));
        plugins = [.. plugins.Where(p => p.Id != id)];
    }

    async Task SearchPluginsAsync(List<SearchPlugin> chosen, string query, string category, ChannelWriter<SearchResult> output, Action<string>? problem, CancellationToken token)
    {
        await foreach (var m in RunAsync(["search", engines, string.Join(',', chosen.Select(p => p.Id)), category, query], token).ConfigureAwait(false))
        {
            if (m.Kind == "failed")
                problem?.Invoke($"{m.Id}: {m.Message}");
            if (m.Kind != "result" || string.IsNullOrEmpty(m.Link))
                continue;
            var plugin = chosen.Find(p => p.Url.TrimEnd('/').Equals(m.Engine?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            await output.WriteAsync(new SearchResult(m.Name ?? "", m.Link, m.Size, m.Seeds, m.Leeches, plugin?.Name ?? m.Engine ?? "", m.Page ?? "",
                m.Date > 0 ? DateTimeOffset.FromUnixTimeSeconds(m.Date) : null) { SourceId = plugin?.Id ?? "" }, token).ConfigureAwait(false);
        }
    }

    sealed record RunnerMessage(string Kind, string? Id, string? Name, string? Url, string? Link, string? Engine, string? Page, string? Path, string[]? Categories,
        string? Message, long Size = -1, int Seeds = -1, int Leeches = -1, long Date = -1);

    async IAsyncEnumerable<RunnerMessage> RunAsync(string[] arguments, [EnumeratorCancellation] CancellationToken token)
    {
        var script = Path.Combine(dataDirectory, "search", "runner.py");
        await using (var resource = typeof(SearchService).Assembly.GetManifestResourceStream("runner.py")!)
        await using (var file = File.Create(script))
            await resource.CopyToAsync(file, token).ConfigureAwait(false);

        using var proxy = new LoopbackProxy(session.Network);
        var python = FindPython() ?? throw new FileNotFoundException("Search plugins need Python 3. Install it, or set its location in the options.");
        var start = new ProcessStartInfo(python)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            Environment = { ["PEERWAVE_PROXY_PORT"] = proxy.Port.ToString(CultureInfo.InvariantCulture), ["PEERWAVE_PROXY_TOKEN"] = proxy.Token },
        };
        foreach (var argument in (string[])["-I", "-X", "utf8", script, .. arguments])
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        try
        {
            while (await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (JsonSerializer.Deserialize<RunnerMessage>(line, JsonSerializerOptions.Web) is { } message)
                    yield return message;
            }
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    public string? FindPython()
    {
        if (session.Settings.PythonPath is { Length: > 0 } configured)
            return File.Exists(configured) ? configured : null;
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var local = Path.Combine(data, "Programs", "Python");
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.Contains(@"\WindowsApps", StringComparison.OrdinalIgnoreCase)) // that one only opens the Store
            .Concat(Directory.Exists(local) ? Directory.GetDirectories(local, "Python3*").OrderDescending() : [])
            .Append(Path.Combine(data, "Python", "bin")) // the Python install manager
            .SelectMany(p => (string[])[Path.Combine(p.Trim('"'), "python.exe"), Path.Combine(p.Trim('"'), "python3.exe")])
            .FirstOrDefault(File.Exists);
    }

    static string VersionOf(string source) => VersionComment().Match(source) is { Success: true } m ? m.Groups[1].Value : "";

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*$")]
    private static partial Regex PluginName();

    [GeneratedRegex(@"^#\s*VERSION:\s*(\S+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex VersionComment();
}
