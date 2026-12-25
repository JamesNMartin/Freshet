using System.ComponentModel;
using WinTorrent.Core.Session;

namespace WinTorrent.App.Views;

public sealed partial class FilterRow(string key, string label, string glyph, Func<TorrentSnapshot, bool> matches, bool custom = false) : INotifyPropertyChanged
{
    static readonly PropertyChangedEventArgs CountChanged = new(nameof(Count));

    public string Key { get; } = key;
    public string Label { get; } = label;
    public string Glyph { get; } = glyph;
    /// <summary>Made by the user, so it can be edited and removed.</summary>
    public bool Custom { get; } = custom;
    public Func<TorrentSnapshot, bool> Matches { get; } = matches;
    public int Count { get; private set; }
    public override string ToString() => $"{Label}, {Count}"; // read out by screen readers
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Recount(IReadOnlyList<TorrentSnapshot> torrents)
    {
        var count = torrents.Count(Matches);
        if (count == Count)
            return;
        Count = count;
        PropertyChanged?.Invoke(this, CountChanged);
    }

    public static List<FilterRow> Statuses() =>
    [
        new("all", "All", "\uE8FD", _ => true),
        new("downloading", "Downloading", "\uE896", t => !t.IsComplete && t.IsRunning),
        new("seeding", "Seeding", "\uE898", t => t.IsComplete && t.IsRunning),
        new("finished", "Finished", "\uE73E", t => t.IsComplete),
        new("running", "Running", "\uE768", t => t.IsRunning),
        new("stopped", "Stopped", "\uE769", t => !t.IsRunning),
        new("active", "Active", "\uE945", t => t.IsActive),
        new("inactive", "Inactive", "\uE708", t => !t.IsActive),
        new("stalled", "Stalled", "\uE916", t => t.Status is TorrentStatus.StalledDownloading or TorrentStatus.StalledSeeding),
        new("stalled-up", "Stalled seeding", "\uE898", t => t.Status is TorrentStatus.StalledSeeding),
        new("stalled-down", "Stalled downloading", "\uE896", t => t.Status is TorrentStatus.StalledDownloading),
        new("checking", "Checking", "\uE895", t => t.Status is TorrentStatus.Checking),
        new("moving", "Moving", "\uE8DE", t => t.Status is TorrentStatus.Moving),
        new("errors", "With errors", "\uE7BA", t => t.Status is TorrentStatus.Errored or TorrentStatus.MissingFiles),
    ];
}
