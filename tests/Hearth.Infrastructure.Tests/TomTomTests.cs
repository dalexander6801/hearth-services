using System.Net;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Traffic;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

public class TomTomOptionsTests
{
    private static TomTomOptions Configure(string? key, params TomTomPlace[] destinations)
    {
        var options = new TomTomOptions { ApiKey = key, Origin = new TomTomPlace { Latitude = 37.5, Longitude = -77.4 } };
        foreach (var destination in destinations)
        {
            options.Destinations.Add(destination);
        }

        return options;
    }

    private static TomTomPlace Placed(string id) => new() { Id = id, Latitude = 37.6, Longitude = -77.5 };

    [Fact]
    public void A_key_an_origin_and_placed_destinations_are_enough()
    {
        Configure("test-key", Placed("a"), Placed("b")).IsConfigured.ShouldBeTrue();
    }

    [Fact]
    public void Destinations_with_only_ids_and_names_are_not_enough()
    {
        // appsettings.json names the destinations; their coordinates come from the environment.
        Configure("test-key", new TomTomPlace { Id = "downtown", Name = "Downtown" }, new TomTomPlace { Id = "boulders", Name = "Boulders" })
            .IsConfigured.ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(37.6, 0)]
    [InlineData(0, -77.5)]
    public void Every_destination_needs_both_coordinates(double latitude, double longitude)
    {
        Configure("test-key", Placed("a"), new TomTomPlace { Id = "b", Latitude = latitude, Longitude = longitude })
            .IsConfigured.ShouldBeFalse();
    }

    [Fact]
    public void No_destinations_or_no_key_is_not_enough()
    {
        Configure("test-key").IsConfigured.ShouldBeFalse();
        Configure(" ", Placed("a")).IsConfigured.ShouldBeFalse();
    }
}

public class TomTomRouteTests
{
    private static readonly TomTomPlace Downtown = new() { Id = "downtown", Name = "Downtown", Latitude = 37.5, Longitude = -77.4 };

    [Fact]
    public void A_response_without_routes_gives_no_route()
    {
        var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TomTom", "route-none.json"))).RootElement;

        TomTomMapper.ToRoute(Downtown, json).ShouldBeNull();
        TomTomMapper.Path(json).ShouldBeEmpty();
    }

    [Fact]
    public void A_response_missing_the_routes_array_gives_no_route()
    {
        var json = JsonDocument.Parse("""{ "formatVersion": "0.0.12" }""").RootElement;

        TomTomMapper.ToRoute(Downtown, json).ShouldBeNull();
    }

    [Fact]
    public void Tiles_beyond_the_panels_deepest_zoom_are_refused()
    {
        TomTomMapper.TileUri(MapLayer.Base, 18, 0, 0, "k").ShouldNotBeNull();
        TomTomMapper.TileUri(MapLayer.Base, 19, 0, 0, "k").ShouldBeNull();
    }
}

public class TomTomRefreshTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 11, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Refreshes_every_fifth_tick_although_the_ticks_jitter()
    {
        // Minute ticks that each land a few milliseconds early or late.
        var fetchedAt = new List<int>();
        var lastFetch = DateTimeOffset.MinValue;
        for (var tick = 0; tick <= 30; tick++)
        {
            var now = Start.AddMinutes(tick).AddMilliseconds(tick % 2 == 0 ? 7 : 2);
            if (TomTomCommute.IsDue(now, lastFetch, TimeSpan.FromMinutes(5)))
            {
                fetchedAt.Add(tick);
                lastFetch = now;
            }
        }

        fetchedAt.ShouldBe([0, 5, 10, 15, 20, 25, 30]);
    }

    [Fact]
    public void A_refresh_is_not_due_a_tick_early()
    {
        TomTomCommute.IsDue(Start.AddMinutes(4), Start, TimeSpan.FromMinutes(5)).ShouldBeFalse();
        TomTomCommute.IsDue(Start.AddMinutes(1), Start, TimeSpan.FromMinutes(1)).ShouldBeTrue();
    }
}

public class TomTomCommuteLoopTests
{
    [Fact]
    public async Task Outside_the_commute_window_routes_still_refresh_for_the_traffic_screen()
    {
        // A window that never opens: Start equal to End.
        var closed = new CommuteOptions { Start = new TimeOnly(7, 0), End = new TimeOnly(7, 0), WeekdaysOnly = false };
        var (store, service, handler) = Create(_ => Json(OneRoute), closed);
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => Fetched(store), ct);

        handler.Calls.ShouldBe(1);
        store.Current.Commute.Active.ShouldBeFalse();
        store.Current.Commute.Routes.Single().Minutes.ShouldBe(20);
        await service.StopAsync(ct);
    }

    private const string OneRoute = """
        { "routes": [ { "summary": { "travelTimeInSeconds": 1200, "historicTrafficTravelTimeInSeconds": 1200 } } ] }
        """;

    [Fact]
    public async Task A_response_without_routes_does_not_stop_the_service()
    {
        var (store, service, handler) = Create(_ => Json("""{ "routes": [] }"""));
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => Fetched(store) || service.ExecuteTask!.IsCompleted, ct);

        service.ExecuteTask!.IsCompleted.ShouldBeFalse();
        handler.Calls.ShouldBe(1);
        store.Current.Commute.Routes.ShouldBeEmpty();
        await service.StopAsync(ct);
    }

    [Fact]
    public async Task An_unexpected_failure_is_reported_and_the_loop_carries_on()
    {
        var (store, service, _) = Create(_ => throw new NotSupportedException("boom"));
        var ct = TestContext.Current.CancellationToken;

        await service.StartAsync(ct);
        await Until(() => Fetched(store) || service.ExecuteTask!.IsCompleted, ct);

        service.ExecuteTask!.IsCompleted.ShouldBeFalse();
        Traffic(store)!.Status.ShouldBe(IntegrationStatus.Degraded);
        await service.StopAsync(ct);
    }

    private static Integration? Traffic(StateStore store) =>
        store.Current.System.Integrations.SingleOrDefault(i => i.Id == Integrations.Traffic.Id);

    // The loop starts by reporting that it is fetching; anything else means the first fetch is over.
    private static bool Fetched(StateStore store) => Traffic(store) is { Detail: not TomTomCommute.Starting };

    private static async Task Until(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, ct);
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static (StateStore Store, TomTomCommute Service, Handler Handler) Create(Func<HttpRequestMessage, HttpResponseMessage> respond, CommuteOptions? commute = null)
    {
        var store = new StateStore();
        var options = new TomTomOptions { ApiKey = "test-key", Origin = new TomTomPlace { Latitude = 37.5, Longitude = -77.4 } };
        options.Destinations.Add(new TomTomPlace { Id = "downtown", Name = "Downtown", Latitude = 37.55, Longitude = -77.45 });
        var handler = new Handler(respond);
        var service = new TomTomCommute(
            store,
            new IntegrationRegistry(store),
            new HomeClock(TimeProvider.System, Options.Create(new HomeOptions())),
            TimeProvider.System,
            new Clients(handler),
            Options.Create(options),
            Options.Create(commute ?? new CommuteOptions { AlwaysActive = true }),
            NullLogger<TomTomCommute>.Instance);
        return (store, service, handler);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}

public sealed class TomTomTilesTests : IDisposable
{
    private readonly GatedHandler _handler = new();
    private readonly TomTomTiles _tiles;

    public TomTomTilesTests() =>
        _tiles = new TomTomTiles(new Clients(_handler), Options.Create(new TomTomOptions { ApiKey = "test-key" }), NullLogger<TomTomTiles>.Instance);

    [Fact]
    public async Task Tiles_deeper_than_the_panel_zooms_are_not_fetched()
    {
        _handler.Release();

        (await _tiles.GetAsync(MapLayer.Base, 19, 0, 0, TestContext.Current.CancellationToken)).ShouldBeNull();
        _handler.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Concurrent_requests_for_one_tile_share_one_upstream_fetch()
    {
        var ct = TestContext.Current.CancellationToken;

        var first = _tiles.GetAsync(MapLayer.Traffic, 12, 1166, 1586, ct);
        var second = _tiles.GetAsync(MapLayer.Traffic, 12, 1166, 1586, ct);
        _handler.Release();
        var tiles = await Task.WhenAll(first, second);

        _handler.Calls.ShouldBe(1);
        tiles.ShouldAllBe(t => t != null && t.Png.SequenceEqual(GatedHandler.Png));
        (await _tiles.GetAsync(MapLayer.Traffic, 12, 1166, 1586, ct)).ShouldNotBeNull();
        _handler.Calls.ShouldBe(1, "the tile is cached now");
    }

    [Fact]
    public async Task A_failed_fetch_is_not_remembered()
    {
        var ct = TestContext.Current.CancellationToken;
        _handler.Status = HttpStatusCode.TooManyRequests;
        _handler.Release();

        (await _tiles.GetAsync(MapLayer.Base, 3, 1, 1, ct)).ShouldBeNull();
        _handler.Status = HttpStatusCode.OK;
        (await _tiles.GetAsync(MapLayer.Base, 3, 1, 1, ct)).ShouldNotBeNull();
        _handler.Calls.ShouldBe(2);
    }

    public void Dispose() => _tiles.Dispose();

    private sealed class GatedHandler : HttpMessageHandler
    {
        public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47];

        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls;

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public void Release() => _gate.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await _gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(Status) { Content = new ByteArrayContent(Png) };
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
