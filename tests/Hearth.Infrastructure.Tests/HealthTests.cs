using System.Collections.Immutable;
using System.Globalization;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Health;
using Hearth.Infrastructure.HomeAssistant;
using Hearth.Infrastructure.Simulated;
using Hearth.Infrastructure.Strava;

namespace Hearth.Infrastructure.Tests;

// Apple Health as Health Auto Export files it in Home Assistant, and workouts from Strava, against made-up fixtures:
// an automation called "Health Metrics" on one phone, with the metric names Health Auto Export uses, sending some
// readings in metric units (energy in kJ, distance in km, weight in kg, water in mL) to be turned into the panel's.
public class HealthTests
{
    private static readonly TimeZoneInfo Home = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly DateOnly Today = new(2026, 12, 5);
    private const string Prefix = "hae.healthmetrics_";

    private static HaSnapshot Phone() =>
        HaSnapshot.Empty.WithAllStates(HomeAssistantMapper.ParseStates(HomeAssistantMapperTests.Fixture("health-states.json")));

    private static string StravaFixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Strava", name));

    // --- Apple Health ---

    private static AppleHealthReading Reading(DateOnly? day = null) => HomeAssistantHealthMapper.Read(Phone(), Prefix, day ?? Today, Home);

    [Theory]
    [InlineData("Health Metrics", "hae.healthmetrics_")]
    [InlineData("  Morning Sync ", "hae.morningsync_")]
    [InlineData("phone_2", "hae.phone_2_")]
    public void Entity_ids_start_with_the_automation_name_in_lower_case_without_spaces(string automation, string prefix) =>
        HomeAssistantHealthMapper.Prefix(automation).ShouldBe(prefix);

    [Fact]
    public void Todays_activity_is_read_in_the_units_the_panel_shows()
    {
        // Energy sent in kJ and distance in km; the stand hours were last sent yesterday, so aren't today's.
        Reading().Activity.ShouldBe(new HealthActivity(
            Steps: 6234,
            ActiveCalories: 383,
            RestingCalories: 1232,
            ExerciseMinutes: 32,
            MoveMinutes: 0,
            StandHours: null,
            StandMinutes: 26,
            DistanceMiles: 2.61,
            CyclingMiles: 0,
            SwimmingYards: 0,
            FlightsClimbed: 4,
            DaylightMinutes: 29));
    }

    [Fact]
    public void The_heart_sleep_and_walking_are_read_with_when_they_were_measured()
    {
        var reading = Reading();
        var sent = new DateTimeOffset(2026, 12, 5, 18, 34, 18, TimeSpan.Zero);

        reading.Heart.ShouldBe(new HealthHeart(57, 67, 48, 131, 90, 51, 16.5, 96, sent), "blood oxygen sent as a fraction");
        reading.Sleep.ShouldBe(new HealthSleep(6.31, 4.19, 0.51, 1.61, 0.19, 0, new DateTimeOffset(2026, 12, 5, 11, 5, 0, TimeSpan.Zero)));
        reading.Mobility.ShouldBe(new HealthMobility(2.6, 27.2, 25, 33.3, 0.91, 1.28, 1640, 88.3, 2.4, sent));
        reading.Body.ShouldBe(new HealthBody(220.9, new DateTimeOffset(2026, 11, 20, 13, 0, 0, TimeSpan.Zero), null, null));
        reading.SyncedAt.ShouldBe(sent);
        reading.Found.ShouldBeTrue();
    }

    [Fact]
    public void Todays_food_is_read_with_the_vitamins_and_minerals_in_the_panels_order()
    {
        var nutrition = Reading().Nutrition;

        (nutrition with { Micronutrients = [] }).ShouldBe(new HealthNutrition(414, 46.2, 42.8, 5.0, 1.4, 5.5, 0, 92, 105, 16.9, 0, 0, []));
        nutrition.Micronutrients.Select(n => (n.Name, n.Value, n.Unit)).ShouldBe(
            [("Vitamin C", 12.5, "mg"), ("Riboflavin", 0.04, "mg"), ("Folate", 89.4, "mcg"), ("Iron", 1.3, "mg")]);
    }

    [Fact]
    public void Every_other_number_the_phone_sent_this_week_is_kept_by_a_readable_name()
    {
        // Electrodermal activity is a month old; a symptom isn't a number; another phone's entities aren't theirs.
        Reading().Other.Select(o => (o.Name, o.Value, o.Unit)).ShouldBe(
        [
            ("Blood alcohol content", 0, "%"),
            ("Heart rate variability rmssd", 21, "ms"),
            ("Number of times fallen", 0, "count"),
        ]);
    }

    [Fact]
    public void Tomorrow_the_totals_are_gone_but_measurements_stand_for_their_time()
    {
        var tomorrow = Reading(Today.AddDays(1));
        var inAWeek = Reading(Today.AddDays(7));

        tomorrow.Activity.ShouldBe(HealthActivity.None);
        tomorrow.Nutrition.ShouldBe(HealthNutrition.None);
        tomorrow.Sleep.TotalHours.ShouldBe(6.31, "last night's sleep still shows the morning after");
        tomorrow.Heart.Resting.ShouldBe(57);
        Reading(Today.AddDays(2)).Sleep.ShouldBe(HealthSleep.None);
        inAWeek.Heart.ShouldBe(HealthHeart.None);
        inAWeek.Mobility.ShouldBe(HealthMobility.None);
        inAWeek.Body.WeightLb.ShouldBe(220.9, "a weight stands until the next weighing");
    }

    [Fact]
    public void Someone_whose_phone_sent_nothing_has_nothing()
    {
        var silent = HomeAssistantHealthMapper.Read(Phone(), "hae.nobody_", Today, Home);

        silent.Found.ShouldBeFalse();
        silent.Activity.ShouldBe(HealthActivity.None);
        silent.Other.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(10.0, "km", "mi", 6.21371)]
    [InlineData(70.0, "kg", "lb", 154.3234)]
    [InlineData(500.0, "mL", "fl_oz_us", 16.907)]
    [InlineData(1.5, "g", "mg", 1500.0)]
    [InlineData(3.0, "furlong", "mi", 3.0)]
    [InlineData(3.0, null, "mi", 3.0)]
    public void Units_are_turned_into_the_panels(double value, string? unit, string target, double expected) =>
        HomeAssistantHealthMapper.Convert(value, unit, target)!.Value.ShouldBe(expected, 0.001);

    [Fact]
    public void The_week_takes_each_days_last_figure()
    {
        var days = HomeAssistantHealthMapper.DailyValues(HomeAssistantMapperTests.Fixture("health-history.json"), Prefix, Home);

        var week = HomeAssistantHealthMapper.Week(days, ImmutableDictionary<(string, DateOnly), double>.Empty, Today, Home, Reading());

        week.Select(day => day.Date).ShouldBe([.. Enumerable.Range(0, 7).Select(day => new DateOnly(2026, 11, 29).AddDays(day))]);
        // 11 pm on the 2nd and ten past midnight on the 3rd fall on their own days; "unavailable" is skipped.
        week.Select(day => day.Steps).ShouldBe([2000, null, 9500, 11000, 7400, null, 6234]);
        week[1].WeightLb.ShouldBe(221.6, "weighed in kg on the 30th");
        week[2].ShouldBe(new HealthDay(new DateOnly(2026, 12, 1), 9500, 40, 500, null, null, 59, null, null, null));
        week[3].SleepHours.ShouldBe(7.25);
        // Today: what the phone last sent today, ahead of the history read earlier.
        week[6].ShouldBe(new HealthDay(Today, 6234, 32, 383, null, 6.31, 57, 51, 414, null));
    }

    [Fact]
    public void A_day_caught_up_on_with_the_days_before_it_keeps_its_own_last_figure()
    {
        // Health Auto Export's first sync sent a week of step counts in two minutes, oldest first.
        var start = new DateTimeOffset(2026, 12, 4, 18, 29, 45, TimeSpan.Zero);
        int[] sent = [4544, 9661, 8512, 6195, 9819, 4005, 1736];
        var rows = sent.Select((steps, i) => new { s = steps.ToString(CultureInfo.InvariantCulture), lu = start.AddSeconds(20 * i).ToUnixTimeSeconds() + 0.5 });
        using var history = System.Text.Json.JsonSerializer.SerializeToDocument(new Dictionary<string, object> { [Prefix + "step_count"] = rows.ToList() });

        var days = HomeAssistantHealthMapper.DailyValues(history.RootElement, Prefix, Home);

        days[("step_count", new DateOnly(2026, 12, 4))].ShouldBe(1736);
    }

    [Fact]
    public void A_history_answer_that_is_not_a_map_gives_no_days() =>
        HomeAssistantHealthMapper.DailyValues(System.Text.Json.JsonDocument.Parse("[]").RootElement, Prefix, Home).ShouldBeEmpty();

    [Fact]
    public void Apple_health_says_whose_phone_is_silent()
    {
        HomeAssistantHealth.Health([], 2, historyFailed: false).ShouldBe((IntegrationStatus.Ok, null));
        HomeAssistantHealth.Health(["Sam"], 2, historyFailed: false).ShouldBe((IntegrationStatus.Degraded, "Nothing from Sam's phone yet"));
        HomeAssistantHealth.Health(["Alex", "Sam"], 2, historyFailed: false).Status.ShouldBe(IntegrationStatus.Offline);
        HomeAssistantHealth.Health([], 2, historyFailed: true).Status.ShouldBe(IntegrationStatus.Degraded);
    }

    // --- Strava ---

    [Fact]
    public void Strava_activities_become_workouts_newest_first()
    {
        var workouts = StravaMapper.Workouts(StravaFixture("activities.json"));

        workouts.Select(w => w.Id).ShouldBe(["strava-9000000002", "strava-9000000003", "strava-9000000001", "strava-9000000004"]);
        workouts[0].ShouldBe(new Workout(
            "strava-9000000002", WorkoutKind.Run, "Morning Run", new DateTimeOffset(2026, 12, 4, 11, 30, 0, TimeSpan.Zero), 1984, 3.51, 112, 152));
        workouts[2].ShouldBe(new Workout(
            "strava-9000000001", WorkoutKind.Ride, "Lunch Ride", new DateTimeOffset(2026, 12, 2, 17, 0, 0, TimeSpan.Zero), 3720, 14.2, 486, 138));
    }

    [Fact]
    public void A_workout_that_goes_nowhere_has_no_distance_and_an_untitled_one_is_named_for_its_kind()
    {
        var workouts = StravaMapper.Workouts(StravaFixture("activities.json"));

        workouts[1].Kind.ShouldBe(WorkoutKind.Strength);
        workouts[1].DistanceMiles.ShouldBeNull();
        workouts[1].ElevationFeet.ShouldBeNull();
        workouts[1].AverageHeartRate.ShouldBeNull();
        workouts[3].Name.ShouldBe("Hike");
    }

    [Theory]
    [InlineData("TrailRun", WorkoutKind.Run)]
    [InlineData("VirtualRide", WorkoutKind.Ride)]
    [InlineData("Walk", WorkoutKind.Walk)]
    [InlineData("Swim", WorkoutKind.Swim)]
    [InlineData("Pilates", WorkoutKind.Yoga)]
    [InlineData("Kayaking", WorkoutKind.Other)]
    [InlineData(null, WorkoutKind.Other)]
    public void Strava_sports_are_grouped_into_kinds(string? sport, WorkoutKind kind) => StravaMapper.Kind(sport).ShouldBe(kind);

    [Fact]
    public void An_answer_that_is_not_a_list_is_refused() =>
        Should.Throw<System.Text.Json.JsonException>(() => StravaMapper.Workouts("""{"message":"Authorization Error"}"""));

    [Fact]
    public void The_newest_refresh_token_is_used_until_the_person_signs_in_again()
    {
        var saved = StravaTokens.ParseTokenFile(StravaTokens.TokenFileJson(
            new Dictionary<string, string> { [StravaTokens.Hash("first")] = "rotated", [StravaTokens.Hash("gone")] = "stale" },
            ["first", "second"]));

        saved.Count.ShouldBe(1, "a token nobody is configured with any more is dropped");
        StravaTokens.Choose("first", saved).ShouldBe("rotated");
        StravaTokens.Choose("second", saved).ShouldBe("second");
        StravaTokens.Choose("signed-in-again", saved).ShouldBe("signed-in-again");
    }

    [Fact]
    public void A_token_file_that_is_not_saved_tokens_counts_as_none()
    {
        StravaTokens.ParseTokenFile("not json").ShouldBeEmpty();
        StravaTokens.ParseTokenFile("""{"a":""}""").ShouldBeEmpty();
    }

    [Fact]
    public void Strava_is_read_no_more_than_every_five_minutes_and_backs_off_after_failures()
    {
        StravaWorkouts.Interval(TimeSpan.FromMinutes(1)).ShouldBe(TimeSpan.FromMinutes(5));
        StravaWorkouts.Interval(TimeSpan.FromMinutes(20)).ShouldBe(TimeSpan.FromMinutes(20));
        StravaWorkouts.RetryDelay(1, TimeSpan.FromMinutes(15)).ShouldBe(TimeSpan.FromSeconds(30));
        StravaWorkouts.RetryDelay(3, TimeSpan.FromMinutes(15)).ShouldBe(TimeSpan.FromMinutes(2));
        StravaWorkouts.RetryDelay(9, TimeSpan.FromMinutes(15)).ShouldBe(TimeSpan.FromMinutes(15));
    }

    // --- People ---

    [Fact]
    public void Everyone_named_gets_a_tab_marked_with_the_sources_set_up_for_them()
    {
        var options = new HealthOptions();
        options.People.Add(new HealthPersonOptions { Name = " Alex ", AppleHealth = "Health Metrics", StravaRefreshToken = "token" });
        options.People.Add(new HealthPersonOptions { Name = "" });
        options.People.Add(new HealthPersonOptions { Name = "Sam", AppleHealth = " " });

        var people = HealthRoster.People(options, homeAssistant: true, strava: false);

        people.ShouldBe([
            HealthPerson.Empty("person-1", "Alex", appleHealth: true, strava: false),
            HealthPerson.Empty("person-3", "Sam", appleHealth: false, strava: false),
        ]);
    }

    [Fact]
    public void The_demo_people_have_a_week_ending_today_and_workouts_newest_first()
    {
        var now = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.FromHours(-5));

        var demo = SimulatedHealth.Demo(now);

        demo.People.Count.ShouldBe(2);
        demo.People.ShouldAllBe(person => person.Week.Count == 7 && person.Week[6].Date == Today);
        demo.People.ShouldAllBe(person => person.Workouts.SequenceEqual(person.Workouts.OrderByDescending(w => w.Start)));
    }
}
