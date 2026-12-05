using Hearth.Domain;

namespace Hearth.Application;

// What the application needs from each integration. A provider also keeps its slice of the
// StateStore current on its own (from an event stream or by polling); these methods are only
// the commands. Each returns false when the target does not exist.

public interface ILightingProvider
{
    Task<bool> SetRoomAsync(string roomId, RoomCommand command, CancellationToken cancellationToken);

    Task<bool> SetLightAsync(string lightId, LightCommand command, CancellationToken cancellationToken);

    Task SetAllAsync(bool on, CancellationToken cancellationToken);
}

public interface IPlugProvider
{
    Task<bool> SetAsync(string plugId, bool on, CancellationToken cancellationToken);

    Task SetAllAsync(bool on, CancellationToken cancellationToken);
}

public interface IMediaProvider
{
    Task ControlAsync(MediaAction action, CancellationToken cancellationToken);

    Task SetVolumeAsync(int volume, CancellationToken cancellationToken);

    Task<bool> TransferAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>
    /// Plays an album, playlist, artist or Liked Songs (<paramref name="contextUri"/>) from the top, or
    /// from <paramref name="trackUri"/> within it; with no context, plays the track alone. When no
    /// speaker is active it starts on one (<see cref="MediaState.DeviceToStart"/>). False when the
    /// provider knows the item doesn't exist.
    /// </summary>
    Task<bool> StartAsync(string? contextUri, string? trackUri, CancellationToken cancellationToken);

    Task SetShuffleAsync(bool on, CancellationToken cancellationToken);

    Task SetRepeatAsync(RepeatMode repeat, CancellationToken cancellationToken);

    /// <summary>Moves within the playing track; see <see cref="MediaState.NormalizePosition"/>.</summary>
    Task SeekAsync(int positionMs, CancellationToken cancellationToken);

    /// <summary>Adds a track to the end of the queue. False when the provider knows it doesn't exist.</summary>
    Task<bool> QueueAsync(string trackUri, CancellationToken cancellationToken);
}

/// <summary>
/// What the panel's music browser reads: the account's library, an opened album, playlist or artist,
/// and search. Answers to requests, not state, so they never reach <see cref="StateStore"/>.
/// Each throws <see cref="MediaBrowseException"/> when the answer can't be had right now.
/// </summary>
public interface IMediaLibrary
{
    Task<MediaLibrary> GetLibraryAsync(CancellationToken cancellationToken);

    /// <summary>Null when there is no such album, playlist or artist.</summary>
    Task<MediaDetail?> GetCollectionAsync(string uri, CancellationToken cancellationToken);

    Task<MediaSearchResults> SearchAsync(string query, CancellationToken cancellationToken);
}

/// <summary>
/// The panel's own speaker. Spotify no longer gives audio to unofficial players, so the kiosk browser
/// plays Spotify itself (the Web Playback SDK, as <see cref="MediaState.PanelDeviceName"/>) and needs
/// an access token for it. Only processes on the Pi reach the API (it and nginx listen on localhost).
/// </summary>
public interface IPanelPlayer
{
    /// <summary>
    /// Null when there is no Spotify, or the sign-in lacks the playback permissions. Throws
    /// <see cref="MediaBrowseException"/> when Spotify can't be reached right now.
    /// </summary>
    Task<PlayerToken?> GetTokenAsync(CancellationToken cancellationToken);
}

/// <summary>The music browser can't answer right now; <see cref="Exception.Message"/> says why, in words for the panel.</summary>
public sealed class MediaBrowseException : Exception
{
    public MediaBrowseException()
    {
    }

    public MediaBrowseException(string message)
        : base(message)
    {
    }

    public MediaBrowseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The panel's own Bluetooth speakers. Pairing and connecting take seconds, so the device commands
/// only start the work: the device shows as busy, then connected or with a problem, through the state.
/// </summary>
public interface IBluetoothProvider
{
    /// <summary>Starts looking for nearby devices for <see cref="BluetoothState.ScanLength"/>, or stops.</summary>
    Task ScanAsync(bool on, CancellationToken cancellationToken);

    /// <summary>Pairs first when needed, then connects; other speakers are disconnected, since the panel plays through one.</summary>
    Task<bool> ConnectAsync(string deviceId, CancellationToken cancellationToken);

    Task<bool> DisconnectAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>Removes the pairing.</summary>
    Task<bool> ForgetAsync(string deviceId, CancellationToken cancellationToken);
}

public interface IClimateProvider
{
    Task SetTargetAsync(double targetF, CancellationToken cancellationToken);
}

/// <summary>
/// The car. Each command returns false when there is no car (or no such heater or action), and otherwise once the car
/// has answered; a car that refuses says why in <see cref="CarState.Problem"/>, through the state. An asleep car is
/// woken first, which can take a while.
/// </summary>
public interface ICarProvider
{
    Task<bool> SetAsync(CarCommand command, CancellationToken cancellationToken);

    Task<bool> SetHeaterAsync(string heaterId, CarHeaterCommand command, CancellationToken cancellationToken);

    Task<bool> RunAsync(CarAction action, CancellationToken cancellationToken);
}

/// <summary>A still image, fetched by the server so the camera's credentials never reach the browser.</summary>
public sealed record CameraImage(byte[] Content, string ContentType);

/// <summary>
/// The front-door camera. Doorbell presses and motion reach <c>DoorState</c> on their own; this only
/// serves the still that <c>DoorState.SnapshotUrl</c> points at.
/// </summary>
public interface IDoorCamera
{
    /// <summary>The latest still, or null when there is no camera or it did not answer.</summary>
    Task<CameraImage?> SnapshotAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The cameras: their stills, and live view. Live view is WebRTC between the panel and the camera; this only
/// carries what the two sides must tell each other to connect.
/// </summary>
public interface ICameras
{
    /// <summary>The camera's latest still, or null when there is no such camera, no recording, or it did not answer.</summary>
    Task<CameraImage?> SnapshotAsync(string cameraId, CancellationToken cancellationToken);

    /// <summary>How to set up the connection for the camera's live view; null when it has none.</summary>
    Task<LiveConfig?> LiveConfigAsync(string cameraId, CancellationToken cancellationToken);

    /// <summary>
    /// Sends the panel's offer and gives what the camera's side sends back until <paramref name="cancellationToken"/>
    /// ends the live view. Problems arrive as an error signal, which is the last.
    /// </summary>
    IAsyncEnumerable<LiveSignal> LiveAsync(string cameraId, string offer, CancellationToken cancellationToken);

    /// <summary>One of the panel's network candidates for the live view <paramref name="sessionId"/>; false when there is no such camera.</summary>
    Task<bool> LiveCandidateAsync(string cameraId, string sessionId, IceCandidate candidate, CancellationToken cancellationToken);
}

public static class CameraSnapshot
{
    /// <summary>The address of a camera's still for the panel; <paramref name="version"/> changes when the picture does.</summary>
    public static string Url(string cameraId, string version) => $"/api/cameras/{Uri.EscapeDataString(cameraId)}/snapshot?v={Uri.EscapeDataString(version)}";
}

public static class DoorSnapshot
{
    /// <summary>Where the API serves <see cref="IDoorCamera.SnapshotAsync"/>.</summary>
    public const string Path = "/api/door/snapshot";

    /// <summary>The snapshot's address for the panel; <paramref name="version"/> changes when the picture does, so the browser fetches it again.</summary>
    public static string Url(string version) => $"{Path}?v={Uri.EscapeDataString(version)}";
}

/// <summary>What became of a post to <see cref="IHealthFeed"/>.</summary>
public enum HealthFeedResult
{
    /// <summary>Kept; the person's week shows it.</summary>
    Saved,

    /// <summary>The key is nobody's.</summary>
    UnknownKey,

    /// <summary>Not Health Auto Export's JSON.</summary>
    NotUnderstood,
}

/// <summary>
/// Apple Health by the day, as each phone's Health Auto Export app posts it (a "REST API" automation) with its
/// person's key. Unlike Home Assistant, which only knows when a reading arrived, these say which day each is for.
/// </summary>
public interface IHealthFeed
{
    Task<HealthFeedResult> ReceiveAsync(string key, System.Text.Json.JsonElement payload, CancellationToken cancellationToken);
}
