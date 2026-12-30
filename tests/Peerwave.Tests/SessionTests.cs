using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using Peerwave.Core;
using Peerwave.Core.Session;
using Peerwave.Network;
using Peerwave.Network.WireGuard;
using Xunit;

namespace Peerwave.Tests;

[Collection("Tunnel")]
public sealed class SessionTests(ITestOutputHelper log) : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("peerwave-test-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    static int FreePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    AppSettings Settings(string name, Action<AppSettings>? change = null)
    {
        var settings = new AppSettings
        {
            SavePath = Path.Combine(root, name, "files"),
            ListenPort = FreePort(),
            LocalDiscovery = false,
            PortForwarding = false,
            Dht = false,
        };
        change?.Invoke(settings);
        Directory.CreateDirectory(settings.SavePath);
        return settings;
    }

    async Task<(byte[] Torrent, string Folder)> CreateContentAsync(string saveFolder)
    {
        var folder = Path.Combine(saveFolder, "sample");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "big.bin"), RandomNumberGenerator.GetBytes(24_000_000));
        await File.WriteAllBytesAsync(Path.Combine(folder, "sub", "small.bin"), RandomNumberGenerator.GetBytes(300_000));
        var creator = new TorrentCreator(TorrentType.V1Only) { PieceLength = 1 << 18 };
        return ((await creator.CreateAsync(new TorrentFileSource(folder))).Encode(), folder);
    }

    static async Task Until(Func<bool> condition, string what, int seconds = 60)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed.TotalSeconds < seconds, "Timed out waiting for: " + what);
            await Task.Delay(100);
        }
    }

    static void AssertSameFiles(string expected, string actual)
    {
        foreach (var file in Directory.EnumerateFiles(expected, "*", SearchOption.AllDirectories))
            Assert.Equal(SHA256.HashData(File.ReadAllBytes(file)), SHA256.HashData(File.ReadAllBytes(Path.Combine(actual, Path.GetRelativePath(expected, file)))));
    }

    static async Task<(TunnelNetwork A, TunnelNetwork B)> TunnelPairAsync()
    {
        byte[] keyA = WireGuardCrypto.GeneratePrivateKey(), keyB = WireGuardCrypto.GeneratePrivateKey();
        int portA = FreePort(), portB = FreePort();
        var a = new TunnelNetwork(IPAddress.Parse("10.9.0.1"), null, []);
        var b = new TunnelNetwork(IPAddress.Parse("10.9.0.2"), null, []);
        var configA = new WireGuardConfig(keyA, WireGuardCrypto.PublicKey(keyB), new IPEndPoint(IPAddress.Loopback, portB), LocalPort: portA);
        var configB = new WireGuardConfig(keyB, WireGuardCrypto.PublicKey(keyA), new IPEndPoint(IPAddress.Loopback, portA), LocalPort: portB);
        await Task.WhenAll(a.ConnectAsync(configA, TimeSpan.FromSeconds(20), default), b.ConnectAsync(configB, TimeSpan.FromSeconds(20), default));
        return (a, b);
    }

    /// <summary>Every TCP and UDP socket this process has open, as Windows sees them.</summary>
    static List<string> OwnSockets()
    {
        using var process = Process.Start(new ProcessStartInfo("netstat.exe", "-ano") { RedirectStandardOutput = true })!;
        var pid = Environment.ProcessId.ToString();
        return process.StandardOutput.ReadToEnd().Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith(" " + pid)).ToList();
    }

    [Theory(Timeout = 120_000)]
    [InlineData(TransportMode.TcpOnly)]
    [InlineData(TransportMode.UtpOnly)]
    public async Task Torrent_downloads_entirely_inside_the_tunnel(TransportMode transport)
    {
        var (networkA, networkB) = await TunnelPairAsync();
        using (networkA)
        using (networkB)
        {
            var seedSettings = Settings("seed", s => s.Transport = transport);
            var (torrent, folder) = await CreateContentAsync(seedSettings.SavePath);
            await using var seed = new TorrentSession(Path.Combine(root, "seed", "data"), seedSettings, networkA);
            await using var leech = new TorrentSession(Path.Combine(root, "leech", "data"), Settings("leech", s => s.Transport = transport), networkB);
            await seed.StartAsync();
            await leech.StartAsync();

            var id = (await seed.AddFileAsync(torrent)).Id;
            await Until(() => seed.Find(id)!.Status == TorrentStatus.StalledSeeding, "the seed to be ready");
            // Starting from a magnet link also covers metadata exchange.
            await leech.AddMagnetAsync(seed.Find(id)!.Magnet);
            await Until(() => leech.Find(id)!.IsRunning, "the download to start");
            await leech.AddPeersAsync(id, [$"10.9.0.1:{seedSettings.ListenPort}"]);

            await Until(() => leech.Find(id)!.DownloadSpeed > 0 || leech.Find(id)!.IsComplete, "data to flow");
            var sockets = OwnSockets();
            log.WriteLine($"{transport}:\n  " + string.Join("\n  ", sockets));
            Assert.DoesNotContain(sockets, s => s.StartsWith("TCP"));
            Assert.Equal(2, sockets.Count(s => s.StartsWith("UDP"))); // one WireGuard socket for each end

            await Until(() => leech.Find(id)!.CompletedOn is not null, "completion");
            AssertSameFiles(folder, Path.Combine(leech.Settings.SavePath, "sample"));
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task Losing_the_tunnel_stops_traffic_and_opens_nothing_else()
    {
        var (networkA, networkB) = await TunnelPairAsync();
        using (networkA)
        using (networkB)
        {
            var seedSettings = Settings("seed");
            var (torrent, _) = await CreateContentAsync(seedSettings.SavePath);
            await using var seed = new TorrentSession(Path.Combine(root, "seed", "data"), seedSettings, networkA);
            await using var leech = new TorrentSession(Path.Combine(root, "leech", "data"), Settings("leech", s => s.DownloadLimit = 1000), networkB);
            await seed.StartAsync();
            await leech.StartAsync();
            var id = (await seed.AddFileAsync(torrent)).Id;
            await leech.AddFileAsync(torrent);
            await Until(() => seed.Find(id)!.IsComplete && leech.Find(id)!.IsRunning, "both to start");
            await leech.AddPeersAsync(id, [$"10.9.0.1:{seedSettings.ListenPort}"]);
            await Until(() => leech.Find(id)!.Downloaded > 0, "data to flow");

            networkB.Disconnect();
            networkA.Disconnect();
            // An address that is reachable from this PC must still not be contacted.
            using var trap = new TcpListener(IPAddress.Loopback, 0);
            trap.Start();
            await leech.AddPeersAsync(id, [$"127.0.0.1:{((IPEndPoint)trap.LocalEndpoint).Port}"]);
            await Until(() => leech.Find(id)!.Status == TorrentStatus.Blocked, "the blocked status");
            await Task.Delay(1500);
            var downloaded = leech.Find(id)!.Downloaded;
            await Task.Delay(4000);
            Assert.Equal(downloaded, leech.Find(id)!.Downloaded);
            Assert.False(trap.Pending());
            Assert.Single(OwnSockets()); // the trap itself
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task Direct_download_uses_incomplete_folder_renames_and_survives_restart()
    {
        var seedSettings = Settings("seed");
        var (torrent, folder) = await CreateContentAsync(seedSettings.SavePath);
        var direct = new DirectNetwork();
        await using var seed = new TorrentSession(Path.Combine(root, "seed", "data"), seedSettings, direct);
        await seed.StartAsync();
        var id = (await seed.AddFileAsync(torrent)).Id;
        await Until(() => seed.Find(id)!.IsComplete, "the seed check");

        var incomplete = Path.Combine(root, "leech", "partial");
        var settings = Settings("leech", s => (s.UseIncompletePath, s.IncompletePath) = (true, incomplete));
        var data = Path.Combine(root, "leech", "data");
        var finished = 0;
        await using (var leech = new TorrentSession(data, settings, direct))
        {
            leech.TorrentFinished += _ => finished++;
            await leech.StartAsync();
            await leech.AddFileAsync(torrent, new AddOptions { Stopped = true, Category = "Tests", Tags = ["one"] });
            var files = await leech.GetFilesAsync(id);
            var small = files.Single(f => f.Path.EndsWith("small.bin")).Index;
            await leech.RenameFileAsync(id, small, "sub/renamed.bin");
            await Assert.ThrowsAsync<ArgumentException>(() => leech.RenameFileAsync(id, small, "..\\..\\escape.bin"));
            leech.Start(id);
            await Until(() => leech.Find(id)!.IsRunning, "the start");
            await leech.AddPeersAsync(id, [$"127.0.0.1:{seedSettings.ListenPort}"]);
            await Until(() => leech.Find(id) is { CompletedOn: not null, Status: not TorrentStatus.Moving, IncompletePath: null }, "completion and move");
            var target = Path.Combine(settings.SavePath, "sample");
            Assert.Equal(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, "big.bin"))), SHA256.HashData(File.ReadAllBytes(Path.Combine(target, "big.bin"))));
            Assert.True(File.Exists(Path.Combine(target, "sub", "renamed.bin")));
            Assert.False(Directory.Exists(Path.Combine(incomplete, "sample")));
        }
        Assert.Equal(1, finished);

        await using var again = new TorrentSession(data, settings, direct);
        await again.StartAsync();
        var restored = again.Find(id)!;
        Assert.True(restored.IsComplete, $"Restored as {restored.Status} at {restored.Progress}");
        Assert.Equal("Tests", restored.Category);
        Assert.Equal(["one"], restored.Tags);
        Assert.True(restored.Downloaded >= 24_000_000);
        await Until(() => again.Find(id)!.Status == TorrentStatus.StalledSeeding, "seeding without a recheck", 15);

        await again.RemoveAsync(id, deleteContent: true);
        Assert.False(Directory.Exists(Path.Combine(settings.SavePath, "sample")));
        Assert.True(Directory.Exists(settings.SavePath));
    }

    [Fact(Timeout = 60_000)]
    public async Task Queue_limits_how_many_run_and_force_ignores_it()
    {
        var settings = Settings("queue", s => s.MaxActiveDownloads = 2);
        await using var session = new TorrentSession(Path.Combine(root, "queue", "data"), settings, new DirectNetwork());
        await session.StartAsync();
        var ids = new List<string>();
        for (var i = 0; i < 4; i++)
            ids.Add((await session.AddMagnetAsync($"magnet:?xt=urn:btih:{new string((char)('a' + i), 40)}&dn=t{i}")).Id);
        await Until(() => ids.Select(i => session.Find(i)!.Status).SequenceEqual(
            [TorrentStatus.FetchingMetadata, TorrentStatus.FetchingMetadata, TorrentStatus.QueuedDownload, TorrentStatus.QueuedDownload]), "two of four to run");
        session.Reorder([ids[3]], QueueMove.Top);
        await Until(() => session.Find(ids[3])!.Status == TorrentStatus.FetchingMetadata && session.Find(ids[1])!.Status == TorrentStatus.QueuedDownload, "the reordered queue");
        session.Start(ids[2], force: true);
        await Until(() => session.Find(ids[2]) is { Forced: true, Status: TorrentStatus.FetchingMetadata }, "the forced start");
        await Assert.ThrowsAsync<DuplicateTorrentException>(() => session.AddMagnetAsync($"magnet:?xt=urn:btih:{new string('a', 40)}"));
    }

    // ---- Torrents that must be refused ------------------------------------------------------------------------

    static byte[] Hostile(string format, params string[] path)
    {
        var info = new BEncodedDictionary { ["name"] = new BEncodedString("x"), ["piece length"] = new BEncodedNumber(16384) };
        var hash = new BEncodedString(new byte[20]);
        switch (format)
        {
            case "single":
                (info["name"], info["length"], info["pieces"]) = (new BEncodedString(path[0]), new BEncodedNumber(5), hash);
                break;
            case "multiple":
                var parts = new BEncodedList();
                parts.AddRange(path.Select(p => new BEncodedString(p)));
                (info["files"], info["pieces"]) = (new BEncodedList { new BEncodedDictionary { ["length"] = new BEncodedNumber(5), ["path"] = parts } }, hash);
                break;
            default:
                var node = new BEncodedDictionary { [""] = new BEncodedDictionary { ["length"] = new BEncodedNumber(5), ["pieces root"] = new BEncodedString(new byte[32]) } };
                foreach (var part in path.Reverse())
                    node = new BEncodedDictionary { [part] = node };
                (info["meta version"], info["file tree"]) = (new BEncodedNumber(2), node);
                break;
        }
        return new BEncodedDictionary { ["info"] = info }.Encode();
    }

    public static TheoryData<string> UnsafeNames =>
    [
        "../out.txt", "..\\out.txt", "../../a/out.txt", "a/../../out.txt", "a\\..\\..\\out.txt", "a/..\\../out.txt", "a\\../..\\out.txt",
        "/out.txt", "\\out.txt", "\\\\host\\share\\out.txt", "//host/share/out.txt", "C:\\out.txt", "C:/out.txt", "C:out.txt", "..", ".. /out.txt", "a/..", "",
    ];

    [Theory]
    [MemberData(nameof(UnsafeNames))]
    public void File_names_cannot_leave_the_download_folder(string name)
    {
        foreach (var format in (string[])["single", "multiple", "v2"])
        {
            Assert.ThrowsAny<Exception>(() => Torrent.Load(Hostile(format, name).AsSpan()));
            Assert.False(Torrent.TryLoad(new MemoryStream(Hostile(format, name)), out _));
        }
    }

    [Fact]
    public void File_names_split_over_folders_cannot_leave_the_download_folder()
    {
        foreach (var format in (string[])["multiple", "v2"])
        {
            Assert.Throws<TorrentException>(() => Torrent.Load(Hostile(format, "..", "out.txt").AsSpan()));
            Assert.Throws<TorrentException>(() => Torrent.Load(Hostile(format, "a", "..", "..", "out.txt").AsSpan()));
        }
    }

    [Theory]
    [InlineData("film.mkv")]
    [InlineData("..hidden")]
    [InlineData("wait...what.txt")]
    [InlineData(".profile")]
    [InlineData("Part 1: the start.mkv")]
    public void Ordinary_file_names_are_accepted(string name)
    {
        foreach (var format in (string[])["single", "multiple", "v2"])
            Assert.Equal(name, Torrent.Load(Hostile(format, name).AsSpan()).Files[0].Path);
    }

    [Fact]
    public void Paths_are_kept_inside_their_folder()
    {
        var folder = Path.Combine(root, "files");
        Assert.Equal(Path.Combine(folder, "a", "b.txt"), TorrentSession.PathInside(folder, Path.Combine("a", "b.txt")));
        Assert.Equal(Path.Combine(Path.GetPathRoot(root)!, "b.txt"), TorrentSession.PathInside(Path.GetPathRoot(root)!, "b.txt"));
        foreach (var path in (string[])[Path.Combine("..", "b.txt"), Path.Combine("..", "files2", "b.txt"), Path.Combine(root, "b.txt"), Path.Combine("a", "..", "..", "b.txt"), ""])
            Assert.Throws<InvalidDataException>(() => TorrentSession.PathInside(folder, path));
    }

    [Fact(Timeout = 60_000)]
    public async Task A_refused_torrent_leaves_nothing_behind()
    {
        var settings = Settings("refused");
        var data = Path.Combine(root, "refused", "data");
        await using var session = new TorrentSession(data, settings, new DirectNetwork());
        await session.StartAsync();
        await Assert.ThrowsAsync<TorrentException>(() => session.AddFileAsync(Hostile("single", "../out.txt")));
        Assert.Empty(session.Torrents);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "refused"), "*.torrent", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(root, "refused", "out.txt")));
    }

    [Theory]
    [InlineData('l')]
    [InlineData('d')]
    public void Deeply_nested_data_is_refused(char kind)
    {
        byte[] Nested(int depth) => System.Text.Encoding.ASCII.GetBytes("d1:a" + string.Concat(Enumerable.Repeat(kind == 'l' ? "l" : "d1:a", depth)) + (kind == 'l' ? "" : "i1e") + new string('e', depth) + "e");
        Assert.NotNull(BEncodedValue.Decode(Nested(100)));
        Assert.NotNull(BEncodedValue.Decode(new MemoryStream(Nested(100))));
        var bad = Nested(100_000);
        Assert.Throws<BEncodingException>(() => BEncodedValue.Decode(bad));
        Assert.Throws<BEncodingException>(() => BEncodedValue.Decode(new MemoryStream(bad)));
        Assert.Throws<TorrentException>(() => Torrent.Load(bad.AsSpan()));
        Assert.Throws<TorrentException>(() => Torrent.Load(new MemoryStream(bad)));
    }
}
