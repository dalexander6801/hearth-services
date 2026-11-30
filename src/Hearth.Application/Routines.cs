using Hearth.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Application;

public enum RoutineActionKind { AllLights, Room, AllPlugs, Plug, Media, Climate }

/// <summary>One step of a routine. Which fields matter depends on <see cref="Kind"/>.</summary>
public sealed class RoutineAction
{
    public RoutineActionKind Kind { get; set; }

    /// <summary>Room id for <see cref="RoutineActionKind.Room"/>, plug id for <see cref="RoutineActionKind.Plug"/>.</summary>
    public string? TargetId { get; set; }

    public bool? On { get; set; }

    public int? Brightness { get; set; }

    public string? SceneId { get; set; }

    public MediaAction? Media { get; set; }

    public double? TargetF { get; set; }
}

public sealed class RoutineDefinition
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public IList<RoutineAction> Actions { get; } = [];
}

public sealed class RoutineOptions
{
    public const string Section = "Routines";

    /// <summary>When empty, <see cref="DefaultRoutines"/> are used.</summary>
    public IList<RoutineDefinition> Items { get; } = [];
}

/// <summary>Routines that need no knowledge of the particular home.</summary>
public static class DefaultRoutines
{
    public static IReadOnlyList<RoutineDefinition> Create() =>
    [
        Routine("good-morning", "Good morning", new RoutineAction { Kind = RoutineActionKind.AllLights, On = true }),
        Routine(
            "leaving",
            "Leaving",
            new RoutineAction { Kind = RoutineActionKind.AllLights, On = false },
            new RoutineAction { Kind = RoutineActionKind.AllPlugs, On = false },
            new RoutineAction { Kind = RoutineActionKind.Media, Media = MediaAction.Pause }),
        Routine("all-off", "All off", new RoutineAction { Kind = RoutineActionKind.AllLights, On = false }),
        Routine(
            "goodnight",
            "Goodnight",
            new RoutineAction { Kind = RoutineActionKind.AllLights, On = false },
            new RoutineAction { Kind = RoutineActionKind.AllPlugs, On = false },
            new RoutineAction { Kind = RoutineActionKind.Media, Media = MediaAction.Pause }),
    ];

    private static RoutineDefinition Routine(string id, string name, params RoutineAction[] actions)
    {
        var routine = new RoutineDefinition { Id = id, Name = name };
        foreach (var action in actions)
        {
            routine.Actions.Add(action);
        }

        return routine;
    }
}

/// <summary>Runs a named list of actions across the integrations with one tap.</summary>
public sealed partial class RoutineEngine(
    StateStore store,
    ILightingProvider lighting,
    IPlugProvider plugs,
    IMediaProvider media,
    IClimateProvider climate,
    IOptions<RoutineOptions> options,
    ILogger<RoutineEngine> logger)
{
    private readonly IReadOnlyList<RoutineDefinition> _routines =
        options.Value.Items.Count > 0 ? [.. options.Value.Items] : DefaultRoutines.Create();

    /// <summary>Puts the routine list into the state store. Call once at startup.</summary>
    public void Publish() =>
        store.Update(state => state with
        {
            Routines = new RoutinesState([.. _routines.Select(r => new RoutineSummary(r.Id, r.Name))]),
        });

    /// <summary>
    /// Runs every action in order. One integration being down does not stop the rest: "Goodnight"
    /// should still turn the lights off when the music service is unreachable.
    /// </summary>
    /// <returns>False when there is no routine with that id.</returns>
    public async Task<bool> RunAsync(string id, CancellationToken cancellationToken)
    {
        var routine = _routines.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        if (routine is null)
        {
            return false;
        }

        foreach (var action in routine.Actions)
        {
            try
            {
                await RunAsync(action, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidOperationException)
            {
                LogActionFailed(logger, ex, routine.Id, action.Kind);
            }
        }

        return true;
    }

    private Task RunAsync(RoutineAction action, CancellationToken cancellationToken) => action.Kind switch
    {
        RoutineActionKind.AllLights => lighting.SetAllAsync(action.On ?? false, cancellationToken),
        RoutineActionKind.Room when action.TargetId is { } roomId =>
            lighting.SetRoomAsync(roomId, new RoomCommand(action.On, action.Brightness, action.SceneId), cancellationToken),
        RoutineActionKind.AllPlugs => plugs.SetAllAsync(action.On ?? false, cancellationToken),
        RoutineActionKind.Plug when action.TargetId is { } plugId => plugs.SetAsync(plugId, action.On ?? false, cancellationToken),
        RoutineActionKind.Media when action.Media is { } mediaAction => media.ControlAsync(mediaAction, cancellationToken),
        RoutineActionKind.Climate when action.TargetF is { } targetF => climate.SetTargetAsync(targetF, cancellationToken),
        _ => Task.CompletedTask,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Routine {RoutineId}: {Kind} action failed; continuing")]
    private static partial void LogActionFailed(ILogger logger, Exception exception, string routineId, RoutineActionKind kind);
}
