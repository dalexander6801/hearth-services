using System.Text.Json.Nodes;
using Hearth.Domain;
using Hearth.Infrastructure.Hue;
using Hearth.Infrastructure.Simulated;

namespace Hearth.Infrastructure.Tests;

public class HueColorTests
{
    [Fact]
    public void Red_is_the_xy_signify_documents_for_the_wide_gamut()
    {
        HueColor.ToXy("#ff0000").ShouldBe((0.7006, 0.2993));
    }

    [Theory]
    [InlineData("#ff0000")]
    [InlineData("#00ff00")]
    [InlineData("#0000ff")]
    [InlineData("#ffffff")]
    [InlineData("#ff8000")]
    [InlineData("#8000ff")]
    public void A_colour_survives_the_trip_to_xy_and_back(string hex)
    {
        var (x, y) = HueColor.ToXy(hex);

        HueColor.ToHex(x, y).ShouldBe(hex);
    }

    [Fact]
    public void A_dim_colour_comes_back_at_full_brightness()
    {
        // xy carries no brightness; the light's dimming does.
        var (x, y) = HueColor.ToXy("#800000");

        HueColor.ToHex(x, y).ShouldBe("#ff0000");
    }

    [Theory]
    [InlineData(2000, 500)]
    [InlineData(2700, 370)]
    [InlineData(6500, 154)]
    [InlineData(1000, 500)]
    [InlineData(10000, 154)]
    public void White_temperatures_become_mirek_inside_the_bridge_range(int kelvin, int mirek)
    {
        HueColor.ToMirek(kelvin).ShouldBe(mirek);
    }

    [Theory]
    [InlineData("#A1b2C3", "#a1b2c3")]
    [InlineData(" #000000 ", "#000000")]
    [InlineData("a1b2c3", null)]
    [InlineData("#abc", null)]
    [InlineData("#gggggg", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_hash_and_six_hex_digits_is_a_colour(string? text, string? expected)
    {
        Light.NormalizeColor(text).ShouldBe(expected);
    }
}

public class HueColorCommandTests
{
    private static string? Room(RoomCommand command, bool roomOn) => HueResources.GroupedLightCommand(command, roomOn)?.ToJsonString();

    private static string? One(LightCommand command) => HueResources.LightCommandBody(command)?.ToJsonString();

    [Fact]
    public void A_colour_for_a_lit_room_changes_only_the_colour()
    {
        Room(new RoomCommand(Color: "#ff0000"), roomOn: true).ShouldBe("""{"color":{"xy":{"x":0.7006,"y":0.2993}}}""");
    }

    [Fact]
    public void A_colour_for_a_dark_room_turns_it_on()
    {
        Room(new RoomCommand(Color: "#ff0000"), roomOn: false).ShouldBe("""{"color":{"xy":{"x":0.7006,"y":0.2993}},"on":{"on":true}}""");
    }

    [Fact]
    public void A_white_temperature_goes_as_mirek()
    {
        Room(new RoomCommand(ColorTempK: 2700), roomOn: true).ShouldBe("""{"color_temperature":{"mirek":370}}""");
    }

    [Fact]
    public void A_colour_wins_over_a_temperature()
    {
        Room(new RoomCommand(ColorTempK: 2700, Color: "#0000ff"), roomOn: true)!.ShouldNotContain("color_temperature");
    }

    [Fact]
    public void Off_ignores_the_colour()
    {
        Room(new RoomCommand(On: false, Color: "#ff0000"), roomOn: true).ShouldBe("""{"on":{"on":false}}""");
        One(new LightCommand(On: false, Brightness: 40, Color: "#ff0000")).ShouldBe("""{"on":{"on":false}}""");
    }

    [Fact]
    public void Any_change_to_one_light_turns_it_on()
    {
        One(new LightCommand(Brightness: 40)).ShouldBe("""{"dimming":{"brightness":40},"on":{"on":true}}""");
        One(new LightCommand(ColorTempK: 6500)).ShouldBe("""{"color_temperature":{"mirek":154},"on":{"on":true}}""");
        One(new LightCommand(On: true)).ShouldBe("""{"on":{"on":true}}""");
        One(new LightCommand()).ShouldBeNull();
    }

    [Fact]
    public void A_light_in_colour_mode_reports_its_colour_and_one_in_white_mode_its_temperature()
    {
        var resources = new HueResources();
        resources.Load("room", (JsonArray)JsonNode.Parse("""
            [ { "id": "r", "metadata": { "name": "Room" }, "children": [ { "rid": "d1", "rtype": "device" }, { "rid": "d2", "rtype": "device" }, { "rid": "d3", "rtype": "device" } ] } ]
            """)!);
        resources.Load("light", (JsonArray)JsonNode.Parse("""
            [
              { "id": "colour", "owner": { "rid": "d1" }, "metadata": { "name": "A" }, "on": { "on": true }, "dimming": { "brightness": 50 },
                "color_temperature": { "mirek": null, "mirek_valid": false }, "color": { "xy": { "x": 0.7006, "y": 0.2993 } } },
              { "id": "white", "owner": { "rid": "d2" }, "metadata": { "name": "B" }, "on": { "on": true }, "dimming": { "brightness": 50 },
                "color_temperature": { "mirek": 370, "mirek_valid": true }, "color": { "xy": { "x": 0.4572, "y": 0.4099 } } },
              { "id": "plain", "owner": { "rid": "d3" }, "metadata": { "name": "C" }, "on": { "on": false }, "dimming": { "brightness": 50 } }
            ]
            """)!);

        var lights = resources.ToLightsState().Rooms.Single().Lights;

        lights.Single(l => l.Id == "colour").ShouldBe(new Light("colour", "A", true, 50, null, "#ff0000", true, true));
        lights.Single(l => l.Id == "white").ShouldBe(new Light("white", "B", true, 50, 2703, null, true, true));
        lights.Single(l => l.Id == "plain").ShouldBe(new Light("plain", "C", false, 50, null, null, false, false));
    }
}

public class SimulatedLightColorTests
{
    private static readonly Light Bulb = new("l", "Lamp", false, 80, 2700, null, true, true);

    [Fact]
    public void A_colour_turns_the_light_on_and_leaves_white_mode()
    {
        SimulatedLighting.Apply(Bulb, new LightCommand(Color: "#00FF00")).ShouldBe(Bulb with { On = true, Color = "#00ff00", ColorTempK = null });
    }

    [Fact]
    public void A_white_only_light_ignores_a_colour()
    {
        var white = Bulb with { SupportsColor = false };

        SimulatedLighting.Apply(white, new LightCommand(Color: "#00ff00")).ShouldBe(white with { On = true });
    }

    [Fact]
    public void A_room_colour_reaches_every_light_that_can_show_it()
    {
        var room = SimulatedLighting.Seed().Rooms[0];

        var red = SimulatedLighting.Apply(room, new RoomCommand(Color: "#ff0000"));

        red.On.ShouldBeTrue();
        red.ActiveSceneId.ShouldBeNull();
        red.Lights.ShouldAllBe(l => l.On && l.Color == "#ff0000");
    }
}
