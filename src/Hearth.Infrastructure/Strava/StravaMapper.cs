using System.Globalization;
using System.Text.Json;
using Hearth.Domain;

namespace Hearth.Infrastructure.Strava;

/// <summary>Strava's list of an athlete's activities (<c>GET /athlete/activities</c>), as workouts.</summary>
internal static class StravaMapper
{
    /// <summary>How many workouts each person keeps.</summary>
    internal const int MaxWorkouts = 20;

    private const double MetresPerMile = 1609.344;
    private const double FeetPerMetre = 3.28084;

    /// <summary>The workouts in a page of activities, newest first. An activity without an id or a start is skipped.</summary>
    /// <exception cref="JsonException">The answer is not JSON, or not a list.</exception>
    public static IReadOnlyList<Workout> Workouts(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Strava's activities are not a list.");
        }

        return [.. document.RootElement.EnumerateArray()
            .Select(Workout)
            .OfType<Workout>()
            .OrderByDescending(workout => workout.Start)
            .Take(MaxWorkouts)];
    }

    internal static WorkoutKind Kind(string? sportType) => sportType switch
    {
        "Run" or "TrailRun" or "VirtualRun" => WorkoutKind.Run,
        "Ride" or "VirtualRide" or "EBikeRide" or "GravelRide" or "MountainBikeRide" or "EMountainBikeRide" or "Velomobile" or "Handcycle" => WorkoutKind.Ride,
        "Walk" => WorkoutKind.Walk,
        "Hike" or "Snowshoe" => WorkoutKind.Hike,
        "Swim" => WorkoutKind.Swim,
        "WeightTraining" or "Crossfit" or "HighIntensityIntervalTraining" => WorkoutKind.Strength,
        "Yoga" or "Pilates" => WorkoutKind.Yoga,
        _ => WorkoutKind.Other,
    };

    private static Workout? Workout(JsonElement activity)
    {
        if (activity.ValueKind != JsonValueKind.Object
            || !activity.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt64(out var id)
            || Text(activity, "start_date") is not { } startText
            || !DateTimeOffset.TryParse(startText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start))
        {
            return null;
        }

        var kind = Kind(Text(activity, "sport_type") ?? Text(activity, "type"));
        var name = Text(activity, "name")?.Trim();
        return new Workout(
            $"strava-{id.ToString(CultureInfo.InvariantCulture)}",
            kind,
            string.IsNullOrEmpty(name) ? kind.ToString() : name,
            start,
            (int)Math.Round(Number(activity, "moving_time") ?? 0),
            Positive(Number(activity, "distance") / MetresPerMile, 2),
            Positive(Number(activity, "total_elevation_gain") * FeetPerMetre, 0),
            Number(activity, "average_heartrate") is { } heartRate and > 0 ? (int)Math.Round(heartRate) : null);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;

    /// <summary>Rounded; null for nothing at all, as a workout that goes nowhere still reports a distance of 0.</summary>
    private static double? Positive(double? value, int digits) =>
        value is { } v && Math.Round(v, digits) > 0 ? Math.Round(v, digits) : null;
}
