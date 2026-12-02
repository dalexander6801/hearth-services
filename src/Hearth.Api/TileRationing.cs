using Microsoft.AspNetCore.RateLimiting;

namespace Hearth.Api;

/// <summary>
/// Every map tile the server hasn't cached costs one request from the TomTom key's daily allowance.
/// The Traffic screen draws about 20 tiles of 512 px per layer, two layers, and refreshes the traffic
/// layer once a minute, so a fresh map is 40 to 80 tiles and staying on it about 20 a minute. One
/// shared bucket (behind nginx every panel has the same address) of 240 tiles, refilled at 120 a
/// minute, lets the panel open and pan the map several times in a row, while a client walking the
/// tile space gets 7,200 tiles an hour instead of as many as it can ask for.
/// </summary>
public static class TileRationing
{
    public const string Policy = "map-tiles";

    public const int Burst = 240;

    public static IServiceCollection AddMapTileRationing(this IServiceCollection services) =>
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddTokenBucketLimiter(Policy, bucket =>
            {
                bucket.TokenLimit = Burst;
                bucket.TokensPerPeriod = 20;
                bucket.ReplenishmentPeriod = TimeSpan.FromSeconds(10);
                bucket.QueueLimit = 0;
            });
        });
}
