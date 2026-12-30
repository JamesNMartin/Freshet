using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using MonoTorrent;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.Dht;
using MonoTorrent.Trackers;
using Peerwave.Core;
using Peerwave.Core.Search;
using Peerwave.Core.Services;
using Peerwave.Core.Session;
using Peerwave.Core.Web;
using Peerwave.Network;
using Xunit;

namespace Peerwave.Tests;

/// <summary>What strangers, remote users and torrents must not be able to do.</summary>
public sealed class HardeningTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("peerwave-hardening-").FullName;

    public void Dispose() => Directory.Delete(root, true);

    static CancellationToken Token => TestContext.Current.CancellationToken;

    static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // ---- Memory -----------------------------------------------------------------------------------------------

    [Fact(Timeout = 60_000)]
    public async Task A_tracker_cannot_send_an_endless_or_inflated_response()
    {
        static byte[] Zip(byte[] plain)
        {
            using var packed = new MemoryStream();
            using (var zip = new GZipStream(packed, CompressionLevel.Fastest))
                zip.Write(plain);
            return packed.ToArray();
        }
        var good = Zip("d8:completei3e8:intervali1800e5:peers6:\u0001\u0002\u0003\u0004\u0005\u0006e"u8.ToArray());
        var inflated = new byte[64 << 20];
        "d5:peers67000000:"u8.CopyTo(inflated);
        var bomb = Zip(inflated);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var request = Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer));
                var body = request.StartsWith("GET /good", StringComparison.Ordinal) ? good : bomb;
                try
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                    await stream.WriteAsync(body);
                }
                catch (IOException)
                {
                    // the client gave up, as it should
                }
            }
        }, Token);

        async Task<AnnounceResponse> Announce(string path)
        {
            var tracker = new HttpTrackerConnection(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{path}"), family => new DirectNetwork(IPAddress.Loopback).CreateHttpClient(family), AddressFamily.InterNetwork);
            return await tracker.AnnounceAsync(new AnnounceRequest(0, 0, 1, TorrentEvent.None, InfoHashes.FromV1(new InfoHash(new byte[20])), false, new byte[20], _ => (null, 6881), false), Token);
        }
        var fine = await Announce("/good/announce");
        Assert.Equal((TrackerState.Ok, 1), (fine.State, fine.Peers.Values.Single().Count));
        Assert.Equal(TrackerState.InvalidResponse, (await Announce("/bomb/announce")).State);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(20_000, true)]
    [InlineData(int.MaxValue, false)]
    [InlineData((32 << 20) + 1, false)]
    public async Task The_size_a_peer_claims_for_a_magnet_is_checked(int size, bool accepted)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new AppSettings { SavePath = root, ListenPort = FreePort(), LocalDiscovery = false, PortForwarding = false, Dht = false, Encryption = EncryptionMode.Disable, Transport = TransportMode.TcpOnly };
        await using var session = new TorrentSession(Path.Combine(root, "data"), settings, new DirectNetwork(IPAddress.Loopback));
        await session.StartAsync();
        var hash = new string('a', 40);
        var id = (await session.AddMagnetAsync("magnet:?xt=urn:btih:" + hash)).Id;
        await session.AddPeersAsync(id, [listener.LocalEndpoint.ToString()!]);

        using var client = await listener.AcceptTcpClientAsync(Token);
        var stream = client.GetStream();
        var greeting = new byte[68];
        await stream.ReadExactlyAsync(greeting, Token);
        "-XX0001-abcdefghijkl"u8.CopyTo(greeting.AsSpan(48));
        await stream.WriteAsync(greeting, Token); // the same torrent and abilities, but another peer
        byte[] hello = [20, 0, .. Encoding.ASCII.GetBytes($"d1:md11:ut_metadatai3ee13:metadata_sizei{size}ee")];
        await stream.WriteAsync((byte[])[0, 0, 0, (byte)hello.Length, .. hello], Token);

        async Task<bool> AsksForDetails()
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(Token);
            patience.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                while (true)
                {
                    var head = new byte[4];
                    await stream.ReadExactlyAsync(head, patience.Token);
                    var message = new byte[System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head)];
                    await stream.ReadExactlyAsync(message, patience.Token);
                    if (message is [20, 3, ..])
                        return true;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                return false;
            }
        }
        Assert.Equal(accepted, await AsksForDetails());
    }

    [Fact]
    public void Announced_peers_are_limited_and_expire()
    {
        static NodeId Id(int n) => new(SHA1.HashData(BitConverter.GetBytes(n)));
        static Node Peer(int n) => new(Id(n), CompactEndPoint.FromCompact([10, (byte)(n >> 16), (byte)(n >> 8), (byte)n, 1, 1], AddressFamily.InterNetwork));
        var peers = new AnnouncedPeers();
        var start = TimeSpan.FromDays(3);
        for (var i = 0; i < 1000; i++)
        {
            peers.Add(Id(0), Peer(i), start + TimeSpan.FromSeconds(i));
            peers.Add(Id(0), Peer(999), start + TimeSpan.FromSeconds(i)); // again and again
        }
        var kept = peers.Get(Id(0), start + TimeSpan.FromSeconds(1000));
        Assert.Equal(AnnouncedPeers.MaxPeersPerTorrent, kept.Count);
        Assert.Contains(kept, n => n.Id == Id(998)); // the newest stay
        Assert.DoesNotContain(kept, n => n.Id == Id(5));

        for (var i = 0; i < 5000; i++)
            peers.Add(Id(i), Peer(i), start);
        Assert.Equal(AnnouncedPeers.MaxTorrents, peers.Count);
        Assert.Empty(peers.Get(Id(1), start + AnnouncedPeers.Lifetime));
        peers.RemoveExpired(start + AnnouncedPeers.Lifetime);
        Assert.Equal(1, peers.Count); // some peers of the first torrent came later
        peers.RemoveExpired(start + 2 * AnnouncedPeers.Lifetime);
        Assert.Equal(0, peers.Count);
    }

    // ---- Commands ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("tool.exe %N", Kept)]
    [InlineData("python.exe -u script.py %N", Kept)]
    [InlineData("bash.exe script.sh %N", Kept)]
    [InlineData("powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\\x.ps1 %N", Kept)]
    [InlineData("\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -File \"C:\\my scripts\\x.ps1\" -Name %N", Kept)]
    [InlineData("run.cmd %N", Batch)]
    [InlineData("cmd /c echo %N", Batch)]
    [InlineData("C:\\Windows\\System32\\CMD.EXE /c echo %N", Batch)]
    [InlineData("cmd /c powershell -File x.ps1 %N", Batch)] // cmd reads it first
    [InlineData("tool.exe /run cmd /c echo %N", Batch)]
    [InlineData("powershell Write-Host %N", Code)]
    [InlineData("powershell Write-Host -f %N", Code)]
    [InlineData("powershell -NoProfile Get-Item -File %N", Code)]
    [InlineData("powershell -NoProfile -Command Write-Host %N", Code)]
    [InlineData("powershell -c \"Write-Host '%N'\"", Code)]
    [InlineData("pwsh.exe -Command \"Get-Item -File %N\"", Code)]
    [InlineData("cmd /c \"powershell -Command Write-Host %N\"", Code)]
    [InlineData("bash -lc \"echo %N\"", Code)]
    [InlineData("python -c \"print('%N')\"", Code)]
    [InlineData("wsl echo %N", Code)]
    public void Torrent_names_cannot_become_commands(string template, string expected)
    {
        var torrent = new TorrentSnapshot { Id = "id", Name = Kept };
        Assert.EndsWith(expected, Automation.BuildCommand(template, torrent)[^1].TrimEnd('\'', ')'));
        Assert.Equal(Kept, Automation.Variables(torrent)["PEERWAVE_NAME"]);
    }

    const string Kept = "A.b-1 [x] & calc; $(calc) 'q’ | %PATH% `r";
    const string Batch = "A.b-1 [x] _ calc; $_calc_ 'q’ _ _PATH_ `r";
    const string Code = "A.b-1 _x_ _ calc_ __calc_ _q_ _ _PATH_ _r";

    // ---- Web interface ----------------------------------------------------------------------------------------

    async Task<(AppHost Host, HttpClient Http)> WebAsync(Action<AppSettings>? change = null)
    {
        var (key, hash) = WebServer.CreateApiKey();
        var settings = new AppSettings { WebEnabled = true, WebPort = FreePort(), WebPasswordHash = Passwords.Hash("correct horse"), WebApiKeyHash = hash, SavePath = @"C:\peerwave-test\files", ShowCountries = false };
        change?.Invoke(settings);
        JsonStore.Save(Path.Combine(root, "settings.json"), settings);
        var host = new AppHost(root);
        await host.StartAsync();
        Assert.Null(host.WebError);
        var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true }) { BaseAddress = new Uri(host.WebAddress!) };
        http.DefaultRequestHeaders.Add("X-API-Key", key);
        return (host, http);
    }

    static FormUrlEncodedContent Form(params (string, string)[] values) => new(values.Select(v => KeyValuePair.Create(v.Item1, v.Item2)));

    const string Magnet = "magnet:?xt=urn:btih:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb&dn=Sample";

    [Fact(Timeout = 60_000)]
    public async Task Remote_users_can_only_save_in_approved_folders()
    {
        var (host, http) = await WebAsync(s => s.WebSaveFolders = [@"D:\Media\"]);
        await using var _ = host;
        using var __ = http;
        async Task<HttpStatusCode> Post(string action, params (string, string)[] values) => (await http.PostAsync("/api/v2/" + action, Form(values), Token)).StatusCode;
        static string Json(string name, string value) => new JsonObject { [name] = value }.ToJsonString();

        foreach (var folder in (string[])[@"C:\Users\x\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup", @"C:\peerwave-test\files\..\other", @"C:\peerwave-test\files2", @"C:\peerwave-test", @"D:\"])
        {
            Assert.Equal(HttpStatusCode.Conflict, await Post("torrents/add", ("urls", Magnet), ("stopped", "true"), ("savepath", folder)));
            Assert.Equal(HttpStatusCode.Conflict, await Post("torrents/add", ("urls", Magnet), ("stopped", "true"), ("useDownloadPath", "true"), ("downloadPath", folder)));
            Assert.Equal(HttpStatusCode.Conflict, await Post("torrents/setLocation", ("hashes", "all"), ("location", folder)));
            Assert.Equal(HttpStatusCode.Conflict, await Post("torrents/createCategory", ("category", "bad"), ("savePath", folder)));
            Assert.Equal(HttpStatusCode.Conflict, await Post("torrents/createCategory", ("category", "bad"), ("downloadPath", folder)));
            Assert.Equal(HttpStatusCode.Conflict, await Post("app/setPreferences", ("json", Json("save_path", folder))));
            Assert.Equal(HttpStatusCode.Conflict, await Post("app/setPreferences", ("json", Json("temp_path", folder))));
            Assert.Equal(HttpStatusCode.Conflict, await Post("rss/setRule", ("ruleName", "bad"), ("ruleDef", Json("savePath", folder))));
        }
        Assert.Empty(host.Session.Torrents);
        Assert.Empty(host.Session.Categories);
        Assert.Empty(host.Rss.Rules);
        Assert.Equal((@"C:\peerwave-test\files", ""), (host.Settings.SavePath, host.Settings.IncompletePath));
        Assert.Equal(HttpStatusCode.OK, await Post("app/setPreferences", ("json", """{"web_save_folders":"C:\\","WebSaveFolders":["C:\\"]}""")));
        Assert.Equal([@"D:\Media\"], host.Settings.WebSaveFolders); // only the app itself can approve more

        host.Session.SetCategory("own", new CategoryInfo { SavePath = @"E:\Own" });
        foreach (var folder in (string[])[@"C:\peerwave-test\files", "c:/PEERWAVE-test/files/tv", @"D:\Media", @"D:\Media\a\b", @"E:\Own\x"])
            Assert.Equal(HttpStatusCode.OK, await Post("torrents/createCategory", ("category", "good"), ("savePath", folder)));
        Assert.Equal(HttpStatusCode.OK, await Post("app/setPreferences", ("json", Json("save_path", @"D:\Media\new"))));
    }

    [Fact(Timeout = 60_000)]
    public async Task Little_is_read_before_the_sign_in()
    {
        var (host, http) = await WebAsync();
        await using var _ = host;
        using var __ = http;
        using var stranger = new HttpClient { BaseAddress = http.BaseAddress };
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await stranger.PostAsync("/api/v2/auth/login", Form(("username", "admin"), ("password", new string('x', 100_000))), Token)).StatusCode);
        Assert.Equal("Ok.", await (await stranger.PostAsync("/api/v2/auth/login", Form(("username", "admin"), ("password", "correct horse")), Token)).Content.ReadAsStringAsync(Token));

        // Refused from its headers alone: the promised content is never sent.
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, host.Settings.WebPort, Token);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"POST /api/v2/torrents/add HTTP/1.1\r\nHost: localhost:{host.Settings.WebPort}\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: 60000000\r\n\r\n"), Token);
        using var reader = new StreamReader(client.GetStream());
        Assert.Contains("403", await reader.ReadLineAsync(Token));
    }

    [Fact]
    public void Lockouts_count_a_whole_ipv6_connection()
    {
        static IPAddress Block(string address) => WebServer.BlockOf(IPAddress.Parse(address));
        Assert.Equal(Block("2001:db8:1:2::1"), Block("2001:db8:1:2:ffff:1:2:3"));
        Assert.NotEqual(Block("2001:db8:1:2::1"), Block("2001:db8:1:3::1"));
        Assert.NotEqual(Block("192.0.2.1"), Block("192.0.2.2"));
    }

    [Fact(Timeout = 60_000)]
    public async Task A_created_certificate_encrypts_the_web_interface()
    {
        var path = Path.Combine(root, "web-certificate.pfx");
        var (password, fingerprint) = WebServer.CreateCertificate(path);
        var (host, http) = await WebAsync(s => (s.WebCertificatePath, s.WebCertificatePassword) = (path, password));
        await using var _ = host;
        using var __ = http;
        Assert.StartsWith("https://", host.WebAddress);
        Assert.StartsWith("v", await http.GetStringAsync("/api/v2/app/version", Token));

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, host.Settings.WebPort, Token);
        await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync("localhost");
        Assert.Equal(fingerprint.Replace(":", ""), new X509Certificate2(tls.RemoteCertificate!).GetCertHashString(HashAlgorithmName.SHA256));
    }

    [Theory]
    [InlineData("127.0.0.1", "", false)]
    [InlineData("::1", "", false)]
    [InlineData("0.0.0.0", "", true)]
    [InlineData("*", "", true)]
    [InlineData("192.168.1.5", "", true)]
    [InlineData("0.0.0.0", "x.pfx", false)]
    public void Unencrypted_access_from_the_network_is_noticed(string address, string certificate, bool exposed)
        => Assert.Equal(exposed, WebServer.IsExposed(new AppSettings { WebAddress = address, WebCertificatePath = certificate }));

    // ---- Search plugins ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Search_plugins_are_not_downloaded_over_http()
    {
        await using var session = new TorrentSession(root, new AppSettings { SavePath = root }, new BlockedNetwork("test"));
        var search = new SearchService(session, root);
        await Assert.ThrowsAsync<ArgumentException>(() => search.InstallPluginAsync("http://example.com/sample.py", Token));
        await Assert.ThrowsAnyAsync<Exception>(() => search.InstallPluginAsync("https://example.com/sample.py", Token)); // blocked here, but not refused
        Assert.False(File.Exists(Path.Combine(root, "search", "engines", "sample.py")));
    }
}
