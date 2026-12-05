using System.Net.Http.Headers;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.News;

public sealed class NewsFeed
{
    /// <summary>Shown with each headline, such as "BBC News".</summary>
    public string Name { get; set; } = "";

    /// <summary>An https RSS or Atom address.</summary>
    public string Url { get; set; } = "";

    internal Uri? Address =>
        Name.Trim().Length > 0 && Uri.TryCreate(Url.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
}

public sealed class NewsOptions
{
    public const string Section = "News";

    /// <summary>"rss" (the feeds below) or "simulated" (made-up headlines, no network).</summary>
    public string Provider { get; set; } = "rss";

    /// <summary>The feeds to read; one with no name or a non-https address is skipped.</summary>
    public IList<NewsFeed> Feeds { get; } = [];

    public TimeSpan RefreshEvery { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The feeds that can be read: a name and an https address.</summary>
    internal IReadOnlyList<NewsFeed> UsableFeeds => [.. Feeds.Where(f => f.Address is not null)];

    public bool IsConfigured =>
        string.Equals(Provider, "rss", StringComparison.OrdinalIgnoreCase) && UsableFeeds.Count > 0;
}

/// <summary>
/// Keeps the news slice current from the configured feeds. Each feed is read in turn; one that fails
/// keeps its last headlines on the panel and makes News "Degraded" until it answers again.
/// </summary>
public sealed partial class RssNews(
    StateStore store,
    IntegrationRegistry integrations,
    TimeProvider time,
    IHttpClientFactory httpClients,
    IOptions<NewsOptions> options,
    ILogger<RssNews> logger) : BackgroundService
{
    public const string HttpClientName = "news";

    /// <summary>Far above any real feed (BBC's is under 30 KB); a larger answer is refused.</summary>
    public const long MaxFeedBytes = 2 * 1024 * 1024;

    private static readonly TimeSpan MinimumRefresh = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(15);

    /// <summary>The configured refresh interval, but at least five minutes: feeds change slowly, and publishers ask for restraint.</summary>
    internal static TimeSpan Interval(TimeSpan configured) => configured < MinimumRefresh ? MinimumRefresh : configured;

    /// <summary>15 seconds after a failure, doubling each time, never longer than the usual interval (as the weather does).</summary>
    internal static TimeSpan RetryDelay(int failures, TimeSpan every)
    {
        var delay = FirstRetry * Math.Pow(2, Math.Clamp(failures - 1, 0, 10));
        return delay < every ? delay : every;
    }

    /// <summary>Sets how the client asks: a plain user agent (some publishers refuse requests without one), a cap on size.</summary>
    public static void ConfigureClient(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.Timeout = TimeSpan.FromSeconds(10);
        client.MaxResponseContentBufferSize = MaxFeedBytes;
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Hearth", "1.0"));
        client.DefaultRequestHeaders.Accept.ParseAdd("application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.9");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // No made-up headlines on a real panel: it stays empty until the first feed answers.
        integrations.Report(Integrations.News, IntegrationStatus.Offline, "Waiting for the first headlines");
        var feeds = options.Value.UsableFeeds;
        var every = Interval(options.Value.RefreshEvery);
        var latest = new Dictionary<NewsFeed, IReadOnlyList<NewsItem>>();
        var failures = 0;
        while (true)
        {
            var failed = new List<string>();
            foreach (var feed in feeds)
            {
                try
                {
                    latest[feed] = await FetchAsync(feed, stoppingToken);
                }
                catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
                {
                    LogFeedFailed(logger, feed.Name, ex.GetType().Name);
                    failed.Add(feed.Name);
                }
            }

            if (latest.Count > 0)
            {
                // In configured order, so two stories at the same minute keep the feeds' own order.
                var items = NewsState.Latest(feeds.Where(latest.ContainsKey).SelectMany(feed => latest[feed]));
                store.Update(state => state with { News = new NewsState(items, time.GetUtcNow()) });
            }

            Report(failed, latest.Count > 0);
            failures = failed.Count == feeds.Count ? failures + 1 : 0;
            await Task.Delay(failures == 0 ? every : RetryDelay(failures, every), time, stoppingToken);
        }
    }

    private async Task<IReadOnlyList<NewsItem>> FetchAsync(NewsFeed feed, CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        using var response = await client.GetAsync(feed.Address, cancellationToken);
        response.EnsureSuccessStatusCode();
        return FeedMapper.Parse(await response.Content.ReadAsStringAsync(cancellationToken), feed.Name.Trim());
    }

    private void Report(List<string> failed, bool hasHeadlines)
    {
        if (failed.Count == 0)
        {
            integrations.Report(Integrations.News, IntegrationStatus.Ok);
            return;
        }

        var names = string.Join(", ", failed.Distinct(StringComparer.Ordinal));
        integrations.Report(
            Integrations.News,
            hasHeadlines ? IntegrationStatus.Degraded : IntegrationStatus.Offline,
            $"Couldn't reach {names}");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the {Feed} news feed ({Error})")]
    private static partial void LogFeedFailed(ILogger logger, string feed, string error);
}
