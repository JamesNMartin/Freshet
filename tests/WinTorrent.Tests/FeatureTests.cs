using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinTorrent.Core;
using WinTorrent.Core.Rss;
using WinTorrent.Core.Search;
using WinTorrent.Core.Services;
using WinTorrent.Core.Session;
using WinTorrent.Core.Web;
using WinTorrent.Network;
using Xunit;

namespace WinTorrent.Tests;

public sealed class FeatureTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("wintorrent-feature-").FullName;
    const string Magnet = "magnet:?xt=urn:btih:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa&dn=Sample";

    public void Dispose() => Directory.Delete(root, true);

    // ---- RSS --------------------------------------------------------------------------------------------------

    [Fact]
    public void Reads_rss_and_atom()
    {
        var (title, rss) = FeedParser.Parse("""
            <?xml version="1.0"?><!DOCTYPE rss [<!ENTITY x SYSTEM "file:///c:/windows/win.ini">]>
            <rss version="2.0" xmlns:itunes="urn:i"><channel><title>News</title>
            <item><itunes:title>wrong</itunes:title><title>A &amp;amp; B</title><guid>1</guid><link>http://e/1</link><enclosure url="http://e/1.torrent" type="application/x-bittorrent"/><pubDate>Mon, 03 Mar 2025 10:00:00 EST</pubDate></item>
            <item><title>Magnet</title><link>magnet:?xt=urn:btih:1</link></item></channel></rss>
            """u8.ToArray());
        Assert.Equal("News", title);
        Assert.Equal(("A & B", "http://e/1.torrent", "http://e/1"), (rss[0].Title, rss[0].TorrentUrl, rss[0].Link));
        Assert.Equal(new DateTimeOffset(2025, 3, 3, 15, 0, 0, TimeSpan.Zero), rss[0].Date);
        Assert.Equal("magnet:?xt=urn:btih:1", rss[1].TorrentUrl);

        var (_, atom) = FeedParser.Parse("""
            <feed xmlns="http://www.w3.org/2005/Atom"><title>F</title><entry><id>x</id><title>T</title><link href="http://e/p"/><link rel="enclosure" href="http://e/t"/><updated>2025-01-02T03:04:05Z</updated></entry></feed>
            """u8.ToArray());
        Assert.Equal(("x", "http://e/t", "http://e/p"), (atom[0].Id, atom[0].TorrentUrl, atom[0].Link));
        Assert.Throws<FormatException>(() => FeedParser.Parse("<html></html>"u8.ToArray()));
        Assert.Throws<FormatException>(() => FeedParser.Parse("not xml"u8.ToArray()));
    }

    [Theory]
    [InlineData("1x2;8-15;5;30-", "Show S01E02 720p", true)]
    [InlineData("1x2;8-15;5;30-", "Show S01E03", false)]
    [InlineData("1x2;8-15;5;30-", "Show 1x12", true)]
    [InlineData("1x2;8-15;5;30-", "Show S01E31", true)]
    [InlineData("1x2;8-15;5;30-", "Show S02E01", true)]
    [InlineData("1x2;8-15", "Show S02E08", false)]
    [InlineData("1x2", "Show 1080p", false)]
    public void Episode_filter(string filter, string title, bool expected) => Assert.Equal(expected, new RssRule { EpisodeFilter = filter }.Matches(title));

    [Theory]
    [InlineData("show 720p", "", "The Show 720p", true)]
    [InlineData("show 1080p", "", "The Show 720p", false)]
    [InlineData("foo|show", "", "The Show", true)]
    [InlineData("sh?w*p", "", "The Show 720p", true)]
    [InlineData("show", "720p|hdtv", "The Show HDTV", false)]
    public void Words_and_wildcards(string must, string not, string title, bool expected) => Assert.Equal(expected, new RssRule { MustContain = must, MustNotContain = not }.Matches(title));

    [Fact]
    public void Smart_filter_skips_seen_episodes_but_takes_one_repack()
    {
        var rule = new RssRule { Name = "r", SmartFilter = true };
        bool Take(string title) => rule.Accept(new RssArticle { Title = title, Date = DateTimeOffset.Now }, allowRepacks: true);
        Assert.True(Take("Show S01E01 720p"));
        Assert.False(Take("Show 1x01 1080p"));
        Assert.True(Take("Show S01E01 REPACK"));
        Assert.False(Take("Show S01E01 PROPER"));
        Assert.True(Take("Daily 2025.03.04"));
        Assert.False(Take("Daily 2025-3-4 720p"));
        Assert.False(new RssRule { UseRegex = true, MustContain = "(unclosed" }.Matches("anything"));
    }

    // ---- Search -----------------------------------------------------------------------------------------------

    [Fact]
    public void Reads_torznab_results()
    {
        var results = SearchService.ParseTorznab("""
            <rss xmlns:torznab="http://torznab.com/schemas/2015/feed"><channel><item><title>Linux</title><link>http://127.0.0.1/dl</link><size>1000</size><pubDate>Mon, 03 Mar 2025 10:00:00 +0000</pubDate>
            <torznab:attr name="seeders" value="5"/><torznab:attr name="peers" value="8"/></item></channel></rss>
            """u8.ToArray(), new TorznabIndexer { Name = "i" }).ToList();
        Assert.Equal(("Linux", 1000L, 5, 3), (results[0].Name, results[0].Size, results[0].Seeds, results[0].Leeches));
        Assert.Throws<IOException>(() => SearchService.ParseTorznab("<error code='100' description='Bad key'/>"u8.ToArray(), new TorznabIndexer()).ToList());
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.168.1.4", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("10.evil.example", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("localhost", true)]
    public void Only_local_indexers_skip_the_tunnel(string host, bool local) => Assert.Equal(local, SearchService.IsLocal(host));

    // ---- Automation -------------------------------------------------------------------------------------------

    [Fact]
    public void Torrent_names_cannot_add_arguments_or_shell_syntax()
    {
        var torrent = new TorrentSnapshot { Id = "id", Name = "a\" --evil & calc %N" };
        Assert.Equal(["tool.exe", "--name", "a_ --evil & calc %N", "100%"], Automation.BuildCommand("tool.exe --name \"%N\" 100%", torrent));
        Assert.Equal(@"C:\x y\run.bat|a_ --evil _ calc _N", string.Join('|', Automation.BuildCommand("\"C:\\x y\\run.bat\" %N", torrent)));
    }

    [Fact]
    public async Task Feeds_and_remote_users_cannot_name_local_or_network_paths()
    {
        await using var session = new TorrentSession(root, new AppSettings(), new BlockedNetwork("test"));
        foreach (var source in (string[])[@"\\127.0.0.1\share\x.torrent", @"C:\Windows\win.ini", "file:///c:/windows/win.ini"])
            await Assert.ThrowsAsync<FormatException>(() => session.AddAnyAsync(source));
        await Assert.ThrowsAnyAsync<Exception>(() => session.AddAnyAsync("http://example.com/x.torrent")); // blocked, not sent
    }

    [Fact]
    public void Secrets_are_not_stored_as_text()
    {
        var path = Path.Combine(root, "s.json");
        JsonStore.Save(path, new AppSettings { MailPassword = "hunter2-mail", Indexers = [new() { ApiKey = "hunter2-key" }] });
        Assert.DoesNotContain("hunter2", File.ReadAllText(path));
        var loaded = JsonStore.Load<AppSettings>(path);
        Assert.Equal(("hunter2-mail", "hunter2-key"), (loaded.MailPassword, loaded.Indexers[0].ApiKey));
    }

    [Fact]
    public async Task Creates_a_torrent_with_tiers()
    {
        var file = Path.Combine(root, "data.bin");
        await File.WriteAllBytesAsync(file, new byte[100_000]);
        var bytes = await Creator.CreateAsync(new CreateOptions { Source = file, Trackers = "http://a/announce\nhttp://b/announce\n\nhttp://c/announce", SourceTag = "SRC", Private = true }, null, default);
        var torrent = MonoTorrent.Torrent.Load(bytes);
        Assert.Equal([2, 1], torrent.AnnounceUrls.Select(t => t.Count));
        Assert.True(torrent.IsPrivate && torrent.InfoHashes.IsHybrid);
    }

    // ---- Web --------------------------------------------------------------------------------------------------

    static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    async Task<(AppHost Host, HttpClient Http, string Key)> WebAsync()
    {
        var (key, hash) = WebServer.CreateApiKey();
        var settings = new AppSettings
        {
            WebEnabled = true, WebPort = FreePort(), WebPasswordHash = Passwords.Hash("correct horse"), WebApiKeyHash = hash, WebMaxFailures = 3, SavePath = Path.Combine(root, "files"),
            MailPassword = "hunter2", RunOnFinished = "secret-command.exe",
        };
        JsonStore.Save(Path.Combine(root, "settings.json"), settings);
        var host = new AppHost(root);
        await host.StartAsync();
        Assert.Null(host.WebError);
        return (host, new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = new Uri(host.WebAddress!) }, key);
    }

    static FormUrlEncodedContent Form(params (string, string)[] values) => new(values.Select(v => KeyValuePair.Create(v.Item1, v.Item2)));

    [Fact]
    public async Task Web_api_controls_torrents_and_sends_only_changes()
    {
        var (host, http, _) = await WebAsync();
        await using (host)
        using (http)
        {
            Assert.Contains("<title>WinTorrent</title>", await http.GetStringAsync("/"));
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v2/torrents/info")).StatusCode);
            Assert.Equal("Ok.", await (await http.PostAsync("/api/v2/auth/login", Form(("username", "admin"), ("password", "correct horse")))).Content.ReadAsStringAsync());

            var full = JsonNode.Parse(await http.GetStringAsync("/api/v2/sync/maindata?rid=0"))!;
            Assert.True((bool)full["full_update"]!);
            Assert.Equal("Ok.", await (await http.PostAsync("/api/v2/torrents/add", Form(("urls", Magnet), ("stopped", "true"), ("tags", "x,y")))).Content.ReadAsStringAsync());
            var delta = JsonNode.Parse(await http.GetStringAsync("/api/v2/sync/maindata?rid=" + full["rid"]))!;
            Assert.Null(delta["full_update"]);
            var id = new string('a', 40);
            Assert.Equal("Sample", (string)delta["torrents"]![id]!["name"]!);

            var info = JsonNode.Parse(await http.GetStringAsync("/api/v2/torrents/info?filter=stopped&tag=x"))!.AsArray();
            Assert.Equal((id, "stoppedDL"), ((string)info[0]!["hash"]!, (string)info[0]!["state"]!));
            await http.PostAsync("/api/v2/torrents/createCategory", Form(("category", "tv"), ("savePath", "")));
            Assert.True((await http.PostAsync("/api/v2/torrents/setCategory", Form(("hashes", "all"), ("category", "tv")))).IsSuccessStatusCode);
            Assert.Equal("tv", host.Session.Find(id)!.Category);

            var preferences = await http.GetStringAsync("/api/v2/app/preferences");
            Assert.DoesNotContain("hunter2", preferences);
            Assert.DoesNotContain("secret-command", preferences);
            Assert.True((await http.PostAsync("/api/v2/app/setPreferences", Form(("json", """{"dl_limit":10240,"autorun_program":"calc.exe","web_ui_password":"x"}""")))).IsSuccessStatusCode);
            Assert.Equal((10, "secret-command.exe"), (host.Settings.DownloadLimit, host.Settings.RunOnFinished));
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("/api/v2/app/setPreferences", Form(("json", """{"save_path":"\\\\evil\\share"}""")))).StatusCode);

            await http.PostAsync("/api/v2/torrents/delete", Form(("hashes", id), ("deleteFiles", "false")));
            var gone = JsonNode.Parse(await http.GetStringAsync("/api/v2/sync/maindata?rid=" + delta["rid"]))!;
            Assert.Equal(id, (string)gone["torrents_removed"]![0]!);
        }
    }

    [Fact]
    public async Task Web_access_is_guarded()
    {
        var (host, http, key) = await WebAsync();
        await using (host)
        using (http)
        {
            async Task<HttpStatusCode> Send(HttpMethod method, string path, Action<HttpRequestMessage> change)
            {
                using var bare = new HttpClient(new HttpClientHandler { UseCookies = false });
                var request = new HttpRequestMessage(method, host.WebAddress + path);
                change(request);
                return (await bare.SendAsync(request)).StatusCode;
            }
            void Key(HttpRequestMessage r) => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Get, "/api/v2/app/version", Key));
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(HttpMethod.Get, "/api/v2/app/version", r => { Key(r); r.Headers.Host = "evil.example"; }));
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(HttpMethod.Post, "/api/v2/torrents/stop", r => { Key(r); r.Headers.Add("Origin", "http://evil.example"); }));
            Assert.Equal(HttpStatusCode.MethodNotAllowed, await Send(HttpMethod.Get, "/api/v2/torrents/delete?hashes=all", Key));
            for (var i = 0; i < 3; i++)
                Assert.Equal("Fails.", await (await http.PostAsync("/api/v2/auth/login", Form(("username", "admin"), ("password", "wrong")))).Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync("/api/v2/auth/login", Form(("username", "admin"), ("password", "correct horse")))).StatusCode);
        }
    }

    [Fact]
    public async Task Vpn_only_blocks_everything_until_signed_in()
    {
        await using var host = new AppHost(root);
        await host.StartAsync();
        Assert.Equal(NetworkMode.VpnOnly, host.Settings.Network);
        Assert.False(host.Session.Network.IsReady);
        await Assert.ThrowsAsync<NetworkBlockedException>(() => host.Session.Network.ConnectTcpAsync(new IPEndPoint(IPAddress.Loopback, 80), default));
        var next = host.Settings.Clone();
        next.Proxy = ProxyKind.Socks5; // a proxy must not become a way around the tunnel
        (next.ProxyHost, next.ProxyPort) = ("127.0.0.1", 9);
        await host.ApplySettingsAsync(next);
        await Assert.ThrowsAsync<NetworkBlockedException>(() => host.Session.Network.ConnectTcpAsync(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 80), default));
    }
}
