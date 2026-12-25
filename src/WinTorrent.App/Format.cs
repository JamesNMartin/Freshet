using WinTorrent.Core.Session;

namespace WinTorrent.App;

/// <summary>Numbers and states as people read them.</summary>
public static class Format
{
    static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];

    public static string Size(long bytes)
    {
        if (bytes < 0)
            return "";
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value.ToString(value < 10 ? "0.00" : "0.0")} {Units[unit]}";
    }

    public static string Speed(long bytes, bool blankZero = true) => bytes <= 0 && blankZero ? "" : Size(Math.Max(0, bytes)) + "/s";
    public static string Limit(int kib) => kib <= 0 ? "No limit" : Speed(kib * 1024L);
    public static string Percent(double fraction) => fraction >= 1 ? "100%" : $"{Math.Floor(Math.Clamp(fraction, 0, 1) * 1000) / 10:0.0}%";
    public static string Ratio(double ratio) => ratio < 0 || double.IsInfinity(ratio) ? "∞" : double.IsNaN(ratio) ? "" : ratio.ToString("0.00");
    public static string Date(DateTimeOffset? time) => time is { } t ? t.LocalDateTime.ToString("g") : "";

    public static string Time(TimeSpan? time) => time switch
    {
        null => "",
        { TotalDays: >= 100 } => "∞",
        { TotalDays: >= 1 } t => $"{(int)t.TotalDays}d {t.Hours}h",
        { TotalHours: >= 1 } t => $"{t.Hours}h {t.Minutes}m",
        { TotalMinutes: >= 1 } t => $"{t.Minutes}m {t.Seconds}s",
        { } t => $"{t.Seconds}s",
    };

    public static string Counted(int connected, int swarm) => swarm > 0 ? $"{connected} ({swarm})" : connected.ToString();
    public static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

    public static string Status(TorrentSnapshot t) => t.Status switch
    {
        TorrentStatus.FetchingMetadata => "Fetching details",
        TorrentStatus.Downloading => t.Forced ? "Downloading (forced)" : "Downloading",
        TorrentStatus.StalledDownloading => "Waiting for peers",
        TorrentStatus.QueuedDownload or TorrentStatus.QueuedSeeding => "Queued",
        TorrentStatus.Seeding => t.Forced ? "Seeding (forced)" : "Seeding",
        TorrentStatus.StalledSeeding => "Seeding, idle",
        TorrentStatus.Checking => "Checking",
        TorrentStatus.Moving => "Moving",
        TorrentStatus.Stopped => "Stopped",
        TorrentStatus.Completed => "Finished",
        TorrentStatus.MissingFiles => "Files missing",
        TorrentStatus.Blocked => "On hold, no VPN",
        _ => "Error",
    };

    /// <summary>Segoe Fluent Icons. The shape differs for every state, so colour is never the only cue.</summary>
    public static (string Glyph, string Brush) Icon(TorrentStatus status) => status switch
    {
        TorrentStatus.Downloading => ("\uE896", "AccentTextFillColorPrimaryBrush"),
        TorrentStatus.StalledDownloading => ("\uE896", "TextFillColorTertiaryBrush"),
        TorrentStatus.FetchingMetadata => ("\uE946", "AccentTextFillColorPrimaryBrush"),
        TorrentStatus.Seeding => ("\uE898", "GoodBrush"),
        TorrentStatus.StalledSeeding => ("\uE898", "TextFillColorTertiaryBrush"),
        TorrentStatus.QueuedDownload or TorrentStatus.QueuedSeeding => ("\uE823", "TextFillColorSecondaryBrush"),
        TorrentStatus.Checking => ("\uE895", "TextFillColorSecondaryBrush"),
        TorrentStatus.Moving => ("\uE8DE", "TextFillColorSecondaryBrush"),
        TorrentStatus.Completed => ("\uE73E", "GoodBrush"),
        TorrentStatus.Stopped => ("\uE769", "TextFillColorSecondaryBrush"),
        TorrentStatus.Blocked => ("\uE72E", "CautionBrush"),
        _ => ("\uE7BA", "BadBrush"),
    };
}
