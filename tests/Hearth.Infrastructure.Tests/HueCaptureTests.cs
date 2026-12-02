using System.Text.Json.Nodes;
using Hearth.Domain;
using Hearth.Infrastructure.Hue;

namespace Hearth.Infrastructure.Tests;

// Fixtures/Hue holds responses captured from a real bridge (BSB002, API 1.78) on 2026-12-01,
// with ids replaced and light names made generic. events.txt is the raw event stream while a
// room was dimmed to 80% and back, a scene recalled in another room, and that room switched off.
public class HueCaptureTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Hue", name));

    private static HueResources Loaded()
    {
        var resources = new HueResources();
        foreach (var type in HueResources.Types)
        {
            resources.Load(type, (JsonArray)JsonNode.Parse(Fixture($"{type}.json"))!["data"]!);
        }

        return resources;
    }

    private static Room RoomNamed(HueResources resources, string name) =>
        resources.ToLightsState().Rooms.Single(r => r.Name == name);

    [Fact]
    public void A_real_bridge_maps_to_its_rooms_lights_and_scenes()
    {
        var rooms = Loaded().ToLightsState().Rooms;

        // The bridge's whole-home group (owner bridge_home) is not a room.
        rooms.Select(r => r.Name).ShouldBe(["Bedroom", "Front Room", "Living room"]);
        rooms.Select(r => r.Lights.Count).ShouldBe([2, 2, 3]);

        var front = rooms[1];
        front.On.ShouldBeTrue();
        front.Brightness.ShouldBe(100);
        front.Lights.Count(l => l.On).ShouldBe(1);
        front.Scenes.Select(s => s.Name).ShouldBe(["Concentrate", "Energize", "Nightlight", "Read", "Relax", "Rest"]);
        front.ActiveSceneId.ShouldBeNull();

        var bedroom = rooms[0];
        bedroom.On.ShouldBeFalse();
        bedroom.Brightness.ShouldBe(0);
        bedroom.Lights[0].ColorTempK.ShouldBe(2732); // mirek 366
    }

    [Fact]
    public void The_captured_event_stream_replays_onto_the_loaded_state()
    {
        var resources = Loaded();
        var lines = Fixture("events.txt").Split('\n');
        var messages = lines.Select(HueResources.ParseEventLine).OfType<JsonArray>().ToList();

        messages.Count.ShouldBe(lines.Count(l => l.StartsWith("data:", StringComparison.Ordinal)));
        HueResources.ParseEventLine(": hi").ShouldBeNull();

        // Front Room dimmed to 80%: only the lamp that was on changes.
        resources.Apply(messages[0]).ShouldBe(HueChange.Changed);
        resources.Apply(messages[1]).ShouldBe(HueChange.Changed);
        var front = RoomNamed(resources, "Front Room");
        front.Brightness.ShouldBe(80);
        front.Lights.Select(l => (l.On, l.Brightness)).ShouldBe([(true, 80), (false, 100)]);

        foreach (var message in messages.Skip(2))
        {
            resources.Apply(message).ShouldNotBe(HueChange.Reload);
        }

        // Back to 100%, then the bedroom scene came on and the bedroom went off again.
        RoomNamed(resources, "Front Room").Brightness.ShouldBe(100);
        var bedroom = RoomNamed(resources, "Bedroom");
        bedroom.On.ShouldBeFalse();
        bedroom.ActiveSceneId.ShouldBeNull();
        bedroom.Lights[0].ColorTempK.ShouldBe(2890); // the scene's mirek 346 stays after switching off
    }

    [Fact]
    public void Recalling_a_scene_marks_it_active()
    {
        var resources = Loaded();
        var messages = Fixture("events.txt").Split('\n').Select(HueResources.ParseEventLine).OfType<JsonArray>().ToList();
        var recall = messages.FindIndex(m => m.ToJsonString().Contains("\"static\"", StringComparison.Ordinal));
        recall.ShouldBeGreaterThan(0);

        // The scene's status arrives first; the next message carries its lights and the room's group together.
        foreach (var message in messages.Take(recall + 2))
        {
            resources.Apply(message);
        }

        var bedroom = RoomNamed(resources, "Bedroom");
        bedroom.On.ShouldBeTrue();
        bedroom.Lights.ShouldAllBe(l => l.On);
        bedroom.Scenes.Single(s => s.Id == bedroom.ActiveSceneId).Name.ShouldBe("Read");
    }

    [Fact]
    public void Dimming_a_room_that_is_on_leaves_its_other_lights_off()
    {
        // Sending "on" with the brightness switched on every light in the room on the real bridge.
        HueResources.GroupedLightCommand(new RoomCommand(null, 80, null), roomOn: true)!.ToJsonString()
            .ShouldBe("""{"dimming":{"brightness":80}}""");
        HueResources.GroupedLightCommand(new RoomCommand(null, 80, null), roomOn: false)!.ToJsonString()
            .ShouldBe("""{"dimming":{"brightness":80},"on":{"on":true}}""");
        HueResources.GroupedLightCommand(new RoomCommand(false, null, null), roomOn: true)!.ToJsonString()
            .ShouldBe("""{"on":{"on":false}}""");
        HueResources.GroupedLightCommand(new RoomCommand(null, 0, null), roomOn: true)!.ToJsonString()
            .ShouldBe("""{"dimming":{"brightness":1}}""");
        HueResources.GroupedLightCommand(new RoomCommand(null, null, null), roomOn: true).ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Switching_a_room_off_sends_only_off(bool roomOn)
    {
        HueResources.GroupedLightCommand(new RoomCommand(On: false, Brightness: 50), roomOn)!.ToJsonString()
            .ShouldBe("""{"on":{"on":false}}""");
        HueResources.GroupedLightCommand(new RoomCommand(On: false, Brightness: 50, SceneId: "s"), roomOn)!.ToJsonString()
            .ShouldBe("""{"on":{"on":false}}""");
    }

    [Fact]
    public void A_scene_can_be_recalled_at_a_brightness()
    {
        HueResources.SceneRecallCommand(new RoomCommand(SceneId: "s"))!.ToJsonString()
            .ShouldBe("""{"recall":{"action":"active"}}""");
        HueResources.SceneRecallCommand(new RoomCommand(Brightness: 60, SceneId: "s"))!.ToJsonString()
            .ShouldBe("""{"recall":{"action":"active","dimming":{"brightness":60}}}""");
        HueResources.SceneRecallCommand(new RoomCommand(On: true, Brightness: 250, SceneId: "s"))!.ToJsonString()
            .ShouldBe("""{"recall":{"action":"active","dimming":{"brightness":100}}}""");
    }

    [Fact]
    public void A_command_that_switches_the_room_off_recalls_no_scene()
    {
        HueResources.SceneRecallCommand(new RoomCommand(On: false, SceneId: "s")).ShouldBeNull();
        HueResources.SceneRecallCommand(new RoomCommand(On: false, Brightness: 50, SceneId: "s")).ShouldBeNull();
    }
}
