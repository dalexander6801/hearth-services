using Hearth.Domain;

namespace Hearth.Application;

/// <summary>
/// Kitchen-style countdown timers. A finished timer stays in the list (the panel rings) until it
/// is removed.
/// </summary>
public sealed class TimerService(StateStore store, TimeProvider time)
{
    public const int MaxDurationSec = 24 * 60 * 60;
    public const int MaxTimers = 8;

    /// <summary>Returns null when the duration is out of range or there are already too many timers.</summary>
    public HomeTimer? Add(string? label, int durationSec)
    {
        if (durationSec is < 1 or > MaxDurationSec)
        {
            return null;
        }

        var name = string.IsNullOrWhiteSpace(label) ? "Timer" : label.Trim();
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
}
