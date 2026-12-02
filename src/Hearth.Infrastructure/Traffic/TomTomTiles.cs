using System.Collections.Concurrent;
using Hearth.Application;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Traffic;

public enum MapLayer { Base, Traffic }

/// <param name="Png">The tile image.</param>
/// <param name="MaxAge">How long the panel's browser may keep it.</param>
public sealed record MapTile(byte[] Png, TimeSpan MaxAge);

/// <summary>
/// Map tiles for the Traffic screen, fetched from TomTom here so the API key never reaches the browser.
/// Base tiles are kept a day and traffic tiles a minute, which keeps a wall panel far inside TomTom's
/// free daily tile allowance.
/// </summary>
public sealed partial class TomTomTiles(
    IHttpClientFactory httpClients,
    IOptions<TomTomOptions> options,
    ILogger<TomTomTiles> logger) : IDisposable
{
    public const string HttpClientName = "tomtom-tiles";

    /// <summary>Tiles kept in memory at most, by bytes: about 200 base tiles.</summary>
    public const long CacheBytes = 48L * 1024 * 1024;

    private static readonly TimeSpan BaseAge = TimeSpan.FromDays(1);
    private static readonly TimeSpan TrafficAge = TimeSpan.FromMinutes(1);

    // Its own cache, so the size limit applies to tiles alone.
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = CacheBytes });

    // Fetches under way, so a map opening many views of one tile at once asks TomTom for it once.
    private readonly ConcurrentDictionary<(MapLayer, int, int, int), Lazy<Task<byte[]?>>> _fetching = new();

    // A fetch is shared by every caller waiting for it, so it is cancelled only when the app stops.
    private readonly CancellationTokenSource _stopping = new();

    public bool IsAvailable => !string.IsNullOrWhiteSpace(options.Value.ApiKey);

    /// <summary>The tile, or null when there is no key, the address is out of range, or TomTom didn't answer.</summary>
    public async Task<MapTile?> GetAsync(MapLayer layer, int z, int x, int y, CancellationToken cancellationToken)
    {
        if (!IsAvailable || TomTomMapper.TileUri(layer, z, x, y, options.Value.ApiKey!) is not { } uri)
        {
            return null;
        }

        var age = layer == MapLayer.Base ? BaseAge : TrafficAge;
        var cacheKey = (layer, z, x, y);
        if (_cache.TryGetValue(cacheKey, out byte[]? cached) && cached is not null)
        {
            return new MapTile(cached, age);
        }

        var fetch = _fetching.GetOrAdd(cacheKey, key => new Lazy<Task<byte[]?>>(() => FetchAsync(key, uri, age)));
        var png = await fetch.Value.WaitAsync(cancellationToken);
        return png is null ? null : new MapTile(png, age);
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        _cache.Dispose();
    }

    private async Task<byte[]?> FetchAsync((MapLayer Layer, int, int, int) key, Uri uri, TimeSpan age)
    {
        try
        {
            using var client = httpClients.CreateClient(HttpClientName);
            using var response = await client.GetAsync(uri, _stopping.Token);
            if (!response.IsSuccessStatusCode)
            {
                // The request URI carries the key, so log the status only.
                LogTileRefused(logger, key.Layer, (int)response.StatusCode);
                return null;
            }

            var png = await response.Content.ReadAsByteArrayAsync(_stopping.Token);
            _cache.Set(key, png, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = age, Size = png.Length });
            return png;
        }
        catch (Exception ex) when (ex.IsRecoverable(_stopping.Token))
        {
            LogTileFailed(logger, key.Layer, ex.GetType().Name);
            return null;
        }
        finally
        {
            // The tile is cached by now, or failed and may be asked for again.
            _fetching.TryRemove(key, out _);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "TomTom refused a {Layer} tile ({Status})")]
    private static partial void LogTileRefused(ILogger logger, MapLayer layer, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not fetch a {Layer} tile ({Failure})")]
    private static partial void LogTileFailed(ILogger logger, MapLayer layer, string failure);
}
