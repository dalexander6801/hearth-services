using Hearth.Domain;
using Hearth.Infrastructure.Nest;

namespace Hearth.Infrastructure.Tests;

public class NestSetpointQueueTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly ClimateState Read68 = new(66, 68, ClimateMode.Heat, ClimateAction.Idle);

    private static DateTimeOffset At(double seconds) => T0.AddSeconds(seconds);

    /// <summary>Asks for <paramref name="target"/> at <paramref name="seconds"/>, then takes and sends it once it settles.</summary>
    private static SetpointQueue SentAt(double target, double seconds, bool accepted = true)
    {
        var queue = new SetpointQueue();
        queue.Ask(target, At(seconds - 1.5));
        queue.TryTake(At(seconds), out _).ShouldBeTrue();
        queue.Sent(target, accepted, At(seconds));
        return queue;
    }

    [Fact]
    public void Nothing_is_due_before_a_press()
    {
        var queue = new SetpointQueue();

        queue.DueAt.ShouldBeNull();
        queue.TryTake(At(100), out _).ShouldBeFalse();
    }

    [Fact]
    public void A_press_is_due_once_the_presses_settle()
    {
        var queue = new SetpointQueue();
        queue.Ask(70, T0);

        queue.DueAt.ShouldBe(At(1.5));
        queue.TryTake(At(1), out _).ShouldBeFalse();
        queue.TryTake(At(1.5), out var target).ShouldBeTrue();
        target.ShouldBe(70);
    }

    [Fact]
    public void Quick_presses_coalesce_into_the_latest_target()
    {
        var queue = new SetpointQueue();
        queue.Ask(70, T0);
        queue.Ask(71, At(1));
        queue.Ask(72, At(2));

        queue.TryTake(At(3), out _).ShouldBeFalse();
        queue.TryTake(At(3.5), out var target).ShouldBeTrue();
        target.ShouldBe(72);
    }

    [Fact]
    public void Commands_are_at_least_12_seconds_apart()
    {
        var queue = SentAt(70, 1.5);
        queue.Ask(71, At(2));

        queue.DueAt.ShouldBe(At(13.5));
        queue.TryTake(At(13), out _).ShouldBeFalse();
        queue.TryTake(At(13.5), out var target).ShouldBeTrue();
        target.ShouldBe(71);
    }

    [Fact]
    public void Taking_a_target_reserves_the_command_slot_before_anything_is_sent()
    {
        var queue = new SetpointQueue();
        queue.Ask(70, T0);
        queue.TryTake(At(1.5), out _).ShouldBeTrue();

        // Whatever happens to the attempt, the target stays pending and isn't due again straight away.
        queue.DueAt.ShouldBe(At(13.5));
    }

    [Fact]
    public void A_failed_attempt_backs_off_until_the_retry_time()
    {
        var queue = new SetpointQueue();
        queue.Ask(70, T0);
        queue.TryTake(At(1.5), out _).ShouldBeTrue();

        queue.Failed(At(61.5));

        queue.DueAt.ShouldBe(At(61.5));
        queue.TryTake(At(30), out _).ShouldBeFalse();
        queue.TryTake(At(61.5), out var target).ShouldBeTrue();
        target.ShouldBe(70);
    }

    [Fact]
    public void A_failure_with_nothing_in_flight_does_not_delay_the_next_press()
    {
        var queue = new SetpointQueue();
        queue.Failed(At(60));

        queue.Ask(70, T0);

        queue.DueAt.ShouldBe(At(1.5));
    }

    [Fact]
    public void A_pause_holds_back_every_command_until_it_ends()
    {
        var queue = new SetpointQueue();
        queue.PauseUntil(At(60));
        queue.Ask(70, T0);

        queue.DueAt.ShouldBe(At(60));
    }

    [Fact]
    public void A_press_while_sending_goes_out_next_time()
    {
        var queue = new SetpointQueue();
        queue.Ask(70, T0);
        queue.TryTake(At(1.5), out _).ShouldBeTrue();
        queue.Ask(71, At(1.6));

        queue.Sent(70, accepted: true, At(2));

        queue.DueAt.ShouldBe(At(13.5));
        queue.TryTake(At(13.5), out var target).ShouldBeTrue();
        target.ShouldBe(71);
    }

    [Fact]
    public void A_pending_target_shows_over_what_nest_reports()
    {
        var queue = new SetpointQueue();
        queue.Ask(72, T0);

        queue.Overlay(Read68, At(1)).TargetF.ShouldBe(72);
    }

    [Fact]
    public void A_sent_target_is_held_until_nest_reports_it()
    {
        var queue = SentAt(70, 1.5);

        queue.Overlay(Read68, At(5)).TargetF.ShouldBe(70);
        queue.Overlay(Read68 with { TargetF = 70 }, At(10)).TargetF.ShouldBe(70);

        // Reported once, the hold is over: a later change made on the thermostat itself shows.
        queue.Overlay(Read68, At(15)).TargetF.ShouldBe(68);
    }

    [Fact]
    public void A_sent_target_is_held_for_45_seconds_at_most()
    {
        var queue = SentAt(70, 1.5);

        queue.Overlay(Read68, At(46)).TargetF.ShouldBe(70);
        queue.Overlay(Read68, At(46.5)).TargetF.ShouldBe(68);
        queue.Overlay(Read68, At(47)).TargetF.ShouldBe(68);
    }

    [Fact]
    public void A_refused_target_is_not_held()
    {
        var queue = SentAt(70, 1.5, accepted: false);

        queue.DueAt.ShouldBeNull();
        queue.Overlay(Read68, At(2)).TargetF.ShouldBe(68);
    }

    [Fact]
    public void The_overlay_leaves_everything_but_the_target_alone()
    {
        var queue = new SetpointQueue();
        queue.Ask(72, T0);
        var read = new ClimateState(65.6, 64, ClimateMode.Cool, ClimateAction.Cooling);

        queue.Overlay(read, At(1)).ShouldBe(read with { TargetF = 72 });
    }
}
