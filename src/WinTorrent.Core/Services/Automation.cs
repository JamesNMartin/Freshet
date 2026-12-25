using System.Diagnostics;
using System.Text;
using WinTorrent.Core.Session;

namespace WinTorrent.Core.Services;

/// <summary>Everything that happens by itself: watched folders, commands, mail and keeping the computer awake.</summary>
public sealed class Automation : IAsyncDisposable
{
    readonly TorrentSession session;
    readonly CancellationTokenSource stop = new();
    readonly Dictionary<string, (long Length, DateTime Written)> pending = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> refused = new(StringComparer.OrdinalIgnoreCase);
    readonly WakeLock wake = new();
    Task loop = Task.CompletedTask;

    public Automation(TorrentSession session)
    {
        this.session = session;
        session.TorrentAdded += t => RunCommand(session.Settings.RunOnAdded, t);
        session.TorrentFinished += OnFinished;
        session.Updated += KeepAwake;
    }

    public void Start() => loop = WatchAsync();

    void OnFinished(TorrentSnapshot torrent)
    {
        RunCommand(session.Settings.RunOnFinished, torrent);
        if (session.Settings.MailEnabled)
            _ = SendMailAsync($"Finished: {torrent.Name}", $"{torrent.Name}\n\nSize: {torrent.Size:N0} bytes\nSaved in: {torrent.SavePath}\nTime active: {torrent.ActiveTime:d\\.hh\\:mm\\:ss}\n");
    }

    async Task SendMailAsync(string subject, string body)
    {
        try
        {
            await SendTestMailAsync(subject, body).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"The mail notification was not sent: {ex.Message}");
        }
    }

    /// <summary>Sends a message and lets the caller see what went wrong.</summary>
    public Task SendTestMailAsync(string subject = "Test message", string body = "Mail notifications are working.")
        => Smtp.SendAsync(session.Network, session.Settings, subject, body, stop.Token);

    void KeepAwake()
    {
        var s = session.Settings;
        wake.Set((s.PreventSleepDownloading || s.PreventSleepSeeding) && session.Torrents.Any(t => t.IsRunning && (t.IsComplete ? s.PreventSleepSeeding : s.PreventSleepDownloading)));
    }

    // ---- Commands ---------------------------------------------------------------------------------------------

    /// <summary>Placeholders understood in the "run a program" settings.</summary>
    public static readonly IReadOnlyDictionary<string, string> Placeholders = new Dictionary<string, string>
    {
        ["%N"] = "Torrent name", ["%L"] = "Category", ["%G"] = "Tags, separated by commas", ["%F"] = "Content path", ["%D"] = "Save path",
        ["%Z"] = "Size in bytes", ["%T"] = "Current tracker", ["%I"] = "Info hash (v1)", ["%J"] = "Info hash (v2)", ["%K"] = "Torrent ID",
    };

    static void RunCommand(string template, TorrentSnapshot torrent)
    {
        if (string.IsNullOrWhiteSpace(template))
            return;
        try
        {
            var parts = BuildCommand(template, torrent);
            var start = new ProcessStartInfo(parts[0]) { UseShellExecute = false, CreateNoWindow = false };
            foreach (var argument in parts.Skip(1))
                start.ArgumentList.Add(argument);
            Process.Start(start)?.Dispose();
            Log.Info($"Started {Path.GetFileName(parts[0])} for \"{torrent.Name}\"");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or IOException)
        {
            Log.Error($"The program for \"{torrent.Name}\" did not start: {ex.Message}");
        }
    }

    /// <summary>
    /// Splits the template first and fills it in afterwards, so a torrent's name can never add arguments. Batch files are read by
    /// cmd.exe, which interprets more than quotes, so those also lose its special characters.
    /// </summary>
    internal static List<string> BuildCommand(string template, TorrentSnapshot t)
    {
        var parts = Split(template);
        if (parts.Count == 0)
            throw new ArgumentException("There is no program to run.");
        var batch = Path.GetExtension(parts[0]).ToLowerInvariant() is ".bat" or ".cmd";
        for (var i = 1; i < parts.Count; i++)
        {
            var text = new StringBuilder();
            for (var c = 0; c < parts[i].Length; c++)
            {
                var value = parts[i][c] != '%' || c + 1 == parts[i].Length ? null : parts[i][c + 1] switch
                {
                    'N' => t.Name, 'L' => t.Category, 'G' => string.Join(',', t.Tags), 'F' => t.ContentPath, 'D' => t.SavePath, 'Z' => t.TotalSize.ToString(),
                    'T' => t.Tracker, 'I' => t.HashV1 ?? "", 'J' => t.HashV2 ?? "", 'K' => t.Id, _ => null,
                };
                if (value is null)
                {
                    text.Append(parts[i][c]);
                    continue;
                }
                c++;
                foreach (var ch in value)
                    text.Append(ch == '"' || (batch && "&|<>^%!()\r\n".Contains(ch)) ? '_' : ch);
            }
            parts[i] = text.ToString();
        }
        return parts;
    }

    static List<string> Split(string command)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        bool quoted = false, any = false;
        foreach (var c in command)
        {
            if (c == '"')
                (quoted, any) = (!quoted, true);
            else if (c == ' ' && !quoted)
            {
                if (any)
                    parts.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else
            {
                current.Append(c);
                any = true;
            }
        }
        if (any)
            parts.Add(current.ToString());
        return parts;
    }

    // ---- Watched folders --------------------------------------------------------------------------------------

    async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                foreach (var folder in session.Settings.WatchFolders)
                    await ScanAsync(folder).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal async Task ScanAsync(WatchFolder folder)
    {
        List<FileInfo> files;
        try
        {
            files = [.. new DirectoryInfo(folder.Path).EnumerateFiles().Where(f => f.Extension.ToLowerInvariant() is ".torrent" or ".magnet")];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return; // an unplugged drive is not worth a message every five seconds
        }
        foreach (var file in files.Where(f => !refused.Contains(f.FullName)))
        {
            // Wait until the size has settled, or a file that is still being copied would be read half finished.
            var state = (file.Length, file.LastWriteTimeUtc);
            if (!pending.TryGetValue(file.FullName, out var before) || before != state)
            {
                pending[file.FullName] = state;
                continue;
            }
            pending.Remove(file.FullName);
            var options = new AddOptions { Category = folder.Category, SavePath = folder.SavePath.Length > 0 ? folder.SavePath : null };
            try
            {
                if (file.Extension.Equals(".torrent", StringComparison.OrdinalIgnoreCase))
                    await session.AddFileAsync(await File.ReadAllBytesAsync(file.FullName, stop.Token).ConfigureAwait(false), options).ConfigureAwait(false);
                else
                    await AddLinksAsync(await File.ReadAllLinesAsync(file.FullName, stop.Token).ConfigureAwait(false), options).ConfigureAwait(false);
                file.Delete();
            }
            catch (DuplicateTorrentException)
            {
                file.Delete();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                refused.Add(file.FullName);
                Log.Warn($"\"{file.Name}\" in a watched folder could not be added: {ex.Message}");
            }
        }
    }

    async Task AddLinksAsync(string[] lines, AddOptions options)
    {
        var links = lines.Select(l => l.Trim()).Where(l => l.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)).ToList();
        if (links.Count == 0)
            throw new FormatException("It has no magnet links.");
        foreach (var link in links)
        {
            try
            {
                await session.AddMagnetAsync(link, options).ConfigureAwait(false);
            }
            catch (DuplicateTorrentException)
            {
                // Already here. The remaining links still count.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        session.Updated -= KeepAwake;
        session.TorrentFinished -= OnFinished;
        await stop.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
        wake.Dispose();
    }
}
