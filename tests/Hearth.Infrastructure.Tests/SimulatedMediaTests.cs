using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Simulated;

namespace Hearth.Infrastructure.Tests;

public class SimulatedMediaTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 20, 0, 0, TimeSpan.Zero);

    private static (StateStore Store, SimulatedMedia Media, ManualTime Time) Player(bool playing, int progressMs)
    {
        var store = new StateStore();
        var time = new ManualTime(Start);
        store.Update(state => state with
        {
            Media = state.Media with { IsPlaying = playing, Track = SimulatedMedia.Playlist[0], ProgressMs = progressMs, ProgressAt = Start },
        });
        return (store, new SimulatedMedia(store, new IntegrationRegistry(store), time), time);
    }

    [Fact]
    public async Task Play_while_already_playing_does_not_rewind()
    {
        var (store, media, time) = Player(playing: true, progressMs: 10_000);
        time.Now = Start.AddSeconds(5);

        await media.ControlAsync(MediaAction.Play, TestContext.Current.CancellationToken);

        store.Current.Media.PositionAt(time.Now).ShouldBe(15_000);
        store.Current.Media.IsPlaying.ShouldBeTrue();
    }

    [Fact]
    public async Task Play_after_a_pause_carries_on_from_where_it_paused()
    {
        var (store, media, time) = Player(playing: false, progressMs: 10_000);
        time.Now = Start.AddMinutes(3);

        await media.ControlAsync(MediaAction.Play, TestContext.Current.CancellationToken);
        time.Now = Start.AddMinutes(3).AddSeconds(2);

        store.Current.Media.IsPlaying.ShouldBeTrue();
        store.Current.Media.PositionAt(time.Now).ShouldBe(12_000);
    }

    [Fact]
    public async Task Pause_then_play_keeps_the_position()
    {
        var (store, media, time) = Player(playing: true, progressMs: 0);
        time.Now = Start.AddSeconds(30);
        await media.ControlAsync(MediaAction.Pause, TestContext.Current.CancellationToken);
        time.Now = Start.AddSeconds(90);
        await media.ControlAsync(MediaAction.Play, TestContext.Current.CancellationToken);
        time.Now = Start.AddSeconds(100);

        store.Current.Media.PositionAt(time.Now).ShouldBe(40_000);
    }

    [Fact]
    public async Task Skips_from_many_callers_at_once_leave_the_track_where_the_count_says()
    {
        var (store, media, _) = Player(playing: true, progressMs: 0);
        var playlist = SimulatedMedia.Playlist;
        const int Callers = 8;
        var skipped = 0;

        // Rounds of simultaneous skips, checking after each that the store shows the track the count says.
        for (var round = 0; round < 2_000; round++)
        {
            Parallel.For(0, Callers, _ => media.ControlAsync(MediaAction.Next, CancellationToken.None).GetAwaiter().GetResult());
            skipped += Callers;
            store.Current.Media.Track.ShouldBe(playlist[skipped % playlist.Count], $"after round {round}");
        }

        // And single skips carry on from what the store shows.
        await media.ControlAsync(MediaAction.Next, TestContext.Current.CancellationToken);
        store.Current.Media.Track.ShouldBe(playlist[(skipped + 1) % playlist.Count]);
        await media.ControlAsync(MediaAction.Previous, TestContext.Current.CancellationToken);
        await media.ControlAsync(MediaAction.Previous, TestContext.Current.CancellationToken);
        store.Current.Media.Track.ShouldBe(playlist[(skipped - 1) % playlist.Count]);
    }

    [Fact]
    public async Task Volume_is_kept_within_range()
    {
        var (store, media, _) = Player(playing: true, progressMs: 0);

        await media.SetVolumeAsync(140, TestContext.Current.CancellationToken);
        store.Current.Media.Volume.ShouldBe(MediaState.MaxVolume);
        await media.SetVolumeAsync(-5, TestContext.Current.CancellationToken);
        store.Current.Media.Volume.ShouldBe(0);
    }

    [Fact]
    public async Task A_track_chosen_in_an_album_plays_and_next_carries_on_through_the_album()
    {
        var (store, media, _) = Player(playing: false, progressMs: 50_000);
        var library = await media.GetLibraryAsync(TestContext.Current.CancellationToken);
        var album = library.Albums[1];
        var detail = (await media.GetCollectionAsync(album.Uri, TestContext.Current.CancellationToken)).ShouldNotBeNull();

        (await media.StartAsync(album.Uri, detail.Items[1].Uri, TestContext.Current.CancellationToken)).ShouldBeTrue();
        store.Current.Media.ShouldSatisfyAllConditions(
            m => m.IsPlaying.ShouldBeTrue(),
            m => m.ProgressMs.ShouldBe(0),
            m => m.ContextUri.ShouldBe(album.Uri),
            m => m.Track!.Uri.ShouldBe(detail.Items[1].Uri));

        await media.ControlAsync(MediaAction.Next, TestContext.Current.CancellationToken);
        store.Current.Media.Track!.Uri.ShouldBe(detail.Items[2].Uri);
    }

    [Fact]
    public async Task Choosing_something_unknown_changes_nothing()
    {
        var (store, media, _) = Player(playing: true, progressMs: 0);
        var before = store.Current.Media;

        (await media.StartAsync("spotify:album:nosuchalbum", null, TestContext.Current.CancellationToken)).ShouldBeFalse();
        (await media.StartAsync(null, "spotify:track:nosuchtrack", TestContext.Current.CancellationToken)).ShouldBeFalse();
        // A track from another album isn't in this one.
        (await media.StartAsync(SimulatedCatalog.Albums[0].Uri, SimulatedCatalog.Albums[1].Tracks[0].Uri, TestContext.Current.CancellationToken)).ShouldBeFalse();
        (await media.QueueAsync("spotify:track:nosuchtrack", TestContext.Current.CancellationToken)).ShouldBeFalse();

        store.Current.Media.ShouldBeSameAs(before);
    }

    [Fact]
    public async Task Playing_with_no_speaker_active_starts_on_the_panel()
    {
        var (store, media, _) = Player(playing: false, progressMs: 0);
        store.Update(state => state with
        {
            Media = state.Media with
            {
                Devices = [new("phone", "Phone", MediaDeviceKind.Phone, false), new("panel", MediaState.PanelDeviceName, MediaDeviceKind.Speaker, false)],
            },
        });

        (await media.StartAsync(MediaItem.LikedSongsUri, null, TestContext.Current.CancellationToken)).ShouldBeTrue();

        store.Current.Media.Devices.Single(d => d.Active).Id.ShouldBe("panel");
        store.Current.Media.Track.ShouldBe(SimulatedCatalog.LikedSongs.Tracks[0]);
    }

    [Fact]
    public async Task A_queued_track_plays_next_then_the_context_carries_on()
    {
        var (store, media, _) = Player(playing: true, progressMs: 0);
        var queued = SimulatedCatalog.Albums[2].Tracks[1];

        (await media.QueueAsync(queued.Uri!, TestContext.Current.CancellationToken)).ShouldBeTrue();
        await media.ControlAsync(MediaAction.Next, TestContext.Current.CancellationToken);
        store.Current.Media.Track.ShouldBe(queued);

        await media.ControlAsync(MediaAction.Next, TestContext.Current.CancellationToken);
        store.Current.Media.Track.ShouldNotBe(queued);
    }

    [Fact]
    public async Task Shuffle_repeat_and_seek_change_the_player()
    {
        var (store, media, time) = Player(playing: true, progressMs: 0);
        time.Now = Start.AddSeconds(20);

        await media.SetShuffleAsync(true, TestContext.Current.CancellationToken);
        await media.SetRepeatAsync(RepeatMode.All, TestContext.Current.CancellationToken);
        await media.SeekAsync(120_000, TestContext.Current.CancellationToken);

        store.Current.Media.Shuffle.ShouldBeTrue();
        store.Current.Media.Repeat.ShouldBe(RepeatMode.All);
        store.Current.Media.PositionAt(time.Now).ShouldBe(120_000);

        await media.SeekAsync(int.MaxValue, TestContext.Current.CancellationToken);
        store.Current.Media.ProgressMs.ShouldBe(SimulatedMedia.Playlist[0].DurationMs);
    }

    [Fact]
    public async Task The_simulated_browser_answers_like_spotify()
    {
        var (_, media, _) = Player(playing: true, progressMs: 0);
        var ct = TestContext.Current.CancellationToken;

        var library = await media.GetLibraryAsync(ct);
        library.Playlists[0].Uri.ShouldBe(MediaItem.LikedSongsUri);
        library.Recent.ShouldAllBe(r => r.Kind == MediaItemKind.Track && r.ContextUri != null);
        // Every URI is shaped like Spotify's, so the panel and the API treat them alike.
        library.Playlists.Concat(library.Albums).Concat(library.Recent).ShouldAllBe(i => MediaItem.KindOf(i.Uri) == i.Kind);

        // A followed playlist, like on Spotify, plays but doesn't list its songs.
        var followed = (await media.GetCollectionAsync(SimulatedCatalog.Playlists[^1].Uri, ct)).ShouldNotBeNull();
        followed.Items.ShouldBeEmpty();
        followed.Note.ShouldBe(MediaDetail.NotOwnedNote);

        var artist = (await media.GetCollectionAsync(SimulatedCatalog.Albums[0].ArtistUri, ct)).ShouldNotBeNull();
        artist.Item.Kind.ShouldBe(MediaItemKind.Artist);
        artist.Items.ShouldAllBe(a => a.Kind == MediaItemKind.Album);

        var found = await media.SearchAsync("  TIDE ", ct);
        found.Artists.ShouldHaveSingleItem().Title.ShouldBe("The Low Tide");
        found.Tracks.ShouldAllBe(t => t.ContextUri != null);
        (await media.SearchAsync(" ", ct)).ShouldBeSameAs(MediaSearchResults.Empty);
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
