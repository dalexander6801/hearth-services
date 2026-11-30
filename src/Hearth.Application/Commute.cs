namespace Hearth.Application;

public sealed class CommuteOptions
{
    public const string Section = "Commute";

    /// <summary>Local time the commute card starts showing and routes start refreshing.</summary>
    public TimeOnly Start { get; set; } = new(6, 0);

    public TimeOnly End { get; set; } = new(9, 0);

    public bool WeekdaysOnly { get; set; } = true;

    /// <summary>Ignore the window; useful when working on the commute card outside the morning.</summary>
    public bool AlwaysActive { get; set; }
}

public static class CommuteSchedule
{
    /// <summary>Whether <paramref name="localNow"/> (already in the home's zone) falls inside the commute window.</summary>
    public static bool IsActive(CommuteOptions options, DateTimeOffset localNow)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.AlwaysActive)
        {
            return true;
        }

        if (options.WeekdaysOnly && localNow.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            return false;
        }

        var now = TimeOnly.FromTimeSpan(localNow.TimeOfDay);
        return now >= options.Start && now < options.End;
    }
}
