using System.Globalization;
using Hearth.Domain;

namespace Hearth.Application;

/// <summary>WMO weather interpretation codes, the scheme Open-Meteo uses.</summary>
public static class WmoCodes
{
    public static string Describe(int code) => code switch
    {
        0 => "Clear",
        1 => "Mostly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        51 or 53 or 55 => "Drizzle",
        56 or 57 => "Freezing drizzle",
        61 => "Light rain",
        63 => "Rain",
        65 => "Heavy rain",
        66 or 67 => "Freezing rain",
        71 => "Light snow",
        73 => "Snow",
        75 => "Heavy snow",
        77 => "Snow grains",
        80 or 81 => "Showers",
        82 => "Heavy showers",
        85 or 86 => "Snow showers",
        95 => "Thunderstorms",
        96 or 99 => "Thunderstorms with hail",
        _ => "Unknown",
    };

    public static bool IsSnow(int code) => code is (>= 71 and <= 77) or 85 or 86;

    public static bool IsWet(int code) => code >= 51 && code != 77;
}

public static class WeatherHeadline
{
    private const int LikelyPercent = 50;

    /// <summary>
    /// One sentence worth reading from across the room: when rain or snow starts or stops in the
    /// next half day, otherwise the conditions and today's high.
    /// </summary>
    public static string Build(WeatherNow current, IReadOnlyList<HourlyForecast> hourly, IReadOnlyList<DailyForecast> daily, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(hourly);
        ArgumentNullException.ThrowIfNull(daily);

        var ahead = hourly.Take(12).ToList();
        var wetNow = WmoCodes.IsWet(current.Code);

        if (!wetNow && ahead.FirstOrDefault(h => h.PrecipChance >= LikelyPercent && WmoCodes.IsWet(h.Code)) is { } starts)
        {
            return $"{(WmoCodes.IsSnow(starts.Code) ? "Snow" : "Rain")} starts around {Clock(starts.Time, zone)}.";
        }

        if (wetNow && ahead.FirstOrDefault(h => h.PrecipChance < LikelyPercent && !WmoCodes.IsWet(h.Code)) is { } stops)
        {
            return $"{(WmoCodes.IsSnow(current.Code) ? "Snow" : "Rain")} eases around {Clock(stops.Time, zone)}.";
        }

        return daily.Count > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{current.Condition}. High {Math.Round(daily[0].HighF)}°.")
            : $"{current.Condition}.";
    }

    private static string Clock(DateTimeOffset time, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(time, zone).ToString("h tt", CultureInfo.InvariantCulture).ToLowerInvariant();
}
