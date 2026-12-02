namespace Hearth.Application.Tests;

public class CommuteScheduleTests
{
    private static readonly TimeSpan Eastern = TimeSpan.FromHours(-5);

    private static readonly CommuteOptions Overnight = new() { Start = new TimeOnly(22, 0), End = new TimeOnly(2, 0) };

    // 2026-11-30 is a Monday; 2026-11-27 a Friday, 2026-11-28 a Saturday, 2026-11-29 a Sunday.
    [Theory]
    [InlineData(30, 21, 59, false)]
    [InlineData(30, 22, 0, true)]
    [InlineData(30, 23, 59, true)]
    [InlineData(1, 0, 0, true)] // Tuesday just after midnight: Monday's window
    [InlineData(1, 1, 59, true)]
    [InlineData(1, 2, 0, false)]
    [InlineData(1, 12, 0, false)]
    public void An_overnight_window_runs_across_midnight(int day, int hour, int minute, bool expected)
    {
        var now = Local(day, hour, minute);

        CommuteSchedule.IsActive(Overnight, now).ShouldBe(expected);
    }

    [Theory]
    [InlineData(28, 1, 0, true)] // Saturday morning: Friday night's window
    [InlineData(28, 22, 30, false)] // Saturday night
    [InlineData(29, 23, 0, false)] // Sunday night
    [InlineData(30, 1, 0, false)] // Monday morning: Sunday night's window
    public void Weekdays_only_goes_by_the_day_the_window_started(int day, int hour, int minute, bool expected)
    {
        CommuteSchedule.IsActive(Overnight, Local(day, hour, minute)).ShouldBe(expected);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(7, 30)]
    [InlineData(23, 59)]
    public void A_window_that_starts_when_it_ends_is_never_active(int hour, int minute)
    {
        var options = new CommuteOptions { Start = new TimeOnly(7, 0), End = new TimeOnly(7, 0), WeekdaysOnly = false };

        CommuteSchedule.IsActive(options, Local(30, hour, minute)).ShouldBeFalse();
    }

    private static DateTimeOffset Local(int day, int hour, int minute) =>
        day >= 27 ? new(2026, 11, day, hour, minute, 0, Eastern) : new(2026, 12, day, hour, minute, 0, Eastern);
}
