using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Simulated;
using Hearth.Infrastructure.Traffic;
using Hearth.Infrastructure.Weather;

namespace Hearth.Infrastructure.Tests;

public class OpenMeteoMapperTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // 2026-11-30 05:00 UTC is local midnight in Richmond (UTC-5). Hours start there.
    private const long Midnight = 1796014800;

    private static JsonElement Response()
    {
        var hours = Enumerable.Range(0, 24).ToList();
        var json = $$"""
            {
              "utc_offset_seconds": -18000,
              "current": { "time": {{Midnight + (12 * 3600)}}, "temperature_2m": 47.3, "weather_code": 2 },
              "hourly": {
                "time": [{{string.Join(",", hours.Select(h => Midnight + (h * 3600)))}}],
                "temperature_2m": [{{string.Join(",", hours.Select(h => 40 + h))}}],
                "precipitation_probability": [{{string.Join(",", hours.Select(h => h == 16 ? "80" : h == 13 ? "null" : "5"))}}],
                "weather_code": [{{string.Join(",", hours.Select(h => h == 16 ? 63 : 2))}}]
              },
              "daily": {
                "time": [{{Midnight}}, {{Midnight + 86400}}],
                "weather_code": [63, 0],
                "temperature_2m_max": [63.0, 52.1],
                "temperature_2m_min": [39.2, 38.0],
                "sunrise": [{{Midnight + (7 * 3600)}}, {{Midnight + 86400 + (7 * 3600)}}],
                "sunset": [{{Midnight + (17 * 3600)}}, {{Midnight + 86400 + (17 * 3600)}}]
              }
            }
            """;
        return JsonDocument.Parse(json).RootElement;
    }

    [Fact]
    public void Maps_the_forecast_starting_from_the_current_hour()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(Midnight + (12 * 3600) + 1200); // 12:20 local

        var weather = OpenMeteoMapper.Map(Response(), now, Zone);

        weather.Current.ShouldBe(new WeatherNow(47.3, "Partly cloudy", 2));
        weather.Hourly.Count.ShouldBe(12);
        weather.Hourly[0].Time.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(Midnight + (12 * 3600)));
        weather.Hourly[0].TempF.ShouldBe(52);
        weather.Hourly[1].PrecipChance.ShouldBe(0, "a missing probability counts as none");
        weather.Daily.Select(d => d.Date).ShouldBe([new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 1)]);
        weather.Daily[0].Condition.ShouldBe("Rain");
        weather.Sunrise.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(Midnight + (7 * 3600)));
        weather.Headline.ShouldBe("Rain starts around 4 pm.");
    }

    [Fact]
    public void The_request_asks_for_fahrenheit_and_unix_times_at_the_home()
    {
        var uri = OpenMeteoMapper.RequestUri(37.5407, -77.436).ToString();

        uri.ShouldStartWith("https://api.open-meteo.com/v1/forecast?latitude=37.5407&longitude=-77.436&");
        uri.ShouldContain("temperature_unit=fahrenheit");
        uri.ShouldContain("timeformat=unixtime");
    }

    [Fact]
    public void The_stand_in_forecast_is_complete()
    {
        var weather = SimulatedWeather.Create(DateTimeOffset.FromUnixTimeSeconds(Midnight + 3600), Zone);

        weather.Hourly.Count.ShouldBe(12);
        weather.Daily.Count.ShouldBe(7);
        weather.Headline.ShouldNotBeNullOrWhiteSpace();
    }
}

public class TomTomMapperTests
{
    private static readonly TomTomPlace Downtown = new() { Id = "downtown", Name = "Downtown", Latitude = 37.5, Longitude = -77.4 };

    [Theory]
    [InlineData(1440, 1140, 24, 19, 5, "Slower than usual")]
    [InlineData(1260, 1140, 21, 19, 2, "A little slower than usual")]
    [InlineData(1100, 1140, 18, 19, 0, "Usual traffic")]
    public void Compares_the_live_time_with_the_typical_time(int live, int historic, int minutes, int typical, int delay, string note)
    {
        var json = JsonDocument.Parse($$"""
            { "routes": [ { "summary": {
                "travelTimeInSeconds": {{live}}, "noTrafficTravelTimeInSeconds": 1000,
                "historicTrafficTravelTimeInSeconds": {{historic}}, "trafficDelayInSeconds": 0 } } ] }
            """).RootElement;

        TomTomMapper.ToRoute(Downtown, json).ShouldBe(new CommuteRoute("downtown", "Downtown", minutes, typical, delay, note));
    }

    [Fact]
    public void Reads_a_real_calculate_route_response()
    {
        // Captured 2026-12-01 for two public points in central Richmond, with the route geometry removed:
        // 442 s live, 418 s historic, 334 s with no traffic.
        var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TomTom", "route-central-richmond.json"))).RootElement;

        TomTomMapper.ToRoute(Downtown, json).ShouldBe(new CommuteRoute("downtown", "Downtown", 7, 7, 0, "Usual traffic"));
    }

    [Fact]
    public void The_request_carries_coordinates_and_asks_for_live_traffic()
    {
        var origin = new TomTomPlace { Latitude = 37.1234567, Longitude = -77.7654321 };

        var uri = TomTomMapper.RequestUri(origin, Downtown, "k e y").AbsoluteUri;

        uri.ShouldStartWith("https://api.tomtom.com/routing/1/calculateRoute/37.12346,-77.76543:37.5,-77.4/json?");
        uri.ShouldContain("traffic=true");
        uri.ShouldContain("computeTravelTimeFor=all");
        uri.ShouldEndWith("key=k%20e%20y");
    }
}

public class SimulatedHomeTests
{
    private static Room LivingRoom() => SimulatedLighting.Seed().Rooms.Single(r => r.Id == "living-room");

    [Fact]
    public void The_seeded_house_has_some_rooms_lit()
    {
        var rooms = SimulatedLighting.Seed().Rooms;

        rooms.Count.ShouldBe(6);
        rooms.Count(r => r.On).ShouldBe(2);
        LivingRoom().ActiveSceneId.ShouldBe("living-room:relax");
        LivingRoom().Brightness.ShouldBe(60);
    }

    [Fact]
    public void Setting_brightness_turns_the_room_on_and_leaves_the_scene()
    {
        var bedroom = SimulatedLighting.Seed().Rooms.Single(r => r.Id == "bedroom");

        var after = SimulatedLighting.Apply(bedroom, new RoomCommand(Brightness: 250));

        after.On.ShouldBeTrue();
        after.Brightness.ShouldBe(100);
        after.Lights.ShouldAllBe(l => l.On && l.Brightness == 100);
        SimulatedLighting.Apply(LivingRoom(), new RoomCommand(Brightness: 20)).ActiveSceneId.ShouldBeNull();
    }

    [Fact]
    public void Turning_a_room_off_keeps_its_last_brightness_for_next_time()
    {
        var after = SimulatedLighting.Apply(LivingRoom(), new RoomCommand(On: false));

        after.On.ShouldBeFalse();
        after.Brightness.ShouldBe(60);
        after.ActiveSceneId.ShouldBeNull();
    }

    [Fact]
    public void An_unknown_scene_is_ignored()
    {
        var before = LivingRoom();

        SimulatedLighting.Apply(before, new RoomCommand(SceneId: "kitchen:bright")).ShouldBe(before with { Lights = before.Lights });
    }

    [Fact]
    public void Playback_position_advances_only_while_playing_and_stops_at_the_end()
    {
        var at = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var media = new MediaState(true, new Track("t", "a", "b", null, 10_000), 4_000, at, 50, false, RepeatMode.Off, [], []);

        SimulatedMedia.Position(media, at.AddSeconds(3)).ShouldBe(7_000);
        SimulatedMedia.Position(media, at.AddSeconds(30)).ShouldBe(10_000);
        SimulatedMedia.Position(media with { IsPlaying = false }, at.AddSeconds(3)).ShouldBe(4_000);
    }

    [Fact]
    public async Task The_thermostat_clamps_its_target_and_reports_what_it_is_doing()
    {
        var store = new StateStore();
        var climate = new SimulatedClimate(store, new IntegrationRegistry(store));
        var ct = TestContext.Current.CancellationToken;
        await climate.StartAsync(ct);

        await climate.SetTargetAsync(64, ct);
        store.Current.Climate.ShouldBe(new ClimateState(68, 64, ClimateMode.Heat, ClimateAction.Idle));

        await climate.SetTargetAsync(120, ct);
        store.Current.Climate.ShouldBe(new ClimateState(68, 90, ClimateMode.Heat, ClimateAction.Heating));
    }
}
