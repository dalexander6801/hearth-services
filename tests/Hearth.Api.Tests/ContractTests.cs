using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Hearth.Api.Tests;

/// <summary>
/// Pins every field the panel reads, by path: hearth-ui/src/api/types.ts describes the same list. A
/// failure here means the wire contract changed; change types.ts with it.
/// </summary>
public sealed class ContractTests(HearthApp app) : IClassFixture<HearthApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task State_has_exactly_the_fields_types_ts_describes()
    {
        var client = app.CreateClient();
        // So the timers list has an entry to describe.
        (await client.PostAsJsonAsync("/api/timers", new { label = "Tea", durationSec = 180 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var state = await client.GetFromJsonAsync<JsonElement>("/api/state", Ct);

        Paths(state).ShouldBe(StatePaths, ignoreOrder: false, customMessage: string.Join(Environment.NewLine, Paths(state)));
    }

    [Fact]
    public async Task Map_has_exactly_the_fields_types_ts_describes()
    {
        var map = await app.CreateClient().GetFromJsonAsync<JsonElement>("/api/map", Ct);

        Paths(map).ShouldBe(["available", "center", "center.lat", "center.lon"], ignoreOrder: false);
    }

    /// <summary>Every property path, in document order; <c>[]</c> stands for the first element of an array.</summary>
    private static List<string> Paths(JsonElement element, string prefix = "")
    {
        var paths = new List<string>();
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var path = prefix.Length == 0 ? property.Name : $"{prefix}.{property.Name}";
                    paths.Add(path);
                    paths.AddRange(Paths(property.Value, path));
                }

                break;
            case JsonValueKind.Array when element.GetArrayLength() > 0:
                paths.AddRange(Paths(element[0], prefix + "[]"));
                break;
        }

        return paths;
    }

    // Written out by hand from types.ts; one line per interface. Not generated from the response.
    private static readonly string[] StatePaths =
    [
        "lights", "lights.rooms",
        "lights.rooms[].id", "lights.rooms[].name", "lights.rooms[].on", "lights.rooms[].brightness", "lights.rooms[].activeSceneId", "lights.rooms[].lights",
        "lights.rooms[].lights[].id", "lights.rooms[].lights[].name", "lights.rooms[].lights[].on", "lights.rooms[].lights[].brightness", "lights.rooms[].lights[].colorTempK", "lights.rooms[].lights[].color",
        "lights.rooms[].lights[].supportsColor", "lights.rooms[].lights[].supportsColorTemp",
        "lights.rooms[].scenes",
        "lights.rooms[].scenes[].id", "lights.rooms[].scenes[].name",

        "plugs", "plugs.plugs",
        "plugs.plugs[].id", "plugs.plugs[].name", "plugs.plugs[].on", "plugs.plugs[].watts",

        "media", "media.isPlaying", "media.track",
        "media.track.title", "media.track.artist", "media.track.album", "media.track.artUrl", "media.track.durationMs",
        "media.progressMs", "media.progressAt", "media.volume", "media.shuffle", "media.repeat", "media.devices",
        "media.devices[].id", "media.devices[].name", "media.devices[].kind", "media.devices[].active",
        "media.disallowed",

        "bluetooth", "bluetooth.available", "bluetooth.scanning", "bluetooth.devices",
        "bluetooth.devices[].id", "bluetooth.devices[].name", "bluetooth.devices[].paired", "bluetooth.devices[].connected", "bluetooth.devices[].busy", "bluetooth.devices[].problem",

        "weather", "weather.current",
        "weather.current.tempF", "weather.current.condition", "weather.current.code",
        "weather.hourly",
        "weather.hourly[].time", "weather.hourly[].tempF", "weather.hourly[].precipChance", "weather.hourly[].code",
        "weather.daily",
        "weather.daily[].date", "weather.daily[].highF", "weather.daily[].lowF", "weather.daily[].condition", "weather.daily[].code",
        "weather.sunrise", "weather.sunset", "weather.headline",

        "commute", "commute.active", "commute.routes",
        "commute.routes[].id", "commute.routes[].name", "commute.routes[].minutes", "commute.routes[].typicalMinutes", "commute.routes[].delayMinutes", "commute.routes[].note", "commute.routes[].path",
        "commute.leaveBy", "commute.updatedAt",

        "calendar", "calendar.events",
        "calendar.events[].id", "calendar.events[].title", "calendar.events[].start", "calendar.events[].end", "calendar.events[].allDay", "calendar.events[].note",

        "climate", "climate.currentF", "climate.targetF", "climate.mode", "climate.action",

        "door", "door.lastEventKind", "door.lastEventAt", "door.snapshotUrl",

        "timers", "timers.timers",
        "timers.timers[].id", "timers.timers[].label", "timers.timers[].durationSec", "timers.timers[].endsAt",

        "routines", "routines.routines",
        "routines.routines[].id", "routines.routines[].name",

        "system", "system.version", "system.integrations",
        "system.integrations[].id", "system.integrations[].name", "system.integrations[].status", "system.integrations[].detail",
    ];
}
