using Hearth.Domain;

namespace Hearth.Application.Tests;

public class StateStoreTests
{
    [Fact]
    public void Raises_one_event_for_each_slice_that_changed()
    {
        var store = new StateStore();
        var changed = new List<string>();
        store.Changed += (_, e) => changed.Add(e.Name);

        store.Update(s => s with
        {
            Climate = s.Climate with { TargetF = 70 },
            Door = s.Door with { LastEventKind = DoorEventKind.Ring },
        });

        changed.ShouldBe([Slices.Climate, Slices.Door]);
        store.Current.Climate.TargetF.ShouldBe(70);
    }

    [Fact]
    public void Stays_quiet_when_a_slice_is_rewritten_with_the_same_value()
    {
        var store = new StateStore();
        var raised = 0;
        store.Changed += (_, _) => raised++;

        store.Update(s => s with { Climate = s.Climate with { TargetF = s.Climate.TargetF } });

        raised.ShouldBe(0);
    }

    [Fact]
    public void Reporting_an_integration_replaces_its_earlier_report()
    {
        var store = new StateStore();
        var registry = new IntegrationRegistry(store);

        registry.Report("hue", "Philips Hue", IntegrationStatus.Offline, "Connecting");
        registry.Report("weather", "Weather", IntegrationStatus.Ok);
        registry.Report("hue", "Philips Hue", IntegrationStatus.Ok);

        store.Current.System.Integrations.ShouldBe(
        [
            new Integration("hue", "Philips Hue", IntegrationStatus.Ok, null),
            new Integration("weather", "Weather", IntegrationStatus.Ok, null),
        ]);
    }
}
