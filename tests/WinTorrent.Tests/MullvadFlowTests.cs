using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinTorrent.Network;
using WinTorrent.Network.Mullvad;
using WinTorrent.Network.Vpn;
using WinTorrent.Tests.Interop;
using Xunit;

namespace WinTorrent.Tests;

/// <summary>The whole sign-in, connect and sign-out path. The API is a stand-in; the VPN server is a real kernel WireGuard peer.</summary>
[Collection("Tunnel")]
public sealed class MullvadFlowTests : IDisposable
{
    const string Account = "1234123412341234"; // only ever sent to the stand-in below
    readonly string folder = Directory.CreateTempSubdirectory("wt-vpn").FullName;

    sealed class StandIn : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        public readonly List<JsonObject> Devices = [];
        public KernelPeer? Peer;

        static HttpResponseMessage Json(object body, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = JsonContent.Create(body) };
        static JsonObject Device(string id, string key) => new() { ["id"] = id, ["name"] = "test " + id, ["pubkey"] = key, ["ipv4_address"] = "10.64.0.2/32", ["ipv6_address"] = "fd00::2/128", ["created"] = "2026-01-01T00:00:00+00:00" };

        public StandIn(int existing)
        {
            for (var i = 0; i < existing; i++)
                Devices.Add(Device("old" + i, ""));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Assert.Equal("api.mullvad.net", request.RequestUri.Host);
            Calls.Add($"{request.Method} {path}");
            if (path == "/auth/v1/token")
            {
                var sent = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                return sent.GetProperty("account_number").GetString() == Account
                    ? Json(new { access_token = "t", expiry = DateTimeOffset.UtcNow.AddHours(1) })
                    : Json(new { code = "INVALID_ACCOUNT" }, HttpStatusCode.BadRequest);
            }
            if (path == "/app/v1/relays")
            {
                var port = Peer!.Config.Endpoint.Port;
                return Json(new
                {
                    locations = new Dictionary<string, object> { ["se-sto"] = new { country = "Sweden", city = "Stockholm" } },
                    wireguard = new
                    {
                        relays = new[] { new { hostname = "se-sto-wg-001", location = "se-sto", active = true, owned = true, weight = 100, ipv4_addr_in = Peer.Config.Endpoint.Address.ToString(), public_key = Convert.ToBase64String(Peer.Config.PeerPublicKey) } },
                        port_ranges = new[] { new[] { port, port } }, ipv4_gateway = "10.64.0.1", ipv6_gateway = "fd00::1",
                    },
                });
            }
            Assert.Equal("Bearer t", request.Headers.Authorization!.ToString());
            if (path == "/accounts/v1/accounts/me")
                return Json(new { id = "x", expiry = DateTimeOffset.UtcNow.AddDays(30) });
            if (request.Method == HttpMethod.Get)
                return Json(Devices);
            if (request.Method == HttpMethod.Delete)
            {
                Devices.RemoveAll(d => path.EndsWith((string)d["id"]!));
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (Devices.Count >= 5)
                return Json(new { code = "MAX_DEVICES_REACHED" }, HttpStatusCode.BadRequest);
            var key = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("pubkey").GetString()!;
            Peer = await KernelPeer.StartAsync(clientPublicKey: Convert.FromBase64String(key));
            Devices.Add(Device("new", key));
            return Json(Devices[^1], HttpStatusCode.Created);
        }
    }

    [Fact(Timeout = 120_000)]
    public async Task Signing_in_connects_and_signing_out_leaves_nothing_behind()
    {
        var server = new StandIn(existing: 5);
        await using var vpn = new VpnService(folder, server);
        Assert.Equal("INVALID_ACCOUNT", (await Assert.ThrowsAsync<MullvadException>(() => vpn.AddMullvadAsync("9999 9999 9999 9999"))).Code);
        Assert.Equal("MAX_DEVICES_REACHED", (await Assert.ThrowsAsync<MullvadException>(() => vpn.AddMullvadAsync(Account))).Code);
        Assert.False(vpn.IsSignedIn);
        await vpn.RemoveDeviceAsync(Account, (await vpn.GetDevicesAsync(Account))[0].Id);
        await vpn.AddMullvadAsync("1234 1234 1234 1234");
        Assert.Equal("test new", vpn.Active!.Mullvad!.DeviceName);
        var stored = await File.ReadAllBytesAsync(Path.Combine(folder, "vpn.dat"));
        Assert.Equal(-1, stored.AsSpan().IndexOf("1234123412341234"u8));

        // The first attempt goes to the usual port, where nobody listens here, so this covers trying again as well.
        var connected = new TaskCompletionSource();
        var states = new List<VpnState>();
        vpn.StatusChanged += s => { states.Add(s.State); if (s.State == VpnState.Connected) connected.TrySetResult(); };
        await vpn.SetLocationAsync("se-sto");
        await vpn.ConnectAsync();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Contains(VpnState.Reconnecting, states);
        Assert.Equal("Stockholm", vpn.Status.Server!.City);

        var tunnel = vpn.Tunnel!;
        Assert.Equal([IPAddress.Parse("10.64.0.1")], await tunnel.ResolveAsync("tracker.example", AddressFamily.InterNetwork, default));
        await using (var stream = await tunnel.ConnectTcpAsync(new IPEndPoint(IPAddress.Parse("10.64.0.1"), 7), default))
        {
            await stream.WriteAsync("through"u8.ToArray());
            var reply = new byte[7];
            await stream.ReadExactlyAsync(reply);
            Assert.Equal("through"u8.ToArray(), reply);
        }

        await vpn.DisconnectAsync();
        await Assert.ThrowsAsync<NetworkBlockedException>(() => tunnel.ConnectTcpAsync(new IPEndPoint(IPAddress.Loopback, 7), default));
        await vpn.RemoveAsync(vpn.Active!.Id);
        Assert.Contains("DELETE /accounts/v1/devices/new", server.Calls);
        Assert.False(File.Exists(Path.Combine(folder, "vpn.dat")));
        Assert.Equal(VpnState.SignedOut, vpn.Status.State);
        server.Peer!.Dispose();
    }

    public void Dispose() => Directory.Delete(folder, true);
}
