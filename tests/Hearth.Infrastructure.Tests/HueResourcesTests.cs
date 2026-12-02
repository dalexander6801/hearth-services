using System.Text.Json.Nodes;
using Hearth.Infrastructure.Hue;

namespace Hearth.Infrastructure.Tests;

// Small hand-written fixtures in the Hue API v2 shape, trimmed to the fields the mapper reads.
// HueCaptureTests covers the same mapping with responses captured from a real bridge.
public class HueResourcesTests
{
    private const string Rooms = """
        [
          { "id": "room-office", "type": "room", "metadata": { "name": "Office" },
            "children": [ { "rid": "dev-desk", "rtype": "device" } ],
            "services": [ { "rid": "group-office", "rtype": "grouped_light" } ] },
          { "id": "room-living", "type": "room", "metadata": { "name": "Living room" },
            "children": [ { "rid": "dev-lamp", "rtype": "device" }, { "rid": "dev-strip", "rtype": "device" } ],
            "services": [ { "rid": "group-living", "rtype": "grouped_light" } ] }
        ]
        """;

    private const string Lights = """
        [
          { "id": "light-lamp", "type": "light", "owner": { "rid": "dev-lamp", "rtype": "device" },
            "metadata": { "name": "Floor lamp" }, "on": { "on": true }, "dimming": { "brightness": 62.5 },
            "color_temperature": { "mirek": 370, "mirek_valid": true } },
          { "id": "light-strip", "type": "light", "owner": { "rid": "dev-strip", "rtype": "device" },
            "metadata": { "name": "Shelf strip" }, "on": { "on": false }, "dimming": { "brightness": 100 },
            "color_temperature": { "mirek": null, "mirek_valid": false }, "color": { "xy": { "x": 0.5, "y": 0.4 } } },
          { "id": "light-desk", "type": "light", "owner": { "rid": "dev-desk", "rtype": "device" },
            "metadata": { "name": "Desk" }, "on": { "on": false }, "dimming": { "brightness": 40 } }
        ]
        """;

    private const string Groups = """
        [
          { "id": "group-living", "type": "grouped_light", "owner": { "rid": "room-living", "rtype": "room" },
            "on": { "on": true }, "dimming": { "brightness": 62.5 } },
          { "id": "group-office", "type": "grouped_light", "owner": { "rid": "room-office", "rtype": "room" },
            "on": { "on": false }, "dimming": { "brightness": 0 } },
          { "id": "group-home", "type": "grouped_light", "owner": { "rid": "home", "rtype": "bridge_home" },
            "on": { "on": true } }
        ]
        """;

    private const string Scenes = """
        [
          { "id": "scene-relax", "type": "scene", "metadata": { "name": "Relax" },
            "group": { "rid": "room-living", "rtype": "room" }, "status": { "active": "static" } },
          { "id": "scene-bright", "type": "scene", "metadata": { "name": "Bright" },
            "group": { "rid": "room-living", "rtype": "room" }, "status": { "active": "inactive" } }
        ]
        """;

    private static HueResources Loaded()
    {
        var resources = new HueResources();
        resources.Load("room", (JsonArray)JsonNode.Parse(Rooms)!);
        resources.Load("light", (JsonArray)JsonNode.Parse(Lights)!);
        resources.Load("grouped_light", (JsonArray)JsonNode.Parse(Groups)!);
        resources.Load("scene", (JsonArray)JsonNode.Parse(Scenes)!);
        return resources;
    }

    [Fact]
    public void Maps_rooms_with_their_lights_scenes_and_group_state()
    {
        var rooms = Loaded().ToLightsState().Rooms;

        rooms.Select(r => r.Name).ShouldBe(["Living room", "Office"]);

        var living = rooms[0];
        living.Id.ShouldBe("room-living");
        living.On.ShouldBeTrue();
        living.Brightness.ShouldBe(62);
        living.ActiveSceneId.ShouldBe("scene-relax");
        living.Scenes.Select(s => s.Name).ShouldBe(["Bright", "Relax"]);
        living.Lights.Select(l => l.Name).ShouldBe(["Floor lamp", "Shelf strip"]);
        living.Lights[0].ColorTempK.ShouldBe(2703);
        living.Lights[1].ColorTempK.ShouldBeNull();

        var office = rooms[1];
        office.On.ShouldBeFalse();
        office.ActiveSceneId.ShouldBeNull();
        office.Lights.Count.ShouldBe(1);
    }

    [Fact]
    public void An_update_event_changes_only_the_fields_it_carries()
    {
        var resources = Loaded();
        var events = (JsonArray)JsonNode.Parse("""
            [ { "type": "update", "data": [
                { "id": "light-desk", "type": "light", "on": { "on": true } },
                { "id": "group-office", "type": "grouped_light", "on": { "on": true }, "dimming": { "brightness": 40 } },
                { "id": "scene-relax", "type": "scene", "status": { "active": "inactive" } },
                { "id": "unknown", "type": "motion", "motion": { "motion": true } }
            ] } ]
            """)!;

        resources.Apply(events).ShouldBe(HueChange.Changed);

        var rooms = resources.ToLightsState().Rooms;
        var office = rooms.Single(r => r.Name == "Office");
        office.On.ShouldBeTrue();
        office.Brightness.ShouldBe(40);
        office.Lights[0].On.ShouldBeTrue();
        office.Lights[0].Name.ShouldBe("Desk");
        office.Lights[0].Brightness.ShouldBe(40);
        rooms.Single(r => r.Name == "Living room").ActiveSceneId.ShouldBeNull();
    }

    [Theory]
    [InlineData("""[ { "type": "add", "data": [ { "id": "light-new", "type": "light" } ] } ]""")]
    [InlineData("""[ { "type": "delete", "data": [ { "id": "light-desk", "type": "light" } ] } ]""")]
    [InlineData("""[ { "type": "add", "data": [ { "id": "room-new", "type": "room" } ] } ]""")]
    [InlineData("""[ { "type": "update", "data": [ { "id": "light-desk", "type": "light", "on": { "on": true } } ] }, { "type": "delete", "data": [ { "id": "scene-relax", "type": "scene" } ] } ]""")]
    public void Added_or_removed_resources_ask_for_a_full_reload(string message)
    {
        Loaded().Apply((JsonArray)JsonNode.Parse(message)!).ShouldBe(HueChange.Reload);
    }

    [Theory]
    [InlineData("motion", """{ "motion": { "motion": true, "motion_valid": true } }""")]
    [InlineData("light_level", """{ "light": { "light_level": 18000, "light_level_valid": true } }""")]
    [InlineData("temperature", """{ "temperature": { "temperature": 21.5 } }""")]
    [InlineData("zigbee_connectivity", """{ "status": "connectivity_issue" }""")]
    [InlineData("device_power", """{ "power_state": { "battery_level": 80, "battery_state": "normal" } }""")]
    [InlineData("button", """{ "button": { "last_event": "short_release" } }""")]
    public void Events_about_resources_that_are_not_tracked_change_nothing(string type, string fields)
    {
        var change = (JsonObject)JsonNode.Parse(fields)!;
        change["id"] = "sensor-1";
        change["type"] = type;
        var events = new JsonArray(new JsonObject { ["type"] = "update", ["data"] = new JsonArray(change) });

        Loaded().Apply(events).ShouldBe(HueChange.Unchanged);
    }

    [Fact]
    public void Updates_to_tracked_ids_that_are_not_loaded_change_nothing()
    {
        var events = (JsonArray)JsonNode.Parse("""
            [ { "type": "update", "data": [
                { "id": "light-elsewhere", "type": "light", "on": { "on": true } },
                { "id": "group-elsewhere", "type": "grouped_light", "dimming": { "brightness": 10 } }
            ] } ]
            """)!;

        Loaded().Apply(events).ShouldBe(HueChange.Unchanged);
    }

    [Fact]
    public void An_update_that_repeats_known_values_changes_nothing()
    {
        var events = (JsonArray)JsonNode.Parse("""
            [ { "type": "update", "data": [
                { "id": "light-lamp", "type": "light", "on": { "on": true }, "dimming": { "brightness": 62.5 } }
            ] } ]
            """)!;

        Loaded().Apply(events).ShouldBe(HueChange.Unchanged);
    }

    [Fact]
    public void An_update_to_a_known_light_is_a_change()
    {
        var resources = Loaded();
        var events = (JsonArray)JsonNode.Parse("""
            [ { "type": "update", "data": [
                { "id": "sensor-1", "type": "motion", "motion": { "motion": true } },
                { "id": "light-lamp", "type": "light", "dimming": { "brightness": 30 } }
            ] } ]
            """)!;

        resources.Apply(events).ShouldBe(HueChange.Changed);
        resources.ToLightsState().Rooms.Single(r => r.Id == "room-living").Lights[0].Brightness.ShouldBe(30);
    }

    [Fact]
    public void Commands_address_the_rooms_grouped_light()
    {
        var resources = Loaded();

        resources.GroupedLightFor("room-living").ShouldBe("group-living");
        resources.GroupedLightFor("room-missing").ShouldBeNull();
        resources.RoomGroupedLights().Order().ShouldBe(["group-living", "group-office"]);
        resources.HasScene("scene-bright").ShouldBeTrue();
    }

    [Fact]
    public void The_whole_home_is_the_grouped_light_owned_by_the_bridge()
    {
        Loaded().HomeGroupedLight().ShouldBe("group-home");

        var withoutHome = Loaded();
        withoutHome.Load("grouped_light", new JsonArray(((JsonArray)JsonNode.Parse(Groups)!)
            .OfType<JsonObject>()
            .Where(g => g["owner"]!["rtype"]!.GetValue<string>() != "bridge_home")
            .Select(g => (JsonNode)g.DeepClone())
            .ToArray()));
        withoutHome.HomeGroupedLight().ShouldBeNull();
    }
}
