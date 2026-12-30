using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Peerwave.Core;
using Peerwave.Core.Engine;
using Peerwave.Core.Services;
using Peerwave.Core.Session;
using Peerwave.Network;
using Xunit;

namespace Peerwave.Tests;

/// <summary>Services tested against small real servers on this computer.</summary>
public sealed class ServiceTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("peerwave-service-").FullName;
    static readonly DirectNetwork Direct = new(IPAddress.Loopback);

    readonly List<TcpListener> listeners = [];
    readonly List<TcpClient> clients = [];

    /// <summary>Closes every socket: the session tests check all that this process has open.</summary>
    public void Dispose()
    {
        listeners.ForEach(l => l.Stop());
        lock (clients)
            clients.ForEach(c => c.Dispose());
        Directory.Delete(root, true);
    }

    int Serve(Func<Stream, Task> handle)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        listeners.Add(listener);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    return;
                }
                lock (clients)
                    clients.Add(client);
                _ = Task.Run(async () =>
                {
                    using (client)
                        try { await handle(client.GetStream()); } catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException) { }
                });
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    static Task Echo(Stream s) => s.CopyToAsync(s);

    static async Task<string> LineAsync(Stream s)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            await s.ReadExactlyAsync(one);
            if (one[0] == '\n')
                return line.ToString().TrimEnd('\r');
            line.Append((char)one[0]);
        }
    }

    static async Task Relay(Stream client, IPAddress address, int port)
    {
        using var target = new TcpClient();
        await target.ConnectAsync(address, port);
        await Task.WhenAny(client.CopyToAsync(target.GetStream()), target.GetStream().CopyToAsync(client));
    }

    // ---- Proxy ------------------------------------------------------------------------------------------------

    static async Task Socks(Stream s)
    {
        var head = new byte[2];
        await s.ReadExactlyAsync(head);
        await s.ReadExactlyAsync(new byte[head[1]]);
        await s.WriteAsync(new byte[] { 5, 2 });
        await s.ReadExactlyAsync(head);
        var user = new byte[head[1] + 1];
        await s.ReadExactlyAsync(user);
        var password = new byte[user[^1]];
        await s.ReadExactlyAsync(password);
        var good = Encoding.UTF8.GetString(user[..^1]) == "me" && Encoding.UTF8.GetString(password) == "pass";
        await s.WriteAsync(new byte[] { 1, (byte)(good ? 0 : 1) });
        if (!good)
            return;
        var request = new byte[10];
        await s.ReadExactlyAsync(request);
        await s.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        await Relay(s, new IPAddress(request[4..8]), request[8] << 8 | request[9]);
    }

    static async Task Connect(Stream s)
    {
        var target = (await LineAsync(s)).Split(' ')[1];
        var good = false;
        while (await LineAsync(s) is { Length: > 0 } header)
            good |= header == "Proxy-Authorization: Basic " + Convert.ToBase64String("me:pass"u8);
        await s.WriteAsync(Encoding.ASCII.GetBytes(good ? "HTTP/1.1 200 OK\r\n\r\n" : "HTTP/1.1 407 No\r\n\r\n"));
        if (good)
            await Relay(s, IPAddress.Parse(target.Split(':')[0]), int.Parse(target.Split(':')[1]));
    }

    [Theory(Timeout = 20_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Proxies_carry_traffic_and_check_the_password(bool socks)
    {
        var echo = Serve(Echo);
        var port = Serve(socks ? Socks : Connect);
        var network = new ProxyNetwork(Direct, new ProxyServer(socks, "127.0.0.1", port, "me", "pass"));
        await using var stream = await network.ConnectTcpAsync(new IPEndPoint(IPAddress.Loopback, echo), default);
        var data = RandomNumberGenerator.GetBytes(200_000);
        var write = stream.WriteAsync(data).AsTask();
        var reply = new byte[data.Length];
        await stream.ReadExactlyAsync(reply);
        await write;
        Assert.Equal(data, reply);
        var wrong = new ProxyNetwork(Direct, new ProxyServer(socks, "127.0.0.1", port, "me", "nope"));
        await Assert.ThrowsAsync<IOException>(() => wrong.ConnectTcpAsync(new IPEndPoint(IPAddress.Loopback, echo), default));
        Assert.Throws<NetworkBlockedException>(() => network.BindUdp(new IPEndPoint(IPAddress.Any, 0)));
    }

    // ---- Mail -------------------------------------------------------------------------------------------------

    [Fact(Timeout = 20_000)]
    public async Task Mail_is_delivered_and_a_password_never_travels_unprotected()
    {
        var seen = new List<string>();
        using var key = RSA.Create(2048);
        using var signed = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(signed.Export(X509ContentType.Pfx), null);
        var port = Serve(async s =>
        {
            Task Say(string text) => s.WriteAsync(Encoding.ASCII.GetBytes(text + "\r\n")).AsTask();
            await Say("220 hello");
            var body = false;
            while (true)
            {
                var line = await LineAsync(s);
                lock (seen) seen.Add(line);
                if (body) { if (line == ".") { body = false; await Say("250 ok"); } }
                else if (line.StartsWith("EHLO")) await Say("250-hi\r\n250 STARTTLS");
                else if (line == "DATA") { body = true; await Say("354 go"); }
                else if (line == "STARTTLS")
                {
                    await Say("220 go");
                    var tls = new SslStream(s);
                    await tls.AuthenticateAsServerAsync(certificate);
                    s = tls;
                }
                else await Say("250 ok");
            }
        });
        var settings = new AppSettings { MailServer = "127.0.0.1", MailPort = port, MailTls = false, MailFrom = "a@example.org", MailTo = "b@example.org" };
        await using var session = new TorrentSession(root, settings, Direct);
        await using var automation = new Automation(session);
        await automation.SendTestMailAsync("Größe", "Fertig ✓");
        lock (seen)
        {
            Assert.Contains("MAIL FROM:<a@example.org>", seen);
            Assert.Contains("RCPT TO:<b@example.org>", seen);
            Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("Fertig ✓")), seen);
            seen.Clear();
        }
        (settings.MailUser, settings.MailPassword) = ("me", "secret");
        await Assert.ThrowsAsync<IOException>(() => automation.SendTestMailAsync());
        settings.MailTls = true; // the server's certificate is not one Windows trusts
        await Assert.ThrowsAsync<System.Security.Authentication.AuthenticationException>(() => automation.SendTestMailAsync());
        lock (seen)
            Assert.DoesNotContain(seen, l => l.StartsWith("AUTH"));
    }

    // ---- Watched folders --------------------------------------------------------------------------------------

    [Fact(Timeout = 30_000)]
    public async Task Watched_folders_add_everything_and_keep_what_they_cannot_read()
    {
        var watched = Directory.CreateDirectory(Path.Combine(root, "watch")).FullName;
        await using var session = new TorrentSession(Path.Combine(root, "data"), new AppSettings { SavePath = root }, new BlockedNetwork("test"));
        await session.StartAsync();
        await using var automation = new Automation(session);
        static string Link(char c) => $"magnet:?xt=urn:btih:{new string(c, 40)}&dn={c}";
        await session.AddMagnetAsync(Link('a'));
        File.WriteAllLines(Path.Combine(watched, "links.magnet"), [Link('a'), "", Link('b')]);
        File.WriteAllText(Path.Combine(watched, "empty.magnet"), "nothing here");
        File.WriteAllText(Path.Combine(watched, "broken.torrent"), "not a torrent");
        File.WriteAllText(Path.Combine(watched, "note.txt"), "leave me");
        var folder = new WatchFolder { Path = watched };
        for (var i = 0; i < 3; i++)
            await automation.ScanAsync(folder);
        Assert.Equal(["a", "b"], session.Torrents.Select(t => t.Name).Order());
        Assert.Equal(["broken.torrent", "empty.magnet", "note.txt"], Directory.GetFiles(watched).Select(f => Path.GetFileName(f)!).Order());
    }

    // ---- Block lists and schedule -----------------------------------------------------------------------------

    static byte[] Binary(byte version)
    {
        byte[] mark = [0xFF, 0xFF, 0xFF, 0xFF, .. "P2B"u8, version], range = [10, 1, 0, 0, 10, 1, 0, 255];
        return version < 3 ? [.. mark, .. "bad\0"u8, .. range, .. "x\0"u8, 10, 2, 0, 5, 10, 2, 0, 5]
            : [.. mark, 0, 0, 0, 1, .. "bad\0"u8, 0, 0, 0, 2, 0, 0, 0, 0, .. range, 0, 0, 0, 0, 10, 2, 0, 5, 10, 2, 0, 5];
    }

    [Theory]
    [InlineData("dat")]
    [InlineData("p2p")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    public void Block_lists_are_read(string kind)
    {
        var path = Path.Combine(root, "list");
        File.WriteAllBytes(path, kind switch
        {
            "dat" => "# x\n010.001.000.000 - 010.001.000.255 , 000 , bad\n010.002.000.005 - 010.002.000.005 , 100 , x\n010.003.000.000 - 010.003.000.255 , 200 , allowed\n"u8.ToArray(),
            "p2p" => "Bad: people:10.1.0.0-10.1.0.255\nx:10.2.0.5-10.2.0.5\n"u8.ToArray(),
            _ => Binary(byte.Parse(kind)),
        });
        var filter = new IpFilter();
        filter.LoadFile(path);
        Assert.Equal(2, filter.RangeCount);
        foreach (var (address, blocked) in ((string, bool)[])[("10.1.0.0", true), ("10.1.0.255", true), ("::ffff:10.1.0.9", true), ("10.1.1.0", false), ("10.2.0.5", true), ("10.2.0.6", false), ("10.3.0.1", false)])
            Assert.Equal(blocked, filter.IsBlocked(IPAddress.Parse(address)));
        if (kind.Length == 1)
        {
            File.WriteAllBytes(path, Binary(byte.Parse(kind))[..^3]);
            Assert.Throws<FormatException>(() => filter.LoadFile(path));
            Assert.Equal(2, filter.RangeCount); // a damaged update leaves the old list in force
        }
    }

    [Theory]
    [InlineData("2026-12-25 23:00", ScheduleDays.Weekdays, true)]  // Friday evening
    [InlineData("2026-12-26 02:00", ScheduleDays.Weekdays, true)]  // still Friday's night
    [InlineData("2026-12-26 23:00", ScheduleDays.Weekdays, false)]
    [InlineData("2026-12-28 02:00", ScheduleDays.Weekends, true)]  // Sunday's night
    [InlineData("2026-12-25 12:00", ScheduleDays.Every, false)]
    [InlineData("2026-12-25 22:00", ScheduleDays.Every, true)]
    [InlineData("2026-12-26 06:00", ScheduleDays.Every, false)]
    public void Schedule_handles_nights(string now, ScheduleDays days, bool expected)
        => Assert.Equal(expected, TorrentSession.InSchedule(new AppSettings { ScheduleFrom = new(22, 0), ScheduleTo = new(6, 0), ScheduleDays = days }, DateTime.Parse(now, System.Globalization.CultureInfo.InvariantCulture)));

    // ---- Countries --------------------------------------------------------------------------------------------

    /// <summary>A tree in which only 10.0.0.0/8 has a record, reached through a pointer as in real files.</summary>
    static byte[] SmallDatabase()
    {
        var file = new List<byte>();
        void Node(int left, int right) => file.AddRange([(byte)(left >> 16), (byte)(left >> 8), (byte)left, (byte)(right >> 16), (byte)(right >> 8), (byte)right]);
        const int nodes = 8;
        for (var i = 0; i < 8; i++)
        {
            var next = i < 7 ? i + 1 : nodes + 16 + 27;
            if ((10 >> (7 - i) & 1) == 0)
                Node(next, nodes);
            else
                Node(nodes, next);
        }
        file.AddRange(new byte[16]);
        static byte[] Text(string s) => [(byte)(0x40 | s.Length), .. Encoding.ASCII.GetBytes(s)];
        file.AddRange([0xE1, .. Text("country"), 0xE1, .. Text("iso_code"), .. Text("SE"), 0, 0, 0, 0, 0]);
        Assert.Equal(nodes * 6 + 16 + 27, file.Count);
        file.AddRange([0x20, 0]); // a pointer to the start of the data
        file.AddRange([0xAB, 0xCD, 0xEF, .. "MaxMind.com"u8, 0xE4, .. Text("node_count"), 0xC1, nodes, .. Text("record_size"), 0xA1, 24, .. Text("ip_version"), 0xA1, 4, .. Text("build_epoch"), 4, 2, 0x65, 0, 0, 0]);
        return [.. file];
    }

    [Fact]
    public void Countries_are_looked_up()
    {
        var countries = new CountryDatabase(SmallDatabase());
        Assert.Equal(["SE", "SE", "", ""], ((string[])["10.0.0.1", "::ffff:10.255.1.1", "11.0.0.1", "2001:db8::1"]).Select(a => countries.Find(IPAddress.Parse(a))));
        Assert.Throws<FormatException>(() => new CountryDatabase([1, 2, 3]));
        var row = new PeerRow("", 0, "", "", "", 0, 0, 0, 0, 0, "SE", "");
        Assert.Equal(("Sweden", "", "Q?"), (row.CountryName, (row with { Country = "" }).CountryName, (row with { Country = "Q?" }).CountryName));
    }

    [Fact(Timeout = 120_000)]
    public async Task The_published_country_list_is_fetched_and_read()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("PEERWAVE_ONLINE_TESTS") == "1", "Downloads 4 MB from db-ip.com; set PEERWAVE_ONLINE_TESTS=1.");
        await using var session = new TorrentSession(root, new AppSettings { SavePath = root }, new DirectNetwork()); // never started, so it opens no port
        await using var upkeep = new Upkeep(session, root);
        upkeep.Start();
        while (session.CountryOf(IPAddress.Parse("193.0.6.139")).Length == 0)
            await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(["NL", "NL", ""], ((string[])["193.0.6.139", "2001:67c:2e8::1", "127.0.0.1"]).Select(a => session.CountryOf(IPAddress.Parse(a)))); // RIPE, in Amsterdam
    }

    // ---- Update check -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("v0.6.0", "0.6.0")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("v1.2.3.4", "1.2.3")]
    [InlineData("v1.0.0-beta", null)]
    [InlineData("nightly", null)]
    [InlineData("", null)]
    public void Release_tags_are_read(string tag, string? expected) => Assert.Equal(expected, UpdateCheck.ParseVersion(tag)?.ToString());

    /// <summary>Answers every request with these header lines and counts them.</summary>
    (string Address, Func<int> Requests) ServeRelease(Func<string, string> answer)
    {
        var requests = 0;
        var port = Serve(async s =>
        {
            var path = (await LineAsync(s)).Split(' ')[1];
            while (await LineAsync(s) is { Length: > 0 })
            {
            }
            Interlocked.Increment(ref requests);
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {answer(path)}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        });
        return ($"http://127.0.0.1:{port}/a/releases/latest", () => Volatile.Read(ref requests));
    }

    static string To(string target) => $"302 Found\r\nLocation: {target}";

    [Theory(Timeout = 20_000)]
    [InlineData("0.6.0.0", "v0.6.0", false)]
    [InlineData("0.6.0.0", "v0.6.1", true)]
    [InlineData("0.9.0.0", "v0.10.0", true)]
    [InlineData("0.10.0.0", "v0.9.9", false)]
    [InlineData("1.0.0.0", "v0.99.0", false)]
    public async Task Only_a_newer_release_is_reported(string current, string tag, bool newer)
    {
        // The first redirect is what a renamed repository gives.
        var (address, _) = ServeRelease(path => To(path == "/a/releases/latest" ? "/b/releases/latest" : "/b/releases/tag/" + tag));
        await using var session = new TorrentSession(root, new AppSettings { SavePath = root }, Direct);
        var updates = new UpdateCheck(session, address, Version.Parse(current));
        var found = await updates.CheckAsync();
        Assert.Equal(newer ? new NewRelease(Version.Parse(tag[1..]), address.Replace("/a/releases/latest", "/b/releases/tag/" + tag)) : null, found);
        Assert.Equal(found, updates.Available);
    }

    [Theory(Timeout = 20_000)]
    [InlineData("500 Broken")]
    [InlineData("429 Too Many Requests")]
    [InlineData("200 OK")]
    [InlineData("302 Found\r\nLocation: /a/releases")]
    [InlineData("302 Found\r\nLocation: /a/releases/tag/nightly")]
    [InlineData("302 Found\r\nLocation: http://example.invalid/a/releases/tag/v9.0.0")]
    public async Task A_failed_update_check_keeps_what_was_known(string failure)
    {
        var answer = To("/a/releases/tag/v2.0.0");
        var (address, _) = ServeRelease(_ => answer);
        await using var session = new TorrentSession(root, new AppSettings { SavePath = root }, Direct);
        var updates = new UpdateCheck(session, address, new Version(1, 0, 0));
        await updates.CheckAsync();
        answer = failure;
        Assert.True(await Record.ExceptionAsync(() => updates.CheckAsync()) is HttpRequestException or FormatException);
        Assert.Equal(new Version(2, 0, 0), updates.Available?.Version);
    }

    [Fact(Timeout = 20_000)]
    public async Task Update_checks_never_leave_without_the_tunnel()
    {
        var (address, requests) = ServeRelease(_ => To("/a/releases/tag/v2.0.0"));
        await using var session = new TorrentSession(root, new AppSettings { SavePath = root, ShowCountries = false }, new BlockedNetwork("No tunnel."));
        var updates = new UpdateCheck(session, address, new Version(1, 0, 0));
        await Assert.ThrowsAsync<NetworkBlockedException>(() => updates.CheckAsync());
        await using (var upkeep = new Upkeep(session, root, updates))
        {
            upkeep.Start();
            await Task.Delay(500, TestContext.Current.CancellationToken);
        }
        Assert.Equal((0, null), (requests(), updates.Available));
    }

    [Theory(Timeout = 20_000)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Updates_are_looked_for_in_the_background_unless_switched_off(bool on, bool broken)
    {
        var (address, requests) = ServeRelease(_ => broken ? "500 Broken" : To("/a/releases/tag/v2.0.0"));
        await using var session = new TorrentSession(root, new AppSettings { SavePath = root, ShowCountries = false, CheckForUpdates = on }, Direct);
        var updates = new UpdateCheck(session, address, new Version(1, 0, 0));
        await using (var upkeep = new Upkeep(session, root, updates))
        {
            upkeep.Start();
            while (on && (broken ? requests() == 0 : updates.Available is null))
                await Task.Delay(20, TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
        }
        Assert.Equal((on ? 1 : 0, on && !broken), (requests(), updates.Available is not null));
    }

    // ---- Cookies and categories -------------------------------------------------------------------------------

    [Fact(Timeout = 20_000)]
    public async Task Cookies_go_only_to_their_own_site()
    {
        var cookies = TorrentSession.ReadCookies("example.org uid=5; x\nother.net a=b=c\nbroken");
        string Sent(string address) => cookies.GetCookieHeader(new Uri(address));
        Assert.Equal("a=b=c", Sent("http://other.net/x"));
        Assert.Equal("a=b=c", Sent("https://www.other.net/x"));
        Assert.Equal("", Sent("http://notother.net/"));
        var headers = new List<string>();
        var port = Serve(async s =>
        {
            while (await LineAsync(s) is { Length: > 0 } line)
                lock (headers) headers.Add(line);
            await s.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
        });
        await using var session = new TorrentSession(root, new AppSettings { Cookies = "127.0.0.1 login=yes" }, Direct);
        Assert.Equal("ok"u8.ToArray(), await session.FetchAsync($"http://127.0.0.1:{port}/"));
        Assert.Contains("Cookie: login=yes", headers);
        Assert.DoesNotContain("login=yes", System.Text.Json.JsonSerializer.Serialize(session.Settings, JsonStore.Options));
    }

    [Fact]
    public async Task Subcategories_live_inside_their_parent()
    {
        await using var session = new TorrentSession(Path.Combine(root, "data"), new AppSettings { SavePath = root }, Direct);
        session.SetCategory("films", new CategoryInfo { SavePath = "movies" });
        Assert.Equal(Path.Combine(root, "movies", "old"), session.CategoryFolder("films/old"));
        Assert.Equal(root, session.CategoryFolder("music/live"));
        session.Settings.AutomaticManagement = true;
        Assert.Equal(Path.Combine(root, "music", "live"), session.CategoryFolder("music/live"));
        Assert.Equal(Path.Combine(root, "music", "_"), session.CategoryFolder("music/:"));
    }

    // ---- Tracker and finishing --------------------------------------------------------------------------------

    [Fact(Timeout = 90_000)]
    public async Task Built_in_tracker_brings_peers_together_and_finished_files_are_treated_as_asked()
    {
        using var tracker = new EmbeddedTracker(Direct, 0);
        var announce = $"http://127.0.0.1:{tracker.Port}/announce";
        async Task<byte[]> Make(string folder)
            => (await new MonoTorrent.TorrentCreator(MonoTorrent.TorrentType.V1Only) { Announce = announce }.CreateAsync(new MonoTorrent.TorrentFileSource(folder))).Encode();
        AppSettings Options(string name) => new() { SavePath = Directory.CreateDirectory(Path.Combine(root, name)).FullName, ListenPort = FreePort(), Dht = false, LocalDiscovery = false, PortForwarding = false, UseRecycleBin = false };
        var seedOptions = Options("seed");
        var inner = Directory.CreateDirectory(Path.Combine(root, "inner")).FullName;
        File.WriteAllText(Path.Combine(inner, "hello.txt"), "hello");
        var outer = Directory.CreateDirectory(Path.Combine(seedOptions.SavePath, "outer")).FullName;
        File.WriteAllBytes(Path.Combine(outer, "inner.torrent"), await Make(inner));
        File.WriteAllBytes(Path.Combine(outer, "data.bin"), RandomNumberGenerator.GetBytes(3_000_000));
        var torrent = await Make(outer);

        await using var seed = new TorrentSession(Path.Combine(root, "d1"), seedOptions, Direct);
        var options = Options("leech");
        (options.AddNestedTorrents, options.RecheckOnFinish) = (true, true);
        await using var leech = new TorrentSession(Path.Combine(root, "d2"), options, Direct) { CountryOf = _ => "SE" };
        await seed.StartAsync();
        await leech.StartAsync();
        var id = (await seed.AddFileAsync(torrent)).Id;
        while (seed.Find(id) is not { IsComplete: true, IsRunning: true } || seed.GetTrackers(id)[0].Seeds < 0)
        {
            await Task.Delay(500, TestContext.Current.CancellationToken);
        }
        await leech.AddFileAsync(torrent);
        while (leech.Find(id)!.CompletedOn is null || leech.Torrents.Count < 2)
        {
            foreach (var peer in await leech.GetPeersAsync(id))
                Assert.Equal("SE", peer.Country);
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        var got = Path.Combine(options.SavePath, "outer", "data.bin");
        Assert.Equal(File.ReadAllBytes(Path.Combine(outer, "data.bin")), File.ReadAllBytes(got));
        Assert.Contains("ZoneId=3", File.ReadAllText(got + ":Zone.Identifier"));
        Assert.Contains(leech.Torrents, t => t.Name == "inner");
        await leech.RemoveAsync(id, deleteContent: true);
        Assert.False(Directory.Exists(Path.Combine(options.SavePath, "outer")));
    }

    static int FreePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    // ---- Web interface access ---------------------------------------------------------------------------------

    [Fact(Timeout = 30_000)]
    public async Task Forwarded_addresses_count_only_from_trusted_proxies()
    {
        var folder = Path.Combine(root, "ui");
        Directory.CreateDirectory(Path.Combine(folder, "public"));
        Directory.CreateDirectory(Path.Combine(folder, "private"));
        File.WriteAllText(Path.Combine(folder, "public", "index.html"), "login");
        File.WriteAllText(Path.Combine(folder, "private", "index.html"), "inside");
        File.WriteAllText(Path.Combine(folder, "secret.txt"), "secret");
        var settings = new AppSettings
        {
            WebEnabled = true, WebPort = FreePort(), WebPasswordHash = Passwords.Hash("long enough"), WebBypassLocalhost = true, WebTrustedNetworks = ["10.1.0.0/16"], WebHeaders = ["X-Test: yes", "bad header: x"], WebFolder = folder,
            ShowCountries = false, SavePath = root,
        };
        JsonStore.Save(Path.Combine(root, "settings.json"), settings);
        await using var host = new AppHost(root);
        await host.StartAsync();
        Assert.Null(host.WebError);
        using var http = new HttpClient();
        async Task<(HttpStatusCode Code, string Body)> Get(string path, string? forwarded)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, host.WebAddress + path);
            if (forwarded is not null)
                request.Headers.Add("X-Forwarded-For", forwarded);
            using var response = await http.SendAsync(request);
            Assert.Equal("yes", response.Headers.GetValues("X-Test").Single());
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        const string Version = "/api/v2/app/version";
        Assert.Equal(HttpStatusCode.OK, (await Get(Version, null)).Code);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(Version, "127.0.0.1")).Code); // an unknown proxy on this computer
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(Version, "10.1.2.3")).Code);
        host.Settings.WebTrustedProxies = ["127.0.0.1"];
        Assert.Equal(HttpStatusCode.OK, (await Get(Version, "10.1.2.3")).Code);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(Version, "10.1.2.3, 203.0.113.9")).Code); // the first entry was made up by the visitor
        Assert.Equal("inside", (await Get("/", "10.1.2.3")).Body);
        Assert.Equal("login", (await Get("/", "203.0.113.9")).Body);
        foreach (var path in (string[])["/..%2fsecret.txt", "/%2e%2e/secret.txt", "/..%5csecret.txt", "/index.html::$DATA", "/C:/Windows/win.ini"])
            Assert.Equal(HttpStatusCode.NotFound, (await Get(path, "203.0.113.9")).Code);
    }

    // ---- Search plugins ---------------------------------------------------------------------------------------

    [Fact(Timeout = 60_000)]
    public async Task A_python_plugin_searches_through_the_torrent_network()
    {
        var visits = 0;
        var port = Serve(async s =>
        {
            Interlocked.Increment(ref visits);
            while (await LineAsync(s) is { Length: > 0 }) { }
            await s.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 12\r\nConnection: close\r\n\r\nfound-it-too"u8.ToArray());
        });
        var plugin = Path.Combine(root, "sample.py");
        File.WriteAllText(plugin, $$"""
            # VERSION: 1.2
            from helpers import retrieve_url
            from novaprinter import prettyPrinter

            class sample(object):
                url = 'http://127.0.0.1:{{port}}'
                name = 'Sample'
                supported_categories = {'all': '0'}

                def search(self, what, cat='all'):
                    text = retrieve_url(self.url + '/?q=' + what)
                    prettyPrinter({'link': 'magnet:?xt=urn:btih:' + 'a' * 40, 'name': what + ' ' + text, 'size': '1 KB', 'seeds': 3, 'leech': 1, 'engine_url': self.url, 'desc_link': ''})
            """);
        await using var session = new TorrentSession(Path.Combine(root, "data"), new AppSettings { SavePath = root }, Direct);
        var search = new Peerwave.Core.Search.SearchService(session, Path.Combine(root, "data"));
        Assert.SkipWhen(search.FindPython() is null, "Python is not installed.");
        TestContext.Current.TestOutputHelper!.WriteLine(search.FindPython()!);
        var installed = await search.InstallPluginAsync(plugin);
        Assert.Equal(("Sample", "1.2", (string?)null), (installed.Name, installed.Version, installed.Problem));
        var problems = new List<string>();
        var results = new List<Peerwave.Core.Search.SearchResult>();
        await foreach (var r in search.SearchAsync("linux", "all", null, problems.Add, TestContext.Current.CancellationToken))
            results.Add(r);
        Assert.Empty(problems);
        Assert.Equal(("linux found-it-too", 1024L, 3, "Sample"), (results.Single().Name, results[0].Size, results[0].Seeds, results[0].Source));

        await using var blocked = new TorrentSession(Path.Combine(root, "data2"), new AppSettings { SavePath = root }, new BlockedNetwork("off"));
        var stopped = new Peerwave.Core.Search.SearchService(blocked, Path.Combine(root, "data"));
        await stopped.LoadPluginsAsync();
        visits = 0;
        await foreach (var r in stopped.SearchAsync("linux", "all", null, problems.Add, TestContext.Current.CancellationToken))
            Assert.Equal("linux", r.Name.Trim()); // the helper returns nothing for a failed page, and this plugin prints anyway
        Assert.Equal(0, visits);
    }
}
