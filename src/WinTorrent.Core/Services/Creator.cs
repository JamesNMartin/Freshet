using MonoTorrent;

namespace WinTorrent.Core.Services;

public sealed record CreateOptions
{
    public required string Source { get; init; }
    public TorrentType Format { get; init; } = TorrentType.V1V2Hybrid;
    /// <summary>Bytes, or zero to choose from the size of the content.</summary>
    public int PieceSize { get; init; }
    public bool Private { get; init; }
    /// <summary>One address per line; an empty line starts the next tier.</summary>
    public string Trackers { get; init; } = "";
    public string WebSeeds { get; init; } = "";
    public string Comment { get; init; } = "";
    public string SourceTag { get; init; } = "";
}

public static class Creator
{
    public static async Task<byte[]> CreateAsync(CreateOptions options, IProgress<double>? progress, CancellationToken token)
    {
        if (!File.Exists(options.Source) && !Directory.Exists(options.Source))
            throw new FileNotFoundException("Choose a file or folder that exists.");
        var creator = new TorrentCreator(options.Format) { Private = options.Private, Comment = options.Comment, CreatedBy = "WinTorrent 0.1" };
        if (options.PieceSize > 0)
            creator.PieceLength = options.PieceSize;
        foreach (var tier in ParseTiers(options.Trackers))
            creator.Announces.Add(tier);
        foreach (var seed in options.WebSeeds.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            creator.GetrightHttpSeeds.Add(seed);
        if (options.SourceTag.Length > 0)
            creator.SetCustomSecure("source", new MonoTorrent.BEncoding.BEncodedString(options.SourceTag)); // gives private trackers their own info hash
        creator.Hashed += (_, e) => progress?.Report(e.OverallCompletion / 100);
        return (await creator.CreateAsync(new TorrentFileSource(options.Source), token).ConfigureAwait(false)).Encode();
    }

    public static List<List<string>> ParseTiers(string text)
    {
        var tiers = new List<List<string>> { new() };
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.Length > 0)
                tiers[^1].Add(line);
            else if (tiers[^1].Count > 0)
                tiers.Add([]);
        }
        tiers.RemoveAll(t => t.Count == 0);
        return tiers;
    }
}
