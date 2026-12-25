using System.ComponentModel;
using Microsoft.UI.Xaml.Media;
using WinTorrent.Core.Session;

namespace WinTorrent.App.Views;

/// <summary>One line in the list. It stays the same object while its torrent changes, so selection and scrolling survive.</summary>
public sealed partial class TorrentRow(TorrentSnapshot t) : INotifyPropertyChanged
{
    static readonly PropertyChangedEventArgs Everything = new(null);

    public TorrentSnapshot T { get; private set; } = t;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(TorrentSnapshot next)
    {
        if (ReferenceEquals(next, T) || next.Equals(T))
            return;
        T = next;
        PropertyChanged?.Invoke(this, Everything);
    }

    /// <summary>For colours that depend on the theme.</summary>
    public void Repaint() => PropertyChanged?.Invoke(this, Everything);

    public override string ToString() => $"{Name}, {Status}, {ProgressText}"; // read out by screen readers
    public string Queue => T.QueuePosition > 0 ? T.QueuePosition.ToString() : "";
    public string Name => T.Name;
    public string Glyph => Format.Icon(T.Status).Glyph;
    public Brush GlyphBrush => App.Brush(Format.Icon(T.Status).Brush);
    public string Size => T.HasMetadata ? Format.Size(T.Size) : "";
    public string TotalSize => T.HasMetadata ? Format.Size(T.TotalSize) : "";
    public double Progress => T.Progress * 100;
    public string ProgressText => Format.Percent(T.Progress);
    public string Status => Format.Status(T);
    public string Seeds => Format.Counted(T.Seeds, T.SwarmSeeds);
    public string Peers => Format.Counted(T.Leeches, T.SwarmLeeches);
    public string Down => Format.Speed(T.DownloadSpeed);
    public string Up => Format.Speed(T.UploadSpeed);
    public string Eta => T.IsComplete || !T.IsRunning ? "" : T.Eta is null ? "∞" : Format.Time(T.Eta);
    public string Ratio => Format.Ratio(T.Ratio);
    public string Availability => T.Availability > 0 ? T.Availability.ToString("0.00") : "";
    public string Category => T.Category;
    public string Tags => string.Join(", ", T.Tags);
    public string Added => Format.Date(T.AddedOn);
    public string Completed => Format.Date(T.CompletedOn);
    public string Tracker => T.Tracker;
    public string DownLimit => Format.Limit(T.DownloadLimit);
    public string UpLimit => Format.Limit(T.UploadLimit);
    public string Downloaded => Format.Size(T.Downloaded);
    public string Uploaded => Format.Size(T.Uploaded);
    public string SessionDownloaded => Format.Size(T.SessionDownloaded);
    public string SessionUploaded => Format.Size(T.SessionUploaded);
    public string Remaining => Format.Size(T.Remaining);
    public string ActiveTime => Format.Time(T.ActiveTime);
    public string SeedingTime => Format.Time(T.SeedingTime);
    public string SavePath => T.SavePath;
    public string LastActivity => Format.Date(T.LastActivity);
    public string LastSeen => Format.Date(T.LastSeenComplete);
    public string Hash => T.Id;
    public string Private => T.Private ? "Yes" : "No";
}

public sealed record Column(string Key, string Header, double Width, bool Shown, bool Right, Func<TorrentSnapshot, IComparable?> Sort)
{
    public static readonly IReadOnlyList<Column> All =
    [
        new("Queue", "#", 48, true, true, t => t.QueuePosition == 0 ? int.MaxValue : t.QueuePosition),
        new("Name", "Name", 270, true, false, t => t.Name),
        new("Size", "Size", 84, true, true, t => t.Size),
        new("Progress", "Progress", 130, true, false, t => t.Progress),
        new("Status", "Status", 128, true, false, t => t.Status),
        new("Seeds", "Seeds", 72, true, true, t => t.Seeds * 100000L + t.SwarmSeeds),
        new("Peers", "Peers", 72, true, true, t => t.Leeches * 100000L + t.SwarmLeeches),
        new("Down", "Down speed", 112, true, true, t => t.DownloadSpeed),
        new("Up", "Up speed", 112, true, true, t => t.UploadSpeed),
        new("Eta", "Time left", 88, true, true, t => t.Eta ?? TimeSpan.MaxValue),
        new("Ratio", "Ratio", 64, true, true, t => t.Ratio),
        new("Category", "Category", 110, true, false, t => t.Category),
        new("Tags", "Tags", 110, true, false, t => string.Join(", ", t.Tags)),
        new("Added", "Added", 140, true, false, t => t.AddedOn),
        new("Completed", "Finished", 140, false, false, t => t.CompletedOn ?? DateTimeOffset.MinValue),
        new("Availability", "Availability", 90, false, true, t => t.Availability),
        new("Tracker", "Tracker", 180, false, false, t => t.Tracker),
        new("DownLimit", "Down limit", 104, false, true, t => t.DownloadLimit),
        new("UpLimit", "Up limit", 104, false, true, t => t.UploadLimit),
        new("Downloaded", "Downloaded", 96, false, true, t => t.Downloaded),
        new("Uploaded", "Uploaded", 96, false, true, t => t.Uploaded),
        new("SessionDownloaded", "Downloaded this session", 160, false, true, t => t.SessionDownloaded),
        new("SessionUploaded", "Uploaded this session", 150, false, true, t => t.SessionUploaded),
        new("Remaining", "Remaining", 96, false, true, t => t.Remaining),
        new("TotalSize", "Total size", 96, false, true, t => t.TotalSize),
        new("ActiveTime", "Time active", 96, false, true, t => t.ActiveTime),
        new("SeedingTime", "Time seeding", 100, false, true, t => t.SeedingTime),
        new("SavePath", "Save path", 220, false, false, t => t.SavePath),
        new("LastActivity", "Last activity", 140, false, false, t => t.LastActivity ?? DateTimeOffset.MinValue),
        new("LastSeen", "Last seen complete", 140, false, false, t => t.LastSeenComplete ?? DateTimeOffset.MinValue),
        new("Hash", "Info hash", 300, false, false, t => t.Id),
        new("Private", "Private", 72, false, false, t => t.Private),
    ];
}
