using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Peerwave.Core.Session;

namespace Peerwave.Core.Services;

/// <summary>Things fetched now and then in the background, always over the torrent network: country data, tracker lists, dynamic DNS and news of a new version.</summary>
public sealed partial class Upkeep : IAsyncDisposable
{
    readonly TorrentSession session;
    readonly UpdateCheck? updates;
    readonly string countryPath;
    readonly CancellationTokenSource stop = new();
    readonly ConcurrentDictionary<string, DateTimeOffset> waiting = new();
    CountryDatabase? countries;
    string? trackerSource, dnsLogin, dnsAddress, dnsRefused;
    Task loop = Task.CompletedTask;

    public Upkeep(TorrentSession session, string dataDirectory, UpdateCheck? updates = null)
    {
        this.updates = updates;
        this.session = session;
        countryPath = Path.Combine(dataDirectory, "countries.mmdb");
        session.CountryOf = address => session.Settings.ShowCountries ? countries?.Find(address) ?? "" : "";
    }

    public void Start() => loop = Task.Run(LoopAsync);

    async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            do
            {
                var s = session.Settings;
                if (s.CheckForUpdates && updates is not null)
                    await TryAsync("updates", TimeSpan.FromDays(1), TimeSpan.FromHours(1), "Could not look for a new version", () => updates.CheckAsync(stop.Token)).ConfigureAwait(false);
                if (s.ShowCountries)
                    await TryAsync("countries", TimeSpan.FromDays(1), TimeSpan.FromHours(1), "Country data could not be updated", UpdateCountriesAsync).ConfigureAwait(false);
                if (s.ExtraTrackersUrl != trackerSource)
                    waiting.TryRemove("trackers", out _);
                trackerSource = s.ExtraTrackersUrl;
                if (s.ExtraTrackersUrl.Length == 0)
                    session.DownloadedTrackers = [];
                else
                    await TryAsync("trackers", TimeSpan.FromDays(1), TimeSpan.FromMinutes(30), "The tracker list could not be read", UpdateTrackersAsync).ConfigureAwait(false);
                var login = LoginOf(s);
                if (login != dnsLogin)
                    waiting.TryRemove("dns", out _); // a corrected password is tried at once
                dnsLogin = login;
                if (s.DynamicDns != DynamicDnsProvider.None && s.DynamicDnsHost.Length > 0)
                    await TryAsync("dns", TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30), "Dynamic DNS could not be updated", UpdateDnsAsync).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
    }

    async Task TryAsync(string key, TimeSpan again, TimeSpan retry, string problem, Func<Task> work)
    {
        if (waiting.TryGetValue(key, out var next) && DateTimeOffset.UtcNow < next)
            return;
        if (key == "countries" && countries is null)
            LoadCountries();
        if (!session.Network.IsReady)
            return;
        try
        {
            await work().ConfigureAwait(false);
            waiting[key] = DateTimeOffset.UtcNow + again;
        }
        catch (Exception ex) when (!stop.IsCancellationRequested)
        {
            waiting[key] = DateTimeOffset.UtcNow + retry;
            Log.Warn($"{problem}: {ex.Message}");
        }
    }

    // ---- Countries --------------------------------------------------------------------------------------------

    void LoadCountries()
    {
        try
        {
            if (File.Exists(countryPath))
                countries = new CountryDatabase(File.ReadAllBytes(countryPath));
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
        {
            Log.Warn($"The saved country data could not be read: {ex.Message}");
        }
    }

    async Task UpdateCountriesAsync()
    {
        if (countries is not null && DateTimeOffset.UtcNow - countries.Built < TimeSpan.FromDays(35))
            return;
        byte[] packed;
        var month = DateTime.UtcNow;
        try
        {
            packed = await FetchAsync(month).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            packed = await FetchAsync(month.AddMonths(-1)).ConfigureAwait(false); // this month's file is not out yet
        }
        using var zip = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress);
        using var plain = new MemoryStream();
        var buffer = new byte[1 << 16];
        while (await zip.ReadAsync(buffer, stop.Token).ConfigureAwait(false) is var read and > 0)
        {
            if (plain.Length + read > 128 << 20)
                throw new FormatException("The file is far larger than expected.");
            plain.Write(buffer, 0, read);
        }
        var bytes = plain.ToArray();
        var fresh = new CountryDatabase(bytes);
        await File.WriteAllBytesAsync(countryPath + ".tmp", bytes, stop.Token).ConfigureAwait(false);
        File.Move(countryPath + ".tmp", countryPath, true);
        countries = fresh;
        Log.Info("Country data updated");

        Task<byte[]> FetchAsync(DateTime when)
            => session.FetchAsync($"https://download.db-ip.com/free/dbip-country-lite-{when.ToString("yyyy-MM", CultureInfo.InvariantCulture)}.mmdb.gz", stop.Token);
    }

    // ---- Tracker list -----------------------------------------------------------------------------------------

    async Task UpdateTrackersAsync()
    {
        var text = Encoding.UTF8.GetString(await session.FetchAsync(session.Settings.ExtraTrackersUrl, stop.Token).ConfigureAwait(false));
        session.DownloadedTrackers = [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => Uri.TryCreate(l, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "udp").Distinct().Take(200)];
        Log.Info($"Tracker list read: {session.DownloadedTrackers.Count} trackers");
    }

    // ---- Dynamic DNS ------------------------------------------------------------------------------------------

    static string LoginOf(AppSettings s) => $"{s.DynamicDns}|{s.DynamicDnsHost}|{s.DynamicDnsUser}|{s.DynamicDnsPassword}";

    /// <summary>Publishes the address other peers see, so with the VPN on that is the VPN server's.</summary>
    async Task UpdateDnsAsync()
    {
        var s = session.Settings;
        var login = LoginOf(s);
        if (login == dnsRefused)
            return; // providers block clients that repeat a refused update
        var page = Encoding.UTF8.GetString(await session.FetchAsync("http://checkip.dyndns.org/", stop.Token).ConfigureAwait(false));
        if (Ip().Match(page) is not { Success: true } found || !IPAddress.TryParse(found.Value, out var address))
            throw new FormatException("The address check gave no address.");
        if (dnsAddress == login + address)
            return;
        var server = s.DynamicDns == DynamicDnsProvider.NoIp ? "dynupdate.no-ip.com" : "members.dyndns.org";
        var reply = (await session.FetchAsync($"https://{server}/nic/update?hostname={Uri.EscapeDataString(s.DynamicDnsHost)}&myip={address}", stop.Token,
            login: new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{s.DynamicDnsUser}:{s.DynamicDnsPassword}")))).ConfigureAwait(false)).AsSpan();
        var answer = Encoding.UTF8.GetString(reply).Trim();
        if (answer.StartsWith("good", StringComparison.Ordinal) || answer.StartsWith("nochg", StringComparison.Ordinal))
        {
            dnsAddress = login + address;
            Log.Info($"{s.DynamicDnsHost} now points to {address}");
            return;
        }
        if (!answer.StartsWith("911", StringComparison.Ordinal))
            dnsRefused = login;
        throw new IOException($"The provider answered \"{answer}\".");
    }

    [GeneratedRegex(@"\b\d{1,3}(\.\d{1,3}){3}\b")]
    private static partial Regex Ip();

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
    }
}
