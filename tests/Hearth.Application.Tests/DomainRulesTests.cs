using Hearth.Domain;

namespace Hearth.Application.Tests;

// The rules every provider shares, real or simulated, so a Nest and a simulated thermostat agree.
public class DomainRulesTests
{
    [Theory]
    [InlineData(70.4, 70)]
    [InlineData(70.6, 71)]
    [InlineData(10, 50)]
    [InlineData(120, 90)]
    public void A_thermostat_target_is_whole_degrees_inside_the_range(double asked, double expected) =>
        ClimateState.NormalizeTarget(asked).ShouldBe(expected);

    [Theory]
    [InlineData(ClimateMode.Heat, 72, ClimateAction.Heating)]
    [InlineData(ClimateMode.Heat, 66, ClimateAction.Idle)]
    [InlineData(ClimateMode.Cool, 66, ClimateAction.Cooling)]
    [InlineData(ClimateMode.Cool, 72, ClimateAction.Idle)]
    [InlineData(ClimateMode.Off, 72, ClimateAction.Idle)]
    public void A_new_target_predicts_what_the_system_will_do(ClimateMode mode, double target, ClimateAction expected)
    {
        var climate = new ClimateState(68, 68, mode, ClimateAction.Idle);

        var after = climate.WithTarget(target);

        after.TargetF.ShouldBe(target);
        after.Action.ShouldBe(expected);
        after.CurrentF.ShouldBe(68);
    }

    [Fact]
    public void A_new_target_is_normalized_first() =>
        new ClimateState(68, 68, ClimateMode.Heat, ClimateAction.Idle).WithTarget(200).TargetF.ShouldBe(ClimateState.MaxTargetF);

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(0, 1)]
    [InlineData(55, 55)]
    [InlineData(250, 100)]
    public void Room_brightness_is_one_to_a_hundred(int asked, int expected) =>
        RoomCommand.NormalizeBrightness(asked).ShouldBe(expected);

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(40, 40)]
    [InlineData(101, 100)]
    public void Volume_is_zero_to_a_hundred(int asked, int expected) =>
        MediaState.NormalizeVolume(asked).ShouldBe(expected);

    [Fact]
    public void Playback_position_advances_only_while_playing_and_stops_at_the_end()
    {
        var at = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var media = HomeState.Empty.Media with
        {
            IsPlaying = true,
            Track = new Track("Song", "Artist", "Album", null, 10_000),
            ProgressMs = 4_000,
            ProgressAt = at,
        };

        media.PositionAt(at.AddSeconds(3)).ShouldBe(7_000);
        media.PositionAt(at.AddSeconds(30)).ShouldBe(10_000);
        media.PositionAt(at.AddSeconds(-30)).ShouldBe(0);
        (media with { IsPlaying = false }).PositionAt(at.AddSeconds(3)).ShouldBe(4_000);
        (media with { Track = null }).PositionAt(at.AddSeconds(3)).ShouldBe(4_000);
    }
}

public class FailuresTests
{
    [Fact]
    public void Any_failure_is_recoverable_while_the_caller_is_still_running()
    {
        using var running = new CancellationTokenSource();

        new HttpRequestException().IsRecoverable(running.Token).ShouldBeTrue();
        new FormatException().IsRecoverable(running.Token).ShouldBeTrue();
        new TaskCanceledException("HttpClient timeout").IsRecoverable(running.Token).ShouldBeTrue();
    }

    [Fact]
    public void Cancellation_is_not_recoverable_once_the_caller_is_stopping()
    {
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();

        new OperationCanceledException(stopping.Token).IsRecoverable(stopping.Token).ShouldBeFalse();
        new TaskCanceledException().IsRecoverable(stopping.Token).ShouldBeFalse();
        new HttpRequestException().IsRecoverable(stopping.Token).ShouldBeTrue();
    }
}

public class IntegrationsTests
{
    [Fact]
    public void Every_integration_has_a_distinct_id_and_name()
    {
        Integrations.All.Select(i => i.Id).ShouldBeUnique();
        Integrations.All.Select(i => i.Name).ShouldBeUnique();
        Integrations.All.ShouldAllBe(i => i.Id.Length > 0 && i.Name.Length > 0);
    }

    [Fact]
    public void Reporting_by_integration_uses_its_id_and_name()
    {
        var store = new StateStore();
        new IntegrationRegistry(store).Report(Integrations.Hue, IntegrationStatus.Ok);

        store.Current.System.Integrations.ShouldBe([new Integration("hue", "Philips Hue", IntegrationStatus.Ok, null)]);
    }
}
