using System.Text.Json.Nodes;
using Hearth.Domain;

namespace Hearth.Infrastructure.Hue;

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
    /// Applies one event-stream message (a JSON array of events).
    /// </summary>
    /// <returns>False when resources were added or removed, which calls for a full reload.</returns>
    public bool Apply(JsonArray events)
    {
        foreach (var e in events.OfType<JsonObject>())
        {
            if (Text(e, "type") != "update")
            {
                return false;
            }

            foreach (var change in (e["data"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (Text(change, "type") is { } type && Text(change, "id") is { } id
                    && _byType.TryGetValue(type, out var resources) && resources.TryGetValue(id, out var resource))
                {
                    Merge(resource, change);
                }
            }
        }

        return true;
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

    public bool HasScene(string sceneId) => _byType["scene"].ContainsKey(sceneId);

    public bool IsGroupOn(string groupId) =>
        _byType["grouped_light"].TryGetValue(groupId, out var group) && group["on"]?["on"]?.GetValue<bool>() == true;

    /// <summary>The body of a <c>PUT /resource/scene/{id}</c> that recalls the scene, at the command's brightness if it has one.</summary>
    public static JsonObject SceneRecallCommand(RoomCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var recall = new JsonObject { ["action"] = "active" };
        if (command.Brightness is { } brightness)
        {
            recall["dimming"] = new JsonObject { ["brightness"] = Math.Clamp(brightness, 1, 100) };
        }

        return new JsonObject { ["recall"] = recall };
    }

    /// <summary>
    /// The body of a <c>PUT /resource/grouped_light/{id}</c> for a room command, or null when there is nothing to send.
    /// </summary>
    /// <remarks>
    /// Sending <c>on</c> to a room switches on every light in it, so a brightness change on a room that is already
    /// on carries only <c>dimming</c>: it dims the lights that are on and leaves the others off, as the Hue app does.
    /// </remarks>
    public static JsonObject? GroupedLightCommand(RoomCommand command, bool roomOn)
    {
        ArgumentNullException.ThrowIfNull(command);
        var body = new JsonObject();
        if (command.Brightness is { } brightness)
        {
            body["dimming"] = new JsonObject { ["brightness"] = Math.Clamp(brightness, 1, 100) };
            if (!roomOn)
            {
                body["on"] = new JsonObject { ["on"] = true };
            }
        }
        else if (command.On is { } on)
        {
            body["on"] = new JsonObject { ["on"] = on };
        }

        return body.Count > 0 ? body : null;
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
        var mirek = light["color_temperature"]?["mirek"]?.GetValueKind() == System.Text.Json.JsonValueKind.Number
            ? light["color_temperature"]!["mirek"]!.GetValue<double>()
            : (double?)null;
        return new Light(
            Text(light, "id")!,
            Text(light, "metadata", "name") ?? "Light",
            light["on"]?["on"]?.GetValue<bool>() ?? false,
            (int)Math.Round(light["dimming"]?["brightness"]?.GetValue<double>() ?? 0),
            mirek is > 0 ? (int)Math.Round(1_000_000 / mirek.Value) : null,
            null);
    }

    /// <summary>Updates carry only what changed, nested one or two levels deep (e.g. <c>{"on":{"on":true}}</c>).</summary>
    private static void Merge(JsonObject into, JsonObject change)
    {
        foreach (var (key, value) in change)
        {
            if (value is JsonObject changedChild && into[key] is JsonObject existingChild)
            {
                Merge(existingChild, changedChild);
            }
            else
            {
                into[key] = value?.DeepClone();
            }
        }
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
