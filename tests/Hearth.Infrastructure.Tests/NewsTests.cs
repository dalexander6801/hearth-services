using System.Net;
using System.Text;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.News;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

// FeedMapper against fixtures laid out like real feeds (Fixtures/News), with invented stories.
public class FeedMapperTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "News", name));

    private static IReadOnlyList<NewsItem> Rss() => FeedMapper.Parse(Fixture("rss.xml"), "Example News");

    [Fact]
    public void An_rss_story_has_its_title_summary_date_picture_and_the_feeds_name()
    {
        var first = Rss()[0];

        first.ShouldBe(new NewsItem(
            "https://news.example.com/articles/a1#1",
            "Harbour bridge to close for a week of repairs",
            "Example News",
            "Drivers are advised to use the ring road while engineers replace the expansion joints.",
            new DateTimeOffset(2026, 12, 4, 18, 19, 52, TimeSpan.Zero),
            "https://images.example.com/240/a1.jpg"));
    }

    [Fact]
    public void A_story_without_a_title_is_left_out_and_the_rest_kept()
    {
        Rss().Select(i => i.Title).ShouldBe([
            "Harbour bridge to close for a week of repairs",
            "Museum & gardens open late for the winter lights",
            "Village fete raises record sum for the lifeboat crew",
            "Orchestra's new season begins with a free concert",
        ]);
    }

    [Fact]
    public void Html_in_a_summary_becomes_plain_text()
    {
        Rss()[1].Summary.ShouldBe("The trail runs every evening until January. Tickets go on sale on Monday.");
    }

    [Fact]
    public void A_picture_over_plain_http_is_dropped()
    {
        Rss()[1].ImageUrl.ShouldBeNull();
    }

    [Fact]
    public void Without_a_guid_the_link_is_the_id_and_an_image_enclosure_is_the_picture()
    {
        var fete = Rss()[2];

        fete.Id.ShouldBe("https://news.example.com/articles/a4?at_medium=RSS&at_campaign=rss");
        fete.ImageUrl.ShouldBe("https://images.example.com/240/a4.jpg");
        fete.Summary.ShouldBeNull();
    }

    [Theory]
    [InlineData("https://ichef.bbci.co.uk/ace/standard/240/cpsprodpb/fe4e/live/picture.jpg", "https://ichef.bbci.co.uk/ace/standard/800/cpsprodpb/fe4e/live/picture.jpg")]
    [InlineData("https://ichef.bbci.co.uk/ace/ws/240/cpsprodpb/1/picture.png", "https://ichef.bbci.co.uk/ace/ws/800/cpsprodpb/1/picture.png")]
    [InlineData("https://ichef.bbci.co.uk/news/240/picture.jpg", "https://ichef.bbci.co.uk/news/240/picture.jpg")]
    [InlineData("https://images.example.com/ace/standard/240/picture.jpg", "https://images.example.com/ace/standard/240/picture.jpg")]
    public void A_bbc_picture_is_asked_for_at_the_lead_storys_size_and_others_are_left_alone(string feed, string expected)
    {
        var xml = $"<rss version=\"2.0\" xmlns:media=\"http://search.yahoo.com/mrss/\"><channel><item><title>T</title><media:thumbnail url=\"{feed}\"/></item></channel></rss>";

        FeedMapper.Parse(xml, "X")[0].ImageUrl.ShouldBe(expected);
    }

    [Fact]
    public void A_us_zone_name_in_a_date_is_understood()
    {
        Rss()[2].PublishedAt.ShouldBe(new DateTimeOffset(2026, 12, 4, 14, 30, 0, TimeSpan.Zero));
    }

    [Fact]
    public void A_date_that_cannot_be_read_leaves_the_story_undated()
    {
        Rss()[3].PublishedAt.ShouldBeNull();
    }

    [Fact]
    public void An_atom_entry_reads_like_an_rss_story()
    {
        var items = FeedMapper.Parse(Fixture("atom.xml"), "Example Weekly");

        items[0].ShouldBe(new NewsItem(
            "urn:uuid:1225c695-cfb8-4ebb-aaaa-80da344efa6a",
            "Snow ploughs ready as first frost arrives",
            "Example Weekly",
            "The county has twelve ploughs and a full salt barn for the season.",
            new DateTimeOffset(2026, 12, 4, 12, 15, 0, TimeSpan.Zero),
            "https://weekly.example.org/img/ploughs.jpg"));
        items[1].Summary.ShouldBe("Fresh bread from six in the morning.");
        items[1].PublishedAt.ShouldBe(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        items[1].ImageUrl.ShouldBe("https://weekly.example.org/img/bakery.png");
    }

    [Fact]
    public void A_long_summary_is_cut_at_a_word()
    {
        var words = string.Join(' ', Enumerable.Repeat("headline", 60));
        var xml = $"<rss version=\"2.0\"><channel><item><title>T</title><description>{words}</description></item></channel></rss>";

        var summary = FeedMapper.Parse(xml, "X")[0].Summary!;

        summary.Length.ShouldBeLessThanOrEqualTo(FeedMapper.MaxSummaryLength);
        summary.ShouldEndWith("headline…");
    }

    [Fact]
    public void A_document_type_is_refused_so_entities_cannot_expand()
    {
        const string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE rss [<!ENTITY a "aaaaaaaaaa"><!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;">]>
            <rss version="2.0"><channel><item><title>&b;</title></item></channel></rss>
            """;

        Should.Throw<System.Xml.XmlException>(() => FeedMapper.Parse(xml, "X"));
    }

    [Fact]
    public void A_page_that_is_not_a_feed_is_refused()
    {
        Should.Throw<InvalidDataException>(() => FeedMapper.Parse("<html><body>Moved</body></html>", "X"));
    }

    [Theory]
    [InlineData("Fri, 04 Dec 2026 15:32:43 GMT", "2026-12-04T15:32:43Z")]
    [InlineData("Fri, 4 Dec 2026 15:32:43 +0100", "2026-12-04T14:32:43Z")]
    [InlineData("Fri, 04 Dec 2026 10:32:43 PDT", "2026-12-04T17:32:43Z")]
    [InlineData("2026-12-04T15:32:43.120+02:00", "2026-12-04T13:32:43.12Z")]
    public void Dates_in_rss_and_atom_forms_are_read_as_utc(string text, string expected)
    {
        FeedMapper.ParseDate(text).ShouldBe(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }
}

public class RssNewsLoopTests
{
    private static readonly string Feed = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "News", "rss.xml"));

    [Fact]
    public async Task Headlines_from_a_feed_that_answers_stay_when_another_fails()
    {
        var (store, service) = Create(
            [new() { Name = "Example News", Url = "https://news.example.com/rss.xml" }, new() { Name = "Broken Times", Url = "https://broken.example.com/rss.xml" }],
            request => request.RequestUri!.Host == "news.example.com"
                ? Ok(Feed)
                : new HttpResponseMessage(HttpStatusCode.BadGateway));
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => News(store)?.Status == IntegrationStatus.Degraded, ct);

        News(store)!.Detail.ShouldBe("Couldn't reach Broken Times");
        store.Current.News.Items.Count.ShouldBe(4);
        store.Current.News.Items.ShouldAllBe(i => i.Source == "Example News");
        store.Current.News.Items[0].Title.ShouldBe("Harbour bridge to close for a week of repairs");
        await service.StopAsync(ct);
    }

    [Fact]
    public async Task With_every_feed_failing_the_panel_shows_no_headlines_and_the_loop_carries_on()
    {
        var (store, service) = Create(
            [new() { Name = "Example News", Url = "https://news.example.com/rss.xml" }],
            _ => throw new NotSupportedException("boom"));
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => News(store)?.Detail == "Couldn't reach Example News" || service.ExecuteTask!.IsCompleted, ct);

        service.ExecuteTask!.IsCompleted.ShouldBeFalse();
        News(store)!.Status.ShouldBe(IntegrationStatus.Offline);
        store.Current.News.Items.ShouldBeEmpty();
        await service.StopAsync(ct);
    }

    [Fact]
    public async Task An_answer_far_larger_than_a_feed_is_refused()
    {
        var huge = $"<rss version=\"2.0\"><channel>{new string(' ', (int)RssNews.MaxFeedBytes + 1)}</channel></rss>";
        var (store, service) = Create([new() { Name = "Example News", Url = "https://news.example.com/rss.xml" }], _ => Ok(huge));
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => News(store)?.Detail == "Couldn't reach Example News", ct);

        News(store)!.Status.ShouldBe(IntegrationStatus.Offline);
        await service.StopAsync(ct);
    }

    [Fact]
    public void Only_named_https_feeds_are_used()
    {
        var options = new NewsOptions();
        options.Feeds.Add(new() { Name = "Plain", Url = "http://news.example.com/rss.xml" });
        options.Feeds.Add(new() { Name = "", Url = "https://news.example.com/rss.xml" });
        options.Feeds.Add(new() { Name = "Good", Url = "https://news.example.com/rss.xml" });

        options.UsableFeeds.Select(f => f.Name).ShouldBe(["Good"]);
        options.IsConfigured.ShouldBeTrue();
        new NewsOptions { Provider = "simulated", Feeds = { new() { Name = "Good", Url = "https://news.example.com/rss.xml" } } }.IsConfigured.ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(3, 5)]
    [InlineData(30, 30)]
    public void The_refresh_interval_is_at_least_five_minutes(int configuredMinutes, int expectedMinutes)
    {
        RssNews.Interval(TimeSpan.FromMinutes(configuredMinutes)).ShouldBe(TimeSpan.FromMinutes(expectedMinutes));
    }

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/xml") };

    private static Integration? News(StateStore store) =>
        store.Current.System.Integrations.SingleOrDefault(i => i.Id == Integrations.News.Id);

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, ct);
        }
    }

    private static (StateStore Store, RssNews Service) Create(NewsFeed[] feeds, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var store = new StateStore();
        var options = new NewsOptions();
        foreach (var feed in feeds)
        {
            options.Feeds.Add(feed);
        }

        var service = new RssNews(
            store,
            new IntegrationRegistry(store),
            TimeProvider.System,
            new Clients(new Handler(respond)),
            Options.Create(options),
            NullLogger<RssNews>.Instance);
        return (store, service);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    /// <summary>Clients set up as the app sets them up, over a fake handler.</summary>
    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(handler, disposeHandler: false);
            RssNews.ConfigureClient(client);
            return client;
        }
    }
}
