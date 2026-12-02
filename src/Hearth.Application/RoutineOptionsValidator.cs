using System.Globalization;
using Hearth.Domain;
using Microsoft.Extensions.Options;

namespace Hearth.Application;

/// <summary>
/// Refuses at startup a configured routine that could not do what it says: a step missing the field
/// its kind needs would otherwise do nothing, silently, when someone taps it. Room and scene names
/// are not checked here; they are looked up when the routine runs, against the rooms the lights report.
/// </summary>
public sealed class RoutineOptionsValidator : IValidateOptions<RoutineOptions>
{
    public ValidateOptionsResult Validate(string? name, RoutineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < options.Items.Count; i++)
        {
            var routine = options.Items[i];
            var path = Invariant($"{RoutineOptions.Section}:Items:{i}");
            var where = string.IsNullOrWhiteSpace(routine.Id) ? path : $"{path} ({routine.Id})";

            if (string.IsNullOrWhiteSpace(routine.Id))
            {
                failures.Add($"{where}: Id is required.");
            }
            else if (!ids.TryAdd(routine.Id, path))
            {
                // A routine with a built-in's id replaces it; two configured ones would silently lose one.
                failures.Add($"{where}: the id is already used by {ids[routine.Id]}.");
            }

            if (string.IsNullOrWhiteSpace(routine.Name))
            {
                failures.Add($"{where}: Name is required.");
            }

            if (routine.Actions.Count == 0)
            {
                failures.Add($"{where}: at least one action is required.");
            }

            for (var a = 0; a < routine.Actions.Count; a++)
            {
                var action = routine.Actions[a];
                var step = Invariant($"{where}, action {a + 1} ({action.Kind})");
                failures.AddRange(Check(action).Select(problem => $"{step}: {problem}"));
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static IEnumerable<string> Check(RoutineAction action)
    {
        switch (action.Kind)
        {
            case RoutineActionKind.AllLights or RoutineActionKind.AllPlugs:
                if (action.On is null)
                {
                    yield return "On is required (true or false).";
                }

                break;

            case RoutineActionKind.Plug:
                if (string.IsNullOrWhiteSpace(action.TargetId))
                {
                    yield return "TargetId (the plug id) is required.";
                }

                if (action.On is null)
                {
                    yield return "On is required (true or false).";
                }

                break;

            case RoutineActionKind.Media:
                if (action.Media is not { } media)
                {
                    yield return $"Media is required ({string.Join(", ", Enum.GetNames<MediaAction>())}).";
                }
                else if (!Enum.IsDefined(media))
                {
                    yield return $"Media must be one of {string.Join(", ", Enum.GetNames<MediaAction>())}.";
                }

                break;

            case RoutineActionKind.Climate:
                if (action.TargetF is not { } targetF)
                {
                    yield return "TargetF is required.";
                }
                else if (!(targetF is >= ClimateState.MinTargetF and <= ClimateState.MaxTargetF))
                {
                    yield return Invariant($"TargetF must be between {ClimateState.MinTargetF} and {ClimateState.MaxTargetF} °F.");
                }

                break;

            case RoutineActionKind.Room:
                foreach (var problem in CheckRoom(action))
                {
                    yield return problem;
                }

                break;

            default:
                yield return $"Kind must be one of {string.Join(", ", Enum.GetNames<RoutineActionKind>())}.";
                break;
        }
    }

    private static IEnumerable<string> CheckRoom(RoutineAction action)
    {
        var hasRoom = !string.IsNullOrWhiteSpace(action.Room);
        var hasRoomId = !string.IsNullOrWhiteSpace(action.TargetId);
        if (!hasRoom && !hasRoomId)
        {
            yield return "Room (the room name) or TargetId (the room id) is required.";
        }
        else if (hasRoom && hasRoomId)
        {
            yield return "give Room or TargetId, not both.";
        }

        var hasScene = !string.IsNullOrWhiteSpace(action.Scene);
        var hasSceneId = !string.IsNullOrWhiteSpace(action.SceneId);
        if (hasScene && hasSceneId)
        {
            yield return "give Scene or SceneId, not both.";
        }

        if (action.On is null && action.Brightness is null && !hasScene && !hasSceneId)
        {
            yield return "On, Brightness or a scene is required.";
        }

        if (action.Brightness is { } brightness && brightness is < RoomCommand.MinBrightness or > RoomCommand.MaxBrightness)
        {
            yield return Invariant($"Brightness must be between {RoomCommand.MinBrightness} and {RoomCommand.MaxBrightness}.");
        }

        if (action.On == false && (action.Brightness is not null || hasScene || hasSceneId))
        {
            yield return "On = false turns the room off and ignores Brightness and the scene; leave them out.";
        }
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
