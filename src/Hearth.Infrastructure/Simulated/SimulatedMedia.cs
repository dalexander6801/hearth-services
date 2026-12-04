using System.Collections.Immutable;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>
/// A pretend player over a small made-up catalog (<see cref="SimulatedCatalog"/>). It publishes state
/// the way the Spotify adapter does: a position plus the moment it was sampled, pushed only when
/// something changes, with clients advancing the progress bar themselves. Its browser answers from
/// the same catalog, so the panel's music browser works with no Spotify account.
/// </summary>
public sealed class SimulatedMedia(StateStore store, IntegrationRegistry integrations, TimeProvider time) : BackgroundService, IMediaProvider, IMediaLibrary, IPanelPlayer
{
    // Changed only inside store.Update, which runs under the store's lock.
    private ImmutableQueue<Track> _queue = [];

    /// <summary>The tracks the player starts on and cycles through.</summary>
    internal static IReadOnlyList<Track> Playlist => SimulatedCatalog.Evening.Tracks;

    public Task ControlAsync(MediaAction action, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        store.Update(state => state with
        {
            Media = action switch
            {
                // Already playing: nothing to do. Resuming keeps the position it paused at.
                MediaAction.Play when !state.Media.IsPlaying => Started(state.Media) with { IsPlaying = state.Media.Track is not null, ProgressAt = now },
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

    public Task<bool> StartAsync(string? contextUri, string? trackUri, CancellationToken cancellationToken)
    {
        var track = SimulatedCatalog.FindTrack(trackUri);
        var tracks = contextUri is null ? null : SimulatedCatalog.TracksOf(contextUri);
        var known = (trackUri is null || track is not null) && (contextUri is null || tracks is { Count: > 0 });
        var first = track ?? tracks?[0];
        if (!known || first is null || (track is not null && tracks is not null && !tracks.Contains(track)))
        {
            return Task.FromResult(false);
        }

        // An artist plays from its first track; a track chosen within an artist plays alone, as on Spotify.
        var context = MediaItem.KindOf(contextUri) == MediaItemKind.Artist && track is not null ? null : contextUri;
        var now = time.GetUtcNow();
        store.Update(state => state with
        {
            Media = Started(state.Media) with
            {
                IsPlaying = true,
                Track = first,
                ProgressMs = 0,
                ProgressAt = now,
                ContextUri = context,
            },
        });
        return Task.FromResult(true);
    }

    public Task SetShuffleAsync(bool on, CancellationToken cancellationToken)
    {
        store.Update(state => state with { Media = state.Media with { Shuffle = on } });
        return Task.CompletedTask;
    }

    public Task SetRepeatAsync(RepeatMode repeat, CancellationToken cancellationToken)
    {
        store.Update(state => state with { Media = state.Media with { Repeat = repeat } });
        return Task.CompletedTask;
    }

    public Task SeekAsync(int positionMs, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        store.Update(state => state with
        {
            Media = state.Media with { ProgressMs = MediaState.NormalizePosition(positionMs, state.Media.Track), ProgressAt = now },
        });
        return Task.CompletedTask;
    }

    public Task<bool> QueueAsync(string trackUri, CancellationToken cancellationToken)
    {
        if (SimulatedCatalog.FindTrack(trackUri) is not { } track)
        {
            return Task.FromResult(false);
        }

        store.Update(state =>
        {
            _queue = _queue.Enqueue(track);
            return state;
        });
        return Task.FromResult(true);
    }

    public Task<MediaLibrary> GetLibraryAsync(CancellationToken cancellationToken) => Task.FromResult(SimulatedCatalog.Library());

    public Task<MediaDetail?> GetCollectionAsync(string uri, CancellationToken cancellationToken) => Task.FromResult(SimulatedCatalog.Collection(uri));

    public Task<MediaSearchResults> SearchAsync(string query, CancellationToken cancellationToken) =>
        Task.FromResult(string.IsNullOrWhiteSpace(query) ? MediaSearchResults.Empty : SimulatedCatalog.Search(query.Trim()));

    /// <summary>No Spotify, so no token: the panel's browser starts no player of its own.</summary>
    public Task<PlayerToken?> GetTokenAsync(CancellationToken cancellationToken) => Task.FromResult<PlayerToken?>(null);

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
                Playlist[0],
                62_000,
                time.GetUtcNow(),
                35,
                false,
                RepeatMode.Off,
                [
                    new MediaDevice("living-room", "Living room", MediaDeviceKind.Speaker, true),
                    new MediaDevice("bedroom", "Bedroom", MediaDeviceKind.Speaker, false),
                    new MediaDevice("hearth-panel", MediaState.PanelDeviceName, MediaDeviceKind.Speaker, false),
                    new MediaDevice("phone", "Phone", MediaDeviceKind.Phone, false),
                ],
                [],
                SimulatedCatalog.Evening.Uri),
        });
        integrations.Report(Integrations.Spotify, IntegrationStatus.Simulated, "Not connected yet");

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var now = time.GetUtcNow();
            store.Update(state => state.Media is { IsPlaying: true, Track: { } track } media && media.PositionAt(now) >= track.DurationMs
                ? state with { Media = media.Repeat == RepeatMode.One ? media with { ProgressMs = 0, ProgressAt = now } : Skipped(media, 1, now) }
                : state);
        }
    }

    /// <summary>The player with a speaker active, as Spotify picks one when nothing is.</summary>
    private static MediaState Started(MediaState media)
    {
        if (media.Devices.Any(d => d.Active) || MediaState.DeviceToStart(media.Devices, null, MediaState.PanelDeviceName) is not { } device)
        {
            return media;
        }

        return media with { Devices = [.. media.Devices.Select(d => d with { Active = d.Id == device.Id })] };
    }

    /// <summary>
    /// The next or previous track, worked out from the track and context the store holds, so that
    /// concurrent skips each move on from the one before. A queued track plays next first. Runs
    /// inside store.Update.
    /// </summary>
    private MediaState Skipped(MediaState media, int by, DateTimeOffset now)
    {
        if (by > 0 && !_queue.IsEmpty)
        {
            _queue = _queue.Dequeue(out var queued);
            return media with { Track = queued, ProgressMs = 0, ProgressAt = now };
        }

        // A track playing on its own carries on into the evening mix, as Spotify carries on with similar music.
        var tracks = (media.ContextUri is { } context ? SimulatedCatalog.TracksOf(context) : null) ?? Playlist;
        var current = media.Track is { } track ? Math.Max(0, IndexOf(tracks, track)) : 0;
        var next = ((current + by) % tracks.Count + tracks.Count) % tracks.Count;
        return media with { Track = tracks[next], ProgressMs = 0, ProgressAt = now };
    }

    private static int IndexOf(IReadOnlyList<Track> tracks, Track track)
    {
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i] == track)
            {
                return i;
            }
        }

        return -1;
    }
}
