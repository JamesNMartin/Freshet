using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace WinTorrent.Core.Rss;

public sealed class RssArticle
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Link { get; set; } = "";
    public string TorrentUrl { get; set; } = "";
    public string Author { get; set; } = "";
    public string Category { get; set; } = "";
    public DateTimeOffset Date { get; set; }
    public bool Read { get; set; }
}

/// <summary>Reads RSS 0.9x, 1.0 and 2.0 as well as Atom. Feeds in the wild are loose with namespaces, so only local names are compared.</summary>
public static partial class FeedParser
{
    public static (string Title, List<RssArticle> Articles) Parse(byte[] content)
    {
        using var stream = new MemoryStream(content);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false, MaxCharactersInDocument = 64 << 20 };
        using var reader = XmlReader.Create(stream, settings);
        XElement root;
        try
        {
            root = XDocument.Load(reader).Root ?? throw new FormatException("The feed is empty.");
        }
        catch (XmlException ex)
        {
            throw new FormatException($"This address did not return a feed ({ex.Message}).", ex);
        }
        return root.Name.LocalName.ToLowerInvariant() switch
        {
            "rss" or "rdf" => ParseRss(root),
            "feed" => ParseAtom(root),
            _ => throw new FormatException("This address did not return an RSS or Atom feed."),
        };
    }

    static (string, List<RssArticle>) ParseRss(XElement root)
    {
        var channel = Child(root, "channel") ?? root;
        var items = channel.Elements().Concat(root.Elements()).Where(e => e.Name.LocalName == "item").Distinct();
        var articles = new List<RssArticle>();
        foreach (var item in items)
        {
            var link = Text(item, "link");
            var guid = Text(item, "guid");
            var torrent = "";
            foreach (var enclosure in item.Elements().Where(e => e.Name.LocalName == "enclosure"))
            {
                var url = (string?)enclosure.Attribute("url") ?? "";
                var type = (string?)enclosure.Attribute("type") ?? "";
                if (type.Contains("bittorrent", StringComparison.OrdinalIgnoreCase) || LooksLikeTorrent(url) || torrent.Length == 0)
                    torrent = url;
            }
            var magnet = item.Descendants().Where(e => e.Name.LocalName is "magnetURI" or "magneturi").Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0)
                ?? item.Descendants().Where(e => e.Name.LocalName == "attr" && (string?)e.Attribute("name") == "magneturl").Select(e => (string?)e.Attribute("value")).FirstOrDefault();
            if (torrent.Length == 0)
                torrent = magnet ?? (IsMagnet(guid) ? guid : link);
            articles.Add(Finish(new RssArticle
            {
                Id = guid,
                Title = Text(item, "title"),
                Description = Text(item, "encoded") is { Length: > 0 } full ? full : Text(item, "description"),
                Link = IsMagnet(link) ? "" : link,
                TorrentUrl = torrent,
                Author = Text(item, "author") is { Length: > 0 } author ? author : Text(item, "creator"),
                Category = Text(item, "category"),
                Date = ParseDate(Text(item, "pubDate") is { Length: > 0 } date ? date : Text(item, "date")),
            }));
        }
        return (Text(channel, "title"), articles);
    }

    static (string, List<RssArticle>) ParseAtom(XElement root)
    {
        var baseUri = (string?)root.Attribute(XNamespace.Xml + "base");
        var articles = new List<RssArticle>();
        foreach (var entry in root.Elements().Where(e => e.Name.LocalName == "entry"))
        {
            string link = "", torrent = "";
            foreach (var node in entry.Elements().Where(e => e.Name.LocalName == "link"))
            {
                var href = Absolute((string?)node.Attribute("href") ?? node.Value, baseUri);
                var type = (string?)node.Attribute("type") ?? "";
                if (IsMagnet(href) || type.Contains("bittorrent", StringComparison.OrdinalIgnoreCase) || (string?)node.Attribute("rel") == "enclosure")
                    torrent = href;
                else if (link.Length == 0 || (string?)node.Attribute("rel") is null or "alternate")
                    link = href;
            }
            articles.Add(Finish(new RssArticle
            {
                Id = Text(entry, "id"),
                Title = Text(entry, "title"),
                Description = Text(entry, "content") is { Length: > 0 } content ? content : Text(entry, "summary"),
                Link = link,
                TorrentUrl = torrent.Length > 0 ? torrent : link,
                Author = Child(entry, "author") is { } author ? Text(author, "name") : "",
                Date = ParseDate(Text(entry, "published") is { Length: > 0 } date ? date : Text(entry, "updated")),
            }));
        }
        return (Text(root, "title"), articles);
    }

    static RssArticle Finish(RssArticle article)
    {
        article.Title = WebUtility.HtmlDecode(article.Title).ReplaceLineEndings(" ").Trim();
        if (article.Id.Length == 0)
            article.Id = article.TorrentUrl.Length > 0 ? article.TorrentUrl
                : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(article.Title + article.Link)))[..32];
        return article;
    }

    static string Absolute(string href, string? baseUri)
        => baseUri is not null && Uri.TryCreate(baseUri, UriKind.Absolute, out var root) && Uri.TryCreate(root, href, out var full) ? full.ToString() : href.Trim();

    static XElement? Child(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    /// <summary>Un-prefixed elements win: "itunes:title" must not shadow "title".</summary>
    static string Text(XElement parent, string name)
        => parent.Elements().Where(e => e.Name.LocalName == name).OrderBy(e => e.Name.Namespace == parent.Name.Namespace ? 0 : 1).FirstOrDefault()?.Value.Trim() ?? "";

    static bool IsMagnet(string text) => text.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase);
    static bool LooksLikeTorrent(string url) => IsMagnet(url) || url.Contains(".torrent", StringComparison.OrdinalIgnoreCase);

    /// <summary>RSS dates are RFC 822, with named zones that .NET does not understand; Atom's are ISO 8601.</summary>
    internal static DateTimeOffset ParseDate(string text)
    {
        text = text.Trim();
        var zone = NamedZone().Match(text);
        if (zone.Success)
        {
            var hours = zone.Value.ToUpperInvariant() switch
            {
                "EDT" => -4, "EST" => -5, "CDT" => -5, "CST" => -6, "MDT" => -6, "MST" => -7, "PDT" => -7, "PST" => -8, "CET" => 1, "CEST" => 2, _ => 0,
            };
            text = text[..zone.Index] + $"{(hours < 0 ? '-' : '+')}{Math.Abs(hours):00}:00";
        }
        text = NumericZone().Replace(text, "$1:$2");
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            return date;
        var comma = text.IndexOf(','); // a wrong weekday name makes the strict parser refuse the whole date
        return comma >= 0 && DateTimeOffset.TryParse(text[(comma + 1)..], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date) ? date : DateTimeOffset.Now;
    }

    [GeneratedRegex(@"(?<=\d\s)(UTC|GMT|UT|Z|EDT|EST|CDT|CST|MDT|MST|PDT|PST|CET|CEST)$", RegexOptions.IgnoreCase)]
    private static partial Regex NamedZone();

    [GeneratedRegex(@"([+-]\d{2})(\d{2})$")]
    private static partial Regex NumericZone();
}
