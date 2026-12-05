using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Hearth.Infrastructure.HomeAssistant;

namespace Hearth.Infrastructure.Health;

/// <summary>
/// Apple Health by the day, from the JSON a Health Auto Export "REST API" automation posts with its time grouping
/// set to days: <c>{"data": {"metrics": [{"name": "step_count", "units": "count", "data": [{"date": "2026-11-29
/// 00:00:00 -0500", "qty": 4544}]}]}}</c>. Sleep has its stages instead of <c>qty</c>, dated by the morning the
/// night ended. Only the week's metrics are kept, each in its <see cref="HomeAssistantHealthMapper.WeekUnits"/>.
/// </summary>
internal static class HealthAutoExportMapper
{
    /// <summary>Health Auto Export's name for sleep, which comes as one metric with its stages as fields.</summary>
    private const string Sleep = "sleep_analysis";

    /// <summary>
    /// Each day's figure for each week metric in <paramref name="payload"/>; null when it isn't Health Auto Export's
    /// JSON, or isn't summed up by the day: a metric with two rows for one day is a list of samples, and its last
    /// sample is not the day's figure.
    /// </summary>
    public static ImmutableDictionary<(string Metric, DateOnly Date), double>? Days(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var days = ImmutableDictionary.CreateBuilder<(string Metric, DateOnly Date), double>();
        if (!data.TryGetProperty("metrics", out var metrics) || metrics.ValueKind != JsonValueKind.Array)
        {
            // Workouts alone, or nothing new since the last post.
            return days.ToImmutable();
        }

        foreach (var entry in metrics.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || Text(entry, "name") is not { } name
                || !entry.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var metric = name == Sleep ? HomeAssistantHealthMapper.SleepTotal : name;
            if (!HomeAssistantHealthMapper.WeekUnits.TryGetValue(metric, out var target))
            {
                continue;
            }

            var unit = Text(entry, "units");
            var seen = new HashSet<DateOnly>();
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || Date(Text(row, "date")) is not { } date)
                {
                    continue;
                }

                if (!seen.Add(date))
                {
                    return null;
                }

                var value = name == Sleep
                    ? Number(row, "totalSleep") is > 0 and var total ? total : Number(row, "asleep")
                    : Number(row, "qty");
                if (HomeAssistantHealthMapper.Convert(value, unit, target) is { } converted && double.IsFinite(converted))
                {
                    days[(metric, date)] = converted;
                }
            }
        }

        return days.ToImmutable();
    }

    /// <summary>The day as the phone grouped it: "2026-11-29 00:00:00 -0500" is the 29th wherever it is read.</summary>
    private static DateOnly? Date(string? text) =>
        text is { Length: >= 10 } && DateOnly.TryParseExact(text.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? number
            : null;
}
