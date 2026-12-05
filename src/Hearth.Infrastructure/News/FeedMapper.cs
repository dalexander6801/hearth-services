using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Hearth.Domain;

namespace Hearth.Infrastructure.News;

/// <summary>
/// Turns an RSS 2.0 or Atom feed into headlines. Pure: no network, no clock. A story without a title
/// is left out rather than losing the feed; a feed that is neither format throws.
/// </summary>
internal static partial class FeedMapper
{
    /// <summary>Summaries longer than this are cut at a word, so a card shows a sentence or two.</summary>
    public const int MaxSummaryLength = 280;

    /// <summary>A feed is a few dozen kilobytes; anything near this is not one.</summary>
    private const int MaxCharacters = 4_000_000;

    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Media = "http://search.yahoo.com/mrss/";
    private static readonly XNamespace DublinCore = "http://purl.org/dc/elements/1.1/";

    // The zone names RSS dates use (RFC 822); .NET reads only GMT and numeric offsets.
    private static readonly Dictionary<string, string> ZoneOffsets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UT"] = "+0000", ["Z"] = "+0000",
        ["EST"] = "-0500", ["EDT"] = "-0400",
        ["CST"] = "-0600", ["CDT"] = "-0500",
        ["MST"] = "-0700", ["MDT"] = "-0600",
        ["PST"] = "-0800", ["PDT"] = "-0700",
    };

    public static IReadOnlyList<NewsItem> Parse(string xml, string source)
    {
        ArgumentNullException.ThrowIfNull(xml);
        var root = Load(xml).Root ?? throw new InvalidDataException("The feed is empty.");
        IEnumerable<NewsItem?> items;
        if (root.Name.LocalName == "rss" && root.Name.Namespace == XNamespace.None)
        {
            items = root.Element("channel")?.Elements("item").Select(item => FromRss(item, source)) ?? [];
        }
        else if (root.Name == Atom + "feed")
        {
            items = root.Elements(Atom + "entry").Select(entry => FromAtom(entry, source));
        }
        else
        {
            throw new InvalidDataException($"Not an RSS or Atom feed: the document is <{root.Name.LocalName}>.");
        }

        return [.. items.OfType<NewsItem>()];
    }

    /// <summary>Feeds come from the internet: no DTDs (so no entity expansion or outside files), and a size cap.</summary>
    private static XDocument Load(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxCharacters,
        };
        using var text = new StringReader(xml);
        using var reader = XmlReader.Create(text, settings);
        return XDocument.Load(reader);
    }

    private static NewsItem? FromRss(XElement item, string source)
    {
        var title = Plain(item.Element("title")?.Value);
        if (title is null)
        {
            return null;
        }

        var id = Trimmed(item.Element("guid")?.Value) ?? Trimmed(item.Element("link")?.Value) ?? title;
        var date = ParseDate(item.Element("pubDate")?.Value) ?? ParseDate(item.Element(DublinCore + "date")?.Value);
        var image = MediaImage(item)
            ?? item.Elements("enclosure").Where(IsImage).Select(e => HttpsUrl(e.Attribute("url")?.Value)).FirstOrDefault(url => url is not null);
        return new NewsItem(id, title, source, Summary(item.Element("description")?.Value), date, image);
    }

    private static NewsItem? FromAtom(XElement entry, string source)
    {
        var title = Plain(entry.Element(Atom + "title")?.Value);
        if (title is null)
        {
            return null;
        }

        var link = entry.Elements(Atom + "link")
            .FirstOrDefault(l => (string?)l.Attribute("rel") is null or "alternate")?.Attribute("href")?.Value;
        var id = Trimmed(entry.Element(Atom + "id")?.Value) ?? Trimmed(link) ?? title;
        var date = ParseDate(entry.Element(Atom + "published")?.Value) ?? ParseDate(entry.Element(Atom + "updated")?.Value);
        var summary = Summary(entry.Element(Atom + "summary")?.Value ?? entry.Element(Atom + "content")?.Value);
        var image = MediaImage(entry)
            ?? entry.Elements(Atom + "link")
                .Where(l => (string?)l.Attribute("rel") == "enclosure" && IsImage(l))
                .Select(l => HttpsUrl(l.Attribute("href")?.Value))
                .FirstOrDefault(url => url is not null);
        return new NewsItem(id, title, source, summary, date, image);
    }

    /// <summary>Media RSS: a thumbnail, else an image in media:content (also inside media:group).</summary>
    private static string? MediaImage(XElement item)
    {
        var thumbnails = item.Descendants(Media + "thumbnail").Select(t => HttpsUrl(t.Attribute("url")?.Value));
        var contents = item.Descendants(Media + "content")
            .Where(c => (string?)c.Attribute("medium") == "image" || IsImage(c))
            .Select(c => HttpsUrl(c.Attribute("url")?.Value));
        return thumbnails.Concat(contents).FirstOrDefault(url => url is not null);
    }

    private static bool IsImage(XElement element) =>
        ((string?)element.Attribute("type"))?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Only https pictures: the panel loads them itself, and must not mix in plain http.</summary>
    private static string? HttpsUrl(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? Larger(uri) : null;

    /// <summary>The width the panel asks BBC's image server for: the News screen's lead story is about 900 px wide.</summary>
    internal const int BbcPictureWidth = 800;

    /// <summary>
    /// BBC feeds list 240 px pictures, too small for the lead story. Its image server
    /// (ichef.bbci.co.uk) takes the width in the path, so ask it for a larger copy of the same one.
    /// Every other picture is used as the feed gives it.
    /// </summary>
    private static string Larger(Uri picture) =>
        picture.Host == "ichef.bbci.co.uk"
            ? BbcWidth().Replace(picture.AbsoluteUri, $"/ace/$1/{BbcPictureWidth}/", 1)
            : picture.AbsoluteUri;

    [GeneratedRegex("/ace/(standard|ws)/[0-9]{2,4}/")]
    private static partial Regex BbcWidth();

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Text as the panel shows it: tags removed, entities decoded, runs of white space made one space.</summary>
    internal static string? Plain(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var text = WebUtility.HtmlDecode(Tags().Replace(html, " "));
        text = Space().Replace(text, " ").Trim();
        return text.Length == 0 ? null : text;
    }

    private static string? Summary(string? html)
    {
        var text = Plain(html);
        if (text is null || text.Length <= MaxSummaryLength)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', MaxSummaryLength - 1);
        return string.Concat(text.AsSpan(0, cut > 0 ? cut : MaxSummaryLength - 1).TrimEnd(" ,;:.-".AsSpan()), "…");
    }

    /// <summary>RFC 822 (RSS, "Fri, 04 Dec 2026 15:32:43 GMT") or ISO 8601 (Atom); null when it is neither.</summary>
    internal static DateTimeOffset? ParseDate(string? text)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        var space = trimmed.LastIndexOf(' ');
        if (space > 0 && ZoneOffsets.TryGetValue(trimmed[(space + 1)..], out var offset))
        {
            trimmed = $"{trimmed[..space]} {offset}";
        }

        return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.ToUniversalTime()
            : null;
    }

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}
