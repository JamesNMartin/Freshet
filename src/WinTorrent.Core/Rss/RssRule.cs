using System.Globalization;
using System.Text.RegularExpressions;

namespace WinTorrent.Core.Rss;

/// <summary>Decides which articles are downloaded without being asked.</summary>
public sealed partial class RssRule
{
    static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; }
    /// <summary>Space-separated words that must all appear; "|" separates alternatives. A regular expression when <see cref="UseRegex"/> is set.</summary>
    public string MustContain { get; set; } = "";
    public string MustNotContain { get; set; } = "";
    public bool UseRegex { get; set; }
    /// <summary>Season and episodes, such as "1x2;8-15;30-".</summary>
    public string EpisodeFilter { get; set; } = "";
    /// <summary>Skips an episode that this rule has already downloaded.</summary>
    public bool SmartFilter { get; set; }
    public List<string> Feeds { get; set; } = [];
    public int IgnoreDays { get; set; }
    public DateTimeOffset? LastMatch { get; set; }
    public string Category { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public string SavePath { get; set; } = "";
    public bool? AddStopped { get; set; }
    public ContentLayout? Layout { get; set; }
    public List<string> SeenEpisodes { get; set; } = [];

    /// <summary>Everything except the smart filter, which depends on what was downloaded before.</summary>
    public bool Matches(string title)
        => (MustContain.Length == 0 || AnyAlternative(MustContain, title))
            && (MustNotContain.Length == 0 || !AnyAlternative(MustNotContain, title))
            && MatchesEpisode(title);

    /// <summary>The full decision for a new article. Records the episode when the answer is yes.</summary>
    public bool Accept(RssArticle article, bool allowRepacks)
    {
        if (!Enabled || (IgnoreDays > 0 && LastMatch is { } last && article.Date < last.AddDays(IgnoreDays)) || !Matches(article.Title))
            return false;
        if (SmartFilter && EpisodeOf(article.Title) is { } episode)
        {
            var key = allowRepacks && Repack().IsMatch(article.Title) ? episode + "-REPACK" : episode;
            if (SeenEpisodes.Contains(key))
                return false;
            SeenEpisodes.Add(key);
            if (key != episode && !SeenEpisodes.Contains(episode))
                SeenEpisodes.Add(episode); // the original release would be a step backwards now
        }
        LastMatch = article.Date;
        return true;
    }

    bool AnyAlternative(string expression, string title)
    {
        try
        {
            if (UseRegex)
                return Regex.IsMatch(title, expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            return expression.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Any(option => option.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => WildcardMatch(word, title)));
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    static bool WildcardMatch(string word, string title)
    {
        if (word.AsSpan().IndexOfAny('*', '?') < 0)
            return title.Contains(word, StringComparison.OrdinalIgnoreCase);
        var pattern = Regex.Escape(word).Replace(@"\*", ".*").Replace(@"\?", ".");
        return Regex.IsMatch(title, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
    }

    bool MatchesEpisode(string title)
    {
        if (string.IsNullOrWhiteSpace(EpisodeFilter))
            return true;
        var split = EpisodeFilter.Split('x', 2, StringSplitOptions.TrimEntries);
        if (split.Length != 2 || !int.TryParse(split[0], out var season))
            return false;
        var found = SeasonEpisode().Match(title);
        if (!found.Success)
            return false;
        int titleSeason = Number(found.Groups["s"]), titleEpisode = Number(found.Groups["e"]);
        foreach (var part in split[1].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var range = part.Split('-', 2, StringSplitOptions.TrimEntries);
            if (!int.TryParse(range[0], out var from))
                continue;
            var match = range.Length == 1 ? titleSeason == season && titleEpisode == from
                : range[1].Length == 0 ? (titleSeason == season && titleEpisode >= from) || titleSeason > season // open-ended runs on into later seasons
                : int.TryParse(range[1], out var to) && titleSeason == season && titleEpisode >= from && titleEpisode <= to;
            if (match)
                return true;
        }
        return false;
    }

    static int Number(Group group) => int.Parse(group.ValueSpan, CultureInfo.InvariantCulture);

    /// <summary>"2x07" or "2024.03.09", whichever the title carries.</summary>
    internal static string? EpisodeOf(string title)
    {
        if (SeasonEpisode().Match(title) is { Success: true } numbered)
            return $"{Number(numbered.Groups["s"])}x{Number(numbered.Groups["e"])}";
        if (Dated().Match(title) is { Success: true } dated)
            return $"{dated.Groups["y"].Value}.{Number(dated.Groups["m"]):00}.{Number(dated.Groups["d"]):00}";
        return null;
    }

    [GeneratedRegex(@"(?<![\p{L}\d])(?:s(?<s>\d{1,4})[ ._-]?e(?<e>\d{1,4})|(?<s>\d{1,2})x(?<e>\d{1,4}))(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"(?<!\d)(?<y>(?:19|20)\d{2})[ ._-](?<m>0?[1-9]|1[0-2])[ ._-](?<d>[0-2]?\d|3[01])(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Dated();

    [GeneratedRegex(@"\b(?:repack|proper)\d?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Repack();
}
