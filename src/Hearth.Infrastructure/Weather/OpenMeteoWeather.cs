using System.Globalization;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Weather;

public sealed class WeatherOptions
{
    public const string Section = "Weather";

    /// <summary>"openMeteo" (free, no key) or "simulated" (no network).</summary>
    public string Provider { get; set; } = "openMeteo";

    public TimeSpan RefreshEvery { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>Turns an Open-Meteo forecast response into the weather slice.</summary>
internal static class OpenMeteoMapper
{
    private const int HoursShown = 12;

    public static Uri RequestUri(double latitude, double longitude) => new(string.Create(
        CultureInfo.InvariantCulture,
        $"https://api.open-meteo.com/v1/forecast?latitude={latitude:0.####}&longitude={longitude:0.####}" +
        $"&current=temperature_2m,weather_code" +
        $"&hourly=temperature_2m,precipitation_probability,weather_code" +
        $"&daily=weather_code,temperature_2m_max,temperature_2m_min,sunrise,sunset" +
        $"&temperature_unit=fahrenheit&timezone=auto&forecast_days=7&timeformat=unixtime"));

    /// <summary>
    /// The weather slice from a forecast response. An hour or a day with a value missing is left out
    /// rather than losing the whole forecast.
    /// </summary>
    public static WeatherState Map(JsonElement root, DateTimeOffset now, TimeZoneInfo zone)
    {
        var currentJson = root.GetProperty("current");
        var currentCode = currentJson.GetProperty("weather_code").GetInt32();
        var current = new WeatherNow(currentJson.GetProperty("temperature_2m").GetDouble(), WmoCodes.Describe(currentCode), currentCode);

        var hourlyJson = root.GetProperty("hourly");
        var times = hourlyJson.GetProperty("time");
        var temps = hourlyJson.GetProperty("temperature_2m");
        var chances = hourlyJson.GetProperty("precipitation_probability");
        var codes = hourlyJson.GetProperty("weather_code");
        var hourly = new List<HourlyForecast>(HoursShown);
        var currentHour = now.AddHours(-1);
        for (var i = 0; i < times.GetArrayLength() && hourly.Count < HoursShown; i++)
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(times[i].GetInt64());
            if (at <= currentHour || temps[i].ValueKind != JsonValueKind.Number || codes[i].ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            var chance = chances[i].ValueKind == JsonValueKind.Number ? chances[i].GetInt32() : 0;
            hourly.Add(new HourlyForecast(at, temps[i].GetDouble(), chance, codes[i].GetInt32()));
        }

        var dailyJson = root.GetProperty("daily");
        var days = dailyJson.GetProperty("time");
        var dayCodes = dailyJson.GetProperty("weather_code");
        var highs = dailyJson.GetProperty("temperature_2m_max");
        var lows = dailyJson.GetProperty("temperature_2m_min");
        var daily = new List<DailyForecast>(days.GetArrayLength());
        for (var i = 0; i < days.GetArrayLength(); i++)
        {
            if (dayCodes[i].ValueKind != JsonValueKind.Number || highs[i].ValueKind != JsonValueKind.Number || lows[i].ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            // A day's timestamp is its local midnight in UTC. Converting with the zone, not the response's
            // current offset, keeps the dates right for days after a clock change.
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(days[i].GetInt64()), zone).DateTime);
            var code = dayCodes[i].GetInt32();
            daily.Add(new DailyForecast(date, highs[i].GetDouble(), lows[i].GetDouble(), WmoCodes.Describe(code), code));
        }

        var sunrise = DateTimeOffset.FromUnixTimeSeconds(dailyJson.GetProperty("sunrise")[0].GetInt64());
        var sunset = DateTimeOffset.FromUnixTimeSeconds(dailyJson.GetProperty("sunset")[0].GetInt64());
        return new WeatherState(current, hourly, daily, sunrise, sunset, WeatherHeadline.Build(current, hourly, daily, zone));
    }
}

/// <summary>A fixed, believable forecast for when there is no network or the provider is switched off.</summary>
internal static class SimulatedWeather
{
    public static WeatherState Create(DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var midnight = new DateTimeOffset(local.Date, local.Offset);
        var thisHour = midnight.AddHours(local.Hour);

        var current = new WeatherNow(41, WmoCodes.Describe(2), 2);
        var hourly = Enumerable.Range(0, 12)
            .Select(i =>
            {
                var at = thisHour.AddHours(i);
                var wet = at.Hour is >= 16 and < 20;
                var temp = 44 - (4 * Math.Cos((at.Hour - 3) * Math.PI / 12));
                return new HourlyForecast(at.ToUniversalTime(), Math.Round(temp), wet ? 70 : 10, wet ? 61 : 2);
            })
            .ToList();
        var daily = Enumerable.Range(0, 7)
            .Select(i => new DailyForecast(DateOnly.FromDateTime(local.Date.AddDays(i)), 48 + (i % 3 * 2), 36 + (i % 2 * 2), WmoCodes.Describe(i == 0 ? 61 : 1), i == 0 ? 61 : 1))
            .ToList();
        return new WeatherState(
            current,
            hourly,
            daily,
            midnight.AddHours(7.1).ToUniversalTime(),
            midnight.AddHours(16.9).ToUniversalTime(),
            WeatherHeadline.Build(current, hourly, daily, zone));
    }
}

/// <summary>Keeps the weather slice current from Open-Meteo, which needs no account or key.</summary>
public sealed partial class OpenMeteoWeather(
    StateStore store,
    IntegrationRegistry integrations,
    HomeClock clock,
    TimeProvider time,
    IHttpClientFactory httpClients,
    IOptions<WeatherOptions> options,
    IOptions<HomeOptions> home,
    ILogger<OpenMeteoWeather> logger) : BackgroundService
{
    public const string HttpClientName = "open-meteo";

    private static readonly TimeSpan MinimumRefresh = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(15);

    /// <summary>The configured refresh interval, but at least a minute.</summary>
    internal static TimeSpan Interval(TimeSpan configured) => configured < MinimumRefresh ? MinimumRefresh : configured;

    /// <summary>
    /// How long to wait after <paramref name="failures"/> failed fetches in a row: 15 seconds, then 30,
    /// a minute and so on, never longer than the usual interval. At boot the network is often not up
    /// yet, and the stand-in forecast should not stay on the wall for a whole interval because of it.
    /// </summary>
    internal static TimeSpan RetryDelay(int failures, TimeSpan every)
    {
        var delay = FirstRetry * Math.Pow(2, Math.Clamp(failures - 1, 0, 10));
        return delay < every ? delay : every;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Something to show straight away; replaced by the first successful fetch.
        store.Update(state => state with { Weather = SimulatedWeather.Create(clock.UtcNow, clock.Zone) });

        if (!string.Equals(options.Value.Provider, "openMeteo", StringComparison.OrdinalIgnoreCase))
        {
            integrations.Report(Integrations.Weather, IntegrationStatus.Simulated, "Weather provider switched off");
            return;
        }

        integrations.Report(Integrations.Weather, IntegrationStatus.Offline, "Waiting for first forecast");
        var every = Interval(options.Value.RefreshEvery);
        if (every != options.Value.RefreshEvery)
        {
            LogRefreshTooOften(logger, options.Value.RefreshEvery, every);
        }

        var hasForecast = false;
        var failures = 0;
        while (true)
        {
            try
            {
                using var client = httpClients.CreateClient(HttpClientName);
                using var response = await client.GetAsync(OpenMeteoMapper.RequestUri(home.Value.Latitude, home.Value.Longitude), stoppingToken);
                response.EnsureSuccessStatusCode();
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(stoppingToken));
                var weather = OpenMeteoMapper.Map(json.RootElement, clock.UtcNow, clock.Zone);
                store.Update(state => state with { Weather = weather });
                integrations.Report(Integrations.Weather, IntegrationStatus.Ok);
                hasForecast = true;
                failures = 0;
            }
            catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
            {
                LogFetchFailed(logger, ex);
                failures++;
                // A stale real forecast is still useful; with none at all the card shows sample data.
                integrations.Report(Integrations.Weather, hasForecast ? IntegrationStatus.Degraded : IntegrationStatus.Offline, "Forecast service unreachable");
            }

            await Task.Delay(failures == 0 ? every : RetryDelay(failures, every), time, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not refresh the weather forecast")]
    private static partial void LogFetchFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Weather refresh interval {Configured} is too short; refreshing every {Used}")]
    private static partial void LogRefreshTooOften(ILogger logger, TimeSpan configured, TimeSpan used);
}
