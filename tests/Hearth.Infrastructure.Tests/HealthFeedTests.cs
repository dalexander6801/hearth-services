using System.Collections.Immutable;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Health;
using Hearth.Infrastructure.HomeAssistant;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

// Apple Health by the day, as a Health Auto Export "REST API" automation posts it, against a made-up fixture.
public sealed class HealthFeedTests : IDisposable
{
    private static readonly TimeZoneInfo Home = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly DateOnly Today = new(2026, 12, 5);
    private const string Prefix = "hae.healthmetrics_";
    private const string AlexKey = "made-up-key-for-alex";
    private const string SamKey = "made-up-key-for-sam";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hearth-feed-" + Guid.NewGuid().ToString("N"));

    private string FeedFile => Path.Combine(_folder, "health-days.json");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static JsonElement Posted(string name = "week.json") =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "HealthAutoExport", name))).RootElement;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private HealthFeed Feed(DateOnly? today = null)
    {
        var options = new HealthOptions { FeedFile = FeedFile };
        options.People.Add(new HealthPersonOptions { Name = "Alex", FeedKey = AlexKey });
        options.People.Add(new HealthPersonOptions { Name = "Sam", FeedKey = $"  {SamKey} " });
        options.People.Add(new HealthPersonOptions { Name = "Kim" });
        var noon = (today ?? Today).ToDateTime(new TimeOnly(17, 0));
        var clock = new HomeClock(new FixedTime(new DateTimeOffset(noon, TimeSpan.Zero)), Options.Create(new HomeOptions { TimeZone = "America/New_York" }));
        return new HealthFeed(Options.Create(options), clock, NullLogger<HealthFeed>.Instance);
    }

    [Fact]
    public void Each_days_figure_is_read_in_the_weeks_units_and_dated_as_the_phone_grouped_it()
    {
        var days = HealthAutoExportMapper.Days(Posted())!;

        days.OrderBy(day => day.Key.Metric, StringComparer.Ordinal).ThenBy(day => day.Key.Date)
            .Select(day => (day.Key.Metric, day.Key.Date, Math.Round(day.Value, 2)))
            .ShouldBe(new Dictionary<(string Metric, DateOnly Date), double>
        {
            // A day the phone dates in its own zone stays that day; rows without a number or a date are skipped.
            [("step_count", new DateOnly(2026, 11, 29))] = 4100,
            [("step_count", new DateOnly(2026, 11, 30))] = 9200.4,
            [("step_count", new DateOnly(2026, 12, 4))] = 7650,
            [("step_count", Today)] = 1500,
            [("active_energy", new DateOnly(2026, 11, 30))] = 500,
            [("weight_body_mass", new DateOnly(2026, 12, 3))] = 220.46,
            // Sleep is dated by the morning the night ended, its total from the stages; "asleep" when there are none.
            [("sleep_analysis_totalsleep", new DateOnly(2026, 12, 3))] = 7.25,
            [("sleep_analysis_totalsleep", new DateOnly(2026, 12, 4))] = 6.5,
            [("resting_heart_rate", new DateOnly(2026, 12, 4))] = 62,
        }.OrderBy(day => day.Key.Metric, StringComparer.Ordinal).ThenBy(day => day.Key.Date).Select(day => (day.Key.Metric, day.Key.Date, day.Value)));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"metrics": []}""")]
    [InlineData("""{"data": []}""")]
    // Samples, not summed up by the day: the last of the day's step counts is not its total.
    [InlineData("""{"data": {"metrics": [{"name": "step_count", "units": "count", "data": [{"qty": 40, "date": "2026-12-05 09:01:00 -0500"}, {"qty": 25, "date": "2026-12-05 09:02:00 -0500"}]}]}}""")]
    public void Anything_but_health_auto_exports_json_by_the_day_is_not_understood(string json) =>
        HealthAutoExportMapper.Days(Json(json)).ShouldBeNull();

    [Fact]
    public void A_post_with_no_metrics_has_no_days() =>
        HealthAutoExportMapper.Days(Json("""{"data": {"workouts": []}}""")).ShouldBe(ImmutableDictionary<(string, DateOnly), double>.Empty);

    [Fact]
    public async Task A_post_is_kept_for_the_person_whose_key_it_carries()
    {
        var feed = Feed();
        var changed = 0;
        feed.Changed += (_, _) => changed++;

        (await feed.ReceiveAsync(SamKey, Posted(), TestContext.Current.CancellationToken)).ShouldBe(HealthFeedResult.Saved);

        changed.ShouldBe(1);
        feed.Days("person-2")[("step_count", Today)].ShouldBe(1500);
        feed.Days("person-1").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("made-up-key-for-al")]
    [InlineData("MADE-UP-KEY-FOR-ALEX")]
    public async Task A_key_that_is_nobodys_keeps_nothing(string key)
    {
        var feed = Feed();

        (await feed.ReceiveAsync(key, Posted(), TestContext.Current.CancellationToken)).ShouldBe(HealthFeedResult.UnknownKey);

        feed.Days("person-1").ShouldBeEmpty();
        File.Exists(FeedFile).ShouldBeFalse();
    }

    [Fact]
    public async Task A_post_that_isnt_health_auto_exports_json_keeps_nothing()
    {
        var feed = Feed();

        (await feed.ReceiveAsync(AlexKey, Json("""{"steps": 1}"""), TestContext.Current.CancellationToken)).ShouldBe(HealthFeedResult.NotUnderstood);

        feed.Days("person-1").ShouldBeEmpty();
    }

    [Fact]
    public async Task Days_outlast_a_restart_and_a_later_post_replaces_only_the_days_it_carries()
    {
        await Feed().ReceiveAsync(AlexKey, Posted(), TestContext.Current.CancellationToken);
        var restarted = Feed();

        await restarted.ReceiveAsync(
            AlexKey,
            Json("""{"data": {"metrics": [{"name": "step_count", "units": "count", "data": [{"qty": 2600, "date": "2026-12-05 00:00:00 -0500"}]}]}}"""),
            TestContext.Current.CancellationToken);

        var days = Feed().Days("person-1");
        days[("step_count", Today)].ShouldBe(2600);
        days[("step_count", new DateOnly(2026, 11, 29))].ShouldBe(4100);
        days[("weight_body_mass", new DateOnly(2026, 12, 3))].ShouldBe(220.46, 0.01);
    }

    [Fact]
    public async Task Days_older_than_forty_are_let_go()
    {
        await Feed().ReceiveAsync(AlexKey, Posted(), TestContext.Current.CancellationToken);
        var later = Feed(new DateOnly(2027, 1, 10));

        await later.ReceiveAsync(AlexKey, Json("""{"data": {"metrics": []}}"""), TestContext.Current.CancellationToken);

        // 40 days before 10 January is 1 December.
        later.Days("person-1").Keys.Min(day => day.Date).ShouldBe(new DateOnly(2026, 12, 3));
    }

    [Fact]
    public void An_unreadable_days_file_starts_afresh()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(FeedFile, "not json");

        Feed().Days("person-1").ShouldBeEmpty();
    }

    [Fact]
    public void The_week_takes_the_phones_own_days_over_the_history_and_todays_live_reading_over_both()
    {
        var reading = HomeAssistantHealthMapper.Read(
            HaSnapshot.Empty.WithAllStates(HomeAssistantMapper.ParseStates(HomeAssistantMapperTests.Fixture("health-states.json"))), Prefix, Today, Home);
        var history = HomeAssistantHealthMapper.DailyValues(HomeAssistantMapperTests.Fixture("health-history.json"), Prefix, Home);

        var week = HomeAssistantHealthMapper.Week(history, HealthAutoExportMapper.Days(Posted())!, Today, Home, reading);

        // The 29th, 30th and 4th from the phone; the days between, which it didn't post, from the history; today as the phone last sent Home Assistant.
        week.Select(day => day.Steps).ShouldBe([4100, 9200, 9500, 11000, 7400, 7650, 6234]);
        week[1].ActiveCalories.ShouldBe(500);
        week[4].WeightLb.ShouldBe(220.5);
        week[5].SleepHours.ShouldBe(6.5);
        week[5].RestingHeartRate.ShouldBe(62);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
