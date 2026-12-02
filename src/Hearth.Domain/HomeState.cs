namespace Hearth.Domain;

// Everything the wall panel shows, as one immutable snapshot split into slices. These records are
// the wire contract: hearth-ui/src/api/types.ts mirrors them one for one (camelCase JSON, enums as
// camelCase strings). Change both sides together.
//
// The rules every provider shares (ranges, rounding, predicted state) live here as constants and
// methods. Neither is serialized, so they never change the wire shape; never add instance
// properties for them.

public sealed record HomeState(
    LightsState Lights,
    PlugsState Plugs,
    MediaState Media,
    WeatherState Weather,
    CommuteState Commute,
    CalendarState Calendar,
    ClimateState Climate,
    DoorState Door,
    TimersState Timers,
    RoutinesState Routines,
    SystemState System)
{
    public static HomeState Empty { get; } = new(
        new LightsState([]),
        new PlugsState([]),
        new MediaState(false, null, 0, DateTimeOffset.UnixEpoch, 0, false, RepeatMode.Off, [], []),
        new WeatherState(new WeatherNow(0, "", 0), [], [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, ""),
        new CommuteState(false, [], null, DateTimeOffset.UnixEpoch),
        new CalendarState([]),
        new ClimateState(0, 0, ClimateMode.Off, ClimateAction.Idle),
        new DoorState(null, null, null),
        new TimersState([]),
        new RoutinesState([]),
        new SystemState("", []));
}

// Lighting

public sealed record LightScene(string Id, string Name);

/// <param name="Brightness">0 to 100.</param>
/// <param name="ColorTempK">Kelvin, when the light is in white mode.</param>
/// <param name="Color"><c>#rrggbb</c>, when the light is in colour mode.</param>
public sealed record Light(string Id, string Name, bool On, int Brightness, int? ColorTempK, string? Color);

/// <param name="Brightness">0 to 100, the average of the lights that are on.</param>
public sealed record Room(
    string Id,
    string Name,
    bool On,
    int Brightness,
    string? ActiveSceneId,
    IReadOnlyList<Light> Lights,
    IReadOnlyList<LightScene> Scenes);

public sealed record LightsState(IReadOnlyList<Room> Rooms);

/// <summary>
/// Any subset; fields left null are not changed. <c>On = false</c> turns the room off and ignores the
/// other fields. A brightness with a scene recalls the scene at that brightness.
/// </summary>
public sealed record RoomCommand(bool? On = null, int? Brightness = null, string? SceneId = null)
{
    public const int MinBrightness = 1;
    public const int MaxBrightness = 100;

    /// <summary>A room brightness the lights can show: 0 would mean off, which is <see cref="On"/>'s job.</summary>
    public static int NormalizeBrightness(int brightness) => Math.Clamp(brightness, MinBrightness, MaxBrightness);
}

public sealed record Plug(string Id, string Name, bool On, double? Watts);

public sealed record PlugsState(IReadOnlyList<Plug> Plugs);

// Media

public enum MediaDeviceKind { Speaker, Computer, Phone, Tv, Other }

public enum RepeatMode { Off, All, One }

public enum MediaAction { Play, Pause, Next, Previous }

public sealed record Track(string Title, string Artist, string Album, string? ArtUrl, int DurationMs);

public sealed record MediaDevice(string Id, string Name, MediaDeviceKind Kind, bool Active);

/// <param name="ProgressMs">Position when <paramref name="ProgressAt"/> was sampled; clients advance it locally.</param>
/// <param name="Volume">0 to 100.</param>
/// <param name="Disallowed">Controls the player will not take right now (no going back within a podcast, for one).</param>
public sealed record MediaState(
    bool IsPlaying,
    Track? Track,
    int ProgressMs,
    DateTimeOffset ProgressAt,
    int Volume,
    bool Shuffle,
    RepeatMode Repeat,
    IReadOnlyList<MediaDevice> Devices,
    IReadOnlyList<MediaAction> Disallowed)
{
    public const int MaxVolume = 100;

    public static int NormalizeVolume(int volume) => Math.Clamp(volume, 0, MaxVolume);

    /// <summary>Where playback is at <paramref name="now"/>, given the last sampled position: it advances only while playing, within the track.</summary>
    public int PositionAt(DateTimeOffset now)
    {
        if (!IsPlaying || Track is null)
        {
            return ProgressMs;
        }

        return (int)Math.Clamp(ProgressMs + (long)(now - ProgressAt).TotalMilliseconds, 0, Track.DurationMs);
    }
}

// Weather. Codes are WMO weather interpretation codes, as Open-Meteo reports them.

public sealed record WeatherNow(double TempF, string Condition, int Code);

public sealed record HourlyForecast(DateTimeOffset Time, double TempF, int PrecipChance, int Code);

public sealed record DailyForecast(DateOnly Date, double HighF, double LowF, string Condition, int Code);

public sealed record WeatherState(
    WeatherNow Current,
    IReadOnlyList<HourlyForecast> Hourly,
    IReadOnlyList<DailyForecast> Daily,
    DateTimeOffset Sunrise,
    DateTimeOffset Sunset,
    string Headline);

// Commute

public sealed record LatLon(double Lat, double Lon);

/// <param name="Path">The route's outline for the map, simplified to a few dozen points; empty when unknown.</param>
public sealed record CommuteRoute(string Id, string Name, int Minutes, int TypicalMinutes, int DelayMinutes, string Note, IReadOnlyList<LatLon> Path);

/// <param name="Active">True inside the configured commute window.</param>
/// <param name="LeaveBy">Local wall-clock time such as "8:05".</param>
public sealed record CommuteState(bool Active, IReadOnlyList<CommuteRoute> Routes, string? LeaveBy, DateTimeOffset UpdatedAt);

/// <summary>Answer to <c>GET /api/map</c>: whether map tiles are available, and where to centre the map when no route is shown.</summary>
public sealed record MapInfo(bool Available, LatLon Center);

// Calendar

public sealed record CalendarEvent(string Id, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, string? Note);

public sealed record CalendarState(IReadOnlyList<CalendarEvent> Events);

// Climate

public enum ClimateMode { Heat, Cool, Off }

public enum ClimateAction { Heating, Cooling, Idle }

public sealed record ClimateState(double CurrentF, double TargetF, ClimateMode Mode, ClimateAction Action)
{
    public const double MinTargetF = 50;
    public const double MaxTargetF = 90;

    /// <summary>A target the thermostat takes: whole degrees, inside the range.</summary>
    public static double NormalizeTarget(double targetF) => Math.Clamp(Math.Round(targetF), MinTargetF, MaxTargetF);

    /// <summary>This state with a new (normalized) target, and the action the system will take for it, as the panel predicts it.</summary>
    public ClimateState WithTarget(double targetF)
    {
        var target = NormalizeTarget(targetF);
        var action = Mode switch
        {
            ClimateMode.Heat when target > CurrentF => ClimateAction.Heating,
            ClimateMode.Cool when target < CurrentF => ClimateAction.Cooling,
            _ => ClimateAction.Idle,
        };
        return this with { TargetF = target, Action = action };
    }
}

// Front door

public enum DoorEventKind { Person, Motion, Ring }

public sealed record DoorState(DoorEventKind? LastEventKind, DateTimeOffset? LastEventAt, string? SnapshotUrl);

// Timers and routines

public sealed record HomeTimer(string Id, string Label, int DurationSec, DateTimeOffset EndsAt);

public sealed record TimersState(IReadOnlyList<HomeTimer> Timers);

public sealed record RoutineSummary(string Id, string Name);

public sealed record RoutinesState(IReadOnlyList<RoutineSummary> Routines);

// System

public enum IntegrationStatus { Ok, Simulated, Degraded, Offline, NotConfigured }

public sealed record Integration(string Id, string Name, IntegrationStatus Status, string? Detail);

public sealed record SystemState(string Version, IReadOnlyList<Integration> Integrations);
