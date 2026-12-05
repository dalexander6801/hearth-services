namespace Hearth.Application;

/// <summary>How an integration appears on the health screen. A real provider and its simulated stand-in report under the same one.</summary>
public sealed record IntegrationInfo(string Id, string Name);

/// <summary>Every integration, so a real provider and its stand-in can never report under different ids.</summary>
public static class Integrations
{
    public static IntegrationInfo Hue { get; } = new("hue", "Philips Hue");

    public static IntegrationInfo Spotify { get; } = new("spotify", "Spotify");

    public static IntegrationInfo Bluetooth { get; } = new("bluetooth", "Bluetooth");

    public static IntegrationInfo Nest { get; } = new("nest", "Nest thermostat");

    public static IntegrationInfo Traffic { get; } = new("traffic", "Traffic");

    public static IntegrationInfo Weather { get; } = new("weather", "Weather");

    public static IntegrationInfo Calendar { get; } = new("calendar", "Calendar");

    public static IntegrationInfo News { get; } = new("news", "News");

    public static IntegrationInfo Ring { get; } = new("ring", "Ring");

    public static IntegrationInfo Plugs { get; } = new("plugs", "Smart plugs");

    public static IntegrationInfo Cameras { get; } = new("cameras", "Ring cameras");

    public static IntegrationInfo Car { get; } = new("car", "Tesla");

    public static IntegrationInfo AppleHealth { get; } = new("apple-health", "Apple Health");

    public static IntegrationInfo Strava { get; } = new("strava", "Strava");

    public static IReadOnlyList<IntegrationInfo> All { get; } = [Hue, Spotify, Bluetooth, Nest, Traffic, Weather, Calendar, News, Ring, Cameras, Plugs, Car, AppleHealth, Strava];
}
