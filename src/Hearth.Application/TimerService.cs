using Hearth.Domain;

namespace Hearth.Application;

/// <summary>
/// Kitchen-style countdown timers. A finished timer stays in the list, showing "Done", until it is
/// removed or <see cref="ShowDoneFor"/> has passed (<see cref="RemoveFinished"/>).
/// </summary>
public sealed class TimerService(StateStore store, TimeProvider time)
{
    public const int MaxDurationSec = 24 * 60 * 60;
    public const int MaxTimers = 8;

    /// <summary>Longer labels are cut: the label is pushed to every panel and has to fit on a timer card.</summary>
    public const int MaxLabelLength = 40;

    /// <summary>How long a finished timer stays on the panel before it is cleared away.</summary>
    public static TimeSpan ShowDoneFor { get; } = TimeSpan.FromMinutes(10);

    /// <summary>Returns null when the duration is out of range or there are already too many timers.</summary>
    public HomeTimer? Add(string? label, int durationSec)
    {
        if (durationSec is < 1 or > MaxDurationSec)
        {
            return null;
        }

        // Long-finished timers don't count against the limit.
        RemoveFinished();
        var name = string.IsNullOrWhiteSpace(label) ? "Timer" : Shorten(label.Trim());
        var timer = new HomeTimer(Guid.NewGuid().ToString("n"), name, durationSec, time.GetUtcNow().AddSeconds(durationSec));
        var added = false;
        store.Update(state =>
        {
            if (state.Timers.Timers.Count >= MaxTimers)
            {
                return state;
            }

            added = true;
            return state with { Timers = new TimersState([.. state.Timers.Timers, timer]) };
        });
        return added ? timer : null;
    }

    public bool Remove(string id)
    {
        var removed = false;
        store.Update(state =>
        {
            var remaining = state.Timers.Timers.Where(t => t.Id != id).ToList();
            removed = remaining.Count != state.Timers.Timers.Count;
            return removed ? state with { Timers = new TimersState(remaining) } : state;
        });
        return removed;
    }

    /// <summary>Clears the timers that finished more than <see cref="ShowDoneFor"/> ago; returns how many.</summary>
    public int RemoveFinished()
    {
        var cutoff = time.GetUtcNow() - ShowDoneFor;
        var removed = 0;
        store.Update(state =>
        {
            var remaining = state.Timers.Timers.Where(t => t.EndsAt > cutoff).ToList();
            removed = state.Timers.Timers.Count - remaining.Count;
            return removed > 0 ? state with { Timers = new TimersState(remaining) } : state;
        });
        return removed;
    }

    private static string Shorten(string label)
    {
        if (label.Length <= MaxLabelLength)
        {
            return label;
        }

        // Never split an emoji or other surrogate pair.
        var length = char.IsHighSurrogate(label[MaxLabelLength - 1]) ? MaxLabelLength - 1 : MaxLabelLength;
        return label[..length].TrimEnd();
    }
}
