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
        return new CommuteRoute(destination.Id, destination.Name, minutes, typical, delay, note, Path(root));
    }

    /// <summary>
    /// The first route's outline from its legs' points, simplified to within about 15 m so it stays a few
    /// dozen points; empty when the response carries no points.
    /// </summary>
    public static IReadOnlyList<LatLon> Path(JsonElement root)
    {
        var points = new List<LatLon>();
        if (root.GetProperty("routes")[0].TryGetProperty("legs", out var legs) && legs.ValueKind == JsonValueKind.Array)
        {
            foreach (var leg in legs.EnumerateArray())
            {
                if (leg.TryGetProperty("points", out var legPoints) && legPoints.ValueKind == JsonValueKind.Array)
                {
                    points.AddRange(legPoints.EnumerateArray().Select(p => new LatLon(p.GetProperty("latitude").GetDouble(), p.GetProperty("longitude").GetDouble())));
                }
            }
        }

        return [.. Simplify(points, 0.00015).Select(p => new LatLon(Math.Round(p.Lat, 5), Math.Round(p.Lon, 5)))];
    }

    /// <summary>Ramer-Douglas-Peucker: drops points that lie within <paramref name="tolerance"/> degrees of the line through their neighbours.</summary>
    public static List<LatLon> Simplify(IReadOnlyList<LatLon> points, double tolerance)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count < 3)
        {
            return [.. points];
        }

        var keep = new bool[points.Count];
        keep[0] = keep[^1] = true;
        var spans = new Stack<(int From, int To)>();
        spans.Push((0, points.Count - 1));
        while (spans.Count > 0)
        {
            var (from, to) = spans.Pop();
            var farthest = -1;
            var distance = tolerance;
            for (var i = from + 1; i < to; i++)
            {
                var d = DistanceToLine(points[i], points[from], points[to]);
                if (d > distance)
                {
                    distance = d;
                    farthest = i;
                }
            }

            if (farthest >= 0)
            {
                keep[farthest] = true;
                spans.Push((from, farthest));
                spans.Push((farthest, to));
            }
        }

        return [.. points.Where((_, i) => keep[i])];
    }

    /// <summary>
    /// A raster tile from TomTom's Map Display (base, night style) or Traffic Flow (traffic, relative speeds
    /// for dark maps) API at 512 px, or null when the tile address is out of range.
    /// </summary>
    public static Uri? TileUri(MapLayer layer, int z, int x, int y, string apiKey)
    {
        var size = 1 << Math.Clamp(z, 0, 30);
        if (z is < 0 or > 22 || x < 0 || y < 0 || x >= size || y >= size)
        {
            return null;
        }

        var path = layer == MapLayer.Base
            ? $"map/1/tile/basic/night/{z}/{x}/{y}.png"
            : $"traffic/map/4/tile/flow/relative0-dark/{z}/{x}/{y}.png";
        return new Uri($"https://api.tomtom.com/{path}?tileSize=512&key={Uri.EscapeDataString(apiKey)}");
    }

    private static double DistanceToLine(LatLon p, LatLon a, LatLon b)
    {
        var dx = b.Lon - a.Lon;
        var dy = b.Lat - a.Lat;
        var length = (dx * dx) + (dy * dy);
        if (length == 0)
        {
            return Math.Sqrt(Math.Pow(p.Lon - a.Lon, 2) + Math.Pow(p.Lat - a.Lat, 2));
        }

        var t = Math.Clamp((((p.Lon - a.Lon) * dx) + ((p.Lat - a.Lat) * dy)) / length, 0, 1);
        return Math.Sqrt(Math.Pow(p.Lon - (a.Lon + (t * dx)), 2) + Math.Pow(p.Lat - (a.Lat + (t * dy)), 2));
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
