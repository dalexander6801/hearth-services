using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;

namespace Hearth.Infrastructure.HomeAssistant;

/// <param name="Unavailable">Names of plugs Home Assistant cannot reach (offline, or the Tuya cloud not answering).</param>
/// <param name="Missing">Configured entity ids that Home Assistant does not have.</param>
internal sealed record PlugsReport(IReadOnlyList<Plug> Plugs, IReadOnlyList<string> Unavailable, IReadOnlyList<string> Missing);

internal enum DoorbellPresence { NotFound, Unavailable, Available }

/// <param name="CameraEntityId">The camera whose still <see cref="DoorState.SnapshotUrl"/> serves; null when there is none to show.</param>
internal sealed record DoorReport(DoorState State, string? CameraEntityId, DoorbellPresence Presence);

/// <summary>
/// Home Assistant's WebSocket answers, read into Hearth's records. Pure: no I/O, no clock. Formats are those of
/// <c>config/entity_registry/list</c>, <c>config/device_registry/list</c>, <c>get_states</c> and the
/// <c>state_changed</c> event (https://developers.home-assistant.io/docs/api/websocket).
/// </summary>
internal static class HomeAssistantMapper
{
    public const string TuyaPlatform = "tuya";
    public const string RingPlatform = "ring";

    // The Ring integration's entity kinds (their translation keys, and the end of their unique ids).
    private const string RingDing = "ding";
    private const string RingMotion = "motion";
    private const string RingLiveView = "live_view";
    private const string RingLastRecording = "last_recording";
    private const string RingLastActivity = "last_activity";

    // --- Reading Home Assistant's answers ---

    public static List<HaEntity> ParseEntityRegistry(JsonElement result)
    {
        var entities = new List<HaEntity>();
        foreach (var entry in Items(result))
        {
            if (Text(entry, "entity_id") is not { } entityId || Text(entry, "platform") is not { } platform)
            {
                continue;
            }

            entities.Add(new HaEntity(
                entityId,
                platform,
                Text(entry, "device_id"),
                Text(entry, "name"),
                Text(entry, "translation_key"),
                Text(entry, "unique_id"),
                Text(entry, "entity_category"),
                Hidden: Text(entry, "disabled_by") is not null || Text(entry, "hidden_by") is not null));
        }

        return entities;
    }

    public static List<HaDevice> ParseDeviceRegistry(JsonElement result)
    {
        var devices = new List<HaDevice>();
        foreach (var entry in Items(result))
        {
            if (Text(entry, "id") is { } id && (Text(entry, "name_by_user") ?? Text(entry, "name")) is { } name)
            {
                devices.Add(new HaDevice(id, name));
            }
        }

        return devices;
    }

    public static List<HaState> ParseStates(JsonElement result) =>
        [.. Items(result).Select(ParseState).OfType<HaState>()];

    public static HaState? ParseState(JsonElement state)
    {
        if (state.ValueKind != JsonValueKind.Object
            || Text(state, "entity_id") is not { } entityId
            || Text(state, "state") is not { } value)
        {
            return null;
        }

        var attributes = ImmutableDictionary.CreateBuilder<string, string?>(StringComparer.Ordinal);
        if (state.TryGetProperty("attributes", out var all) && all.ValueKind == JsonValueKind.Object)
        {
            foreach (var attribute in all.EnumerateObject())
            {
                switch (attribute.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        attributes[attribute.Name] = attribute.Value.GetString();
                        break;
                    case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                        attributes[attribute.Name] = attribute.Value.GetRawText();
                        break;
                    case JsonValueKind.Null:
                        attributes[attribute.Name] = null;
                        break;
                }
            }
        }

        var lastChanged = Timestamp(Text(state, "last_changed")) ?? DateTimeOffset.UnixEpoch;
        var lastUpdated = Timestamp(Text(state, "last_updated")) ?? lastChanged;
        return new HaState(entityId, value, attributes.ToImmutable(), lastChanged, lastUpdated);
    }

    /// <summary>
    /// The entity and its new state from a <c>state_changed</c> event (the message's <c>event</c> object). The new
    /// state is null when the entity was removed. Null for anything else.
    /// </summary>
    public static (string EntityId, HaState? NewState)? ParseStateChanged(JsonElement @event)
    {
        if (Text(@event, "event_type") != "state_changed"
            || !@event.TryGetProperty("data", out var data)
            || Text(data, "entity_id") is not { } entityId)
        {
            return null;
        }

        var newState = data.TryGetProperty("new_state", out var state) ? ParseState(state) : null;
        return (entityId, newState);
    }

    // --- Plugs ---

    /// <summary>
    /// The plugs: the <paramref name="configured"/> switch entities in that order, or when none are configured,
    /// every switch the Tuya integration provides that isn't a settings switch (child lock, indicator light).
    /// </summary>
    public static PlugsReport Plugs(HaSnapshot snapshot, IReadOnlyCollection<string> configured)
    {
        List<string> chosen;
        var missing = new List<string>();
        if (configured.Count > 0)
        {
            chosen = [];
            foreach (var entityId in configured.Select(id => id.Trim()).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal))
            {
                if (snapshot.States.ContainsKey(entityId) || snapshot.Entities.ContainsKey(entityId))
                {
                    chosen.Add(entityId);
                }
                else
                {
                    missing.Add(entityId);
                }
            }
        }
        else
        {
            chosen = [.. snapshot.Entities.Values
                .Where(e => e.Domain == "switch" && e.Platform == TuyaPlatform && e.EntityCategory is null && !e.Hidden)
                .Select(e => e.EntityId)];
        }

        // A power strip is one device with several outlets and one power reading for them all, so the reading
        // and the device's name only go to a plug that is its device's only outlet.
        var plugsOnDevice = snapshot.Entities.Values
            .Where(e => e.Domain == "switch" && e.EntityCategory is null && !e.Hidden && e.DeviceId is not null)
            .GroupBy(e => e.DeviceId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var plugs = new List<Plug>();
        var unavailable = new List<string>();
        foreach (var entityId in chosen)
        {
            var deviceId = snapshot.Entities.GetValueOrDefault(entityId)?.DeviceId;
            var alone = deviceId is not null && plugsOnDevice.GetValueOrDefault(deviceId) == 1;
            var state = snapshot.StateOf(entityId);
            var name = (alone ? snapshot.Devices.GetValueOrDefault(deviceId!)?.Name : null)
                ?? state?.Attribute("friendly_name")
                ?? entityId;

            if (state is not { IsAvailable: true })
            {
                unavailable.Add(name);
                plugs.Add(new Plug(entityId, name, false, null));
                continue;
            }

            plugs.Add(new Plug(entityId, name, state.State == "on", alone ? DevicePower(snapshot, deviceId!) : null));
        }

        if (configured.Count == 0)
        {
            plugs.Sort((a, b) =>
            {
                var byName = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                return byName != 0 ? byName : StringComparer.Ordinal.Compare(a.Id, b.Id);
            });
            unavailable.Sort(StringComparer.OrdinalIgnoreCase);
        }

        return new PlugsReport(plugs, unavailable, missing);
    }

    /// <summary>A power sensor's reading in watts; null when it has none or isn't a power sensor.</summary>
    public static double? Watts(HaState? sensor)
    {
        if (sensor is not { IsAvailable: true }
            || sensor.Attribute("device_class") != "power"
            || !double.TryParse(sensor.State, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !double.IsFinite(value))
        {
            return null;
        }

        var watts = sensor.Attribute("unit_of_measurement") switch
        {
            "kW" => value * 1000,
            "mW" => value / 1000,
            _ => value,
        };
        return Math.Round(watts, 1);
    }

    private static double? DevicePower(HaSnapshot snapshot, string deviceId) =>
        snapshot.Entities.Values
            .Where(e => e.DeviceId == deviceId && e.Domain == "sensor" && !e.Hidden)
            .OrderBy(e => e.EntityId, StringComparer.Ordinal)
            .Select(e => Watts(snapshot.StateOf(e.EntityId)))
            .FirstOrDefault(watts => watts is not null);

    // --- Front door ---

    /// <summary>
    /// The front door from the Ring integration: the device named <paramref name="doorbell"/>, or else the
    /// doorbell (the Ring device that reports presses). The latest press or motion is the last event: from the
    /// event entities, which only know what happened since Home Assistant started, or from the last-activity
    /// sensor, which Ring's history fills in a little later.
    /// </summary>
    public static DoorReport Door(HaSnapshot snapshot, string? doorbell)
    {
        var ring = snapshot.Entities.Values
            .Where(e => e.Platform == RingPlatform && e.DeviceId is not null && !e.Hidden)
            .GroupBy(e => e.DeviceId!, StringComparer.Ordinal)
            .Select(g => (Name: snapshot.Devices.GetValueOrDefault(g.Key)?.Name ?? g.Key, Entities: g.ToList()))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var device = string.IsNullOrWhiteSpace(doorbell)
            ? ring.FirstOrDefault(d => Find(d.Entities, "event", RingDing) is not null)
            : ring.FirstOrDefault(d => string.Equals(d.Name, doorbell.Trim(), StringComparison.OrdinalIgnoreCase));
        if (device.Entities is null)
        {
            return new DoorReport(new DoorState(null, null, null), null, DoorbellPresence.NotFound);
        }

        DoorEventKind? kind = null;
        DateTimeOffset? at = null;
        foreach (var (entity, eventKind) in new[] { (Find(device.Entities, "event", RingDing), DoorEventKind.Ring), (Find(device.Entities, "event", RingMotion), DoorEventKind.Motion) })
        {
            // An event entity's state is when it last fired; "unknown" until it ever has.
            if (Timestamp(snapshot.StateOf(entity?.EntityId)?.State) is { } fired && (at is null || fired > at))
            {
                kind = eventKind;
                at = fired;
            }
        }

        // Ring's history: the latest recorded event and what it was. A live view someone opened is not an event.
        var activity = snapshot.StateOf(Find(device.Entities, "sensor", RingLastActivity)?.EntityId);
        var activityKind = activity?.Attribute("category") switch
        {
            "ding" => DoorEventKind.Ring,
            "motion" => DoorEventKind.Motion,
            _ => (DoorEventKind?)null,
        };
        if (activityKind is not null && Timestamp(activity!.State) is { } recorded && (at is null || recorded > at))
        {
            kind = activityKind;
            at = recorded;
        }

        var reachable = device.Entities.Any(e => snapshot.StateOf(e.EntityId) is { State: not "unavailable" });
        var camera = Find(device.Entities, "camera", RingLiveView) ?? Find(device.Entities, "camera", RingLastRecording);
        var version = SnapshotVersion(snapshot.StateOf(camera?.EntityId), at);
        return new DoorReport(
            new DoorState(kind, at, version is null ? null : DoorSnapshot.Url(version)),
            version is null ? null : camera!.EntityId,
            reachable ? DoorbellPresence.Available : DoorbellPresence.Unavailable);
    }

    /// <summary>
    /// What changes when the camera's still does. Ring's cameras in Home Assistant show a frame of the latest
    /// recording and say which one in <c>last_video_id</c>; null there means there is no recording to show
    /// (a Ring Protect subscription keeps them). Without that attribute, the latest event stands in.
    /// </summary>
    private static string? SnapshotVersion(HaState? camera, DateTimeOffset? lastEvent)
    {
        if (camera is null || camera.State == "unavailable")
        {
            return null;
        }

        if (camera.Attributes.TryGetValue("last_video_id", out var videoId))
        {
            return string.IsNullOrEmpty(videoId) ? null : videoId;
        }

        return (lastEvent?.ToUnixTimeSeconds() ?? 0).ToString(CultureInfo.InvariantCulture);
    }

    private static HaEntity? Find(List<HaEntity> entities, string domain, string kind) =>
        entities
            .Where(e => e.Domain == domain && Kind(e) == kind)
            .OrderBy(e => e.EntityId, StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>The Ring integration's kind of entity: its translation key, else the end of its unique id (<c>{device}-{kind}</c>).</summary>
    private static string? Kind(HaEntity entity) =>
        entity.TranslationKey
        ?? (entity.UniqueId is { } unique && unique.LastIndexOf('-') is var dash and >= 0 ? unique[(dash + 1)..] : null);

    // --- Health ---

    /// <summary>What the plugs and Ring show while Home Assistant is not connected.</summary>
    public static (IntegrationStatus Status, string Detail) ConnectionHealth(HomeAssistantStatus status) => status switch
    {
        HomeAssistantStatus.Unauthorized => (IntegrationStatus.Offline, "Home Assistant refused the token: make a new one (deploy/.env.example)"),
        HomeAssistantStatus.Unreachable => (IntegrationStatus.Offline, "Home Assistant unreachable"),
        _ => (IntegrationStatus.Offline, "Connecting to Home Assistant"),
    };

    public static (IntegrationStatus Status, string? Detail) PlugsHealth(PlugsReport report)
    {
        if (report.Plugs.Count == 0 && report.Missing.Count == 0)
        {
            return (IntegrationStatus.Degraded, "No Tuya plugs in Home Assistant: add the Tuya integration there");
        }

        var problems = new List<string>();
        if (report.Missing.Count > 0)
        {
            problems.Add($"Not in Home Assistant: {string.Join(", ", report.Missing)}");
        }

        if (report.Unavailable.Count > 0)
        {
            problems.Add($"Not responding: {string.Join(", ", report.Unavailable)}");
        }

        return problems.Count == 0 ? (IntegrationStatus.Ok, null) : (IntegrationStatus.Degraded, string.Join("; ", problems));
    }

    public static (IntegrationStatus Status, string? Detail) DoorHealth(DoorReport report, string? doorbell) => report.Presence switch
    {
        DoorbellPresence.Available => (IntegrationStatus.Ok, null),
        DoorbellPresence.Unavailable => (IntegrationStatus.Degraded, "The Ring doorbell is unavailable in Home Assistant"),
        _ when !string.IsNullOrWhiteSpace(doorbell) => (IntegrationStatus.Degraded, $"No Ring device named \"{doorbell.Trim()}\" in Home Assistant"),
        _ => (IntegrationStatus.Degraded, "No Ring doorbell in Home Assistant: add the Ring integration there"),
    };

    // --- Helpers ---

    private static IEnumerable<JsonElement> Items(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? Timestamp(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value : null;
}
