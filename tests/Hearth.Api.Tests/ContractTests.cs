using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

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

    [Fact]
    public async Task Music_browser_answers_have_exactly_the_fields_types_ts_describes()
    {
        var client = app.CreateClient();

        var library = await client.GetFromJsonAsync<JsonElement>("/api/media/library", Ct);
        Paths(library).ShouldBe([
            "playlists", .. Item("playlists[]"),
            "albums", .. Item("albums[]"),
            "recent", .. Item("recent[]"),
        ], ignoreOrder: false);

        var album = library.GetProperty("albums")[0].GetProperty("uri").GetString()!;
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/media/collections/{Uri.EscapeDataString(album)}", Ct);
        Paths(detail).ShouldBe(["item", .. Item("item"), "items", .. Item("items[]"), "note"], ignoreOrder: false);

        // A query that finds one of each kind.
        var found = await client.GetFromJsonAsync<JsonElement>("/api/media/search?q=north", Ct);
        Paths(found).ShouldBe([
            "tracks", .. Item("tracks[]"),
            "albums", .. Item("albums[]"),
            "artists", .. Item("artists[]"),
            "playlists", .. Item("playlists[]"),
        ], ignoreOrder: false);
        found.GetProperty("albums")[0].GetProperty("kind").GetString().ShouldBe("album");
    }

    [Fact]
    public async Task Player_token_has_exactly_the_fields_types_ts_describes()
    {
        await using var factory = app.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton<IPanelPlayer>(new TokenPlayer(new PlayerToken("access", DateTimeOffset.UtcNow.AddHours(1))))));

        var token = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/media/player-token", Ct);

        Paths(token).ShouldBe(["accessToken", "expiresAt"], ignoreOrder: false);
    }

    private sealed class TokenPlayer(PlayerToken token) : IPanelPlayer
    {
        public Task<PlayerToken?> GetTokenAsync(CancellationToken cancellationToken) => Task.FromResult<PlayerToken?>(token);
    }

    /// <summary>The fields of a MediaItem under <paramref name="prefix"/>.</summary>
    private static IEnumerable<string> Item(string prefix) =>
        ItemFields.Select(field => $"{prefix}.{field}");

    private static readonly string[] ItemFields = ["uri", "kind", "title", "subtitle", "artUrl", "durationMs", "contextUri"];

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
        "media.track.title", "media.track.artist", "media.track.album", "media.track.artUrl", "media.track.durationMs", "media.track.uri",
        "media.progressMs", "media.progressAt", "media.volume", "media.shuffle", "media.repeat", "media.devices",
        "media.devices[].id", "media.devices[].name", "media.devices[].kind", "media.devices[].active",
        "media.disallowed", "media.contextUri",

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
        "calendar.events[].id", "calendar.events[].title", "calendar.events[].start", "calendar.events[].end", "calendar.events[].allDay", "calendar.events[].note", "calendar.events[].calendarId",
        "calendar.calendars", "calendar.calendars[].id", "calendar.calendars[].name",

        "news", "news.items",
        "news.items[].id", "news.items[].title", "news.items[].source", "news.items[].summary", "news.items[].publishedAt", "news.items[].imageUrl",
        "news.updatedAt",

        "climate", "climate.currentF", "climate.targetF", "climate.mode", "climate.action",

        "door", "door.lastEventKind", "door.lastEventAt", "door.snapshotUrl",

        "cameras", "cameras.cameras",
        "cameras.cameras[].id", "cameras.cameras[].name", "cameras.cameras[].lastEventKind", "cameras.cameras[].lastEventAt", "cameras.cameras[].snapshotUrl", "cameras.cameras[].live", "cameras.cameras[].online",

        "car", "car.present", "car.name", "car.awake", "car.locked", "car.batteryPercent", "car.rangeMiles",
        "car.charging", "car.pluggedIn", "car.chargerKw", "car.energyAddedKwh", "car.fullAt", "car.chargeLimit", "car.chargeAmps", "car.chargeAmpsMax",
        "car.climateOn", "car.keeper", "car.targetF", "car.insideF", "car.outsideF", "car.defrost", "car.heaters",
        "car.heaters[].id", "car.heaters[].name", "car.heaters[].level", "car.heaters[].levels", "car.heaters[].auto",
        "car.sentry", "car.frunkOpen", "car.trunkOpen", "car.chargePortOpen", "car.windowsOpen", "car.open", "car.location", "car.media",
        "car.media.playing", "car.media.title", "car.media.artist", "car.media.source", "car.media.volume",
        "car.actions", "car.softwareVersion", "car.problem", "car.diagnostics",
        "car.diagnostics.tyres",
        "car.diagnostics.tyres.frontLeft", "car.diagnostics.tyres.frontLeft.psi", "car.diagnostics.tyres.frontLeft.low",
        "car.diagnostics.tyres.frontRight", "car.diagnostics.tyres.frontRight.psi", "car.diagnostics.tyres.frontRight.low",
        "car.diagnostics.tyres.rearLeft", "car.diagnostics.tyres.rearLeft.psi", "car.diagnostics.tyres.rearLeft.low",
        "car.diagnostics.tyres.rearRight", "car.diagnostics.tyres.rearRight.psi", "car.diagnostics.tyres.rearRight.low",
        "car.diagnostics.odometerMiles", "car.diagnostics.usableBatteryPercent", "car.diagnostics.batteryHeater", "car.diagnostics.chargerVolts",
        "car.diagnostics.chargerAmps", "car.diagnostics.chargeRateMph", "car.diagnostics.chargeCable", "car.diagnostics.fastCharger",
        "car.diagnostics.scheduledCharging", "car.diagnostics.preconditioning", "car.diagnostics.overheatCooling", "car.diagnostics.dashcam",
        "car.diagnostics.driverPresent", "car.diagnostics.latestVersion",

        "health", "health.people",
        "health.people[].id", "health.people[].name",
        "health.people[].activity",
        "health.people[].activity.steps", "health.people[].activity.activeCalories", "health.people[].activity.restingCalories", "health.people[].activity.exerciseMinutes", "health.people[].activity.moveMinutes", "health.people[].activity.standHours", "health.people[].activity.standMinutes", "health.people[].activity.distanceMiles", "health.people[].activity.cyclingMiles", "health.people[].activity.swimmingYards", "health.people[].activity.flightsClimbed", "health.people[].activity.daylightMinutes",
        "health.people[].heart",
        "health.people[].heart.resting", "health.people[].heart.average", "health.people[].heart.lowest", "health.people[].heart.highest", "health.people[].heart.walking", "health.people[].heart.variabilityMs", "health.people[].heart.respiratoryRate", "health.people[].heart.bloodOxygenPercent", "health.people[].heart.updatedAt",
        "health.people[].sleep",
        "health.people[].sleep.totalHours", "health.people[].sleep.coreHours", "health.people[].sleep.deepHours", "health.people[].sleep.remHours", "health.people[].sleep.awakeHours", "health.people[].sleep.inBedHours", "health.people[].sleep.updatedAt",
        "health.people[].nutrition",
        "health.people[].nutrition.calories", "health.people[].nutrition.proteinG", "health.people[].nutrition.carbsG", "health.people[].nutrition.fatG", "health.people[].nutrition.saturatedFatG", "health.people[].nutrition.fiberG", "health.people[].nutrition.sugarG", "health.people[].nutrition.sodiumMg", "health.people[].nutrition.cholesterolMg", "health.people[].nutrition.waterFlOz", "health.people[].nutrition.caffeineMg", "health.people[].nutrition.alcoholDrinks", "health.people[].nutrition.micronutrients",
        "health.people[].nutrition.micronutrients[].id", "health.people[].nutrition.micronutrients[].name", "health.people[].nutrition.micronutrients[].value", "health.people[].nutrition.micronutrients[].unit", "health.people[].nutrition.micronutrients[].at",
        "health.people[].mobility",
        "health.people[].mobility.walkingSpeedMph", "health.people[].mobility.stepLengthIn", "health.people[].mobility.asymmetryPercent", "health.people[].mobility.doubleSupportPercent", "health.people[].mobility.stairUpFtPerSec", "health.people[].mobility.stairDownFtPerSec", "health.people[].mobility.sixMinuteWalkFeet", "health.people[].mobility.headphoneAudioDb", "health.people[].mobility.physicalEffortMets", "health.people[].mobility.updatedAt",
        "health.people[].body",
        "health.people[].body.weightLb", "health.people[].body.weighedAt", "health.people[].body.bodyFatPercent", "health.people[].body.bodyMassIndex",
        "health.people[].other",
        "health.people[].other[].id", "health.people[].other[].name", "health.people[].other[].value", "health.people[].other[].unit", "health.people[].other[].at",
        "health.people[].week",
        "health.people[].week[].date", "health.people[].week[].steps", "health.people[].week[].exerciseMinutes", "health.people[].week[].activeCalories", "health.people[].week[].standHours", "health.people[].week[].sleepHours", "health.people[].week[].restingHeartRate", "health.people[].week[].variabilityMs", "health.people[].week[].caloriesEaten", "health.people[].week[].weightLb",
        "health.people[].workouts",
        "health.people[].workouts[].id", "health.people[].workouts[].kind", "health.people[].workouts[].name", "health.people[].workouts[].start", "health.people[].workouts[].movingSeconds", "health.people[].workouts[].distanceMiles", "health.people[].workouts[].elevationFeet", "health.people[].workouts[].averageHeartRate",
        "health.people[].healthSyncedAt", "health.people[].appleHealth", "health.people[].strava",

        "timers", "timers.timers",
        "timers.timers[].id", "timers.timers[].label", "timers.timers[].durationSec", "timers.timers[].endsAt",

        "routines", "routines.routines",
        "routines.routines[].id", "routines.routines[].name",

        "system", "system.version", "system.integrations",
        "system.integrations[].id", "system.integrations[].name", "system.integrations[].status", "system.integrations[].detail",
        "system.neighborhoodUrl",
    ];
}
