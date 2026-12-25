using MonoTorrent.Client;

namespace WinTorrent.Core.Session;

public enum TorrentStatus
{
    FetchingMetadata, Downloading, StalledDownloading, QueuedDownload,
    Seeding, StalledSeeding, QueuedSeeding,
    Checking, Moving, Stopped, Completed, MissingFiles, Errored, Blocked,
}

public enum FilePriority { Skip = 0, Low = 1, Normal = 4, High = 6, Maximum = 7 }

/// <summary>What is saved about a torrent between runs.</summary>
public sealed class TorrentRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Magnet { get; set; }
    public string SavePath { get; set; } = "";
    /// <summary>Where unfinished data lives, or null when it is written straight to <see cref="SavePath"/>.</summary>
    public string? IncompletePath { get; set; }
    /// <summary>Folder that wraps the content below the save path, or empty.</summary>
    public string RootFolder { get; set; } = "";
    public ContentLayout Layout { get; set; }
    public string Category { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public bool Stopped { get; set; }
    public bool Forced { get; set; }
    public bool Sequential { get; set; }
    public bool EdgesFirst { get; set; }
    public bool SuperSeeding { get; set; }
    public bool AutoManaged { get; set; }
    public StopCondition StopCondition { get; set; }
    public int QueuePosition { get; set; }
    public int DownloadLimit { get; set; }
    public int UploadLimit { get; set; }
    /// <summary>Null follows the global setting; negative means unlimited.</summary>
    public double? RatioLimit { get; set; }
    public int? SeedingMinutesLimit { get; set; }
    public int? InactiveMinutesLimit { get; set; }
    public ShareLimitAction? ShareAction { get; set; }
    public DateTimeOffset AddedOn { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? CompletedOn { get; set; }
    public DateTimeOffset? LastActivity { get; set; }
    public DateTimeOffset? LastSeenComplete { get; set; }
    public long Downloaded { get; set; }
    public long Uploaded { get; set; }
    public long ActiveSeconds { get; set; }
    public long SeedingSeconds { get; set; }
    public string? Comment { get; set; }
    public Dictionary<int, FilePriority> Priorities { get; set; } = [];
    public Dictionary<int, string> RenamedFiles { get; set; } = [];
    public List<string>? Trackers { get; set; }
}

public sealed record TrackerInfo(string Url, int Tier, string Status, int Seeds, int Leeches, int Downloads, string Message, TimeSpan? NextAnnounce);

public sealed record PeerRow(string Address, int Port, string Client, string Flags, string Connection, double Progress, long DownloadSpeed, long UploadSpeed,
    long Downloaded, long Uploaded, string Country, string HostName)
{
    /// <summary>The country in words, or the bare code if Windows does not know it.</summary>
    public string CountryName
    {
        get
        {
            try
            {
                return Country.Length == 0 ? "" : new System.Globalization.RegionInfo(Country).EnglishName;
            }
            catch (ArgumentException)
            {
                return Country;
            }
        }
    }
}

public sealed record FileRow(int Index, string Path, long Size, double Progress, FilePriority Priority, double Availability);

/// <summary>An immutable view of one torrent, rebuilt every second and shared by the window and the web interface.</summary>
public sealed record TorrentSnapshot
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? HashV1 { get; init; }
    public string? HashV2 { get; init; }
    public TorrentStatus Status { get; init; }
    public bool Forced { get; init; }
    public string? Error { get; init; }
    /// <summary>Selected bytes, against every byte in <see cref="TotalSize"/>.</summary>
    public long Size { get; init; }
    public long TotalSize { get; init; }
    public double Progress { get; init; }
    public long Remaining { get; init; }
    public long DownloadSpeed { get; init; }
    public long UploadSpeed { get; init; }
    public long Downloaded { get; init; }
    public long Uploaded { get; init; }
    public long SessionDownloaded { get; init; }
    public long SessionUploaded { get; init; }
    public int Seeds { get; init; }
    public int SwarmSeeds { get; init; }
    public int Leeches { get; init; }
    public int SwarmLeeches { get; init; }
    public double Ratio { get; init; }
    public double Availability { get; init; }
    public TimeSpan? Eta { get; init; }
    /// <summary>Counted from 1.</summary>
    public int QueuePosition { get; init; }
    public string Category { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = [];
    public DateTimeOffset AddedOn { get; init; }
    public DateTimeOffset? CompletedOn { get; init; }
    public DateTimeOffset? LastActivity { get; init; }
    public DateTimeOffset? LastSeenComplete { get; init; }
    public DateTime? CreatedOn { get; init; }
    public string Tracker { get; init; } = "";
    public IReadOnlyList<string> TrackerHosts { get; init; } = [];
    public bool TrackerFailed { get; init; }
    public bool TrackerWarned { get; init; }
    public int DownloadLimit { get; init; }
    public int UploadLimit { get; init; }
    public double? RatioLimit { get; init; }
    public int? SeedingMinutesLimit { get; init; }
    public int? InactiveMinutesLimit { get; init; }
    public ShareLimitAction? ShareAction { get; init; }
    public TimeSpan ActiveTime { get; init; }
    public TimeSpan SeedingTime { get; init; }
    public string SavePath { get; init; } = "";
    public string? IncompletePath { get; init; }
    public string ContentPath { get; init; } = "";
    public string Comment { get; init; } = "";
    public string CreatedBy { get; init; } = "";
    public bool Private { get; init; }
    public bool HasMetadata { get; init; }
    public bool Sequential { get; init; }
    public bool EdgesFirst { get; init; }
    public bool SuperSeeding { get; init; }
    public bool AutoManaged { get; init; }
    public int PieceCount { get; init; }
    public int PieceSize { get; init; }
    public int PiecesHave { get; init; }
    public int HashFails { get; init; }
    public int Connections { get; init; }
    public string Magnet { get; init; } = "";

    public bool IsComplete => HasMetadata && Progress >= 1;
    public bool IsRunning => Status is not (TorrentStatus.Stopped or TorrentStatus.Completed or TorrentStatus.MissingFiles or TorrentStatus.Errored);
    public bool IsActive => DownloadSpeed > 0 || UploadSpeed > 0;
}

/// <summary>A live torrent: the saved record plus the engine object currently serving it.</summary>
sealed class TorrentItem(TorrentRecord record)
{
    public TorrentRecord Record { get; } = record;
    public TorrentManager? Manager { get; set; }
    public TorrentSnapshot Snapshot { get; set; } = new() { Id = record.Id, Name = record.Name };

    /// <summary>Held by anything that changes the engine state of this torrent.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public bool Moving { get; set; }
    public bool Checking { get; set; }
    public bool MissingFiles { get; set; }
    public bool Queued { get; set; }
    public bool Finished { get; set; }
    public bool SawMetadata { get; set; }
    public bool Removed { get; set; }
    public string? Problem { get; set; }
    public List<MonoTorrent.PeerInfo> PeersToRestore { get; set; } = [];
    public long LastReceived { get; set; }
    public long LastSent { get; set; }
    public long SessionReceived { get; set; }
    public long SessionSent { get; set; }
    public long SlowSince { get; set; }
    public double Availability { get; set; }
    public double SmoothedSpeed { get; set; }
    public bool Dirty { get; set; }

    public bool Complete => Manager is { HasMetadata: true } m && m.PartialProgress >= 100;
}
