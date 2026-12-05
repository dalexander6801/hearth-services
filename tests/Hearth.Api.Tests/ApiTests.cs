using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Traffic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Hearth.Api.Tests;

/// <summary>The whole application in memory, on simulated integrations and with no network.</summary>
public sealed class HearthApp : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Not "Development": that would load this PC's user secrets and talk to the real Hue bridge.
        builder.UseEnvironment("Testing");
        builder.UseSetting("Weather:Provider", "simulated");
        builder.UseSetting("News:Provider", "simulated");
        builder.UseSetting("Calendar:Provider", "simulated");
        builder.UseSetting("Commute:AlwaysActive", "true");

        // A PC with real settings in its environment (Hue__AppKey and so on) would otherwise start
        // the real adapters here. These win over environment variables.
        foreach (var key in RealAdapterKeys)
        {
            builder.UseSetting(key, "");
        }
    }

    /// <summary>The settings that switch an integration from simulated to real.</summary>
    public static IReadOnlyList<string> RealAdapterKeys { get; } =
    [
        "Hue:BridgeAddress", "Hue:AppKey",
        "Spotify:ClientId", "Spotify:RefreshToken",
        "Nest:ProjectId", "Nest:ClientId", "Nest:ClientSecret", "Nest:RefreshToken",
        "TomTom:ApiKey",
        "HomeAssistant:Token",
    ];
}

// These pin the wire contract that hearth-ui/src/api/types.ts describes.
public sealed class ApiTests(HearthApp app) : IClassFixture<HearthApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> StateAsync(HttpClient client) =>
        await client.GetFromJsonAsync<JsonElement>("/api/state", Ct);

    [Fact]
    public async Task State_has_every_slice_in_camel_case_with_enums_as_text()
    {
        var state = await StateAsync(app.CreateClient());

        state.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["lights", "plugs", "media", "bluetooth", "weather", "commute", "calendar", "news", "climate", "door", "cameras", "car", "health", "timers", "routines", "system"]);
        state.GetProperty("media").GetProperty("repeat").GetString().ShouldBe("off");
        state.GetProperty("media").GetProperty("disallowed").ValueKind.ShouldBe(JsonValueKind.Array);
        state.GetProperty("commute").GetProperty("routes")[0].GetProperty("path").ValueKind.ShouldBe(JsonValueKind.Array);
        state.GetProperty("media").GetProperty("devices")[0].GetProperty("kind").GetString().ShouldBe("speaker");
        state.GetProperty("climate").GetProperty("action").GetString().ShouldBe("heating");
        state.GetProperty("door").GetProperty("lastEventKind").GetString().ShouldBe("person");
        state.GetProperty("system").GetProperty("integrations")[0].GetProperty("status").GetString().ShouldBe("simulated");
        state.GetProperty("lights").GetProperty("rooms")[0].GetProperty("activeSceneId").GetString().ShouldBe("living-room:relax");
        state.GetProperty("commute").GetProperty("routes").GetArrayLength().ShouldBe(2);
        state.GetProperty("routines").GetProperty("routines").EnumerateArray().Select(r => r.GetProperty("id").GetString())
            .ShouldBe(["good-morning", "leaving", "all-off", "goodnight", "dinner", "movie", "relax"]);
    }

    [Fact]
    public async Task Commands_answer_204_and_unknown_targets_404()
    {
        var client = app.CreateClient();

        (await client.PostAsJsonAsync("/api/lights/rooms/bedroom", new { brightness = 40 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/lights/rooms/attic", new { on = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/plugs/desk-fan", new { on = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/media/next", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/media/dance", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/media/volume", new { volume = 20 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/media/device", new { deviceId = "garage" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/climate", new { targetF = 71 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/timers", new { durationSec = 0 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsync("/api/routines/nope/run", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/bluetooth/scan", new { on = false }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/bluetooth/devices/02:00:00:00:00:01/connect", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/bluetooth/devices/02:00:00:00:99:99/disconnect", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.DeleteAsync("/api/bluetooth/devices/not-a-device", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var state = await StateAsync(client);
        var bedroom = state.GetProperty("lights").GetProperty("rooms").EnumerateArray().Single(r => r.GetProperty("id").GetString() == "bedroom");
        bedroom.GetProperty("on").GetBoolean().ShouldBeTrue();
        bedroom.GetProperty("brightness").GetInt32().ShouldBe(40);
        state.GetProperty("media").GetProperty("volume").GetInt32().ShouldBe(20);
        state.GetProperty("climate").GetProperty("targetF").GetDouble().ShouldBe(71);
    }

    [Fact]
    public async Task The_car_takes_commands_heaters_and_actions_and_refuses_unknown_ones()
    {
        var client = app.CreateClient();

        (await client.PostAsJsonAsync("/api/car", new { locked = false, keeper = "dog", targetF = 99, chargeLimit = 30 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/car", new { keeper = "party" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/car/heaters/seat-front-left", new { level = "high" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/car/heaters/seat-rear-left", new { level = "high" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsync("/api/car/actions/flashLights", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync("/api/car/actions/launch", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsync("/api/car/actions/2", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var car = (await StateAsync(client)).GetProperty("car");
        car.GetProperty("locked").GetBoolean().ShouldBeFalse();
        car.GetProperty("keeper").GetString().ShouldBe("dog");
        car.GetProperty("climateOn").GetBoolean().ShouldBeTrue();
        car.GetProperty("targetF").GetDouble().ShouldBe(CarState.MaxTargetF);
        car.GetProperty("chargeLimit").GetInt32().ShouldBe(CarState.MinChargeLimit);
        car.GetProperty("heaters")[0].GetProperty("level").GetString().ShouldBe("high");
        car.GetProperty("heaters")[0].GetProperty("auto").GetBoolean().ShouldBeFalse();
        car.GetProperty("actions")[1].GetString().ShouldBe("flashLights");
    }

    [Fact]
    public async Task One_light_takes_a_colour_and_a_bad_colour_is_refused()
    {
        var client = app.CreateClient();

        (await client.PostAsJsonAsync("/api/lights/office-1", new { color = "#FF0000" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/lights/office-2", new { colorTempK = 6500 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/lights/no-such-light", new { on = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/lights/office-1", new { color = "red" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/lights/rooms/office", new { color = "#12345" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var office = (await StateAsync(client)).GetProperty("lights").GetProperty("rooms").EnumerateArray()
            .Single(r => r.GetProperty("id").GetString() == "office").GetProperty("lights");
        office[0].GetProperty("on").GetBoolean().ShouldBeTrue();
        office[0].GetProperty("color").GetString().ShouldBe("#ff0000");
        office[1].GetProperty("colorTempK").GetInt32().ShouldBe(6500);
        office[1].GetProperty("color").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task A_command_missing_its_value_is_refused_and_changes_nothing()
    {
        var client = app.CreateClient();
        var before = await StateAsync(client);

        foreach (var path in new[] { "/api/climate", "/api/lights/all", "/api/plugs/desk-fan", "/api/media/volume", "/api/media/device", "/api/timers", "/api/bluetooth/scan", "/api/media/shuffle", "/api/media/repeat", "/api/media/seek", "/api/media/queue", "/api/media/start" })
        {
            (await client.PostAsJsonAsync(path, new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest, path);
        }

        var after = await StateAsync(client);
        after.GetProperty("climate").GetProperty("targetF").GetDouble().ShouldBe(before.GetProperty("climate").GetProperty("targetF").GetDouble());
        after.GetProperty("media").GetProperty("volume").GetInt32().ShouldBe(before.GetProperty("media").GetProperty("volume").GetInt32());
        after.GetProperty("lights").GetProperty("rooms").EnumerateArray().Select(r => r.GetProperty("on").GetBoolean())
            .ShouldBe(before.GetProperty("lights").GetProperty("rooms").EnumerateArray().Select(r => r.GetProperty("on").GetBoolean()));

        // A room command is any subset, so an empty one is valid (and does nothing); a timer's label is optional.
        (await client.PostAsJsonAsync("/api/lights/rooms/bedroom", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/timers", new { durationSec = 60 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public void The_tests_run_on_simulated_integrations()
    {
        var configuration = app.Services.GetRequiredService<IConfiguration>();
        HearthApp.RealAdapterKeys.ShouldAllBe(key => string.IsNullOrEmpty(configuration[key]));

        app.Services.GetRequiredService<ILightingProvider>().GetType().Name.ShouldStartWith("Simulated");
        app.Services.GetRequiredService<IMediaProvider>().GetType().Name.ShouldStartWith("Simulated");
        app.Services.GetRequiredService<IClimateProvider>().GetType().Name.ShouldStartWith("Simulated");
        app.Services.GetRequiredService<IPlugProvider>().GetType().Name.ShouldStartWith("Simulated");
        app.Services.GetRequiredService<IDoorCamera>().GetType().Name.ShouldStartWith("Simulated");
        app.Services.GetRequiredService<TomTomTiles>().IsAvailable.ShouldBeFalse();
        app.Services.GetServices<IHostedService>().ShouldNotContain(s => s.GetType().Name == "TomTomCommute");
    }

    [Fact]
    public async Task A_routine_finishes_when_the_panel_that_started_it_goes_away()
    {
        var lighting = new GatedLighting();
        await using var factory = app.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ILightingProvider>(lighting)));
        var client = factory.CreateClient();
        using var panel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // "All off" turns the lights off; the lights take their time, and the panel is closed meanwhile.
        var request = client.PostAsync("/api/routines/all-off/run", null, panel.Token);
        await lighting.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await panel.CancelAsync();
        // Long enough for the abort to reach a routine that listens to the request.
        await Task.WhenAny(lighting.Finished.Task, Task.Delay(TimeSpan.FromMilliseconds(500), Ct));
        lighting.Release.SetResult();

        (await lighting.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBeTrue("the lights command was cancelled");
        await Should.ThrowAsync<OperationCanceledException>(request);
    }

    /// <summary>Lighting whose first command waits to be released, and which says whether it finished or was cancelled.</summary>
    private sealed class GatedLighting : ILightingProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> SetRoomAsync(string roomId, RoomCommand command, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> SetLightAsync(string lightId, LightCommand command, CancellationToken cancellationToken) => Task.FromResult(true);

        public async Task SetAllAsync(bool on, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
                Finished.TrySetResult(true);
            }
            catch (OperationCanceledException)
            {
                Finished.TrySetResult(false);
                throw;
            }
        }
    }

    [Fact]
    public async Task A_timer_can_be_added_and_removed()
    {
        var client = app.CreateClient();

        (await client.PostAsJsonAsync("/api/timers", new { label = "Tea", durationSec = 180 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var timer = (await StateAsync(client)).GetProperty("timers").GetProperty("timers").EnumerateArray().Single(t => t.GetProperty("label").GetString() == "Tea");
        timer.GetProperty("durationSec").GetInt32().ShouldBe(180);

        var id = timer.GetProperty("id").GetString();
        (await client.DeleteAsync($"/api/timers/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/timers/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_hub_gives_a_snapshot_and_then_pushes_each_changed_slice()
    {
        var client = app.CreateClient();
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, "hub/home"), options => options.HttpMessageHandlerFactory = _ => app.Server.CreateHandler())
            .Build();
        var pushes = new List<(string Name, JsonElement Value)>();
        var plugsPushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The .NET client matches method names exactly; the JavaScript client the panel uses ignores case.
        hub.On<string, JsonElement>("SliceChanged", (name, value) =>
        {
            lock (pushes)
            {
                pushes.Add((name, value));
            }

            if (name == "plugs")
            {
                plugsPushed.TrySetResult();
            }
        });
        await hub.StartAsync(Ct);

        var snapshot = await hub.InvokeAsync<JsonElement>("GetState", Ct);
        snapshot.GetProperty("lights").GetProperty("rooms").GetArrayLength().ShouldBe(6);
        snapshot.GetProperty("climate").GetProperty("mode").GetString().ShouldBe("heat");

        (await client.PostAsJsonAsync("/api/plugs/coffee-maker", new { on = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await plugsPushed.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        JsonElement plugs;
        lock (pushes)
        {
            plugs = pushes.Last(p => p.Name == "plugs").Value;
        }

        var coffee = plugs.GetProperty("plugs").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "coffee-maker");
        coffee.GetProperty("on").GetBoolean().ShouldBeTrue();
        coffee.GetProperty("watts").GetDouble().ShouldBe(950);
    }

    [Fact]
    public async Task The_stand_in_cameras_have_no_pictures_and_live_view_says_what_it_needs()
    {
        var client = app.CreateClient();
        var cameras = (await StateAsync(client)).GetProperty("cameras").GetProperty("cameras");
        cameras.EnumerateArray().Select(c => c.GetProperty("name").GetString()).ShouldBe(["Front door", "Garden", "Garage"]);
        cameras[0].GetProperty("live").GetBoolean().ShouldBeFalse();
        (await client.GetAsync("/api/cameras/garden/snapshot", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, "hub/home"), options => options.HttpMessageHandlerFactory = _ => app.Server.CreateHandler())
            .Build();
        await hub.StartAsync(Ct);

        (await hub.InvokeAsync<JsonElement>("GetLiveConfig", "garden", Ct)).ValueKind.ShouldBe(JsonValueKind.Null);
        var signals = new List<JsonElement>();
        await foreach (var signal in hub.StreamAsync<JsonElement>("WatchLive", "garden", "v=0", Ct))
        {
            signals.Add(signal);
        }

        signals.Single().GetProperty("kind").GetString().ShouldBe("error");
        signals.Single().GetProperty("error").GetString().ShouldBe("Live view needs Home Assistant with the Ring integration.");
        (await hub.InvokeAsync<bool>("AddLiveCandidate", "garden", "session", new { candidate = "candidate:1", sdpMid = "0", sdpMLineIndex = 0 }, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task Music_can_be_chosen_from_the_library_then_shuffled_repeated_sought_and_queued()
    {
        var client = app.CreateClient();
        var library = await client.GetFromJsonAsync<JsonElement>("/api/media/library", Ct);
        library.GetProperty("playlists")[0].GetProperty("uri").GetString().ShouldBe(MediaItem.LikedSongsUri);
        var playlist = library.GetProperty("playlists")[1].GetProperty("uri").GetString()!;
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/media/collections/{Uri.EscapeDataString(playlist)}", Ct);
        var second = detail.GetProperty("items")[1].GetProperty("uri").GetString()!;

        (await client.PostAsJsonAsync("/api/media/start", new { contextUri = playlist, trackUri = second }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var media = (await StateAsync(client)).GetProperty("media");
        media.GetProperty("isPlaying").GetBoolean().ShouldBeTrue();
        media.GetProperty("track").GetProperty("uri").GetString().ShouldBe(second);
        media.GetProperty("contextUri").GetString().ShouldBe(playlist);

        (await client.PostAsJsonAsync("/api/media/shuffle", new { on = true }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/media/repeat", new { repeat = "one" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/media/seek", new { positionMs = 30_000 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/media/queue", new { uri = second }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        media = (await StateAsync(client)).GetProperty("media");
        media.GetProperty("shuffle").GetBoolean().ShouldBeTrue();
        media.GetProperty("repeat").GetString().ShouldBe("one");
        media.GetProperty("progressMs").GetInt32().ShouldBe(30_000);

        // Back as the other tests expect it.
        (await client.PostAsJsonAsync("/api/media/shuffle", new { on = false }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/media/repeat", new { repeat = "off" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Music_commands_and_lookups_refuse_what_is_not_music()
    {
        var client = app.CreateClient();

        (await client.PostAsJsonAsync("/api/media/start", new { contextUri = "https://example.com/album" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/media/start", new { contextUri = "spotify:track:simsaltwind" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/media/start", new { trackUri = "spotify:album:simnightmaps" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/media/start", new { contextUri = "spotify:album:nosuchalbum" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/media/queue", new { uri = "spotify:album:simnightmaps" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/media/queue", new { uri = "spotify:track:nosuchtrack" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync("/api/media/repeat", new { repeat = "sometimes" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/media/repeat", new { repeat = 7 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await client.GetAsync("/api/media/collections/spotify%3Aalbum%3Anosuchalbum", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/media/collections/spotify%3Atrack%3Asimsaltwind", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/media/collections/not-a-uri", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/media/search?q={new string('a', MediaSearchResults.MaxQueryLength + 1)}", Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var nothing = await client.GetFromJsonAsync<JsonElement>("/api/media/search?q=%20", Ct);
        nothing.GetProperty("tracks").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task A_browser_that_cannot_answer_gives_503_with_the_reason()
    {
        await using var factory = app.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IMediaLibrary>(new RefusingLibrary())));
        var client = factory.CreateClient();

        foreach (var path in new[] { "/api/media/library", "/api/media/search?q=x", "/api/media/collections/spotify%3Aalbum%3Aabc" })
        {
            var response = await client.GetAsync(path, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable, path);
            (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString().ShouldBe(RefusingLibrary.Reason);
        }
    }

    [Fact]
    public async Task Without_Spotify_the_panel_gets_no_player_token()
    {
        var response = await app.CreateClient().GetAsync("/api/media/player-token", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        response.Headers.CacheControl?.NoStore.ShouldBeTrue();
    }

    [Fact]
    public async Task A_player_token_is_never_cached_and_an_unreachable_Spotify_gives_503()
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(59);
        await using var giving = app.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IPanelPlayer>(new FixedPlayer(new PlayerToken("access", expires)))));
        var response = await giving.CreateClient().GetAsync("/api/media/player-token", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.ShouldBeTrue();
        (await response.Content.ReadFromJsonAsync<PlayerToken>(Ct)).ShouldBe(new PlayerToken("access", expires));

        await using var refusing = app.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IPanelPlayer>(new FixedPlayer(null, RefusingLibrary.Reason))));
        var refused = await refusing.CreateClient().GetAsync("/api/media/player-token", Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString().ShouldBe(RefusingLibrary.Reason);
    }

    private sealed class FixedPlayer(PlayerToken? token, string? failure = null) : IPanelPlayer
    {
        public Task<PlayerToken?> GetTokenAsync(CancellationToken cancellationToken) =>
            failure is null ? Task.FromResult(token) : throw new MediaBrowseException(failure);
    }

    private sealed class RefusingLibrary : IMediaLibrary
    {
        public const string Reason = "Run deploy/spotify-auth.ps1 again to allow browsing.";

        public Task<MediaLibrary> GetLibraryAsync(CancellationToken cancellationToken) => throw new MediaBrowseException(Reason);

        public Task<MediaDetail?> GetCollectionAsync(string uri, CancellationToken cancellationToken) => throw new MediaBrowseException(Reason);

        public Task<MediaSearchResults> SearchAsync(string query, CancellationToken cancellationToken) => throw new MediaBrowseException(Reason);
    }

    [Fact]
    public async Task Without_a_TomTom_key_there_is_no_map_and_no_tiles()
    {
        var client = app.CreateClient();

        var map = await client.GetFromJsonAsync<JsonElement>("/api/map", Ct);
        map.GetProperty("available").GetBoolean().ShouldBeFalse();
        map.GetProperty("center").GetProperty("lat").GetDouble().ShouldBe(37.5407);
        map.GetProperty("center").GetProperty("lon").GetDouble().ShouldBe(-77.436);

        (await client.GetAsync("/api/map/tiles/base/12/1166/1586.png", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/map/tiles/satellite/12/1166/1586.png", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Without_home_assistant_there_is_no_door_snapshot()
    {
        var client = app.CreateClient();

        (await StateAsync(client)).GetProperty("door").GetProperty("snapshotUrl").ValueKind.ShouldBe(JsonValueKind.Null);
        (await client.GetAsync("/api/door/snapshot", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_door_snapshot_is_served_as_the_camera_gives_it()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xD9];
        await using var factory = app.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IDoorCamera>(new StillCamera(new CameraImage(jpeg, "image/jpeg")))));
        var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/door/snapshot?v=7412345678901234567", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("image/jpeg");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        response.Headers.CacheControl!.Private.ShouldBeTrue();
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(jpeg);
    }

    [Fact]
    public async Task The_health_feed_keeps_a_post_only_with_a_persons_key()
    {
        var feed = new KeyedFeed("made-up-key");
        await using var factory = app.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IHealthFeed>(feed)));
        var client = factory.CreateClient();
        // A month of every metric is far past the 16 KB a command may be.
        var padding = new string('x', 64 * 1024);
        var body = """{"data": {"metrics": [], "note": "PADDING"}}""".Replace("PADDING", padding, StringComparison.Ordinal);

        async Task<HttpStatusCode> Post(string? key, string json)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/health/feed") { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            if (key is not null)
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            }

            using var response = await client.SendAsync(request, Ct);
            return response.StatusCode;
        }

        (await Post(null, body)).ShouldBe(HttpStatusCode.Unauthorized);
        (await Post("someone-elses-key", body)).ShouldBe(HttpStatusCode.Unauthorized);
        (await Post("made-up-key", "not json")).ShouldBe(HttpStatusCode.BadRequest);
        (await Post("made-up-key", """{"steps": 1}""")).ShouldBe(HttpStatusCode.BadRequest);
        (await Post("made-up-key", body)).ShouldBe(HttpStatusCode.NoContent);
        feed.Kept.ShouldBe(1);
    }

    private sealed class KeyedFeed(string key) : IHealthFeed
    {
        public int Kept { get; private set; }

        public Task<HealthFeedResult> ReceiveAsync(string sent, JsonElement payload, CancellationToken cancellationToken)
        {
            if (sent != key)
            {
                return Task.FromResult(HealthFeedResult.UnknownKey);
            }

            if (!payload.TryGetProperty("data", out _))
            {
                return Task.FromResult(HealthFeedResult.NotUnderstood);
            }

            Kept++;
            return Task.FromResult(HealthFeedResult.Saved);
        }
    }

    private sealed class StillCamera(CameraImage image) : IDoorCamera
    {
        public Task<CameraImage?> SnapshotAsync(CancellationToken cancellationToken) => Task.FromResult<CameraImage?>(image);
    }
}
