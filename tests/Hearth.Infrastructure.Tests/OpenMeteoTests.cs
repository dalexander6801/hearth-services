using System.Globalization;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Weather;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

public class OpenMeteoDailyTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // Clocks go forward at 02:00 on Sunday 2027-03-14: midnights up to the 14th are UTC-5, later ones UTC-4.
    private static DateTimeOffset LocalMidnight(int day) => new(2027, 3, day, 0, 0, 0, TimeSpan.FromHours(day >= 15 ? -4 : -5));

    private static readonly DateTimeOffset Now = LocalMidnight(10).AddHours(12);

    private static JsonElement Response(
        Func<int, string>? hourlyCode = null,
        Func<int, string>? dailyMax = null,
        Func<int, string>? dailyMin = null,
        Func<int, string>? dailyCode = null)
    {
        var hours = Enumerable.Range(0, 24).ToList();
        var days = Enumerable.Range(10, 7).ToList();
        string Join<T>(IEnumerable<T> items, Func<T, string> value) => string.Join(",", items.Select(value));
        var json = $$"""
            {
              "utc_offset_seconds": -18000,
              "current": { "time": {{Now.ToUnixTimeSeconds()}}, "temperature_2m": 47.3, "weather_code": 2 },
              "hourly": {
                "time": [{{Join(hours, h => LocalMidnight(10).AddHours(h).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))}}],
                "temperature_2m": [{{Join(hours, h => (40 + h).ToString(CultureInfo.InvariantCulture))}}],
                "precipitation_probability": [{{Join(hours, _ => "5")}}],
                "weather_code": [{{Join(hours, hourlyCode ?? (_ => "2"))}}]
              },
              "daily": {
                "time": [{{Join(days, d => LocalMidnight(d).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))}}],
                "weather_code": [{{Join(days, dailyCode ?? (_ => "1"))}}],
                "temperature_2m_max": [{{Join(days, dailyMax ?? (d => (50 + d).ToString(CultureInfo.InvariantCulture)))}}],
                "temperature_2m_min": [{{Join(days, dailyMin ?? (_ => "35"))}}],
                "sunrise": [{{Join(days, d => LocalMidnight(d).AddHours(7).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))}}],
                "sunset": [{{Join(days, d => LocalMidnight(d).AddHours(19).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))}}]
              }
            }
            """;
        return JsonDocument.Parse(json).RootElement;
    }

    [Fact]
    public void Days_after_the_spring_clock_change_keep_their_own_dates()
    {
        var weather = OpenMeteoMapper.Map(Response(), Now, Zone);

        weather.Daily.Select(d => d.Date).ShouldBe([.. Enumerable.Range(10, 7).Select(d => new DateOnly(2027, 3, d))]);
        weather.Daily.Select(d => d.HighF).ShouldBe([60, 61, 62, 63, 64, 65, 66]);
    }

    [Fact]
    public void An_hour_without_a_weather_code_is_skipped()
    {
        // Hour 14 (2 pm) has no code; the rest of the forecast is kept.
        var weather = OpenMeteoMapper.Map(Response(hourlyCode: h => h == 14 ? "null" : "2"), Now, Zone);

        weather.Hourly.Count.ShouldBe(11);
        weather.Hourly.ShouldNotContain(h => h.Time == LocalMidnight(10).AddHours(14));
        weather.Daily.Count.ShouldBe(7);
    }

    [Theory]
    [InlineData("max")]
    [InlineData("min")]
    [InlineData("code")]
    public void A_day_with_a_missing_value_is_skipped(string missing)
    {
        string NullOn12(int day, string value) => day == 12 ? "null" : value;
        var response = missing switch
        {
            "max" => Response(dailyMax: d => NullOn12(d, "55")),
            "min" => Response(dailyMin: d => NullOn12(d, "35")),
            _ => Response(dailyCode: d => NullOn12(d, "1")),
        };

        var weather = OpenMeteoMapper.Map(response, Now, Zone);

        weather.Daily.Select(d => d.Date.Day).ShouldBe([10, 11, 13, 14, 15, 16]);
        weather.Hourly.Count.ShouldBe(12);
    }
}

public class OpenMeteoLoopTests
{
    [Fact]
    public async Task An_unexpected_failure_is_reported_and_the_loop_carries_on()
    {
        var (store, service) = Create(new WeatherOptions(), _ => throw new NotSupportedException("boom"));
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => Weather(store)?.Detail == "Forecast service unreachable" || service.ExecuteTask!.IsCompleted, ct);

        service.ExecuteTask!.IsCompleted.ShouldBeFalse();
        Weather(store)!.Status.ShouldBe(IntegrationStatus.Offline);
        await service.StopAsync(ct);
    }

    [Fact]
    public async Task A_refresh_interval_of_zero_does_not_stop_the_service()
    {
        var (store, service) = Create(new WeatherOptions { RefreshEvery = TimeSpan.Zero }, _ => throw new HttpRequestException());
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => Weather(store)?.Detail == "Forecast service unreachable" || service.ExecuteTask!.IsCompleted, ct);

        service.ExecuteTask!.IsCompleted.ShouldBeFalse();
        await service.StopAsync(ct);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(10, 10)]
    public void The_refresh_interval_is_at_least_a_minute(int configuredMinutes, int expectedMinutes)
    {
        OpenMeteoWeather.Interval(TimeSpan.FromMinutes(configuredMinutes)).ShouldBe(TimeSpan.FromMinutes(expectedMinutes));
    }

    [Theory]
    [InlineData(1, 15)]
    [InlineData(2, 30)]
    [InlineData(3, 60)]
    [InlineData(6, 480)]
    [InlineData(7, 600)]
    [InlineData(1000, 600)]
    public void A_failed_fetch_is_retried_soon_then_less_often(int failures, int expectedSeconds)
    {
        OpenMeteoWeather.RetryDelay(failures, TimeSpan.FromMinutes(10)).ShouldBe(TimeSpan.FromSeconds(expectedSeconds));
    }

    private static Integration? Weather(StateStore store) =>
        store.Current.System.Integrations.SingleOrDefault(i => i.Id == Integrations.Weather.Id);

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, ct);
        }
    }

    private static (StateStore Store, OpenMeteoWeather Service) Create(WeatherOptions options, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var store = new StateStore();
        var home = Options.Create(new HomeOptions());
        var service = new OpenMeteoWeather(
            store,
            new IntegrationRegistry(store),
            new HomeClock(TimeProvider.System, home),
            TimeProvider.System,
            new Clients(new Handler(respond)),
            Options.Create(options),
            home,
            NullLogger<OpenMeteoWeather>.Instance);
        return (store, service);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
