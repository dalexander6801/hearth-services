using System.Reflection;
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

    public static TheoryData<string> SliceProperties => [.. typeof(HomeState).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name)];

    // A slice left out of the store's table would stop reaching the panels without any error.
    [Theory]
    [MemberData(nameof(SliceProperties))]
    public void Every_slice_has_a_wire_name_raises_Changed_and_can_be_read_back(string property)
    {
        var slice = typeof(HomeState).GetProperty(property)!;
        var name = char.ToLowerInvariant(property[0]) + property[1..];
        typeof(Slices).GetFields().Where(f => f.IsLiteral).Select(f => f.GetRawConstantValue()).ShouldContain(name);

        var store = new StateStore();
        var changed = new List<SliceChangedEventArgs>();
        store.Changed += (_, e) => changed.Add(e);
        var value = Different(slice.GetValue(store.Current)!);

        store.Update(state => With(state, slice, value));

        changed.Select(e => e.Name).ShouldBe([name]);
        changed[0].Value.ShouldBeSameAs(value);
        store.Slice(name).ShouldBeSameAs(value);
    }

    [Fact]
    public void Slice_reads_the_current_value()
    {
        var store = new StateStore();
        store.Update(s => s with { Climate = s.Climate with { TargetF = 68 } });
        store.Update(s => s with { Climate = s.Climate with { TargetF = 72 } });

        store.Slice(Slices.Climate).ShouldBe(store.Current.Climate);
        Should.Throw<ArgumentOutOfRangeException>(() => store.Slice("garage"));
    }

    private static T With<T>(T record, PropertyInfo property, object? value)
        where T : notnull
    {
        // Records copy themselves through a compiler-generated Clone method; init setters take reflection.
        var copy = (T)record.GetType().GetMethod("<Clone>$")!.Invoke(record, null)!;
        property.SetValue(copy, value);
        return copy;
    }

    /// <summary>A copy of a slice record that is not equal to it, whatever its fields are.</summary>
    private static object Different(object record)
    {
        foreach (var property in record.GetType().GetProperties().Where(p => p.CanWrite))
        {
            var was = property.GetValue(record);
            var type = property.PropertyType;
            object? now = was switch
            {
                bool b => !b,
                int i => i + 1,
                double d => d + 1,
                string s => s + "x",
                // One more or one fewer item: a slice with value equality on its list sees a fresh empty list as equal.
                System.Collections.IEnumerable items when type.IsGenericType => Array.CreateInstance(type.GetGenericArguments()[0], items.GetEnumerator().MoveNext() ? 0 : 1),
                null when Nullable.GetUnderlyingType(type) is { IsEnum: true } e => Enum.GetValues(e).GetValue(0),
                _ => null,
            };
            if (now is not null && !Equals(now, was))
            {
                return With(record, property, now);
            }
        }

        throw new InvalidOperationException($"No way to vary a {record.GetType().Name}; extend Different.");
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
