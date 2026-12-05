using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Traffic;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Hearth.Api;

public sealed record OnRequest(bool On);

public sealed record VolumeRequest(int Volume);

public sealed record DeviceRequest(string DeviceId);

/// <summary>What to play: an album, playlist, artist or Liked Songs, from the top or from a track in it; or a track alone.</summary>
public sealed record StartRequest(string? ContextUri = null, string? TrackUri = null);

public sealed record RepeatRequest(RepeatMode Repeat);

public sealed record SeekRequest(int PositionMs);

public sealed record QueueRequest(string Uri);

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

        // The car. Commands answer 204 once the car has answered; a refusal arrives as CarState.Problem.
        api.MapPost("/car", async (CarCommand command, ICarProvider car, CancellationToken ct) =>
            command.Keeper is { } keeper && !Enum.IsDefined(keeper)
                ? Results.Problem("Keeper is off, keep, dog or camp.", statusCode: StatusCodes.Status400BadRequest)
                : Found(await car.SetAsync(command, ct)));

        api.MapPost("/car/heaters/{id}", async (string id, CarHeaterCommand command, ICarProvider car, CancellationToken ct) =>
            command.Level is { } level && !Enum.IsDefined(level)
                ? Results.Problem("Level is off, low, medium or high.", statusCode: StatusCodes.Status400BadRequest)
                : Found(await car.SetHeaterAsync(id, command, ct)));

        api.MapPost("/car/actions/{action}", async (string action, ICarProvider car, CancellationToken ct) =>
            Enum.TryParse<CarAction>(action, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) && !int.TryParse(action, out _)
                ? Found(await car.RunAsync(parsed, ct))
                : Results.NotFound());

        api.MapPost("/media/volume", async (VolumeRequest request, IMediaProvider media, CancellationToken ct) =>
        {
            await media.SetVolumeAsync(request.Volume, ct);
            return Results.NoContent();
        });

        api.MapPost("/media/device", async (DeviceRequest request, IMediaProvider media, CancellationToken ct) =>
            Found(await media.TransferAsync(request.DeviceId, ct)));

        // Named routes win over /media/{action} below, so "start" and the rest never reach it.
        api.MapPost("/media/start", async (StartRequest request, IMediaProvider media, CancellationToken ct) =>
        {
            var contextKind = MediaItem.KindOf(request.ContextUri);
            if ((request.ContextUri is null && request.TrackUri is null)
                || (request.ContextUri is not null && contextKind is null or MediaItemKind.Track)
                || (request.TrackUri is not null && MediaItem.KindOf(request.TrackUri) != MediaItemKind.Track))
            {
                return Results.Problem("Give an album, playlist or artist URI, a track URI, or both.", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                return Found(await media.StartAsync(request.ContextUri, request.TrackUri, ct));
            }
            catch (MediaBrowseException ex)
            {
                // Liked Songs is read from the library first, which can need a new sign-in.
                return Unavailable(ex);
            }
        });

        api.MapPost("/media/shuffle", async (OnRequest request, IMediaProvider media, CancellationToken ct) =>
        {
            await media.SetShuffleAsync(request.On, ct);
            return Results.NoContent();
        });

        api.MapPost("/media/repeat", async (RepeatRequest request, IMediaProvider media, CancellationToken ct) =>
        {
            if (!Enum.IsDefined(request.Repeat))
            {
                return Results.Problem("Repeat is off, all or one.", statusCode: StatusCodes.Status400BadRequest);
            }

            await media.SetRepeatAsync(request.Repeat, ct);
            return Results.NoContent();
        });

        api.MapPost("/media/seek", async (SeekRequest request, IMediaProvider media, CancellationToken ct) =>
        {
            await media.SeekAsync(request.PositionMs, ct);
            return Results.NoContent();
        });

        api.MapPost("/media/queue", async (QueueRequest request, IMediaProvider media, CancellationToken ct) =>
            MediaItem.KindOf(request.Uri) == MediaItemKind.Track
                ? Found(await media.QueueAsync(request.Uri, ct))
                : Results.Problem("Only a track can be queued.", statusCode: StatusCodes.Status400BadRequest));

        // The music browser. Answers, not state: they never come as a push. 503 with the reason in
        // "detail" when Spotify can't answer (a sign-in without the browsing scopes, a rate limit).
        api.MapGet("/media/library", async (IMediaLibrary library, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await library.GetLibraryAsync(ct));
            }
            catch (MediaBrowseException ex)
            {
                return Unavailable(ex);
            }
        });

        api.MapGet("/media/collections/{uri}", async (string uri, IMediaLibrary library, CancellationToken ct) =>
        {
            if (MediaItem.KindOf(uri) is null or MediaItemKind.Track)
            {
                return Results.NotFound();
            }

            try
            {
                return await library.GetCollectionAsync(uri, ct) is { } collection ? Results.Ok(collection) : Results.NotFound();
            }
            catch (MediaBrowseException ex)
            {
                return Unavailable(ex);
            }
        });

        api.MapGet("/media/search", async (string? q, IMediaLibrary library, CancellationToken ct) =>
        {
            if (q?.Length > MediaSearchResults.MaxQueryLength)
            {
                return Results.Problem($"Search for at most {MediaSearchResults.MaxQueryLength} characters.", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                return Results.Ok(await library.SearchAsync(q ?? "", ct));
            }
            catch (MediaBrowseException ex)
            {
                return Unavailable(ex);
            }
        });

        // The panel's own player (the kiosk browser) asks for a token here. 404 with no Spotify or a
        // sign-in without the playback permissions; the panel then starts no player. Never cached.
        api.MapGet("/media/player-token", async (IPanelPlayer player, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                return await player.GetTokenAsync(ct) is { } token ? Results.Ok(token) : Results.NotFound();
            }
            catch (MediaBrowseException ex)
            {
                return Unavailable(ex);
            }
        });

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

        // Each camera's picture (CameraState.SnapshotUrl), the same way.
        app.MapGet("/api/cameras/{id}/snapshot", async (string id, ICameras cameras, HttpContext context, CancellationToken ct) =>
        {
            if (await cameras.SnapshotAsync(id, ct) is not { } image)
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "private, max-age=60";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.File(image.Content, image.ContentType);
        });

        // Apple Health by the day from each phone's Health Auto Export, with its person's key as a bearer token. The
        // only route nginx lets in from the LAN (port 8091), so it answers nothing but whether the post was kept.
        app.MapPost(RequestGuard.HealthFeedPath, async (HttpContext context, IHealthFeed feed, CancellationToken ct) =>
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = RequestGuard.HealthFeedMaxBytes;
            }

            var authorization = context.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || authorization[7..].Trim() is not { Length: > 0 } key)
            {
                return Results.Unauthorized();
            }

            JsonDocument payload;
            try
            {
                payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: ct);
            }
            catch (JsonException)
            {
                return Results.Problem("Send Health Auto Export's JSON.", statusCode: StatusCodes.Status400BadRequest);
            }

            using (payload)
            {
                return await feed.ReceiveAsync(key, payload.RootElement, ct) switch
                {
                    HealthFeedResult.Saved => Results.NoContent(),
                    HealthFeedResult.UnknownKey => Results.Unauthorized(),
                    _ => Results.Problem("Send Health Auto Export's JSON, with the time grouping set to days.", statusCode: StatusCodes.Status400BadRequest),
                };
            }
        });

        app.MapGet("/healthz", () => Results.Ok());
    }

    private static IResult Found(bool found) => found ? Results.NoContent() : Results.NotFound();

    private static bool IsColorOrNull(string? color) => color is null || Light.NormalizeColor(color) is not null;

    private static IResult NotAColor() =>
        Results.Problem("color must be #rrggbb.", statusCode: StatusCodes.Status400BadRequest);

    private static IResult Unavailable(MediaBrowseException ex) =>
        Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
}
