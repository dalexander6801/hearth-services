using Hearth.Domain;

namespace Hearth.Application;

/// <summary>Slice names as they appear on the wire: the camelCase property names of <see cref="HomeState"/>.</summary>
public static class Slices
{
    public const string Lights = "lights";
    public const string Plugs = "plugs";
    public const string Media = "media";
    public const string Weather = "weather";
    public const string Commute = "commute";
    public const string Calendar = "calendar";
    public const string Climate = "climate";
    public const string Door = "door";
    public const string Timers = "timers";
    public const string Routines = "routines";
    public const string System = "system";
}

public sealed class SliceChangedEventArgs(string name, object value) : EventArgs
{
    public string Name { get; } = name;

    public object Value { get; } = value;
}

/// <summary>
/// The single source of truth for what the panel shows. Integrations write into it; the hub
/// forwards each changed slice to connected clients.
/// </summary>
public sealed class StateStore
{
    private readonly Lock _gate = new();
    private HomeState _state = HomeState.Empty;

    /// <summary>Raised once per slice whose value changed, after the change is visible in <see cref="Current"/>.</summary>
    public event EventHandler<SliceChangedEventArgs>? Changed;

    public HomeState Current
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// Applies <paramref name="change"/> atomically. It may run under a lock, so it must be quick
    /// and must not call back into the store.
    /// </summary>
    public void Update(Func<HomeState, HomeState> change)
    {
        ArgumentNullException.ThrowIfNull(change);

        var changes = new List<SliceChangedEventArgs>();
        lock (_gate)
        {
            var before = _state;
            _state = change(before);
            Diff(before, _state, changes);
        }

        foreach (var changed in changes)
        {
            Changed?.Invoke(this, changed);
        }
    }

    private static void Diff(HomeState before, HomeState after, List<SliceChangedEventArgs> into)
    {
        Add(Slices.Lights, before.Lights, after.Lights);
        Add(Slices.Plugs, before.Plugs, after.Plugs);
        Add(Slices.Media, before.Media, after.Media);
        Add(Slices.Weather, before.Weather, after.Weather);
        Add(Slices.Commute, before.Commute, after.Commute);
        Add(Slices.Calendar, before.Calendar, after.Calendar);
        Add(Slices.Climate, before.Climate, after.Climate);
        Add(Slices.Door, before.Door, after.Door);
        Add(Slices.Timers, before.Timers, after.Timers);
        Add(Slices.Routines, before.Routines, after.Routines);
        Add(Slices.System, before.System, after.System);

        void Add<T>(string name, T was, T now)
            where T : class
        {
            if (!Equals(was, now))
            {
                into.Add(new SliceChangedEventArgs(name, now));
            }
        }
    }
}
