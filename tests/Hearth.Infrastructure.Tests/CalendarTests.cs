using System.Net;
using System.Text;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Calendars;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

// IcsMapper against an invented calendar laid out as Google and Outlook export them (Fixtures/Calendar).
public class IcsMapperTests
{
    private static readonly TimeZoneInfo Home = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // Midnight on Friday 4 December 2026 at the home, and eight days on.
    private static readonly DateTimeOffset From = new(2026, 12, 4, 5, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = From.AddDays(8);

    internal static string Fixture() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Calendar", "family.ics"));

    private static List<CalendarEvent> Events() => [.. IcsMapper.Parse(Fixture(), "cal1", From, To, Home).OrderBy(e => e.Start)];

    private static CalendarEvent Named(string title) => Events().Single(e => e.Title == title);

    private static DateTimeOffset Utc(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void A_repeating_event_keeps_its_skipped_and_moved_days()
    {
        Events().Where(e => e.Title.StartsWith("Standup", StringComparison.Ordinal)).Select(e => (e.Title, e.Start)).ShouldBe([
            ("Standup (moved)", Utc(7, 15)),
            ("Standup", Utc(11, 14)),
        ]);
    }

    [Fact]
    public void Each_occurrence_has_its_own_id_on_its_calendar()
    {
        var standup = Named("Standup");

        standup.Id.ShouldBe("cal1:standup@example.com:20261211T140000Z");
        standup.CalendarId.ShouldBe("cal1");
        standup.End.ShouldBe(Utc(11, 14, 30));
        Events().Select(e => e.Id).ShouldBeUnique();
    }

    [Fact]
    public void An_all_day_event_runs_from_midnight_to_midnight_at_the_home()
    {
        var bins = Named("Bins out");

        bins.AllDay.ShouldBeTrue();
        bins.Start.ShouldBe(Utc(5, 5));
        bins.End.ShouldBe(Utc(6, 5));
    }

    [Fact]
    public void A_time_without_a_zone_is_the_homes()
    {
        Named("Piano lesson").Start.ShouldBe(Utc(5, 19));
    }

    [Fact]
    public void An_outlook_zone_name_is_understood_and_a_long_place_is_cut_at_a_word()
    {
        var brunch = Named("Brunch");

        brunch.Start.ShouldBe(Utc(6, 16));
        brunch.Note!.Length.ShouldBeLessThanOrEqualTo(IcsMapper.MaxNoteLength);
        brunch.Note.ShouldStartWith("The café on the corner");
        brunch.Note.ShouldEndWith("…");
    }

    [Fact]
    public void The_place_is_the_note()
    {
        Named("Book club").Note.ShouldBe("Library, upstairs room");
    }

    [Fact]
    public void An_event_with_no_title_is_shown_as_busy()
    {
        Named("Busy").Start.ShouldBe(Utc(8, 17));
    }

    [Fact]
    public void Cancelled_finished_and_far_off_events_are_left_out_and_one_still_running_is_kept()
    {
        var titles = Events().Select(e => e.Title).ToList();

        titles.ShouldNotContain("Called off");
        titles.ShouldNotContain("Already over");
        titles.ShouldNotContain("Too far ahead");
        titles.ShouldContain("Night shift");
    }

    [Theory]
    [InlineData("<html><body>Sign in</body></html>")]
    [InlineData("")]
    public void A_page_that_is_not_a_calendar_is_refused(string text)
    {
        Should.Throw<InvalidDataException>(() => IcsMapper.Parse(text, "cal1", From, To, Home));
    }

    [Fact]
    public void A_rule_that_repeats_every_minute_is_capped()
    {
        const string ics = """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:noisy@example.com
            DTSTART:20261204T060000Z
            DTEND:20261204T060100Z
            RRULE:FREQ=MINUTELY
            SUMMARY:Noisy
            END:VEVENT
            END:VCALENDAR
            """;

        IcsMapper.Parse(ics, "cal1", From, To, Home).Count.ShouldBeLessThanOrEqualTo(IcsMapper.MaxOccurrences);
    }
}

public class CalendarOptionsTests
{
    [Theory]
    [InlineData("https://calendar.example.com/private-abc/basic.ics", "https://calendar.example.com/private-abc/basic.ics")]
    [InlineData("webcal://p01-caldav.example.com/published/2/abc", "https://p01-caldav.example.com/published/2/abc")]
    [InlineData("http://calendar.example.com/basic.ics", null)]
    [InlineData("not an address", null)]
    public void Https_and_webcal_addresses_are_read_over_https(string url, string? expected)
    {
        new CalendarFeed { Name = "Family", Url = url }.Address?.AbsoluteUri.ShouldBe(expected);
        (new CalendarFeed { Name = "Family", Url = url }.Address is null).ShouldBe(expected is null);
    }

    [Fact]
    public void Only_named_calendars_with_a_usable_address_count()
    {
        var options = new CalendarOptions();
        options.Calendars.Add(new() { Name = "", Url = "https://calendar.example.com/a.ics" });
        options.Calendars.Add(new() { Name = "Plain", Url = "http://calendar.example.com/b.ics" });
        options.Calendars.Add(new() { Name = "Family", Url = "https://calendar.example.com/c.ics" });

        options.UsableCalendars.Select(c => c.Name).ShouldBe(["Family"]);
        options.IsConfigured.ShouldBeTrue();
        new CalendarOptions { Provider = "simulated", Calendars = { new() { Name = "Family", Url = "https://calendar.example.com/c.ics" } } }
            .IsConfigured.ShouldBeFalse();
    }
}

public class IcsCalendarLoopTests
{
    [Fact]
    public async Task Every_calendar_is_shown_with_its_events_and_one_that_fails_is_named()
    {
        var (store, service) = Create(
            [
                new() { Name = "Family", Url = "https://calendar.example.com/family.ics" },
                new() { Name = "Work", Url = "https://calendar.example.com/work.ics" },
                new() { Name = "School", Url = "webcal://calendar.example.com/school.ics" },
            ],
            request => request.RequestUri!.AbsolutePath switch
            {
                "/family.ics" => Ok(IcsMapperTests.Fixture()),
                "/school.ics" => Ok(Single("assembly@example.com", "Assembly", "20261207T140000Z")),
                _ => new HttpResponseMessage(HttpStatusCode.Forbidden),
            });
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => Health(store)?.Status == IntegrationStatus.Degraded, ct);

        Health(store)!.Detail.ShouldBe("Couldn't read Work");
        var calendar = store.Current.Calendar;
        calendar.Calendars.ShouldBe([new CalendarInfo("cal1", "Family"), new CalendarInfo("cal2", "Work"), new CalendarInfo("cal3", "School")]);
        calendar.Events.Single(e => e.Title == "Assembly").CalendarId.ShouldBe("cal3");
        calendar.Events.ShouldContain(e => e.Title == "Bins out" && e.CalendarId == "cal1");
        calendar.Events.Select(e => e.Start).ShouldBeInOrder();
        await service.StopAsync(ct);
    }

    [Fact]
    public async Task With_every_calendar_failing_the_panel_shows_no_events_and_the_loop_carries_on()
    {
        var (store, service) = Create(
            [new() { Name = "Family", Url = "https://calendar.example.com/family.ics" }],
            _ => Ok("<html>Moved</html>"));
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => Health(store)?.Detail == "Couldn't read Family" || service.ExecuteTask!.IsCompleted, ct);

        service.ExecuteTask!.IsCompleted.ShouldBeFalse();
        Health(store)!.Status.ShouldBe(IntegrationStatus.Offline);
        store.Current.Calendar.Events.ShouldBeEmpty();
        await service.StopAsync(ct);
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(10, 10)]
    public void The_refresh_interval_is_at_least_five_minutes(int configuredMinutes, int expectedMinutes)
    {
        IcsCalendar.Interval(TimeSpan.FromMinutes(configuredMinutes)).ShouldBe(TimeSpan.FromMinutes(expectedMinutes));
    }

    private static string Single(string uid, string title, string start) => $"""
        BEGIN:VCALENDAR
        VERSION:2.0
        BEGIN:VEVENT
        UID:{uid}
        DTSTART:{start}
        DURATION:PT1H
        SUMMARY:{title}
        END:VEVENT
        END:VCALENDAR
        """;

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/calendar") };

    private static Integration? Health(StateStore store) =>
        store.Current.System.Integrations.SingleOrDefault(i => i.Id == Integrations.Calendar.Id);

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, ct);
        }
    }

    private static (StateStore Store, IcsCalendar Service) Create(CalendarFeed[] feeds, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var store = new StateStore();
        var options = new CalendarOptions();
        foreach (var feed in feeds)
        {
            options.Calendars.Add(feed);
        }

        // Friday 4 December 2026, 7 a.m. at the home: the fixture's week.
        var time = new FixedTime(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var clock = new HomeClock(time, Options.Create(new HomeOptions { TimeZone = "America/New_York" }));
        var service = new IcsCalendar(
            store,
            new IntegrationRegistry(store),
            clock,
            time,
            new Clients(new Handler(respond)),
            Options.Create(options),
            NullLogger<IcsCalendar>.Instance);
        return (store, service);
    }

    /// <summary>A clock stopped at one instant; its timers still run in real time.</summary>
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(handler, disposeHandler: false);
            IcsCalendar.ConfigureClient(client);
            return client;
        }
    }
}
