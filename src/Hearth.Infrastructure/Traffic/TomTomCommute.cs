using System.Globalization;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Traffic;

public sealed class TomTomPlace
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public double Latitude { get; set; }

    public double Longitude { get; set; }
}

public sealed class TomTomOptions
{
    public const string Section = "TomTom";

    public string? ApiKey { get; set; }

    /// <summary>Where trips start. Only the coordinates are sent to TomTom.</summary>
    public TomTomPlace Origin { get; set; } = new();

    public IList<TomTomPlace> Destinations { get; } = [];

    public TimeSpan RefreshEvery { get; set; } = TimeSpan.FromMinutes(5);

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey) && Destinations.Count > 0 && (Origin.Latitude != 0 || Origin.Longitude != 0);
}

internal static class TomTomMapper
{
    public static Uri RequestUri(TomTomPlace from, TomTomPlace to, string apiKey) => new(string.Create(
        CultureInfo.InvariantCulture,
        $"https://api.tomtom.com/routing/1/calculateRoute/{from.Latitude:0.#####},{from.Longitude:0.#####}:{to.Latitude:0.#####},{to.Longitude:0.#####}/json" +
        $"?traffic=true&computeTravelTimeFor=all&routeType=fastest&key={Uri.EscapeDataString(apiKey)}"));

    /// <summary>Reads the first route's summary from a Calculate Route response.</summary>
    public static CommuteRoute ToRoute(TomTomPlace destination, JsonElement root)
    {
        var summary = root.GetProperty("routes")[0].GetProperty("summary");
        var minutes = Minutes(summary.GetProperty("travelTimeInSeconds").GetInt32());
        // "Typical" is the historic time for this hour and weekday; fall back to free-flow when absent.
        var typical = summary.TryGetProperty("historicTrafficTravelTimeInSeconds", out var historic)
            ? Minutes(historic.GetInt32())
            : summary.TryGetProperty("noTrafficTravelTimeInSeconds", out var freeFlow) ? Minutes(freeFlow.GetInt32()) : minutes;
        var delay = Math.Max(0, minutes - typical);
        var note = delay switch
        {
            0 => "Usual traffic",
            < 5 => "A little slower than usual",
            _ => "Slower than usual",
        };
        return new CommuteRoute(destination.Id, destination.Name, minutes, typical, delay, note);
    }

    private static int Minutes(int seconds) => (int)Math.Round(seconds / 60.0);
}

/// <summary>
/// Live drive times from TomTom's Routing API, refreshed only inside the commute window so the
/// free daily allowance is never approached.
///
/// Checked with a real key on 2026-12-01: live, typical and free-flow times for both routes.
/// </summary>
public sealed partial class TomTomCommute(
    StateStore store,
    IntegrationRegistry integrations,
    HomeClock clock,
    TimeProvider time,
    IHttpClientFactory httpClients,
    IOptions<TomTomOptions> options,
    IOptions<CommuteOptions> commute,
    ILogger<TomTomCommute> logger) : BackgroundService
{
    public const string HttpClientName = "tomtom";
    private const string Id = "traffic";
    private const string Name = "Traffic";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        integrations.Report(Id, Name, IntegrationStatus.Ok, "Idle outside commute hours");
        var lastFetch = DateTimeOffset.MinValue;

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        do
        {
            if (!CommuteSchedule.IsActive(commute.Value, clock.LocalNow))
            {
                store.Update(state => state.Commute.Active ? state with { Commute = new CommuteState(false, [], null, clock.UtcNow) } : state);
                continue;
            }

            if (clock.UtcNow - lastFetch < options.Value.RefreshEvery)
            {
                continue;
            }

            lastFetch = clock.UtcNow;
            try
            {
                var routes = new List<CommuteRoute>();
                using var client = httpClients.CreateClient(HttpClientName);
                foreach (var destination in options.Value.Destinations)
                {
                    using var response = await client.GetAsync(TomTomMapper.RequestUri(options.Value.Origin, destination, options.Value.ApiKey!), stoppingToken);
                    response.EnsureSuccessStatusCode();
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(stoppingToken));
                    routes.Add(TomTomMapper.ToRoute(destination, json.RootElement));
                }

                store.Update(state => state with { Commute = new CommuteState(true, routes, null, clock.UtcNow) });
                integrations.Report(Id, Name, IntegrationStatus.Ok);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
                || (ex is OperationCanceledException && !stoppingToken.IsCancellationRequested))
            {
                // The request URI carries the API key, so log the failure type only.
                LogFetchFailed(logger, ex.GetType().Name);
                integrations.Report(Id, Name, IntegrationStatus.Degraded, "Traffic service unreachable");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not refresh commute times ({Failure})")]
    private static partial void LogFetchFailed(ILogger logger, string failure);
}
