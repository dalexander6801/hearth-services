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

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
