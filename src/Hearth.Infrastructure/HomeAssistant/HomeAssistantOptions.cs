namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>
/// Home Assistant, running beside Hearth on the Pi. The smart plugs (Tuya / Smart Life), the Ring
/// doorbell and the Tesla are signed in to there once; Hearth only uses its API, with a long-lived access token.
/// </summary>
public sealed class HomeAssistantOptions
{
    public const string Section = "HomeAssistant";

    /// <summary>What the plugs, Ring and the car show on the health screen while Home Assistant is not set up.</summary>
    public const string NotConnectedDetail = "Not connected: set up Home Assistant (deploy/.env.example)";

    /// <summary>Where Home Assistant answers. It runs on the Pi with host networking, so the default reaches it.</summary>
    public string Url { get; set; } = "http://127.0.0.1:8123";

    /// <summary>A long-lived access token, made in Home Assistant under the user's profile, Security tab.</summary>
    public string? Token { get; set; }

    /// <summary>
    /// The switch entities to show as plugs, in this order (e.g. <c>switch.kettle_socket_1</c>). Empty, the
    /// default, shows every switch the Tuya integration provides, apart from its settings switches.
    /// </summary>
    public IList<string> Plugs { get; } = [];

    /// <summary>
    /// Which Ring device is the front door, by its name in Home Assistant, when there is more than one.
    /// Empty picks the doorbell (the device that reports presses).
    /// </summary>
    public string? Doorbell { get; set; }

    /// <summary>Which Tesla to show, by its name in Home Assistant, when there is more than one. Empty picks the first.</summary>
    public string? Car { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Token) && BaseUri is not null;

    /// <summary>The REST API's base address, ending in a slash; null when <see cref="Url"/> is not an http(s) address.</summary>
    public Uri? BaseUri =>
        Uri.TryCreate(Url?.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;

    /// <summary>The WebSocket API's address.</summary>
    public Uri? WebSocketUri =>
        BaseUri is { } baseUri
            ? new UriBuilder(new Uri(baseUri, "api/websocket")) { Scheme = baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" }.Uri
            : null;
}
