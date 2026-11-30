using Microsoft.Extensions.Options;

namespace Hearth.Application;

public sealed class HomeOptions
{
    public const string Section = "Home";

    /// <summary>Where the home is, for weather and sun times. City-level precision is enough.</summary>
    public double Latitude { get; set; } = 37.5407;

    public double Longitude { get; set; } = -77.4360;

    /// <summary>IANA time zone of the home. The Pi's own clock zone is not relied on.</summary>
    public string TimeZone { get; set; } = "America/New_York";
}

/// <summary>The time at the home, whatever zone the host happens to run in.</summary>
public sealed class HomeClock(TimeProvider time, IOptions<HomeOptions> options)
{
    public TimeZoneInfo Zone { get; } = TimeZoneInfo.FindSystemTimeZoneById(options.Value.TimeZone);

    public DateTimeOffset UtcNow => time.GetUtcNow();

    public DateTimeOffset LocalNow => TimeZoneInfo.ConvertTime(time.GetUtcNow(), Zone);
}
