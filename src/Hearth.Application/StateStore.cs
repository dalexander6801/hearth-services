using Hearth.Domain;

namespace Hearth.Application;

/// <summary>Slice names as they appear on the wire: the camelCase property names of <see cref="HomeState"/>.</summary>
public static class Slices
{
    public const string Lights = "lights";
    public const string Plugs = "plugs";
    public const string Media = "media";
    public const string Bluetooth = "bluetooth";
    public const string Weather = "weather";
    public const string Commute = "commute";
    public const string Calendar = "calendar";
    public const string News = "news";
    public const string Climate = "climate";
    public const string Door = "door";
    public const string Cameras = "cameras";
    public const string Car = "car";
    public const string Health = "health";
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
    // Every slice, in HomeState order. Change detection and Slice(name) both read from here, so a
    // slice is either pushed and readable or (caught by the tests) neither.
    private static readonly OrderedDictionary<string, Func<HomeState, object>> SliceReaders = new()
    {
        [Slices.Lights] = s => s.Lights,
        [Slices.Plugs] = s => s.Plugs,
        [Slices.Media] = s => s.Media,
        [Slices.Bluetooth] = s => s.Bluetooth,
        [Slices.Weather] = s => s.Weather,
        [Slices.Commute] = s => s.Commute,
        [Slices.Calendar] = s => s.Calendar,
        [Slices.News] = s => s.News,
        [Slices.Climate] = s => s.Climate,
        [Slices.Door] = s => s.Door,
        [Slices.Cameras] = s => s.Cameras,
        [Slices.Car] = s => s.Car,
        [Slices.Health] = s => s.Health,
        [Slices.Timers] = s => s.Timers,
        [Slices.Routines] = s => s.Routines,
        [Slices.System] = s => s.System,
    };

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

    /// <summary>The current value of the slice called <paramref name="name"/> (one of <see cref="Slices"/>).</summary>
    public object Slice(string name)
    {
        if (!SliceReaders.TryGetValue(name, out var read))
        {
            throw new ArgumentOutOfRangeException(nameof(name), name, "There is no slice by that name.");
        }

        return read(Current);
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
            foreach (var (name, read) in SliceReaders)
            {
                var now = read(_state);
                if (!Equals(read(before), now))
                {
                    changes.Add(new SliceChangedEventArgs(name, now));
                }
            }
        }

        foreach (var changed in changes)
        {
            Changed?.Invoke(this, changed);
        }
    }
}
