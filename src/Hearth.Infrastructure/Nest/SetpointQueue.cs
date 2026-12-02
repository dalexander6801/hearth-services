using Hearth.Domain;

namespace Hearth.Infrastructure.Nest;

/// <summary>
/// The targets on their way to the Nest. SDM allows a thermostat only 5 commands a minute, and a
/// hand on the + button can easily beat that. So only the latest target is sent, once the presses
/// stop and no sooner than <see cref="BetweenCommands"/> after the previous attempt. Until Nest
/// reports a sent target back, reads show it instead of the setpoint Nest still has.
///
/// Every time is passed in, so the rules can be tested without a clock. Thread-safe: presses come
/// from requests, everything else from the Nest loop.
/// </summary>
internal sealed class SetpointQueue
{
    public static readonly TimeSpan SettleAfterPress = TimeSpan.FromSeconds(1.5);
    public static readonly TimeSpan BetweenCommands = TimeSpan.FromSeconds(12);
    public static readonly TimeSpan HoldAskedTarget = TimeSpan.FromSeconds(45);

    private readonly Lock _gate = new();

    // The target waiting to be sent, and when it was last changed.
    private double? _pending;
    private DateTimeOffset _pendingAt;

    // Taken by the loop and not yet sent or failed.
    private double? _inFlight;

    // A target that was sent, held on the panel until Nest reports it (or HoldAskedTarget passes).
    private double? _asked;
    private DateTimeOffset _askedUntil;

    private DateTimeOffset _nextCommandAt;

    /// <summary>When the pending target may be sent, or null when there is none.</summary>
    public DateTimeOffset? DueAt
    {
        get
        {
            lock (_gate)
            {
                return PendingDueAt();
            }
        }
    }

    /// <summary>A press: <paramref name="targetF"/> replaces any target not yet sent.</summary>
    public void Ask(double targetF, DateTimeOffset now)
    {
        lock (_gate)
        {
            _pending = targetF;
            _pendingAt = now;
        }
    }

    /// <summary>
    /// The pending target, when it is due. Taking it uses up the command slot, whether or not the
    /// attempt gets as far as sending, so a failing attempt can't be retried straight away.
    /// </summary>
    public bool TryTake(DateTimeOffset now, out double targetF)
    {
        lock (_gate)
        {
            if (_pending is not { } pending || now < PendingDueAt())
            {
                targetF = default;
                return false;
            }

            targetF = pending;
            _inFlight = pending;
            _nextCommandAt = now + BetweenCommands;
            return true;
        }
    }

    /// <summary>
    /// The taken target was sent. Nest <paramref name="accepted"/> it, so it is held until Nest
    /// reports it; or not (refused, or nothing could be sent), so the next read shows the truth.
    /// A press that came in meanwhile stays pending.
    /// </summary>
    public void Sent(double targetF, bool accepted, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_pending == targetF)
            {
                _pending = null;
            }

            _inFlight = null;
            _asked = accepted ? targetF : null;
            _askedUntil = now + HoldAskedTarget;
        }
    }

    /// <summary>The attempt at the taken target failed: it stays pending, and goes again no sooner than <paramref name="retryAt"/>.</summary>
    public void Failed(DateTimeOffset retryAt)
    {
        lock (_gate)
        {
            if (_inFlight is null)
            {
                return;
            }

            _inFlight = null;
            if (retryAt > _nextCommandAt)
            {
                _nextCommandAt = retryAt;
            }
        }
    }

    /// <summary>No command before <paramref name="until"/> (Google asked us to slow down).</summary>
    public void PauseUntil(DateTimeOffset until)
    {
        lock (_gate)
        {
            if (until > _nextCommandAt)
            {
                _nextCommandAt = until;
            }
        }
    }

    /// <summary><paramref name="read"/> as the panel shows it: with the pending target, or the held one, in place of Nest's.</summary>
    public ClimateState Overlay(ClimateState read, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(read);
        lock (_gate)
        {
            if (_pending is { } pending)
            {
                return read with { TargetF = pending };
            }

            if (_asked is { } asked)
            {
                if (read.TargetF == asked || now >= _askedUntil)
                {
                    _asked = null;
                }
                else
                {
                    return read with { TargetF = asked };
                }
            }

            return read;
        }
    }

    // Under _gate.
    private DateTimeOffset? PendingDueAt()
    {
        if (_pending is null)
        {
            return null;
        }

        var settled = _pendingAt + SettleAfterPress;
        return settled > _nextCommandAt ? settled : _nextCommandAt;
    }
}
