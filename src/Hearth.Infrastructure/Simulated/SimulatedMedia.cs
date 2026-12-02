using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>
/// A pretend player that works through a short made-up playlist. It publishes state the way the
/// Spotify adapter will: a position plus the moment it was sampled, pushed only when something
/// changes, with clients advancing the progress bar themselves.
/// </summary>
public sealed class SimulatedMedia(StateStore store, IntegrationRegistry integrations, TimeProvider time) : BackgroundService, IMediaProvider
{
    private static readonly Track[] Tracks =
    [
        new("Paper Lanterns", "The Low Tide", "Harbour Songs", null, 214_000),
        new("Slow Orbit", "Marlowe Quartet", "Night Maps", null, 187_000),
        new("Copper Morning", "Ida Fenn", "Small Hours", null, 242_000),
        new("Glass Garden", "Northfield", "Glass Garden", null, 203_000),
        new("Last Train Home", "The Low Tide", "Harbour Songs", null, 228_000),
    ];

    internal static IReadOnlyList<Track> Playlist => Tracks;

    public Task ControlAsync(MediaAction action, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        store.Update(state => state with
        {
            Media = action switch
            {
                // Already playing: nothing to do. Resuming keeps the position it paused at.
                MediaAction.Play when !state.Media.IsPlaying => state.Media with { IsPlaying = true, ProgressAt = now },
                MediaAction.Pause when state.Media.IsPlaying => state.Media with { IsPlaying = false, ProgressMs = state.Media.PositionAt(now), ProgressAt = now },
                MediaAction.Next => Skipped(state.Media, 1, now),
                MediaAction.Previous => Skipped(state.Media, -1, now),
                _ => state.Media,
            },
        });
        return Task.CompletedTask;
    }

    public Task SetVolumeAsync(int volume, CancellationToken cancellationToken)
    {
        store.Update(state => state with { Media = state.Media with { Volume = MediaState.NormalizeVolume(volume) } });
        return Task.CompletedTask;
    }

    public Task<bool> TransferAsync(string deviceId, CancellationToken cancellationToken)
    {
        var found = false;
        store.Update(state =>
        {
            found = state.Media.Devices.Any(d => d.Id == deviceId);
            return found
                ? state with { Media = state.Media with { Devices = [.. state.Media.Devices.Select(d => d with { Active = d.Id == deviceId })] } }
                : state;
        });
        return Task.FromResult(found);
    }

    /// <summary>Where playback is at <paramref name="now"/>, given the last sampled position.</summary>
    internal static int Position(MediaState media, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(media);
        return media.PositionAt(now);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        store.Update(state => state with
        {
            Media = new MediaState(
                true,
                Tracks[0],
                62_000,
                time.GetUtcNow(),
                35,
                false,
                RepeatMode.Off,
                [
                    new MediaDevice("living-room", "Living room", MediaDeviceKind.Speaker, true),
                    new MediaDevice("bedroom", "Bedroom", MediaDeviceKind.Speaker, false),
                    new MediaDevice("phone", "Phone", MediaDeviceKind.Phone, false),
                ],
                []),
        });
        integrations.Report(Integrations.Spotify, IntegrationStatus.Simulated, "Not connected yet");

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var now = time.GetUtcNow();
            store.Update(state => state.Media is { IsPlaying: true, Track: { } track } media && media.PositionAt(now) >= track.DurationMs
                ? state with { Media = Skipped(media, 1, now) }
                : state);
        }
    }

    /// <summary>
    /// The next or previous track, worked out from the track the store holds, so that concurrent skips
    /// each move on from the one before.
    /// </summary>
    private static MediaState Skipped(MediaState media, int by, DateTimeOffset now)
    {
        var current = media.Track is { } track ? Math.Max(0, Array.IndexOf(Tracks, track)) : 0;
        var next = ((current + by) % Tracks.Length + Tracks.Length) % Tracks.Length;
        return media with { Track = Tracks[next], ProgressMs = 0, ProgressAt = now };
    }
}
