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
        new TimersState([]),
        new RoutinesState([]),
        new SystemState("", []));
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

// Timers and routines

public sealed record HomeTimer(string Id, string Label, int DurationSec, DateTimeOffset EndsAt);

public sealed record TimersState(IReadOnlyList<HomeTimer> Timers);

public sealed record RoutineSummary(string Id, string Name);

public sealed record RoutinesState(IReadOnlyList<RoutineSummary> Routines);

// System

public enum IntegrationStatus { Ok, Simulated, Degraded, Offline, NotConfigured }

public sealed record Integration(string Id, string Name, IntegrationStatus Status, string? Detail);

public sealed record SystemState(string Version, IReadOnlyList<Integration> Integrations);
