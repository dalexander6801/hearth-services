using Hearth.Domain;

namespace Hearth.Application.Tests;

public class SchedulingTests
{
    private static readonly TimeSpan Eastern = TimeSpan.FromHours(-5);

    // 2026-11-30 is a Monday.
    [Theory]
    [InlineData(30, 5, 59, false)]
    [InlineData(30, 6, 0, true)]
    [InlineData(30, 8, 59, true)]
    [InlineData(30, 9, 0, false)]
    [InlineData(28, 7, 30, false)] // Saturday
    public void Commute_is_active_on_weekday_mornings_only(int day, int hour, int minute, bool expected)
    {
        var now = new DateTimeOffset(2026, 11, day, hour, minute, 0, Eastern);

        CommuteSchedule.IsActive(new CommuteOptions(), now).ShouldBe(expected);
    }

    [Fact]
    public void Always_active_overrides_the_window()
    {
        var saturdayNight = new DateTimeOffset(2026, 11, 28, 22, 0, 0, Eastern);

        CommuteSchedule.IsActive(new CommuteOptions { AlwaysActive = true }, saturdayNight).ShouldBeTrue();
    }

    [Fact]
    public void A_timer_ends_its_duration_after_now_and_can_be_removed()
    {
        var store = new StateStore();
        var clock = new FixedTime(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        var timers = new TimerService(store, clock);

        var timer = timers.Add("  Coffee ", 240);

        timer.ShouldNotBeNull();
        timer.Label.ShouldBe("Coffee");
        timer.EndsAt.ShouldBe(clock.GetUtcNow().AddMinutes(4));
        store.Current.Timers.Timers.ShouldBe([timer]);

        timers.Remove(timer.Id).ShouldBeTrue();
        timers.Remove(timer.Id).ShouldBeFalse();
        store.Current.Timers.Timers.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(TimerService.MaxDurationSec + 1)]
    public void A_timer_with_an_impossible_duration_is_refused(int durationSec)
    {
        var timers = new TimerService(new StateStore(), TimeProvider.System);

        timers.Add("x", durationSec).ShouldBeNull();
    }

    [Fact]
    public void A_long_label_is_cut_to_the_maximum_length()
    {
        var timers = new TimerService(new StateStore(), TimeProvider.System);

        var timer = timers.Add("  " + new string('x', 10_000) + "  ", 60);

        timer.ShouldNotBeNull();
        timer.Label.ShouldBe(new string('x', TimerService.MaxLabelLength));
    }

    [Fact]
    public void A_label_is_trimmed_after_it_is_cut()
    {
        var timers = new TimerService(new StateStore(), TimeProvider.System);
        var label = new string('a', TimerService.MaxLabelLength - 1) + " b";

        timers.Add(label, 60)!.Label.ShouldBe(new string('a', TimerService.MaxLabelLength - 1));
    }

    [Fact]
    public void Cutting_a_label_never_splits_an_emoji()
    {
        var timers = new TimerService(new StateStore(), TimeProvider.System);
        var prefix = new string('a', TimerService.MaxLabelLength - 1);

        timers.Add(prefix + "\U0001F373 eggs", 60)!.Label.ShouldBe(prefix);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_timer_without_a_label_is_called_timer(string? label)
    {
        var timers = new TimerService(new StateStore(), TimeProvider.System);

        timers.Add(label, 60)!.Label.ShouldBe("Timer");
    }

    [Fact]
    public void Timers_are_capped()
    {
        var timers = new TimerService(new StateStore(), TimeProvider.System);
        for (var i = 0; i < TimerService.MaxTimers; i++)
        {
            timers.Add(null, 60).ShouldNotBeNull();
        }

        timers.Add(null, 60).ShouldBeNull();
    }

    [Fact]
    public void A_finished_timer_is_cleared_once_it_has_shown_done_long_enough()
    {
        var store = new StateStore();
        var start = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var longAgo = new TimerService(store, new FixedTime(start)).Add("Eggs", 60)!;
        var lately = new TimerService(store, new FixedTime(start.AddMinutes(5))).Add("Tea", 60)!;
        var running = new TimerService(store, new FixedTime(start.AddMinutes(5))).Add("Bread", 3600)!;

        // 10 minutes and 1 second after Eggs ended; Tea ended only 5 minutes ago.
        var timers = new TimerService(store, new FixedTime(start.AddMinutes(11).AddSeconds(1)));

        timers.RemoveFinished().ShouldBe(1);
        store.Current.Timers.Timers.ShouldBe([lately, running]);
        timers.RemoveFinished().ShouldBe(0);
    }

    [Fact]
    public void Long_finished_timers_do_not_count_against_the_cap()
    {
        var store = new StateStore();
        var start = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var earlier = new TimerService(store, new FixedTime(start));
        for (var i = 0; i < TimerService.MaxTimers; i++)
        {
            earlier.Add(null, 60).ShouldNotBeNull();
        }

        var later = new TimerService(store, new FixedTime(start.AddHours(1)));

        later.Add("Pasta", 600).ShouldNotBeNull();
        store.Current.Timers.Timers.Select(t => t.Label).ShouldBe(["Pasta"]);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

public class WeatherHeadlineTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly DateTimeOffset Noon = new(2026, 11, 30, 12, 0, 0, TimeSpan.FromHours(-5));
    private static readonly DailyForecast[] Today = [new(new DateOnly(2026, 11, 30), 48.4, 36, "Partly cloudy", 2)];

    [Fact]
    public void Says_when_rain_is_due()
    {
        var hourly = Hours((2, 10), (2, 20), (61, 30), (61, 70), (63, 80));

        WeatherHeadline.Build(new WeatherNow(41, "Partly cloudy", 2), hourly, Today, Zone).ShouldBe("Rain starts around 3 pm.");
    }

    [Fact]
    public void Says_snow_when_it_is_snow()
    {
        var hourly = Hours((3, 10), (73, 80));

        WeatherHeadline.Build(new WeatherNow(30, "Overcast", 3), hourly, Today, Zone).ShouldBe("Snow starts around 1 pm.");
    }

    [Fact]
    public void Says_when_rain_will_ease_if_it_is_raining_now()
    {
        var hourly = Hours((63, 90), (61, 60), (3, 20));

        WeatherHeadline.Build(new WeatherNow(44, "Rain", 63), hourly, Today, Zone).ShouldBe("Rain eases around 2 pm.");
    }

    [Fact]
    public void Falls_back_to_conditions_and_the_high_on_a_dry_day()
    {
        var hourly = Hours((2, 10), (1, 5));

        WeatherHeadline.Build(new WeatherNow(41, "Partly cloudy", 2), hourly, Today, Zone).ShouldBe("Partly cloudy. High 48°.");
    }

    private static List<HourlyForecast> Hours(params (int Code, int Chance)[] hours) =>
        [.. hours.Select((h, i) => new HourlyForecast(Noon.AddHours(i).ToUniversalTime(), 40, h.Chance, h.Code))];
}
