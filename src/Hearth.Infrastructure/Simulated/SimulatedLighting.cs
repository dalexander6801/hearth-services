using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>
/// A pretend house of Hue rooms, used until a bridge is configured so the panel can be built and
/// demonstrated without hardware.
/// </summary>
public sealed class SimulatedLighting(StateStore store, IntegrationRegistry integrations) : ILightingProvider, IHostedService
{
    private static readonly (string Id, string Name, int Brightness, int Kelvin)[] ScenePresets =
    [
        ("relax", "Relax", 60, 2200),
        ("bright", "Bright", 100, 4000),
        ("dimmed", "Dimmed", 30, 2700),
        ("nightlight", "Nightlight", 5, 2000),
    ];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Update(state => state with { Lights = Seed() });
        integrations.Report(Integrations.Hue, IntegrationStatus.Simulated, "No bridge configured");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> SetRoomAsync(string roomId, RoomCommand command, CancellationToken cancellationToken)
    {
        var found = false;
        store.Update(state =>
        {
            var rooms = state.Lights.Rooms.Select(room =>
            {
                if (room.Id != roomId)
                {
                    return room;
                }

                found = true;
                return Apply(room, command);
            }).ToList();
            return found ? state with { Lights = new LightsState(rooms) } : state;
        });
        return Task.FromResult(found);
    }

    public Task SetAllAsync(bool on, CancellationToken cancellationToken)
    {
        store.Update(state => state with
        {
            Lights = new LightsState([.. state.Lights.Rooms.Select(room => Apply(room, new RoomCommand(On: on)))]),
        });
        return Task.CompletedTask;
    }

    /// <summary>
    /// What a Hue room does with a command: off wins (ignoring the rest), then a scene (at the command's brightness,
    /// if given), then brightness (which also turns the room on), then on.
    /// </summary>
    internal static Room Apply(Room room, RoomCommand command)
    {
        var lights = room.Lights;
        var sceneId = room.ActiveSceneId;

        if (command.On is false)
        {
            lights = [.. lights.Select(l => l with { On = false })];
            sceneId = null;
        }
        else if (command.SceneId is { } wanted && room.Scenes.Any(s => s.Id == wanted))
        {
            var preset = ScenePresets.First(p => wanted.EndsWith(":" + p.Id, StringComparison.Ordinal));
            var level = command.Brightness is { } brightness ? RoomCommand.NormalizeBrightness(brightness) : preset.Brightness;
            lights = [.. lights.Select(l => l with { On = true, Brightness = level, ColorTempK = preset.Kelvin, Color = null })];
            sceneId = wanted;
        }
        else if (command.Brightness is { } brightness)
        {
            var level = RoomCommand.NormalizeBrightness(brightness);
            lights = [.. lights.Select(l => l with { On = true, Brightness = level })];
            sceneId = null;
        }
        else if (command.On is true)
        {
            lights = [.. lights.Select(l => l with { On = true })];
        }

        var lit = lights.Where(l => l.On).ToList();
        return room with
        {
            Lights = lights,
            ActiveSceneId = sceneId,
            On = lit.Count > 0,
            Brightness = lit.Count > 0 ? (int)Math.Round(lit.Average(l => l.Brightness)) : room.Brightness,
        };
    }

    internal static LightsState Seed() => new(
    [
        Room("living-room", "Living room", "relax", "Floor lamp", "Sofa left", "Sofa right", "Shelf"),
        Room("kitchen", "Kitchen", "bright", "Ceiling", "Counter", "Island"),
        Room("dining", "Dining", null, "Pendant", "Sideboard"),
        Room("bedroom", "Bedroom", null, "Bedside left", "Bedside right"),
        Room("office", "Office", null, "Desk", "Ceiling"),
        Room("porch", "Porch", null, "Porch light"),
    ]);

    private static Room Room(string id, string name, string? activeScene, params string[] lightNames)
    {
        var scenes = ScenePresets.Select(p => new LightScene($"{id}:{p.Id}", p.Name)).ToList();
        var lights = lightNames
            .Select((lightName, index) => new Light($"{id}-{index + 1}", lightName, false, 80, 2700, null))
            .ToList();
        var room = new Room(id, name, false, 80, null, lights, scenes);
        return activeScene is null ? room : Apply(room, new RoomCommand(SceneId: $"{id}:{activeScene}"));
    }
}
