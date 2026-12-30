using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Peerwave.Network;
using Peerwave.Network.OpenVpn;
using Peerwave.Network.Vpn;
using Peerwave.Network.WireGuard;
using Peerwave.Tests.Interop;
using Xunit;

namespace Peerwave.Tests;

/// <summary>Setting up, switching and removing VPNs of every kind.</summary>
[Collection("Tunnel")]
public sealed class VpnSetupTests : IDisposable
{
    static readonly IPAddress Inside = IPAddress.Parse("10.64.0.1");
    readonly string folder = Directory.CreateTempSubdirectory("wt-vpn").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    sealed class StandIn(Func<HttpRequestMessage, string, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => await answer(request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(token));
    }

    static HttpResponseMessage Json(object body) => new() { Content = JsonContent.Create(body) };

    static async Task WaitAsync(VpnService vpn, VpnState state)
    {
        for (var i = 0; vpn.Status.State != state; i++)
        {
            Assert.True(i < 400, $"Still {vpn.Status.State}: {vpn.Status.Message}");
            await Task.Delay(100);
        }
    }

    static async Task EchoAsync(TunnelNetwork tunnel)
    {
        Assert.Equal([Inside], await tunnel.ResolveAsync("tracker.example", AddressFamily.InterNetwork, default));
        await using var stream = await tunnel.ConnectTcpAsync(new IPEndPoint(Inside, 7), default);
        await stream.WriteAsync("through"u8.ToArray());
        var reply = new byte[7];
        await stream.ReadExactlyAsync(reply);
        Assert.Equal("through"u8.ToArray(), reply);
    }

    static string WireGuardText(KernelPeer peer) => $"""
        [Interface]
        # made for a test
        PrivateKey = {Convert.ToBase64String(peer.Config.PrivateKey)}
        Address = 10.64.0.2/32, fd00::2/128
        DNS = 10.64.0.1
        PostUp = /never/run

        [Peer]
        PublicKey = {Convert.ToBase64String(peer.Config.PeerPublicKey)}
        PresharedKey = {Convert.ToBase64String(peer.Config.PresharedKey!)}
        AllowedIPs = 0.0.0.0/0, ::/0
        Endpoint = {peer.Config.Endpoint}
        """;

    [Fact(Timeout = 180_000)]
    public async Task Files_of_both_kinds_connect_and_switching_keeps_the_rule()
    {
        using var wireGuard = await KernelPeer.StartAsync();
        using var openVpn = await OpenVpnPeer.StartAsync(new { tls = "auth" });
        File.WriteAllText(Path.Combine(folder, "home.conf"), WireGuardText(wireGuard));
        File.WriteAllText(Path.Combine(folder, "office.ovpn"), openVpn.File);

        await using var vpn = new VpnService(folder);
        var replaced = 0;
        vpn.TunnelReplaced += () => replaced++;
        Assert.Null(vpn.Tunnel);
        await vpn.AddFilesAsync("Home", VpnFiles.Read([Path.Combine(folder, "home.conf")]), "", "");
        var tunnel = vpn.Tunnel!;
        using var listener = tunnel.ListenTcp(new IPEndPoint(IPAddress.IPv6Any, 6881)); // works before any address is known
        await Assert.ThrowsAsync<NetworkBlockedException>(() => tunnel.ConnectTcpAsync(new IPEndPoint(Inside, 7), default));
        await vpn.ConnectAsync();
        await WaitAsync(vpn, VpnState.Connected);
        await EchoAsync(tunnel);
        await using var open = await tunnel.ConnectTcpAsync(new IPEndPoint(Inside, 7), default);

        var office = VpnFiles.Read([Path.Combine(folder, "office.ovpn")]);
        Assert.Equal("NO_LOGIN", (await Assert.ThrowsAsync<VpnException>(() => vpn.AddFilesAsync("Office", office, "", ""))).Code);
        Assert.Equal(VpnState.Connected, vpn.Status.State);
        await vpn.AddFilesAsync("Office", office, OpenVpnPeer.User, OpenVpnPeer.Password);
        Assert.Equal(VpnState.Disconnected, vpn.Status.State);
        await Assert.ThrowsAsync<IOException>(async () => await open.ReadExactlyAsync(new byte[1]));
        await Assert.ThrowsAsync<NetworkBlockedException>(() => tunnel.ConnectTcpAsync(new IPEndPoint(Inside, 7), default));
        await vpn.ConnectAsync();
        await WaitAsync(vpn, VpnState.Connected);
        await EchoAsync(tunnel);

        // Back to the first one: it connects by itself, because the other was connected.
        await vpn.UseAsync(vpn.Saved[0].Id);
        await WaitAsync(vpn, VpnState.Connected);
        Assert.Equal("home", vpn.Status.Server!.Id);
        await EchoAsync(tunnel);
        Assert.Same(tunnel, vpn.Tunnel);
        Assert.Equal(1, replaced);

        // Nothing readable is stored, and another start finds the same VPNs.
        var stored = await File.ReadAllBytesAsync(Path.Combine(folder, "vpn.dat"));
        Assert.Equal(-1, stored.AsSpan().IndexOf("correct horse"u8));
        await using (var again = new VpnService(folder))
            Assert.Equal((2, "Home"), (again.Saved.Count, again.Active!.Name));

        await vpn.RemoveAsync(vpn.Active!.Id);
        Assert.Equal("Office", vpn.Active!.Name);
        Assert.False(tunnel.IsReady);
        await vpn.RemoveAsync(vpn.Active!.Id);
        Assert.Equal((VpnState.SignedOut, null, 2), (vpn.Status.State, vpn.Tunnel, replaced));
        Assert.False(File.Exists(Path.Combine(folder, "vpn.dat")));
    }

    [Fact(Timeout = 120_000)]
    public async Task A_wrong_password_stops_after_three_attempts_and_stays_blocked()
    {
        using var peer = await OpenVpnPeer.StartAsync(new { });
        await using var vpn = new VpnService(folder);
        await vpn.AddFilesAsync("Test", [new VpnFile("test", peer.File)], OpenVpnPeer.User, "wrong");
        await vpn.ConnectAsync();
        await WaitAsync(vpn, VpnState.Disconnected);
        Assert.Contains("rejected the user name or password", vpn.Status.Message);
        await Assert.ThrowsAsync<NetworkBlockedException>(() => vpn.Tunnel!.ConnectTcpAsync(new IPEndPoint(Inside, 7), default));
    }

    [Fact(Timeout = 120_000)]
    public async Task Private_internet_access_registers_a_key_and_connects()
    {
        KernelPeer? peer = null;
        using var addressSource = await KernelPeer.StartAsync();
        var sessions = 0;
        var server = new StandIn(async (request, body) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "www.privateinternetaccess.com")
                return body == "username=p123&password=a%26b" ? Json(new { token = "session" + ++sessions }) : new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (uri.Host == "serverlist.piaservers.net")
                return new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(new { regions = new[] { new { id = "sweden", name = "SE Stockholm", country = "SE", offline = false, servers = new { wg = new[] { new { ip = addressSource.Config.Endpoint.Address.ToString(), cn = "stockholm401" } } } } } }) + "\n\nsignature") };
            Assert.Equal(("stockholm401", 1337, "/addKey"), (uri.Host, uri.Port, uri.AbsolutePath));
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            if (query["pt"] == "session1")
                return Json(new { status = "ERROR" }); // an old session is renewed by itself
            peer = await KernelPeer.StartAsync(clientPublicKey: Convert.FromBase64String(query["pubkey"]!));
            return Json(new { status = "OK", server_key = Convert.ToBase64String(peer.Config.PeerPublicKey), server_port = peer.Config.Endpoint.Port, peer_ip = "10.64.0.2", dns_servers = new[] { "10.64.0.1" } });
        });
        await using var vpn = new VpnService(folder, server);
        Assert.True((await Assert.ThrowsAsync<VpnException>(() => vpn.AddPrivateInternetAccessAsync("p123", "wrong"))).IsFinal);
        Assert.False(vpn.IsSignedIn);
        await vpn.AddPrivateInternetAccessAsync(" p123", "a&b");
        sessions = 0;
        await vpn.SetLocationAsync("se-sweden");
        await vpn.ConnectAsync();
        await WaitAsync(vpn, VpnState.Connected);
        Assert.Equal("Stockholm, Sweden", vpn.Status.Server!.Label);
        await EchoAsync(vpn.Tunnel!);
        Assert.Null(vpn.Tunnel!.IPv6);
        peer!.Dispose();
    }

    [Fact]
    public async Task An_old_nordvpn_sign_in_never_connects_and_leaves_other_vpns_alone()
    {
        var key = Convert.ToBase64String(new byte[32]);
        var file = new VpnFile("home", $"[Interface]\nPrivateKey={key}\nAddress=10.0.0.2/32\n[Peer]\nPublicKey={key}\nEndpoint=127.0.0.1:9");
        // As version 0.7.0 wrote it, with the kinds as numbers.
        var old = JsonSerializer.SerializeToUtf8Bytes(new
        {
            ActiveId = "nord",
            Items = new object[]
            {
                new { Id = "nord", Kind = 1, Name = "NordVPN", Location = "se", PrivateKey = key, Files = Array.Empty<object>() },
                new { Id = "pia", Kind = 2, Name = "Private Internet Access", Location = "", User = "p123", Password = "secret", Files = Array.Empty<object>() },
                new { Id = "files", Kind = 3, Name = "Home", Location = "", Files = new[] { new { file.Name, file.Text } } },
            },
        });
        File.WriteAllBytes(Path.Combine(folder, "vpn.dat"), ProtectedData.Protect(old, "WinTorrent.Mullvad.v1"u8.ToArray(), DataProtectionScope.CurrentUser));
        var requests = 0;
        await using var vpn = new VpnService(folder, new StandIn((_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));
        Assert.Equal([VpnKind.NordVpn, VpnKind.PrivateInternetAccess, VpnKind.Files], vpn.Saved.Select(v => v.Kind));
        Assert.Contains("no longer signs in to NordVPN", vpn.Status.Message);
        await AssertBlockedAsync();
        await vpn.ConnectAsync(); // as at every start of the app
        await AssertBlockedAsync();
        Assert.Contains("no longer signs in to NordVPN", vpn.Status.Message);
        Assert.Empty(await vpn.GetServersAsync());

        // NordVPN's own files take its place, and the old one is told apart from them.
        await vpn.AddFilesAsync("NordVPN", [file], "", "");
        Assert.Equal(("NordVPN", VpnKind.Files, null), (vpn.Active!.Name, vpn.Active.Kind, vpn.Status.Message));
        await vpn.UseAsync("nord");
        Assert.Equal("Old NordVPN sign-in", vpn.Active!.Name);
        Assert.NotNull(vpn.Status.Message);
        await vpn.RemoveAsync("nord");
        Assert.Equal(("pia", null), (vpn.Active!.Id, vpn.Status.Message));
        await using (var again = new VpnService(folder))
            Assert.Equal(["Private Internet Access", "Home", "NordVPN"], again.Saved.Select(v => v.Name));
        Assert.Equal(0, requests);

        async Task AssertBlockedAsync()
        {
            Assert.Equal(VpnState.Disconnected, vpn.Status.State);
            await Assert.ThrowsAsync<NetworkBlockedException>(() => vpn.Tunnel!.ConnectTcpAsync(new IPEndPoint(Inside, 7), default));
        }
    }

    [Fact]
    public async Task A_mullvad_login_from_an_older_version_is_kept()
    {
        var old = JsonSerializer.SerializeToUtf8Bytes(new MullvadCredentials("1234123412341234", "id", "brave otter", Convert.ToBase64String(new byte[32]), "10.1.2.3/32", "fc00::1/128"));
        File.WriteAllBytes(Path.Combine(folder, "vpn.dat"), ProtectedData.Protect(old, "WinTorrent.Mullvad.v1"u8.ToArray(), DataProtectionScope.CurrentUser));
        await using (var vpn = new VpnService(folder))
        {
            Assert.Equal((VpnState.Disconnected, "brave otter"), (vpn.Status.State, vpn.Active!.Mullvad!.DeviceName));
            Assert.NotNull(vpn.Tunnel);
            await vpn.SetLocationAsync("se");
        }
        await using var again = new VpnService(folder);
        Assert.Equal(("se", "1234123412341234"), (again.Active!.Location, again.Active.Mullvad!.Account));
    }

    [Fact]
    public void An_explicit_location_is_never_replaced()
    {
        VpnServer[] list = [new("a", "se", "Sweden", "se-sto", "Stockholm"), new("b", "de", "Germany", "de-ber", "Berlin"), new("c", "de", "Germany", "de-ber", "Berlin")];
        Assert.Equal("a", VpnService.PickServer(list, "se", null).Id);
        Assert.Equal("a", VpnService.PickServer(list, "se", list[0]).Id);
        Assert.Equal("c", VpnService.PickServer(list, "de-ber", list[1]).Id);
        Assert.Throws<VpnException>(() => VpnService.PickServer(list, "fr", null));
    }

    const string Authority = "-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----";
    const string Minimal = "client\nremote vpn.example 1194 udp\n<ca>\n" + Authority + "\n</ca>\n";

    [Theory]
    [InlineData("dev tap", "tap")]
    [InlineData("http-proxy 10.0.0.1 8080", "proxy")]
    [InlineData("secret static.key", "static key")]
    [InlineData("scramble obfuscate x", "modified")]
    [InlineData("auth whirlpool", "not supported")]
    [InlineData("ca /etc/passwd", "inside the file")]
    [InlineData("<plugin>\n</plugin>", "not supported")]
    [InlineData("<cert>\nx", "no end")]
    public void Openvpn_files_that_cannot_work_say_why(string line, string reason)
        => Assert.Contains(reason, Assert.Throws<VpnException>(() => OpenVpnProfile.Parse(Minimal + line)).Message);

    [Fact]
    public void Openvpn_files_are_read_like_openvpn_does()
    {
        var profile = OpenVpnProfile.Parse(Minimal.Replace("remote vpn.example 1194 udp", """
            proto tcp   # a comment
            port 443
            remote "vpn1.example"
            remote vpn2.example 1195 udp
            remote-random
            verify-x509-name 'C=X, CN=my server' subject
            """));
        Assert.Equal([new OpenVpnRemote("vpn1.example", 443, true), new OpenVpnRemote("vpn2.example", 1195, false)], profile.Remotes);
        Assert.Equal(("C=X, CN=my server", "subject"), (profile.VerifyName, profile.VerifyNameType));
        Assert.Contains("authority", Assert.Throws<VpnException>(() => OpenVpnProfile.Parse("remote vpn.example")).Message);
        Assert.Contains("server", Assert.Throws<VpnException>(() => OpenVpnProfile.Parse("client")).Message);
    }

    [Fact]
    public void Files_next_to_an_openvpn_file_are_taken_in_but_none_from_elsewhere()
    {
        var inner = Directory.CreateDirectory(Path.Combine(folder, "in")).FullName;
        File.WriteAllText(Path.Combine(inner, "ca.crt"), Authority);
        File.WriteAllText(Path.Combine(folder, "outside.crt"), Authority);
        File.WriteAllText(Path.Combine(inner, "a.ovpn"), "remote a.example 1194\nca ca.crt\nauth-user-pass");
        File.WriteAllText(Path.Combine(inner, "b.ovpn"), "remote b.example 1194\nca ../outside.crt");
        var file = Assert.Single(VpnFiles.Read([Path.Combine(inner, "a.ovpn")]));
        Assert.Contains("AAAA", file.Text);
        Assert.True(VpnFiles.NeedLogin([file]));
        Assert.Contains("outside.crt", Assert.Throws<VpnException>(() => VpnFiles.Read([Path.Combine(inner, "b.ovpn")])).Message);
        File.Delete(Path.Combine(inner, "b.ovpn"));
        ZipFile.CreateFromDirectory(inner, Path.Combine(folder, "all.zip"));
        Assert.Equal(file, Assert.Single(VpnFiles.Read([Path.Combine(folder, "all.zip")])));
    }

    [Fact]
    public void Wireguard_files_are_checked()
    {
        var key = Convert.ToBase64String(new byte[32]);
        var good = $"[Interface]\nPrivateKey={key}\nAddress=10.0.0.2/32,fd00::9/128\n[Peer]\nPublicKey={key}\nAllowedIPs=0.0.0.0/0\nEndpoint=[2001:db8::1]:51820";
        var file = WireGuardFile.Parse(good);
        Assert.Equal(("2001:db8::1", 51820, null), (file.Host, file.Port, file.Addresses.IPv6)); // no IPv6 allowed, so none is used
        Assert.NotEmpty(file.Addresses.DnsServers);
        foreach (var (bad, reason) in ((string, string)[])[(good + "\n[Peer]", "several"), (good.Replace("AllowedIPs", "Jc=4\nAllowedIPs").Replace("Address", "Jc=4\nAddress"), "Amnezia"),
            (good.Replace("Endpoint=", "Other="), "Endpoint"), (good.Replace($"PrivateKey={key}", "PrivateKey=abc"), "PrivateKey"), (good.Replace("Address=", "Other="), "Address")])
            Assert.Contains(reason, Assert.Throws<VpnException>(() => WireGuardFile.Parse(bad)).Message);
    }

    [Fact]
    public async Task Real_server_lists_can_be_read()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("PEERWAVE_ONLINE_TESTS") == "1", "Contacts PIA; set PEERWAVE_ONLINE_TESTS=1.");
        using var http = new HttpClient();
        var pia = new PiaProvider(new SavedVpn("x", VpnKind.PrivateInternetAccess, "x"), http, null, folder);
        var servers = await pia.GetServersAsync(default);
        Assert.True(servers.Count > 100);
        Assert.All(servers, s => Assert.True(s.Id.Length > 0 && s.Label.Length > 0 && IPAddress.TryParse(s.Address, out _)));

        // The server's certificate has to pass the check, and only for its own name. The made-up session is refused.
        using var client = pia.ServerClient(servers[0]);
        using var reply = await client.GetAsync($"https://{servers[0].Id}:1337/addKey?pt=none&pubkey=none");
        Assert.DoesNotContain("\"OK\"", await reply.Content.ReadAsStringAsync());
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://other-name:1337/addKey"));
    }

    [Fact]
    public void Real_provider_files_can_be_read()
    {
        // Set to a folder with files downloaded from providers. They are not part of the project.
        var samples = Environment.GetEnvironmentVariable("PEERWAVE_VPN_SAMPLES");
        Assert.SkipUnless(Directory.Exists(samples), "Set PEERWAVE_VPN_SAMPLES to a folder with provider files.");
        foreach (var path in Directory.GetFiles(samples!).Where(p => Path.GetExtension(p) is ".ovpn" or ".conf" or ".zip"))
            Assert.All(VpnFiles.Read([path]), f => ServerCheck.Policy(OpenVpnProfile.Parse(f.Text)));
    }
}
