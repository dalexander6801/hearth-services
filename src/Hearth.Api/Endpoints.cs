using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Traffic;
using Microsoft.Extensions.Options;

namespace Hearth.Api;

public sealed record OnRequest(bool On);

public sealed record VolumeRequest(int Volume);

public sealed record DeviceRequest(string DeviceId);

public sealed record TargetRequest(double TargetF);

/// <param name="Label">Optional; a timer without one is called "Timer".</param>
public sealed record TimerRequest(int DurationSec, string? Label = null);

public static class Endpoints
{
    /// <summary>
    /// Commands answer 204 and nothing else: the outcome reaches every panel as a state push, so
    /// there is one path for "what changed" whether the change came from this panel, another one,
    /// or a wall switch.
    /// </summary>
    public static void MapHearthApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/state", (StateStore store) => store.Current);

        api.MapPost("/lights/rooms/{id}", async (string id, RoomCommand command, ILightingProvider lighting, CancellationToken ct) =>
            !IsColorOrNull(command.Color) ? NotAColor() : Found(await lighting.SetRoomAsync(id, command, ct)));

        api.MapPost("/lights/{id}", async (string id, LightCommand command, ILightingProvider lighting, CancellationToken ct) =>
            !IsColorOrNull(command.Color) ? NotAColor() : Found(await lighting.SetLightAsync(id, command, ct)));

        api.MapPost("/lights/all", async (OnRequest request, ILightingProvider lighting, CancellationToken ct) =>
        {
            await lighting.SetAllAsync(request.On, ct);
            return Results.NoContent();
        });

        api.MapPost("/plugs/{id}", async (string id, OnRequest request, IPlugProvider plugs, CancellationToken ct) =>
            Found(await plugs.SetAsync(id, request.On, ct)));

        api.MapPost("/media/volume", async (VolumeRequest request, IMediaProvider media, CancellationToken ct) =>
        {
            await media.SetVolumeAsync(request.Volume, ct);
            return Results.NoContent();
        });

        api.MapPost("/media/device", async (DeviceRequest request, IMediaProvider media, CancellationToken ct) =>
            Found(await media.TransferAsync(request.DeviceId, ct)));

        // Taken as text because route binding matches enum names case-sensitively, and the wire form is lower case.
        api.MapPost("/media/{action:alpha}", async (string action, IMediaProvider media, CancellationToken ct) =>
        {
            if (!Enum.TryParse<MediaAction>(action, ignoreCase: true, out var parsed))
            {
                return Results.NotFound();
            }

            await media.ControlAsync(parsed, ct);
            return Results.NoContent();
        });

        api.MapPost("/bluetooth/scan", async (OnRequest request, IBluetoothProvider bluetooth, CancellationToken ct) =>
        {
            await bluetooth.ScanAsync(request.On, ct);
            return Results.NoContent();
        });

        // Pairing and connecting carry on in the background; the device shows as busy until they finish.
        api.MapPost("/bluetooth/devices/{id}/connect", async (string id, IBluetoothProvider bluetooth, CancellationToken ct) =>
            Found(await bluetooth.ConnectAsync(id, ct)));

        api.MapPost("/bluetooth/devices/{id}/disconnect", async (string id, IBluetoothProvider bluetooth, CancellationToken ct) =>
            Found(await bluetooth.DisconnectAsync(id, ct)));

        api.MapDelete("/bluetooth/devices/{id}", async (string id, IBluetoothProvider bluetooth, CancellationToken ct) =>
            Found(await bluetooth.ForgetAsync(id, ct)));

        api.MapPost("/climate", async (TargetRequest request, IClimateProvider climate, CancellationToken ct) =>
        {
            await climate.SetTargetAsync(request.TargetF, ct);
            return Results.NoContent();
        });

        api.MapPost("/timers", (TimerRequest request, TimerService timers) =>
            timers.Add(request.Label, request.DurationSec) is null
                ? Results.Problem("The duration is out of range, or there are too many timers.", statusCode: StatusCodes.Status400BadRequest)
                : Results.NoContent());

        api.MapDelete("/timers/{id}", (string id, TimerService timers) => Found(timers.Remove(id)));

        // Not the request's token: closing the panel halfway through "Goodnight" should not leave half the house on.
        api.MapPost("/routines/{id}/run", async (string id, RoutineEngine routines, IHostApplicationLifetime lifetime) =>
            Found(await routines.RunAsync(id, lifetime.ApplicationStopping)));

        // The Traffic screen's map. Tiles come through here so the TomTom key stays on the server.
        api.MapGet("/map", (TomTomTiles tiles, IOptions<HomeOptions> home) =>
            new MapInfo(tiles.IsAvailable, new LatLon(home.Value.Latitude, home.Value.Longitude)));

        api.MapGet("/map/tiles/{layer}/{z:int}/{x:int}/{y:int}.png", async (string layer, int z, int x, int y, TomTomTiles tiles, HttpContext context, CancellationToken ct) =>
        {
            if (!Enum.TryParse<MapLayer>(layer, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                return Results.NotFound();
            }

            if (await tiles.GetAsync(parsed, z, x, y, ct) is not { } tile)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = $"public, max-age={(int)tile.MaxAge.TotalSeconds}";
            return Results.File(tile.Png, "image/png");
        }).RequireRateLimiting(TileRationing.Policy);

        // The door card's picture (DoorState.SnapshotUrl). It comes through here so Home Assistant's token stays on the server.
        app.MapGet(DoorSnapshot.Path, async (IDoorCamera camera, HttpContext context, CancellationToken ct) =>
        {
            if (await camera.SnapshotAsync(ct) is not { } image)
            {
                return Results.NotFound();
            }

            // The address changes with the picture; a minute's reuse keeps a re-render from asking again.
            context.Response.Headers.CacheControl = "private, max-age=60";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(image.Content, image.ContentType);
        });

        app.MapGet("/healthz", () => Results.Ok());
    }

    private static IResult Found(bool found) => found ? Results.NoContent() : Results.NotFound();

    private static bool IsColorOrNull(string? color) => color is null || Light.NormalizeColor(color) is not null;

    private static IResult NotAColor() =>
        Results.Problem("color must be #rrggbb.", statusCode: StatusCodes.Status400BadRequest);
}
