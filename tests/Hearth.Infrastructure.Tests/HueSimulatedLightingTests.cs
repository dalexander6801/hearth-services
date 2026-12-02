using Hearth.Domain;
using Hearth.Infrastructure.Simulated;

namespace Hearth.Infrastructure.Tests;

/// <summary>The simulated Hue house follows the same command rules as the real bridge.</summary>
public class HueSimulatedLightingTests
{
    private static Room SeededRoom(string id) => SimulatedLighting.Seed().Rooms.Single(r => r.Id == id);

    [Fact]
    public void Switching_a_lit_room_off_ignores_a_brightness()
    {
        var after = SimulatedLighting.Apply(SeededRoom("living-room"), new RoomCommand(On: false, Brightness: 50));

        after.On.ShouldBeFalse();
        after.Lights.ShouldAllBe(l => !l.On);
        after.Brightness.ShouldBe(60);
        after.ActiveSceneId.ShouldBeNull();
    }

    [Fact]
    public void Switching_a_room_off_ignores_a_scene()
    {
        var bedroom = SeededRoom("bedroom");

        var after = SimulatedLighting.Apply(bedroom, new RoomCommand(On: false, Brightness: 50, SceneId: "bedroom:bright"));

        after.On.ShouldBeFalse();
        after.Lights.ShouldAllBe(l => !l.On);
        after.ActiveSceneId.ShouldBeNull();
        after.Lights.Select(l => (l.Brightness, l.ColorTempK)).ShouldBe(bedroom.Lights.Select(l => (l.Brightness, l.ColorTempK)));
    }

    [Fact]
    public void A_scene_with_on_true_still_recalls_the_scene()
    {
        var after = SimulatedLighting.Apply(SeededRoom("bedroom"), new RoomCommand(On: true, SceneId: "bedroom:dimmed"));

        after.On.ShouldBeTrue();
        after.ActiveSceneId.ShouldBe("bedroom:dimmed");
        after.Brightness.ShouldBe(30);
    }
}
