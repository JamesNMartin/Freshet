using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Peerwave.Network.Vpn;

/// <summary>
/// What differs between VPN services: how to get servers and how to connect to one. Requests made here go over the
/// computer's own connection, since they are what makes a tunnel possible. They carry nothing about torrents.
/// </summary>
abstract class VpnProvider(SavedVpn saved)
{
    public SavedVpn Saved { get; } = saved;
    public virtual DateTimeOffset? Expiry => null;
    public virtual TimeSpan Timeout => TimeSpan.FromSeconds(12);

    /// <summary>Why this VPN can never connect, or null if it can.</summary>
    public virtual string? Unusable => null;

    public abstract Task<IReadOnlyList<VpnServer>> GetServersAsync(CancellationToken token);

    /// <summary>Prepares a connection. <paramref name="failures"/> counts the attempts since the last success.</summary>
    public abstract Task<ITunnelLink> CreateLinkAsync(VpnServer server, int failures, CancellationToken token);

    /// <summary>A server never says why it ignores a key. Returns a reason if the provider can name one.</summary>
    public virtual Task<string?> ExplainSilenceAsync(CancellationToken token) => Task.FromResult<string?>(null);

    public virtual Task RefreshAsync(CancellationToken token) => Task.CompletedTask;

    /// <summary>Undoes on the provider's side what signing in did. Returns a warning if that failed.</summary>
    public virtual Task<string?> ForgetAsync() => Task.FromResult<string?>(null);

    /// <summary>Asks, through the tunnel, which address others see.</summary>
    public virtual async Task<ExitInfo> CheckExitAsync(HttpClient http, CancellationToken token)
    {
        var lines = (await http.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", token).ConfigureAwait(false)).Split('\n');
        string? Value(string key) => lines.FirstOrDefault(l => l.StartsWith(key + "="))?[(key.Length + 1)..].Trim();
        return new ExitInfo(IPAddress.Parse(Value("ip") ?? "").ToString(), Value("loc"), null, null);
    }

    /// <summary>Finds a server's address the ordinary way, preferring IPv4 because it is the one that always works.</summary>
    protected static async Task<IPAddress> ResolveAsync(string host, CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var literal))
            return literal;
        try
        {
            var all = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
            var v4 = all.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
            var usable = v4.Length > 0 ? v4 : all;
            return usable.Length > 0 ? usable[Random.Shared.Next(usable.Length)] : throw new SocketException((int)SocketError.HostNotFound);
        }
        catch (SocketException)
        {
            throw new VpnException("NO_HOST", $"The VPN server \"{host}\" could not be found. Check your internet connection.");
        }
    }
}

/// <summary>Keeps a provider's server list for half a day, and longer if the provider cannot be reached.</summary>
sealed class ServerCache(string path)
{
    IReadOnlyList<VpnServer>? loaded;

    public async Task<IReadOnlyList<VpnServer>> GetAsync(Func<Task<IReadOnlyList<VpnServer>>> fetch, CancellationToken token)
    {
        if (loaded is not null)
            return loaded;
        if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromHours(12) && await ReadAsync(token).ConfigureAwait(false) is { } fresh)
            return loaded = fresh;
        try
        {
            loaded = await fetch().ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(loaded), token).ConfigureAwait(false);
            return loaded;
        }
        catch (Exception ex) when (ex is HttpRequestException or VpnException or JsonException or KeyNotFoundException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return await ReadAsync(token).ConfigureAwait(false) is { } old ? loaded = old
                : throw new VpnException("NO_SERVERS", "The list of VPN servers could not be downloaded. Check your internet connection.");
        }
    }

    async Task<IReadOnlyList<VpnServer>?> ReadAsync(CancellationToken token)
    {
        try
        {
            return File.Exists(path) && JsonSerializer.Deserialize<List<VpnServer>>(await File.ReadAllBytesAsync(path, token).ConfigureAwait(false)) is { Count: > 0 } list ? list : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }
}
