using System.Text.Json.Nodes;
using Hearth.Domain;

namespace Hearth.Infrastructure.Hue;

/// <summary>What an event-stream message did to the local copy of the bridge's resources.</summary>
internal enum HueChange
{
    /// <summary>Nothing tracked changed: the message was about other resources, or repeated known values.</summary>
    Unchanged,

    /// <summary>Tracked resources changed in place; the lights slice needs publishing.</summary>
    Changed,

    /// <summary>Tracked resources were added or removed, which calls for a full reload.</summary>
    Reload,
}

/// <summary>
/// A local copy of the bridge's resources (Hue API v2), keyed by resource id. Loaded in full on
/// connect, then kept current by merging event-stream updates, and mapped to the lights slice.
/// </summary>
internal sealed class HueResources
{
    public static readonly string[] Types = ["room", "light", "grouped_light", "scene"];

    private readonly Dictionary<string, Dictionary<string, JsonObject>> _byType =
        Types.ToDictionary(t => t, _ => new Dictionary<string, JsonObject>(StringComparer.Ordinal));

    /// <summary>Replaces everything of one type with the <c>data</c> array of a <c>GET /resource/{type}</c> response.</summary>
    public void Load(string type, JsonArray data)
    {
        var resources = _byType[type];
        resources.Clear();
        foreach (var item in data.OfType<JsonObject>())
        {
            if (Text(item, "id") is { } id)
            {
                resources[id] = (JsonObject)item.DeepClone();
            }
        }
    }

    /// <summary>
    /// Applies one event-stream message (a JSON array of events). Most of the stream is about resources
    /// this copy doesn't track (motion, light level, connectivity, battery), and those change nothing.
    /// </summary>
    public HueChange Apply(JsonArray events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var outcome = HueChange.Unchanged;
        foreach (var e in events.OfType<JsonObject>())
        {
            var changes = (e["data"] as JsonArray ?? []).OfType<JsonObject>();
            if (Text(e, "type") != "update")
            {
                // add or delete: only a tracked type changes which rooms, lights and scenes exist.
                if (changes.Any(c => Text(c, "type") is { } type && _byType.ContainsKey(type)))
                {
                    return HueChange.Reload;
                }

                continue;
            }

            foreach (var change in changes)
            {
                if (Text(change, "type") is { } type && Text(change, "id") is { } id
                    && _byType.TryGetValue(type, out var resources) && resources.TryGetValue(id, out var resource)
                    && Merge(resource, change))
                {
                    outcome = HueChange.Changed;
                }
            }
        }

        return outcome;
    }

    /// <summary>
    /// The events in one line of the event stream, or null for anything else. The stream opens with a
    /// <c>: hi</c> comment, then sends an <c>id:</c> line and a <c>data:</c> line (a JSON array) per message.
    /// </summary>
    public static JsonArray? ParseEventLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.StartsWith("data:", StringComparison.Ordinal) ? JsonNode.Parse(line.AsSpan(5).Trim().ToString()) as JsonArray : null;
    }

    public string? GroupedLightFor(string roomId) =>
        _byType["grouped_light"].Values.FirstOrDefault(g => Text(g, "owner", "rid") == roomId) is { } group ? Text(group, "id") : null;

    public IEnumerable<string> RoomGroupedLights() =>
        _byType["room"].Keys.Select(GroupedLightFor).OfType<string>();

    /// <summary>The grouped light for every light on the bridge (owned by <c>bridge_home</c>), if the bridge has one.</summary>
    public string? HomeGroupedLight() =>
        _byType["grouped_light"].Values.FirstOrDefault(g => Text(g, "owner", "rtype") == "bridge_home") is { } group ? Text(group, "id") : null;

    public bool HasScene(string sceneId) => _byType["scene"].ContainsKey(sceneId);

    public bool IsGroupOn(string groupId) =>
        _byType["grouped_light"].TryGetValue(groupId, out var group) && group["on"]?["on"]?.GetValue<bool>() == true;

    /// <summary>
    /// The body of a <c>PUT /resource/scene/{id}</c> that recalls the scene, at the command's brightness if it has one,
    /// or null for a command that switches the room off (which ignores the scene).
    /// </summary>
    public static JsonObject? SceneRecallCommand(RoomCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.On is false)
        {
            return null;
        }

        var recall = new JsonObject { ["action"] = "active" };
        if (command.Brightness is { } brightness)
        {
            recall["dimming"] = new JsonObject { ["brightness"] = RoomCommand.NormalizeBrightness(brightness) };
        }

        return new JsonObject { ["recall"] = recall };
    }

    /// <summary>
    /// The body of a <c>PUT /resource/grouped_light/{id}</c> for a room command, or null when there is nothing to send.
    /// </summary>
    /// <remarks>
    /// Sending <c>on</c> to a room switches on every light in it, so a brightness change on a room that is already
    /// on carries only <c>dimming</c>: it dims the lights that are on and leaves the others off, as the Hue app does.
    /// A command with <c>On = false</c> switches the room off and ignores the rest.
    /// </remarks>
    public static JsonObject? GroupedLightCommand(RoomCommand command, bool roomOn)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.On is false)
        {
            return Off();
        }

        var body = Adjustments(command.Brightness, command.ColorTempK, command.Color);
        if (command.On is true || (body.Count > 0 && !roomOn))
        {
            body["on"] = new JsonObject { ["on"] = true };
        }

        return body.Count > 0 ? body : null;
    }

    /// <summary>
    /// The body of a <c>PUT /resource/light/{id}</c>, or null when there is nothing to send. Unlike a room,
    /// one light comes on with any change: touching its colour means wanting to see it.
    /// </summary>
    public static JsonObject? LightCommandBody(LightCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.On is false)
        {
            return Off();
        }

        var body = Adjustments(command.Brightness, command.ColorTempK, command.Color);
        if (command.On is true || body.Count > 0)
        {
            body["on"] = new JsonObject { ["on"] = true };
        }

        return body.Count > 0 ? body : null;
    }

    public bool HasLight(string lightId) => _byType["light"].ContainsKey(lightId);

    private static JsonObject Off() => new() { ["on"] = new JsonObject { ["on"] = false } };

    /// <summary>Brightness, and a colour or (failing that) a colour temperature. A colour that isn't <c>#rrggbb</c> is ignored.</summary>
    private static JsonObject Adjustments(int? brightness, int? kelvin, string? color)
    {
        var body = new JsonObject();
        if (brightness is { } level)
        {
            body["dimming"] = new JsonObject { ["brightness"] = RoomCommand.NormalizeBrightness(level) };
        }

        if (Light.NormalizeColor(color) is { } hex)
        {
            body["color"] = HueColor.ColorBody(hex);
        }
        else if (kelvin is { } k)
        {
            body["color_temperature"] = HueColor.TemperatureBody(k);
        }

        return body;
    }

    public LightsState ToLightsState()
    {
        var rooms = new List<Room>();
        foreach (var room in _byType["room"].Values.OrderBy(r => Text(r, "metadata", "name"), StringComparer.OrdinalIgnoreCase))
        {
            var roomId = Text(room, "id")!;
            var deviceIds = (room["children"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Where(c => Text(c, "rtype") == "device")
                .Select(c => Text(c, "rid"))
                .ToHashSet();

            var lights = _byType["light"].Values
                .Where(l => deviceIds.Contains(Text(l, "owner", "rid")))
                .OrderBy(l => Text(l, "metadata", "name"), StringComparer.OrdinalIgnoreCase)
                .Select(ToLight)
                .ToList();

            var scenes = _byType["scene"].Values.Where(s => Text(s, "group", "rid") == roomId).ToList();
            var active = scenes.FirstOrDefault(s => Text(s, "status", "active") is { } status && status != "inactive");

            var group = _byType["grouped_light"].Values.FirstOrDefault(g => Text(g, "owner", "rid") == roomId);
            var lit = lights.Where(l => l.On).ToList();
            var on = group?["on"]?["on"]?.GetValue<bool>() ?? lit.Count > 0;
            var brightness = group?["dimming"]?["brightness"]?.GetValue<double>()
                ?? (lit.Count > 0 ? lit.Average(l => l.Brightness) : 0);

            rooms.Add(new Room(
                roomId,
                Text(room, "metadata", "name") ?? "Room",
                on,
                (int)Math.Round(brightness),
                active is null ? null : Text(active, "id"),
                lights,
                [.. scenes
                    .OrderBy(s => Text(s, "metadata", "name"), StringComparer.OrdinalIgnoreCase)
                    .Select(s => new LightScene(Text(s, "id")!, Text(s, "metadata", "name") ?? "Scene"))]));
        }

        return new LightsState(rooms);
    }

    private static Light ToLight(JsonObject light)
    {
        // Mirek is only meaningful while the light is in white mode; in colour mode the bridge reports null.
        // mirek_valid says which of the two the light is showing; older firmware leaves it out.
        var mirek = Number(light["color_temperature"]?["mirek"]);
        var white = mirek is > 0 && light["color_temperature"]?["mirek_valid"]?.GetValue<bool>() != false;
        var x = Number(light["color"]?["xy"]?["x"]);
        var y = Number(light["color"]?["xy"]?["y"]);
        return new Light(
            Text(light, "id")!,
            Text(light, "metadata", "name") ?? "Light",
            light["on"]?["on"]?.GetValue<bool>() ?? false,
            (int)Math.Round(light["dimming"]?["brightness"]?.GetValue<double>() ?? 0),
            white ? HueColor.ToKelvin(mirek!.Value) : null,
            !white && x is { } cx && y is { } cy ? HueColor.ToHex(cx, cy) : null,
            light["color"] is JsonObject,
            light["color_temperature"] is JsonObject);
    }

    private static double? Number(JsonNode? node) =>
        node?.GetValueKind() == System.Text.Json.JsonValueKind.Number ? node.GetValue<double>() : null;

    /// <summary>
    /// Updates carry only what changed, nested one or two levels deep (e.g. <c>{"on":{"on":true}}</c>), though the
    /// bridge often repeats values it already sent.
    /// </summary>
    /// <returns>Whether any value actually differed.</returns>
    private static bool Merge(JsonObject into, JsonObject change)
    {
        var changed = false;
        foreach (var (key, value) in change)
        {
            if (value is JsonObject changedChild && into[key] is JsonObject existingChild)
            {
                changed |= Merge(existingChild, changedChild);
            }
            else if (!JsonNode.DeepEquals(into[key], value))
            {
                into[key] = value?.DeepClone();
                changed = true;
            }
        }

        return changed;
    }

    private static string? Text(JsonNode? node, params string[] path)
    {
        foreach (var key in path)
        {
            node = (node as JsonObject)?[key];
        }

        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }
}
