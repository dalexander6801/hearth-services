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
    BluetoothState Bluetooth,
    WeatherState Weather,
    CommuteState Commute,
    CalendarState Calendar,
    NewsState News,
    ClimateState Climate,
    DoorState Door,
    CamerasState Cameras,
    CarState Car,
    HealthState Health,
    TimersState Timers,
    RoutinesState Routines,
    SystemState System)
{
    public static HomeState Empty { get; } = new(
        new LightsState([]),
        new PlugsState([]),
        new MediaState(false, null, 0, DateTimeOffset.UnixEpoch, 0, false, RepeatMode.Off, [], []),
        new BluetoothState(false, false, []),
        new WeatherState(new WeatherNow(0, "", 0), [], [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, ""),
        new CommuteState(false, [], null, DateTimeOffset.UnixEpoch),
        new CalendarState([], []),
        new NewsState([], DateTimeOffset.UnixEpoch),
        new ClimateState(0, 0, ClimateMode.Off, ClimateAction.Idle),
        new DoorState(null, null, null),
        new CamerasState([]),
        CarState.None,
        HealthState.None,
        new TimersState([]),
        new RoutinesState([]),
        new SystemState("", [], null));
}

// Lighting

public sealed record LightScene(string Id, string Name);

/// <param name="Brightness">0 to 100.</param>
/// <param name="ColorTempK">Kelvin, when the light is in white mode.</param>
/// <param name="Color"><c>#rrggbb</c> at full brightness, when the light is in colour mode.</param>
/// <param name="SupportsColor">The light takes any colour.</param>
/// <param name="SupportsColorTemp">The light takes a white colour temperature.</param>
public sealed record Light(
    string Id,
    string Name,
    bool On,
    int Brightness,
    int? ColorTempK,
    string? Color,
    bool SupportsColor,
    bool SupportsColorTemp)
{
    /// <summary>Warmest white the panel offers: candlelight.</summary>
    public const int MinColorTempK = 2000;

    /// <summary>Coolest white the panel offers: daylight.</summary>
    public const int MaxColorTempK = 6500;

    public static int NormalizeColorTemp(int kelvin) => Math.Clamp(kelvin, MinColorTempK, MaxColorTempK);

    /// <summary>A colour as <c>#rrggbb</c> in lower case, or null when <paramref name="text"/> is not one.</summary>
    public static string? NormalizeColor(string? text)
    {
        var hex = text?.Trim();
        return hex is { Length: 7 } && hex[0] == '#' && hex.Skip(1).All(char.IsAsciiHexDigit)
            ? hex.ToLowerInvariant()
            : null;
    }
}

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
/// other fields. A brightness with a scene recalls the scene at that brightness. A colour or colour
/// temperature applies to every light in the room that can show it, and turns the room on; a colour
/// wins over a temperature. Colours are <c>#rrggbb</c> (<see cref="Light.NormalizeColor"/>).
/// </summary>
public sealed record RoomCommand(bool? On = null, int? Brightness = null, string? SceneId = null, int? ColorTempK = null, string? Color = null)
{
    public const int MinBrightness = 1;
    public const int MaxBrightness = 100;

    /// <summary>A room brightness the lights can show: 0 would mean off, which is <see cref="On"/>'s job.</summary>
    public static int NormalizeBrightness(int brightness) => Math.Clamp(brightness, MinBrightness, MaxBrightness);
}

/// <summary>
/// One light. Any subset; fields left null are not changed. <c>On = false</c> turns it off and ignores
/// the rest; a brightness, colour or colour temperature turns it on. A colour wins over a temperature.
/// </summary>
public sealed record LightCommand(bool? On = null, int? Brightness = null, int? ColorTempK = null, string? Color = null);

public sealed record Plug(string Id, string Name, bool On, double? Watts);

public sealed record PlugsState(IReadOnlyList<Plug> Plugs);

// Media

public enum MediaDeviceKind { Speaker, Computer, Phone, Tv, Other }

public enum RepeatMode { Off, All, One }

public enum MediaAction { Play, Pause, Next, Previous }

/// <param name="Uri">The track's <c>spotify:track:…</c> (or episode) URI, so the browser can mark what is playing; null when unknown.</param>
public sealed record Track(string Title, string Artist, string Album, string? ArtUrl, int DurationMs, string? Uri = null);

public sealed record MediaDevice(string Id, string Name, MediaDeviceKind Kind, bool Active);

/// <param name="ProgressMs">Position when <paramref name="ProgressAt"/> was sampled; clients advance it locally.</param>
/// <param name="Volume">0 to 100.</param>
/// <param name="Disallowed">Controls the player will not take right now (no going back within a podcast, for one).</param>
/// <param name="ContextUri">The album, playlist or artist playing, as a <see cref="MediaItem.Uri"/>; null when a track plays on its own or nothing does.</param>
public sealed record MediaState(
    bool IsPlaying,
    Track? Track,
    int ProgressMs,
    DateTimeOffset ProgressAt,
    int Volume,
    bool Shuffle,
    RepeatMode Repeat,
    IReadOnlyList<MediaDevice> Devices,
    IReadOnlyList<MediaAction> Disallowed,
    string? ContextUri = null)
{
    public const int MaxVolume = 100;

    /// <summary>The name the panel's own Spotify Connect speaker (the kiosk browser's player) shows under, unless configured otherwise.</summary>
    public const string PanelDeviceName = "Hearth panel";

    public static int NormalizeVolume(int volume) => Math.Clamp(volume, 0, MaxVolume);

    /// <summary>A position the player can seek to: within <paramref name="track"/>, or 0 with no track.</summary>
    public static int NormalizePosition(int positionMs, Track? track) => Math.Clamp(positionMs, 0, track?.DurationMs ?? 0);

    /// <summary>
    /// Where to start playing when no speaker is active: the one that played last, if it is still
    /// listed; otherwise the panel's own speaker; otherwise the first one listed. Null when there are none.
    /// </summary>
    public static MediaDevice? DeviceToStart(IReadOnlyList<MediaDevice> devices, string? lastDeviceId, string? panelDeviceName)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return devices.FirstOrDefault(d => d.Active)
            ?? devices.FirstOrDefault(d => d.Id == lastDeviceId)
            ?? devices.FirstOrDefault(d => string.Equals(d.Name, panelDeviceName, StringComparison.OrdinalIgnoreCase))
            ?? (devices.Count > 0 ? devices[0] : null);
    }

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

// The music browser. These are answers to GET requests (/api/media/library, /collections/{uri},
// /search), not part of HomeState: the panel asks for them when it opens a list.

public enum MediaItemKind { Track, Album, Artist, Playlist }

/// <summary>One thing the browser lists: a track, album, artist or playlist (Liked Songs counts as a playlist).</summary>
/// <param name="Uri">Spotify's URI, such as <c>spotify:album:…</c>; Liked Songs is <see cref="LikedSongsUri"/>.</param>
/// <param name="Subtitle">The artists of a track or album, the number of songs in a playlist, or "Artist".</param>
/// <param name="ArtUrl">A small (about 300 px) picture, when there is one.</param>
/// <param name="DurationMs">Tracks only.</param>
/// <param name="ContextUri">Tracks only: the album or playlist that plays on from it when it is chosen; null plays it alone.</param>
public sealed record MediaItem(string Uri, MediaItemKind Kind, string Title, string Subtitle, string? ArtUrl, int? DurationMs, string? ContextUri)
{
    /// <summary>The account's Liked Songs. Spotify gives it no context URI it reliably plays, so it plays as a list of tracks.</summary>
    public const string LikedSongsUri = "spotify:collection:tracks";

    /// <summary>The kind a URI names, or null for anything that isn't a Spotify track, album, artist, playlist or Liked Songs.</summary>
    public static MediaItemKind? KindOf(string? uri)
    {
        if (uri == LikedSongsUri)
        {
            return MediaItemKind.Playlist;
        }

        var parts = uri?.Split(':');
        if (parts is not ["spotify", var kind, var id] || id.Length is 0 or > 64 || !id.All(char.IsAsciiLetterOrDigit))
        {
            return null;
        }

        return kind switch
        {
            "track" => MediaItemKind.Track,
            "album" => MediaItemKind.Album,
            "artist" => MediaItemKind.Artist,
            "playlist" => MediaItemKind.Playlist,
            _ => null,
        };
    }
}

/// <param name="Playlists">Liked Songs first, then the account's playlists.</param>
/// <param name="Recent">Recently played tracks, newest first, each once.</param>
public sealed record MediaLibrary(IReadOnlyList<MediaItem> Playlists, IReadOnlyList<MediaItem> Albums, IReadOnlyList<MediaItem> Recent);

/// <summary>An opened album, playlist or artist.</summary>
/// <param name="Item">The album, playlist or artist itself.</param>
/// <param name="Items">The tracks of an album or playlist, in order; the albums of an artist.</param>
/// <param name="Note">Why the list is shorter than it should be, in words for the panel; it still plays in full.</param>
public sealed record MediaDetail(MediaItem Item, IReadOnlyList<MediaItem> Items, string? Note)
{
    /// <summary>
    /// Since February 2026 Spotify lists a playlist's songs to a Development-mode app only when the
    /// account owns or collaborates on it. Playing it still works.
    /// </summary>
    public const string NotOwnedNote = "Spotify only lists the songs of playlists you made or collaborate on. Play starts it from the top.";
}

/// <summary>Search results, up to <see cref="PerKind"/> of each kind.</summary>
public sealed record MediaSearchResults(IReadOnlyList<MediaItem> Tracks, IReadOnlyList<MediaItem> Albums, IReadOnlyList<MediaItem> Artists, IReadOnlyList<MediaItem> Playlists)
{
    /// <summary>Spotify's own cap for a Development-mode app since February 2026.</summary>
    public const int PerKind = 10;

    public const int MaxQueryLength = 100;

    public static MediaSearchResults Empty { get; } = new([], [], [], []);
}

/// <summary>
/// A Spotify access token for the panel's own player: the kiosk browser plays through Spotify's Web
/// Playback SDK, which takes the token in the page. An answer to a request, never part of the state.
/// </summary>
/// <param name="ExpiresAt">When to ask again; a little before Spotify's own expiry.</param>
public sealed record PlayerToken(string AccessToken, DateTimeOffset ExpiresAt);

// Bluetooth: the speakers the panel itself plays through. The Pi is a Spotify Connect device of its
// own, so choosing it in MediaState.Devices sends the music to whichever speaker is connected here.

/// <param name="Id">The device's Bluetooth address, <c>AA:BB:CC:DD:EE:FF</c>.</param>
/// <param name="Busy">Pairing, connecting or disconnecting is under way.</param>
/// <param name="Problem">Why the last attempt failed, in words for the panel; cleared by the next attempt.</param>
public sealed record BluetoothDevice(string Id, string Name, bool Paired, bool Connected, bool Busy, string? Problem);

/// <param name="Available">The panel has a Bluetooth adapter it can use.</param>
/// <param name="Scanning">Looking for new devices; stops by itself after <see cref="ScanLength"/>.</param>
/// <param name="Devices">Audio devices only: connected first, then paired, then the ones found nearby.</param>
public sealed record BluetoothState(bool Available, bool Scanning, IReadOnlyList<BluetoothDevice> Devices)
{
    public static TimeSpan ScanLength { get; } = TimeSpan.FromSeconds(30);

    /// <summary>True for an id shaped like a Bluetooth address, the only ids a command may name.</summary>
    public static bool IsAddress(string id) =>
        id.Length == 17 && id.Select((c, i) => i % 3 == 2 ? c == ':' : char.IsAsciiHexDigit(c)).All(ok => ok);

    /// <summary>The order the panel lists devices in: connected, then paired, then nearby; by name within each.</summary>
    public static IReadOnlyList<BluetoothDevice> Ordered(IEnumerable<BluetoothDevice> devices) =>
        [.. devices.OrderByDescending(d => d.Connected).ThenByDescending(d => d.Paired).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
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

/// <param name="Id">Unique for each occurrence: a weekly event has a different id every week.</param>
/// <param name="AllDay">Start is midnight at the home and End the midnight after the last day.</param>
/// <param name="Note">Where it is, or a short note; null when there is none.</param>
/// <param name="CalendarId">Which of <see cref="CalendarState.Calendars"/> it is on.</param>
public sealed record CalendarEvent(string Id, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, string? Note, string CalendarId);

/// <param name="Id">Stable while the settings keep the calendars in the same order.</param>
/// <param name="Name">As configured, such as "Family" or "Work".</param>
public sealed record CalendarInfo(string Id, string Name);

/// <param name="Events">Everything from the start of today for about a week, in order of start.</param>
/// <param name="Calendars">Every calendar the events come from, in the configured order.</param>
public sealed record CalendarState(IReadOnlyList<CalendarEvent> Events, IReadOnlyList<CalendarInfo> Calendars)
{
    /// <summary>How many events the panel keeps, across every calendar.</summary>
    public const int MaxEvents = 200;

    /// <summary>
    /// The events of several calendars as one list: in order of start (all-day events first on
    /// their day), each event once (the same title, start and end on two calendars is one event,
    /// kept on the first calendar), at most <see cref="MaxEvents"/>.
    /// </summary>
    public static IReadOnlyList<CalendarEvent> Merge(IEnumerable<CalendarEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var seen = new HashSet<(string, DateTimeOffset, DateTimeOffset)>();
        return [.. events
            .Where(e => seen.Add((e.Title.Trim().ToUpperInvariant(), e.Start, e.End)))
            .OrderBy(e => e.Start)
            .ThenByDescending(e => e.AllDay)
            .Take(MaxEvents)];
    }
}

// News: headlines from the configured RSS and Atom feeds. No links: the panel is a kiosk, and
// tapping a headline must not take it off the panel.

/// <param name="Id">The feed's id for the story (its guid, else its link); the same on every refresh.</param>
/// <param name="Source">The feed's name as configured, such as "BBC News".</param>
/// <param name="Summary">A sentence or two of plain text; null when the feed gives none.</param>
/// <param name="PublishedAt">Null when the feed gives no date it can be read from.</param>
/// <param name="ImageUrl">A small https picture of the story, when the feed has one.</param>
public sealed record NewsItem(string Id, string Title, string Source, string? Summary, DateTimeOffset? PublishedAt, string? ImageUrl);

/// <param name="Items">Newest first, at most <see cref="MaxItems"/>.</param>
/// <param name="UpdatedAt">When the headlines were last fetched; the Unix epoch before the first time.</param>
public sealed record NewsState(IReadOnlyList<NewsItem> Items, DateTimeOffset UpdatedAt)
{
    /// <summary>How many headlines the panel keeps, across every feed.</summary>
    public const int MaxItems = 20;

    /// <summary>
    /// The headlines to show from every feed's items: newest first (undated ones after the dated, in
    /// feed order), each story once (by id, and by title, since one story often runs in two feeds of
    /// the same paper), at most <see cref="MaxItems"/>.
    /// </summary>
    public static IReadOnlyList<NewsItem> Latest(IEnumerable<NewsItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return [.. items
            .Select((item, order) => (item, order))
            .OrderByDescending(entry => entry.item.PublishedAt.HasValue)
            .ThenByDescending(entry => entry.item.PublishedAt)
            .ThenBy(entry => entry.order)
            .Select(entry => entry.item)
            .Where(item =>
            {
                // Both sets learn every item, so a later copy is caught by either.
                var newId = ids.Add(item.Id);
                var newTitle = titles.Add(item.Title.Trim());
                return newId && newTitle;
            })
            .Take(MaxItems)];
    }
}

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

// Cameras: every Ring camera, the doorbell first. Live view is WebRTC between the panel and the camera;
// Hearth only passes the offer, the answer and the network candidates between the panel and Home Assistant.

/// <param name="Id">Stable while the camera stays in Home Assistant; used in the snapshot address and for live view.</param>
/// <param name="SnapshotUrl">A still of the latest recording, from Hearth's own origin; null when there is none.</param>
/// <param name="Live">Live view can be asked for.</param>
/// <param name="Online">Home Assistant can reach the camera.</param>
public sealed record CameraState(
    string Id,
    string Name,
    DoorEventKind? LastEventKind,
    DateTimeOffset? LastEventAt,
    string? SnapshotUrl,
    bool Live,
    bool Online);

/// <summary>The cameras, with value equality, so a list read again unchanged is not pushed again.</summary>
public sealed record CamerasState(IReadOnlyList<CameraState> Cameras)
{
    public bool Equals(CamerasState? other) => other is not null && Cameras.SequenceEqual(other.Cameras);

    public override int GetHashCode() => Cameras.Count;
}

/// <summary>A server the panel's WebRTC connection may use to find a way to the camera (STUN or TURN).</summary>
public sealed record IceServer(IReadOnlyList<string> Urls, string? Username, string? Credential);

/// <summary>How the panel sets up its connection for a camera's live view, before it makes its offer.</summary>
/// <param name="DataChannel">A data channel the camera expects in the offer, by label; null for none.</param>
public sealed record LiveConfig(IReadOnlyList<IceServer> IceServers, string? DataChannel);

/// <summary>A network candidate, as the browser's <c>RTCIceCandidate.toJSON()</c> gives it.</summary>
public sealed record IceCandidate(string Candidate, string? SdpMid, int? SdpMLineIndex, string? UsernameFragment);

public enum LiveSignalKind { Session, Answer, Candidate, Error }

/// <summary>
/// What the camera's side sends during live view, in order: the session (whose id the panel's candidates
/// carry), the answer to the panel's offer, then candidates. An error ends it.
/// </summary>
public sealed record LiveSignal(LiveSignalKind Kind, string? SessionId = null, string? Answer = null, IceCandidate? Candidate = null, string? Error = null);

// Car: a Tesla, through Home Assistant's Tesla Fleet integration. Temperatures are in °F and
// distances in miles, whatever units Home Assistant uses.

public enum CarCharging { Disconnected, Stopped, Starting, Charging, Complete, NoPower }

public enum HeatLevel { Off, Low, Medium, High }

/// <summary>What the climate does while the car is parked: Tesla's Keep, Dog and Camp modes.</summary>
public enum CarKeeper { Off, Keep, Dog, Camp }

/// <summary>One-off things the car does; nothing about them stays in <see cref="CarState"/>.</summary>
public enum CarAction { Wake, FlashLights, Honk, Boombox, Homelink, KeylessDriving, UnlockChargeCable, NextTrack, PreviousTrack }

/// <param name="Id">One of <c>seat-front-left</c>, <c>seat-front-right</c>, <c>seat-rear-left</c>, <c>seat-rear-center</c>, <c>seat-rear-right</c>, <c>steering-wheel</c>.</param>
/// <param name="Levels">The levels this heater has; the steering wheel has no Medium.</param>
/// <param name="Auto">Whether the car sets this heater by itself; null when it can't.</param>
public sealed record CarHeater(string Id, string Name, HeatLevel Level, IReadOnlyList<HeatLevel> Levels, bool? Auto)
{
    /// <summary>Equal when every field is, the levels compared item by item.</summary>
    public bool Equals(CarHeater? other) =>
        other is not null && Id == other.Id && Name == other.Name && Level == other.Level && Auto == other.Auto && Levels.SequenceEqual(other.Levels);

    public override int GetHashCode() => HashCode.Combine(Id, Level, Auto);
}

/// <param name="Title">Null when the car says nothing about what plays.</param>
/// <param name="Source">Where it plays from, such as "Spotify".</param>
/// <param name="Volume">0 to 100.</param>
public sealed record CarMedia(bool Playing, string? Title, string? Artist, string? Source, int Volume);

/// <summary>One tyre: its pressure in psi, and whether the car warns that it is low. Null where the car doesn't say.</summary>
public sealed record CarTyre(double? Psi, bool? Low)
{
    public static CarTyre Unknown { get; } = new(null, null);
}

public sealed record CarTyres(CarTyre FrontLeft, CarTyre FrontRight, CarTyre RearLeft, CarTyre RearRight)
{
    public static CarTyres Unknown { get; } = new(CarTyre.Unknown, CarTyre.Unknown, CarTyre.Unknown, CarTyre.Unknown);
}

/// <summary>
/// The car's readouts, for its Diagnostics page. Each is null where the car doesn't say, which includes the ones turned off
/// in Home Assistant (Tesla Fleet starts tyre pressures, the odometer and others off). Distances in miles, speeds in mph.
/// </summary>
/// <param name="UsableBatteryPercent">The charge the car can use, a little under <see cref="CarState.BatteryPercent"/> in the cold.</param>
/// <param name="BatteryHeater">The battery is warming itself.</param>
/// <param name="ChargerVolts">What the charger supplies; a few volts with nothing plugged in.</param>
/// <param name="ChargeRateMph">Miles of range added an hour of charging.</param>
/// <param name="ChargeCable">The kind of cable plugged in, as the car names it, such as <c>IEC</c> or <c>SAE</c>.</param>
/// <param name="FastCharger">The kind of fast charger, as the car names it, such as <c>Supercharger</c>.</param>
/// <param name="ScheduledCharging">A scheduled charge is waiting to start.</param>
/// <param name="Preconditioning">The car is warming or cooling the cabin and battery before a drive.</param>
/// <param name="OverheatCooling">Cabin overheat protection is cooling the car.</param>
/// <param name="Dashcam">The dashcam is recording.</param>
/// <param name="DriverPresent">Someone is in the driver's seat.</param>
/// <param name="LatestVersion">The software waiting to install; null when the car is up to date.</param>
public sealed record CarDiagnostics(
    CarTyres Tyres,
    double? OdometerMiles,
    int? UsableBatteryPercent,
    bool? BatteryHeater,
    double? ChargerVolts,
    double? ChargerAmps,
    double? ChargeRateMph,
    string? ChargeCable,
    string? FastCharger,
    bool? ScheduledCharging,
    bool? Preconditioning,
    bool? OverheatCooling,
    bool? Dashcam,
    bool? DriverPresent,
    string? LatestVersion)
{
    public static CarDiagnostics None { get; } = new(CarTyres.Unknown, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
}

/// <param name="Present">There is a car: false shows no Car page.</param>
/// <param name="Awake">Online. An asleep car still shows what it last reported, and wakes for a command.</param>
/// <param name="ChargeAmps">What the car asks of the charger; null when it doesn't say.</param>
/// <param name="ChargeAmpsMax">The most the charger takes; <see cref="ChargeAmps"/> is from <see cref="MinChargeAmps"/> to this.</param>
/// <param name="FullAt">When charging will reach the limit; null while not charging.</param>
/// <param name="FrunkOpen">Null when the car doesn't say. The frunk only opens from here; it is closed by hand.</param>
/// <param name="Open">Doors and windows that are open, by name, such as "Rear passenger door".</param>
/// <param name="Location">"Home", "Away" or the name of the zone it is in; never a position.</param>
/// <param name="Actions">The <see cref="CarAction"/>s this car offers.</param>
/// <param name="Problem">Why the last command failed, in the car's words; cleared by the next command that works.</param>
/// <param name="Diagnostics">The car's readouts, for its Diagnostics page.</param>
public sealed record CarState(
    bool Present,
    string Name,
    bool Awake,
    bool Locked,
    int? BatteryPercent,
    double? RangeMiles,
    CarCharging Charging,
    bool PluggedIn,
    double? ChargerKw,
    double? EnergyAddedKwh,
    DateTimeOffset? FullAt,
    int ChargeLimit,
    int? ChargeAmps,
    int ChargeAmpsMax,
    bool ClimateOn,
    CarKeeper Keeper,
    double TargetF,
    double? InsideF,
    double? OutsideF,
    bool Defrost,
    IReadOnlyList<CarHeater> Heaters,
    bool Sentry,
    bool? FrunkOpen,
    bool? TrunkOpen,
    bool? ChargePortOpen,
    bool? WindowsOpen,
    IReadOnlyList<string> Open,
    string? Location,
    CarMedia? Media,
    IReadOnlyList<CarAction> Actions,
    string? SoftwareVersion,
    string? Problem,
    CarDiagnostics Diagnostics)
{
    public const int MinChargeLimit = 50;
    public const int MaxChargeLimit = 100;
    public const int MinChargeAmps = 5;

    /// <summary>Tesla's cabin range, 15 °C to 28 °C.</summary>
    public const double MinTargetF = 59;
    public const double MaxTargetF = 82;

    /// <summary>
    /// Equal when every field is, the lists compared item by item, so a car read again unchanged is not a change
    /// (Home Assistant reports every entity in the house, and each report reads the car again). A new field must be
    /// added here too; <c>DomainRulesTests</c> checks that every field counts.
    /// </summary>
    public bool Equals(CarState? other) =>
        other is not null
        && Present == other.Present && Name == other.Name && Awake == other.Awake && Locked == other.Locked
        && BatteryPercent == other.BatteryPercent && Nullable.Equals(RangeMiles, other.RangeMiles) && Charging == other.Charging
        && PluggedIn == other.PluggedIn && Nullable.Equals(ChargerKw, other.ChargerKw) && Nullable.Equals(EnergyAddedKwh, other.EnergyAddedKwh)
        && FullAt == other.FullAt && ChargeLimit == other.ChargeLimit && ChargeAmps == other.ChargeAmps && ChargeAmpsMax == other.ChargeAmpsMax
        && ClimateOn == other.ClimateOn && Keeper == other.Keeper && TargetF.Equals(other.TargetF)
        && Nullable.Equals(InsideF, other.InsideF) && Nullable.Equals(OutsideF, other.OutsideF) && Defrost == other.Defrost
        && Heaters.SequenceEqual(other.Heaters) && Sentry == other.Sentry && FrunkOpen == other.FrunkOpen && TrunkOpen == other.TrunkOpen
        && ChargePortOpen == other.ChargePortOpen && WindowsOpen == other.WindowsOpen && Open.SequenceEqual(other.Open)
        && Location == other.Location && Media == other.Media && Actions.SequenceEqual(other.Actions)
        && SoftwareVersion == other.SoftwareVersion && Problem == other.Problem && Diagnostics == other.Diagnostics;

    public override int GetHashCode() => HashCode.Combine(Name, Locked, BatteryPercent, Charging, ClimateOn, Problem);

    /// <summary>No car: the panel shows no Car page.</summary>
    public static CarState None { get; } = new(
        false, "", false, false, null, null, CarCharging.Disconnected, false, null, null, null, MinChargeLimit, null, 0,
        false, CarKeeper.Off, 70, null, null, false, [], false, null, null, null, null, [], null, null, [], null, null, CarDiagnostics.None);

    public static int NormalizeChargeLimit(int percent) => Math.Clamp(percent, MinChargeLimit, MaxChargeLimit);

    public static int NormalizeChargeAmps(int amps, int max) => Math.Clamp(amps, MinChargeAmps, Math.Max(MinChargeAmps, max));

    /// <summary>A target the car takes: whole degrees, inside the range.</summary>
    public static double NormalizeTarget(double targetF) => Math.Clamp(Math.Round(targetF), MinTargetF, MaxTargetF);

    /// <summary>
    /// This state as the car will have it once <paramref name="command"/> is done, as the panel predicts it. A keeper
    /// or defrost turns the climate on; turning the climate off ends both. Charging only starts when plugged in.
    /// </summary>
    public CarState With(CarCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var next = this with { Problem = null };
        if (command.Locked is { } locked)
        {
            next = next with { Locked = locked };
        }

        if (command.Climate is { } climate)
        {
            next = climate ? next with { ClimateOn = true } : next with { ClimateOn = false, Keeper = CarKeeper.Off, Defrost = false };
        }

        if (command.Keeper is { } keeper)
        {
            next = next with { Keeper = keeper, ClimateOn = keeper != CarKeeper.Off || next.ClimateOn };
        }

        if (command.TargetF is { } target)
        {
            next = next with { TargetF = NormalizeTarget(target) };
        }

        if (command.Defrost is { } defrost)
        {
            next = next with { Defrost = defrost, ClimateOn = defrost || next.ClimateOn };
        }

        if (command.Sentry is { } sentry)
        {
            next = next with { Sentry = sentry };
        }

        if (command.Charging is { } charging && PluggedIn)
        {
            next = next with { Charging = charging ? CarCharging.Starting : CarCharging.Stopped };
        }

        if (command.ChargeLimit is { } limit)
        {
            next = next with { ChargeLimit = NormalizeChargeLimit(limit) };
        }

        if (command.ChargeAmps is { } amps && ChargeAmps is not null)
        {
            next = next with { ChargeAmps = NormalizeChargeAmps(amps, ChargeAmpsMax) };
        }

        if (command.FrunkOpen == true && FrunkOpen is not null)
        {
            next = next with { FrunkOpen = true };
        }

        if (command.TrunkOpen is { } trunk && TrunkOpen is not null)
        {
            next = next with { TrunkOpen = trunk };
        }

        if (command.ChargePortOpen is { } port && ChargePortOpen is not null)
        {
            next = next with { ChargePortOpen = port };
        }

        if (command.WindowsOpen is { } windows && WindowsOpen is not null)
        {
            next = next with { WindowsOpen = windows };
        }

        if (Media is { } media)
        {
            if (command.Volume is { } volume)
            {
                media = media with { Volume = MediaState.NormalizeVolume(volume) };
            }

            if (command.Playing is { } playing)
            {
                media = media with { Playing = playing };
            }

            next = next with { Media = media };
        }

        return next;
    }

    /// <summary>This state with one heater changed. Choosing a level turns its Auto off, as in the car.</summary>
    public CarState With(string heaterId, CarHeaterCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return this with
        {
            Problem = null,
            Heaters = [.. Heaters.Select(heater =>
            {
                if (heater.Id != heaterId)
                {
                    return heater;
                }

                if (command.Level is { } level && heater.Levels.Contains(level))
                {
                    heater = heater with { Level = level, Auto = heater.Auto is null ? null : false };
                }

                return command.Auto is { } auto && heater.Auto is not null ? heater with { Auto = auto } : heater;
            })],
        };
    }
}

/// <summary>
/// Any subset; fields left null are not changed. Each field is one command to the car, sent in this order. The frunk
/// only opens (<c>FrunkOpen = false</c> is ignored); <c>WindowsOpen</c> vents or closes all the windows together.
/// </summary>
public sealed record CarCommand(
    bool? Locked = null,
    bool? Climate = null,
    CarKeeper? Keeper = null,
    double? TargetF = null,
    bool? Defrost = null,
    bool? Sentry = null,
    bool? Charging = null,
    int? ChargeLimit = null,
    int? ChargeAmps = null,
    bool? FrunkOpen = null,
    bool? TrunkOpen = null,
    bool? ChargePortOpen = null,
    bool? WindowsOpen = null,
    int? Volume = null,
    bool? Playing = null);

/// <summary>One heater: a level, or whether the car sets it by itself.</summary>
public sealed record CarHeaterCommand(HeatLevel? Level = null, bool? Auto = null);

// Health: each person's Apple Health (sent by the Health Auto Export app into Home Assistant) and their
// recent workouts from Strava. People are named in settings only. Every reading is null until the phone sends
// it: a day's totals (activity, food) only count on the day they were sent; the rest stand for a while after.

public sealed record HealthState(IReadOnlyList<HealthPerson> People)
{
    public static HealthState None { get; } = new([]);

    /// <summary>The state with one person changed; unchanged when nobody has that id.</summary>
    public HealthState Update(string personId, Func<HealthPerson, HealthPerson> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return People.Any(p => p.Id == personId)
            ? new HealthState([.. People.Select(p => p.Id == personId ? change(p) : p)])
            : this;
    }

    public bool Equals(HealthState? other) => other is not null && People.SequenceEqual(other.People);

    public override int GetHashCode() => People.Count;
}

/// <param name="Id">Stable for the life of the settings, such as <c>person-1</c>.</param>
/// <param name="Name">As set in the settings.</param>
/// <param name="Other">Every other reading the phone sends, as it sends it, by name.</param>
/// <param name="Week">The last seven days, oldest first, today last.</param>
/// <param name="Workouts">From Strava, newest first.</param>
/// <param name="HealthSyncedAt">When the phone last sent Apple Health readings.</param>
/// <param name="AppleHealth">Apple Health is set up for this person.</param>
/// <param name="Strava">Strava is set up for this person.</param>
public sealed record HealthPerson(
    string Id,
    string Name,
    HealthActivity Activity,
    HealthHeart Heart,
    HealthSleep Sleep,
    HealthNutrition Nutrition,
    HealthMobility Mobility,
    HealthBody Body,
    IReadOnlyList<HealthReading> Other,
    IReadOnlyList<HealthDay> Week,
    IReadOnlyList<Workout> Workouts,
    DateTimeOffset? HealthSyncedAt,
    bool AppleHealth,
    bool Strava)
{
    /// <summary>Someone with nothing read yet.</summary>
    public static HealthPerson Empty(string id, string name, bool appleHealth, bool strava) =>
        new(id, name, HealthActivity.None, HealthHeart.None, HealthSleep.None, HealthNutrition.None, HealthMobility.None,
            HealthBody.None, [], [], [], null, appleHealth, strava);

    public bool Equals(HealthPerson? other) =>
        other is not null
        && Id == other.Id
        && Name == other.Name
        && Activity == other.Activity
        && Heart == other.Heart
        && Sleep == other.Sleep
        && Nutrition == other.Nutrition
        && Mobility == other.Mobility
        && Body == other.Body
        && Other.SequenceEqual(other.Other)
        && Week.SequenceEqual(other.Week)
        && Workouts.SequenceEqual(other.Workouts)
        && HealthSyncedAt == other.HealthSyncedAt
        && AppleHealth == other.AppleHealth
        && Strava == other.Strava;

    public override int GetHashCode() => HashCode.Combine(Id, Activity, Week.Count, Workouts.Count);
}

/// <summary>Today's movement so far.</summary>
/// <param name="ActiveCalories">Energy burned moving, in kilocalories.</param>
/// <param name="RestingCalories">Energy burned at rest (basal), in kilocalories.</param>
/// <param name="MoveMinutes">Apple's move time, used in place of calories by some.</param>
/// <param name="StandHours">Hours with at least a minute of standing.</param>
/// <param name="DistanceMiles">Walking and running.</param>
/// <param name="DaylightMinutes">Time spent in daylight.</param>
public sealed record HealthActivity(
    int? Steps,
    int? ActiveCalories,
    int? RestingCalories,
    int? ExerciseMinutes,
    int? MoveMinutes,
    int? StandHours,
    int? StandMinutes,
    double? DistanceMiles,
    double? CyclingMiles,
    int? SwimmingYards,
    int? FlightsClimbed,
    int? DaylightMinutes)
{
    public static HealthActivity None { get; } = new(null, null, null, null, null, null, null, null, null, null, null, null);
}

/// <summary>The heart and breathing, as the watch last measured them (today's figures where it measures all day).</summary>
/// <param name="Resting">Beats a minute at rest.</param>
/// <param name="Average">Today's average, lowest and highest.</param>
/// <param name="Walking">Average while walking.</param>
/// <param name="VariabilityMs">Heart rate variability (SDNN).</param>
/// <param name="RespiratoryRate">Breaths a minute.</param>
/// <param name="UpdatedAt">When the phone last changed any of these.</param>
public sealed record HealthHeart(
    int? Resting,
    int? Average,
    int? Lowest,
    int? Highest,
    int? Walking,
    int? VariabilityMs,
    double? RespiratoryRate,
    int? BloodOxygenPercent,
    DateTimeOffset? UpdatedAt)
{
    public static HealthHeart None { get; } = new(null, null, null, null, null, null, null, null, null);
}

/// <summary>Last night's sleep, by stage, in hours; null when the phone hasn't sent a night since yesterday.</summary>
/// <param name="TotalHours">Asleep, all stages together.</param>
/// <param name="AwakeHours">Awake during the night.</param>
/// <param name="InBedHours">In bed, where a phone or bed sensor tracks it rather than a watch.</param>
public sealed record HealthSleep(
    double? TotalHours,
    double? CoreHours,
    double? DeepHours,
    double? RemHours,
    double? AwakeHours,
    double? InBedHours,
    DateTimeOffset? UpdatedAt)
{
    public static HealthSleep None { get; } = new(null, null, null, null, null, null, null);
}

/// <summary>What has been logged as eaten and drunk today (by an app such as Lose It! writing to Apple Health).</summary>
/// <param name="Calories">Dietary energy, in kilocalories.</param>
/// <param name="AlcoholDrinks">Standard drinks.</param>
/// <param name="Micronutrients">Vitamins, minerals and the finer fats, as logged.</param>
public sealed record HealthNutrition(
    int? Calories,
    double? ProteinG,
    double? CarbsG,
    double? FatG,
    double? SaturatedFatG,
    double? FiberG,
    double? SugarG,
    double? SodiumMg,
    double? CholesterolMg,
    double? WaterFlOz,
    double? CaffeineMg,
    double? AlcoholDrinks,
    IReadOnlyList<HealthReading> Micronutrients)
{
    public static HealthNutrition None { get; } = new(null, null, null, null, null, null, null, null, null, null, null, null, []);

    public bool Equals(HealthNutrition? other) =>
        other is not null
        && Calories == other.Calories
        && ProteinG == other.ProteinG
        && CarbsG == other.CarbsG
        && FatG == other.FatG
        && SaturatedFatG == other.SaturatedFatG
        && FiberG == other.FiberG
        && SugarG == other.SugarG
        && SodiumMg == other.SodiumMg
        && CholesterolMg == other.CholesterolMg
        && WaterFlOz == other.WaterFlOz
        && CaffeineMg == other.CaffeineMg
        && AlcoholDrinks == other.AlcoholDrinks
        && Micronutrients.SequenceEqual(other.Micronutrients);

    public override int GetHashCode() => HashCode.Combine(Calories, ProteinG, Micronutrients.Count);
}

/// <summary>How the person walks, as the phone measures it in a pocket, and their hearing exposure.</summary>
/// <param name="AsymmetryPercent">Of steps where one foot moves faster than the other.</param>
/// <param name="DoubleSupportPercent">Of the time walking with both feet on the ground.</param>
/// <param name="SixMinuteWalkFeet">How far the phone estimates they could walk in six minutes.</param>
/// <param name="HeadphoneAudioDb">The day's headphone level, in decibels.</param>
/// <param name="PhysicalEffortMets">Today's effort, in METs (kcal per hour per kg).</param>
public sealed record HealthMobility(
    double? WalkingSpeedMph,
    double? StepLengthIn,
    double? AsymmetryPercent,
    double? DoubleSupportPercent,
    double? StairUpFtPerSec,
    double? StairDownFtPerSec,
    int? SixMinuteWalkFeet,
    double? HeadphoneAudioDb,
    double? PhysicalEffortMets,
    DateTimeOffset? UpdatedAt)
{
    public static HealthMobility None { get; } = new(null, null, null, null, null, null, null, null, null, null);
}

/// <param name="WeightLb">The latest weighing, however old.</param>
public sealed record HealthBody(double? WeightLb, DateTimeOffset? WeighedAt, double? BodyFatPercent, double? BodyMassIndex)
{
    public static HealthBody None { get; } = new(null, null, null, null);
}

/// <summary>One reading as the phone sent it.</summary>
/// <param name="Id">The metric's id in Health Auto Export, such as <c>vitamin_c</c>.</param>
/// <param name="Name">Readable, such as "Vitamin C".</param>
/// <param name="Unit">As Apple Health gives it, such as <c>mg</c> or <c>count/min</c>; empty for none.</param>
/// <param name="At">When the phone last changed it.</param>
public sealed record HealthReading(string Id, string Name, double Value, string Unit, DateTimeOffset At);

/// <summary>One day; each null when the phone sent nothing for it that day.</summary>
/// <param name="SleepHours">The night that ended that morning.</param>
/// <param name="CaloriesEaten">Dietary energy logged.</param>
/// <param name="WeightLb">That day's weighing.</param>
public sealed record HealthDay(
    DateOnly Date,
    int? Steps,
    int? ExerciseMinutes,
    int? ActiveCalories,
    int? StandHours,
    double? SleepHours,
    int? RestingHeartRate,
    int? VariabilityMs,
    int? CaloriesEaten,
    double? WeightLb);

public enum WorkoutKind { Run, Ride, Walk, Hike, Swim, Strength, Yoga, Other }

/// <summary>One workout from Strava.</summary>
/// <param name="Name">As titled in Strava, such as "Morning Run".</param>
/// <param name="MovingSeconds">Time spent moving, which leaves out stops.</param>
/// <param name="DistanceMiles">Null for workouts that go nowhere, such as weights.</param>
/// <param name="ElevationFeet">Climbing; null when there was none.</param>
/// <param name="AverageHeartRate">Beats a minute, when a heart rate monitor was worn.</param>
public sealed record Workout(
    string Id,
    WorkoutKind Kind,
    string Name,
    DateTimeOffset Start,
    int MovingSeconds,
    double? DistanceMiles,
    double? ElevationFeet,
    int? AverageHeartRate);

// Timers and routines

public sealed record HomeTimer(string Id, string Label, int DurationSec, DateTimeOffset EndsAt);

public sealed record TimersState(IReadOnlyList<HomeTimer> Timers);

public sealed record RoutineSummary(string Id, string Name);

public sealed record RoutinesState(IReadOnlyList<RoutineSummary> Routines);

// System

public enum IntegrationStatus { Ok, Simulated, Degraded, Offline, NotConfigured }

public sealed record Integration(string Id, string Name, IntegrationStatus Status, string? Detail);

/// <param name="NeighborhoodUrl">
/// The neighborhood's website, which the kiosk browser can open over the panel; null when not set.
/// </param>
public sealed record SystemState(string Version, IReadOnlyList<Integration> Integrations, string? NeighborhoodUrl)
{
    /// <summary>
    /// The address the panel opens for a configured website, or null when it is not a web address.
    /// Always https: a sign-in kept in a secure cookie does not survive on plain http.
    /// </summary>
    public static string? SiteUrl(string? configured) =>
        Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && uri.Host.Contains('.', StringComparison.Ordinal)
            ? new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = uri.Scheme == Uri.UriSchemeHttps && !uri.IsDefaultPort ? uri.Port : -1 }.Uri.AbsoluteUri
            : null;
}
