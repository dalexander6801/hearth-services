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
    private static readonly Track[] Playlist =
    [
        new("Paper Lanterns", "The Low Tide", "Harbour Songs", null, 214_000),
        new("Slow Orbit", "Marlowe Quartet", "Night Maps", null, 187_000),
        new("Copper Morning", "Ida Fenn", "Small Hours", null, 242_000),
        new("Glass Garden", "Northfield", "Glass Garden", null, 203_000),
        new("Last Train Home", "The Low Tide", "Harbour Songs", null, 228_000),
    ];

    private readonly Lock _gate = new();
    private int _index;

    public Task ControlAsync(MediaAction action, CancellationToken cancellationToken)
    {
        switch (action)
        {
            case MediaAction.Play:
                store.Update(state => state with { Media = state.Media with { IsPlaying = true, ProgressAt = time.GetUtcNow() } });
                break;
            case MediaAction.Pause:
                store.Update(state => state with
                {
                    Media = state.Media with { IsPlaying = false, ProgressMs = Position(state.Media, time.GetUtcNow()), ProgressAt = time.GetUtcNow() },
                });
                break;
            case MediaAction.Next:
                Skip(1);
                break;
            case MediaAction.Previous:
                Skip(-1);
                break;
        }

        return Task.CompletedTask;
    }

    public Task SetVolumeAsync(int volume, CancellationToken cancellationToken)
    {
        store.Update(state => state with { Media = state.Media with { Volume = Math.Clamp(volume, 0, 100) } });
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
        if (!media.IsPlaying || media.Track is null)
        {
            return media.ProgressMs;
        }

        var position = media.ProgressMs + (long)(now - media.ProgressAt).TotalMilliseconds;
        return (int)Math.Clamp(position, 0, media.Track.DurationMs);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        store.Update(state => state with
        {
            Media = new MediaState(
                true,
                Playlist[0],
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
        integrations.Report("spotify", "Spotify", IntegrationStatus.Simulated, "Not connected yet");

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var media = store.Current.Media;
            if (media is { IsPlaying: true, Track: not null } && Position(media, time.GetUtcNow()) >= media.Track.DurationMs)
            {
                Skip(1);
            }
        }
    }

    private void Skip(int by)
    {
        Track track;
        lock (_gate)
        {
            _index = ((_index + by) % Playlist.Length + Playlist.Length) % Playlist.Length;
            track = Playlist[_index];
        }

        store.Update(state => state with { Media = state.Media with { Track = track, ProgressMs = 0, ProgressAt = time.GetUtcNow() } });
    }
}
