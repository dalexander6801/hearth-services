namespace Hearth.Application;

public sealed class CommuteOptions
{
    public const string Section = "Commute";

    /// <summary>Local time the commute card starts showing and routes start refreshing.</summary>
    public TimeOnly Start { get; set; } = new(6, 0);

    /// <summary>
    /// Local time the window closes. Earlier than <see cref="Start"/> means the window runs overnight
    /// into the next day; equal to it means the window never opens.
    /// </summary>
    public TimeOnly End { get; set; } = new(9, 0);

    /// <summary>Only open the window Monday to Friday. An overnight window goes by the day it opened.</summary>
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

        var now = TimeOnly.FromTimeSpan(localNow.TimeOfDay);
        DayOfWeek opened;
        if (options.Start < options.End && now >= options.Start && now < options.End)
        {
            opened = localNow.DayOfWeek;
        }
        else if (options.Start > options.End && now >= options.Start)
        {
            opened = localNow.DayOfWeek;
        }
        else if (options.Start > options.End && now < options.End)
        {
            // After midnight in a window that opened yesterday evening.
            opened = localNow.AddDays(-1).DayOfWeek;
        }
        else
        {
            return false;
        }

        return !options.WeekdaysOnly || opened is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
    }
}
