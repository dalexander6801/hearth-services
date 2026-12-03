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

    /// <summary>A coordinate of exactly zero is taken as not set: none of the places this panel routes between lie on the equator or the prime meridian.</summary>
    internal bool IsPlaced => Latitude != 0 && Longitude != 0;
}

public sealed class TomTomOptions
{
    public const string Section = "TomTom";

    public string? ApiKey { get; set; }

    /// <summary>Where trips start. Only the coordinates are sent to TomTom.</summary>
    public TomTomPlace Origin { get; set; } = new();

    public IList<TomTomPlace> Destinations { get; } = [];

    /// <summary>How often routes refresh inside the commute window.</summary>
    public TimeSpan RefreshEvery { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often routes refresh outside the commute window, so the Traffic screen is current at any
    /// hour. With two destinations that is under 250 requests a day, a tenth of TomTom's free allowance.
    /// </summary>
    public TimeSpan IdleRefreshEvery { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// A key and coordinates for the origin and every destination. appsettings.json names the
    /// destinations, so their coordinates are what tells a real setup from the defaults.
    /// </summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey) && Origin.IsPlaced && Destinations.Count > 0 && Destinations.All(d => d.IsPlaced);
}

internal static class TomTomMapper
{
    public static Uri RequestUri(TomTomPlace from, TomTomPlace to, string apiKey) => new(string.Create(
        CultureInfo.InvariantCulture,
        $"https://api.tomtom.com/routing/1/calculateRoute/{from.Latitude:0.#####},{from.Longitude:0.#####}:{to.Latitude:0.#####},{to.Longitude:0.#####}/json" +
        $"?traffic=true&computeTravelTimeFor=all&routeType=fastest&key={Uri.EscapeDataString(apiKey)}"));

    /// <summary>Reads the first route's summary from a Calculate Route response, or null when it has no route.</summary>
    public static CommuteRoute? ToRoute(TomTomPlace destination, JsonElement root)
    {
        if (FirstRoute(root) is not { } route)
        {
            return null;
        }

        var summary = route.GetProperty("summary");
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
        if (FirstRoute(root) is { } route && route.TryGetProperty("legs", out var legs) && legs.ValueKind == JsonValueKind.Array)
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
    /// The deepest zoom the panel asks for: the maxzoom of the maps in hearth-ui's
    /// src/screens/TrafficMap.tsx. Deeper tiles would only spend the TomTom allowance.
    /// </summary>
    public const int MaxZoom = 18;

    /// <summary>
    /// A raster tile from TomTom's Map Display (base, night style) or Traffic Flow (traffic, relative speeds
    /// for dark maps) API at 512 px, or null when the tile address is out of range.
    /// </summary>
    public static Uri? TileUri(MapLayer layer, int z, int x, int y, string apiKey)
    {
        var size = 1 << Math.Clamp(z, 0, MaxZoom);
        if (z is < 0 or > MaxZoom || x < 0 || y < 0 || x >= size || y >= size)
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

    private static JsonElement? FirstRoute(JsonElement root) =>
        root.TryGetProperty("routes", out var routes) && routes.ValueKind == JsonValueKind.Array && routes.GetArrayLength() > 0
            ? routes[0]
            : null;

    private static int Minutes(int seconds) => (int)Math.Round(seconds / 60.0);
}

/// <summary>
/// Live drive times from TomTom's Routing API, all day: every few minutes inside the commute window
/// (when the Home screen shows them), less often outside it (for the Traffic screen), so the free
/// daily allowance is never approached.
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

    /// <summary>How often the loop wakes to check the window, and so the shortest refresh interval.</summary>
    internal static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Whether a refresh is due at this tick. Ticks drift by a few milliseconds either way, so the
    /// interval is measured to the nearest tick; comparing exactly would skip a tick about half the time.
    /// </summary>
    internal static bool IsDue(DateTimeOffset now, DateTimeOffset lastFetch, TimeSpan every) =>
        now - lastFetch >= every - (Tick / 2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        integrations.Report(Integrations.Traffic, IntegrationStatus.Ok, Starting);
        var busy = AtLeastATick(options.Value.RefreshEvery);
        var idle = AtLeastATick(options.Value.IdleRefreshEvery);

        var lastFetch = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(Tick, time);
        do
        {
            var active = CommuteSchedule.IsActive(commute.Value, clock.LocalNow);
            // The window opening or closing shows or hides the Home card at once; the routes stay.
            store.Update(state => state.Commute.Active != active ? state with { Commute = state.Commute with { Active = active } } : state);
            if (!IsDue(clock.UtcNow, lastFetch, active ? busy : idle))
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
                    if (TomTomMapper.ToRoute(destination, json.RootElement) is { } route)
                    {
                        routes.Add(route);
                    }
                    else
                    {
                        LogNoRoute(logger, destination.Id);
                    }
                }

                store.Update(state => state with { Commute = new CommuteState(active, routes, null, clock.UtcNow) });
                if (routes.Count == options.Value.Destinations.Count)
                {
                    integrations.Report(Integrations.Traffic, IntegrationStatus.Ok);
                }
                else
                {
                    integrations.Report(Integrations.Traffic, IntegrationStatus.Degraded, "No route to some destinations");
                }
            }
            catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
            {
                // The request URI carries the API key, so log the failure type only.
                LogFetchFailed(logger, ex.GetType().Name);
                integrations.Report(Integrations.Traffic, IntegrationStatus.Degraded, "Traffic service unreachable");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>The health detail until the first refresh is over.</summary>
    internal const string Starting = "Fetching drive times";

    private TimeSpan AtLeastATick(TimeSpan every)
    {
        if (every >= Tick)
        {
            return every;
        }

        LogRefreshTooOften(logger, every, Tick);
        return Tick;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not refresh commute times ({Failure})")]
    private static partial void LogFetchFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "TomTom found no route to destination {DestinationId}")]
    private static partial void LogNoRoute(ILogger logger, string destinationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "TomTom refresh interval {Configured} is too short; refreshing every {Used}")]
    private static partial void LogRefreshTooOften(ILogger logger, TimeSpan configured, TimeSpan used);
}
