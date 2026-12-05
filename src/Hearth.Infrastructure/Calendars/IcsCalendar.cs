using System.Net.Http.Headers;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Calendars;

public sealed class CalendarFeed
{
    /// <summary>Shown on the panel beside its events' colour, such as "Family" or "Work".</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The calendar's private iCal address (https, or webcal as iCloud gives it). A secret: anyone
    /// with it can read the calendar, so it belongs in the environment, never in appsettings.json.
    /// </summary>
    public string Url { get; set; } = "";

    /// <summary>The address to fetch: https as given, or a webcal address over https; null for anything else.</summary>
    internal Uri? Address
    {
        get
        {
            if (Name.Trim().Length == 0 || !Uri.TryCreate(Url.Trim(), UriKind.Absolute, out var uri))
            {
                return null;
            }

            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                return uri;
            }

            return uri.Scheme == "webcal" ? new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri : null;
        }
    }
}

public sealed class CalendarOptions
{
    public const string Section = "Calendar";

    /// <summary>"ical" (the calendars below) or "simulated" (made-up events, no network).</summary>
    public string Provider { get; set; } = "ical";

    /// <summary>The calendars to show, in this order; one with no name or an address that isn't https or webcal is skipped.</summary>
    public IList<CalendarFeed> Calendars { get; } = [];

    public TimeSpan RefreshEvery { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How far ahead to read, from the start of today. The panel looks a week ahead.</summary>
    public int DaysAhead { get; set; } = 8;

    internal IReadOnlyList<CalendarFeed> UsableCalendars => [.. Calendars.Where(c => c.Address is not null)];

    public bool IsConfigured =>
        string.Equals(Provider, "ical", StringComparison.OrdinalIgnoreCase) && UsableCalendars.Count > 0;
}

/// <summary>
/// Keeps the calendar slice current from every configured iCal address. One that fails keeps its
/// last events on the panel and makes Calendar "Degraded" until it answers again.
/// </summary>
public sealed partial class IcsCalendar(
    StateStore store,
    IntegrationRegistry integrations,
    HomeClock clock,
    TimeProvider time,
    IHttpClientFactory httpClients,
    IOptions<CalendarOptions> options,
    ILogger<IcsCalendar> logger) : BackgroundService
{
    public const string HttpClientName = "calendar";

    /// <summary>Years of a busy calendar are a few megabytes; a larger answer is refused.</summary>
    public const long MaxCalendarBytes = 16 * 1024 * 1024;

    private static readonly TimeSpan MinimumRefresh = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(15);

    /// <summary>The configured interval, but at least five minutes: Google itself refreshes these addresses only every few hours.</summary>
    internal static TimeSpan Interval(TimeSpan configured) => configured < MinimumRefresh ? MinimumRefresh : configured;

    /// <summary>15 seconds after a failure, doubling each time, never longer than the usual interval.</summary>
    internal static TimeSpan RetryDelay(int failures, TimeSpan every)
    {
        var delay = FirstRetry * Math.Pow(2, Math.Clamp(failures - 1, 0, 10));
        return delay < every ? delay : every;
    }

    /// <summary>The id the panel knows a calendar by: its place in the settings.</summary>
    internal static string CalendarId(int index) => $"cal{index + 1}";

    public static void ConfigureClient(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.Timeout = TimeSpan.FromSeconds(20);
        client.MaxResponseContentBufferSize = MaxCalendarBytes;
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Hearth", "1.0"));
        client.DefaultRequestHeaders.Accept.ParseAdd("text/calendar, */*;q=0.5");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // No made-up events on a real panel: it stays empty until the first calendar answers.
        integrations.Report(Integrations.Calendar, IntegrationStatus.Offline, "Waiting for the first calendar");
        var feeds = options.Value.UsableCalendars;
        var calendars = feeds.Select((feed, index) => new CalendarInfo(CalendarId(index), feed.Name.Trim())).ToList();
        var every = Interval(options.Value.RefreshEvery);
        var latest = new Dictionary<int, IReadOnlyList<CalendarEvent>>();
        var failures = 0;
        while (true)
        {
            var today = clock.LocalNow.Date;
            var from = new DateTimeOffset(today, clock.Zone.GetUtcOffset(today));
            var to = from.AddDays(Math.Max(1, options.Value.DaysAhead));
            var failed = new List<string>();
            for (var index = 0; index < feeds.Count; index++)
            {
                try
                {
                    latest[index] = await FetchAsync(feeds[index], calendars[index].Id, from, to, stoppingToken);
                }
                catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
                {
                    // By number: the address is a secret and the name may be a person's.
                    LogCalendarFailed(logger, index + 1, ex.GetType().Name);
                    failed.Add(calendars[index].Name);
                }
            }

            if (latest.Count > 0)
            {
                // In configured order, so an event on two calendars stays on the first.
                var events = CalendarState.Merge(latest.OrderBy(entry => entry.Key).SelectMany(entry => entry.Value));
                store.Update(state => state with { Calendar = new CalendarState(events, calendars) });
            }

            Report(failed, latest.Count > 0);
            failures = failed.Count == feeds.Count ? failures + 1 : 0;
            await Task.Delay(failures == 0 ? every : RetryDelay(failures, every), time, stoppingToken);
        }
    }

    private async Task<IReadOnlyList<CalendarEvent>> FetchAsync(
        CalendarFeed feed, string calendarId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        using var response = await client.GetAsync(feed.Address, cancellationToken);
        response.EnsureSuccessStatusCode();
        var ics = await response.Content.ReadAsStringAsync(cancellationToken);
        return IcsMapper.Parse(ics, calendarId, from, to, clock.Zone);
    }

    private void Report(List<string> failed, bool hasEvents)
    {
        if (failed.Count == 0)
        {
            integrations.Report(Integrations.Calendar, IntegrationStatus.Ok);
            return;
        }

        integrations.Report(
            Integrations.Calendar,
            hasEvents ? IntegrationStatus.Degraded : IntegrationStatus.Offline,
            $"Couldn't read {string.Join(", ", failed)}");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read calendar {Number} ({Error})")]
    private static partial void LogCalendarFailed(ILogger logger, int number, string error);
}
