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

        resources.Apply(events).ShouldBeTrue();

        var rooms = resources.ToLightsState().Rooms;
        var office = rooms.Single(r => r.Name == "Office");
        office.On.ShouldBeTrue();
        office.Brightness.ShouldBe(40);
        office.Lights[0].On.ShouldBeTrue();
        office.Lights[0].Name.ShouldBe("Desk");
        office.Lights[0].Brightness.ShouldBe(40);
        rooms.Single(r => r.Name == "Living room").ActiveSceneId.ShouldBeNull();
    }

    [Fact]
    public void Added_or_removed_resources_ask_for_a_full_reload()
    {
        var events = (JsonArray)JsonNode.Parse("""[ { "type": "add", "data": [ { "id": "light-new", "type": "light" } ] } ]""")!;

        Loaded().Apply(events).ShouldBeFalse();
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
}
