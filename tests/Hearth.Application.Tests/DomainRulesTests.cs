using Hearth.Domain;

namespace Hearth.Application.Tests;

// The rules every provider shares, real or simulated, so a Nest and a simulated thermostat agree.
public class DomainRulesTests
{
    [Theory]
    [InlineData(70.4, 70)]
    [InlineData(70.6, 71)]
    [InlineData(10, 50)]
    [InlineData(120, 90)]
    public void A_thermostat_target_is_whole_degrees_inside_the_range(double asked, double expected) =>
        ClimateState.NormalizeTarget(asked).ShouldBe(expected);

    [Theory]
    [InlineData(ClimateMode.Heat, 72, ClimateAction.Heating)]
    [InlineData(ClimateMode.Heat, 66, ClimateAction.Idle)]
    [InlineData(ClimateMode.Cool, 66, ClimateAction.Cooling)]
    [InlineData(ClimateMode.Cool, 72, ClimateAction.Idle)]
    [InlineData(ClimateMode.Off, 72, ClimateAction.Idle)]
    public void A_new_target_predicts_what_the_system_will_do(ClimateMode mode, double target, ClimateAction expected)
    {
        var climate = new ClimateState(68, 68, mode, ClimateAction.Idle);

        var after = climate.WithTarget(target);

        after.TargetF.ShouldBe(target);
        after.Action.ShouldBe(expected);
        after.CurrentF.ShouldBe(68);
    }

    private static CalendarEvent Event(string calendar, string title, int day, int hour, bool allDay = false) =>
        new($"{calendar}:{title}:{day}", title, new DateTimeOffset(2026, 12, day, hour, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, day, hour + 1, 0, 0, TimeSpan.Zero), allDay, null, calendar);

    [Fact]
    public void Several_calendars_merge_into_one_list_by_start()
    {
        var merged = CalendarState.Merge([Event("cal1", "Dentist", 5, 15), Event("cal2", "Standup", 5, 14), Event("cal1", "Bins", 6, 5, allDay: true), Event("cal2", "Review", 6, 5)]);

        merged.Select(e => e.Title).ShouldBe(["Standup", "Dentist", "Bins", "Review"]);
    }

    [Fact]
    public void An_event_on_two_calendars_is_shown_once_on_the_first()
    {
        var merged = CalendarState.Merge([Event("cal1", "Parents evening", 7, 18), Event("cal2", " parents EVENING", 7, 18), Event("cal2", "Parents evening", 8, 18)]);

        merged.Select(e => (e.CalendarId, e.Start.Day)).ShouldBe([("cal1", 7), ("cal2", 8)]);
    }

    [Fact]
    public void Merged_calendars_keep_at_most_the_maximum()
    {
        CalendarState.Merge(Enumerable.Range(0, 300).Select(i => Event("cal1", $"Event {i}", 1 + (i % 28), i % 20))).Count.ShouldBe(CalendarState.MaxEvents);
    }

    private static NewsItem Story(string id, string title, int? hour) =>
        new(id, title, "Example", null, hour is { } h ? new DateTimeOffset(2026, 12, 4, h, 0, 0, TimeSpan.Zero) : null, null);

    [Fact]
    public void Headlines_are_newest_first_with_undated_ones_last_in_feed_order()
    {
        var latest = NewsState.Latest([Story("a", "A", 9), Story("b", "B", null), Story("c", "C", 15), Story("d", "D", null), Story("e", "E", 12)]);

        latest.Select(i => i.Id).ShouldBe(["c", "e", "a", "b", "d"]);
    }

    [Fact]
    public void A_story_in_two_feeds_is_shown_once()
    {
        var latest = NewsState.Latest([Story("a", "Bridge closes", 9), Story("a", "Bridge closes", 9), Story("b", " bridge CLOSES ", 10)]);

        latest.Select(i => i.Id).ShouldBe(["b"]);
    }

    [Fact]
    public void At_most_twenty_headlines_are_kept()
    {
        var latest = NewsState.Latest(Enumerable.Range(0, 30).Select(i => Story($"{i}", $"Story {i}", i % 24)));

        latest.Count.ShouldBe(NewsState.MaxItems);
    }

    [Fact]
    public void A_new_target_is_normalized_first() =>
        new ClimateState(68, 68, ClimateMode.Heat, ClimateAction.Idle).WithTarget(200).TargetF.ShouldBe(ClimateState.MaxTargetF);

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(0, 1)]
    [InlineData(55, 55)]
    [InlineData(250, 100)]
    public void Room_brightness_is_one_to_a_hundred(int asked, int expected) =>
        RoomCommand.NormalizeBrightness(asked).ShouldBe(expected);

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(40, 40)]
    [InlineData(101, 100)]
    public void Volume_is_zero_to_a_hundred(int asked, int expected) =>
        MediaState.NormalizeVolume(asked).ShouldBe(expected);

    [Fact]
    public void Playback_position_advances_only_while_playing_and_stops_at_the_end()
    {
        var at = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var media = HomeState.Empty.Media with
        {
            IsPlaying = true,
            Track = new Track("Song", "Artist", "Album", null, 10_000),
            ProgressMs = 4_000,
            ProgressAt = at,
        };

        media.PositionAt(at.AddSeconds(3)).ShouldBe(7_000);
        media.PositionAt(at.AddSeconds(30)).ShouldBe(10_000);
        media.PositionAt(at.AddSeconds(-30)).ShouldBe(0);
        (media with { IsPlaying = false }).PositionAt(at.AddSeconds(3)).ShouldBe(4_000);
        (media with { Track = null }).PositionAt(at.AddSeconds(3)).ShouldBe(4_000);
    }
}

public class FailuresTests
{
    [Fact]
    public void Any_failure_is_recoverable_while_the_caller_is_still_running()
    {
        using var running = new CancellationTokenSource();

        new HttpRequestException().IsRecoverable(running.Token).ShouldBeTrue();
        new FormatException().IsRecoverable(running.Token).ShouldBeTrue();
        new TaskCanceledException("HttpClient timeout").IsRecoverable(running.Token).ShouldBeTrue();
    }

    [Fact]
    public void Cancellation_is_not_recoverable_once_the_caller_is_stopping()
    {
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();

        new OperationCanceledException(stopping.Token).IsRecoverable(stopping.Token).ShouldBeFalse();
        new TaskCanceledException().IsRecoverable(stopping.Token).ShouldBeFalse();
        new HttpRequestException().IsRecoverable(stopping.Token).ShouldBeTrue();
    }
}

public class MediaRulesTests
{
    private static readonly MediaDevice Phone = new("phone", "Phone", MediaDeviceKind.Phone, false);
    private static readonly MediaDevice Kitchen = new("kitchen", "Kitchen", MediaDeviceKind.Speaker, false);
    private static readonly MediaDevice Panel = new("panel", MediaState.PanelDeviceName, MediaDeviceKind.Speaker, false);

    [Fact]
    public void Music_starts_where_it_last_played_then_on_the_panel_then_anywhere()
    {
        MediaState.DeviceToStart([Phone, Kitchen, Panel], "kitchen", MediaState.PanelDeviceName).ShouldBe(Kitchen);
        // The last one has gone (switched off): the panel's own speaker.
        MediaState.DeviceToStart([Phone, Panel], "kitchen", MediaState.PanelDeviceName).ShouldBe(Panel);
        MediaState.DeviceToStart([Phone, Kitchen], null, MediaState.PanelDeviceName).ShouldBe(Phone);
        MediaState.DeviceToStart([], "kitchen", MediaState.PanelDeviceName).ShouldBeNull();
        // One already playing wins.
        MediaState.DeviceToStart([Phone, Kitchen with { Active = true }, Panel], null, MediaState.PanelDeviceName).ShouldBe(Kitchen with { Active = true });
    }

    [Theory]
    [InlineData(-10, 0)]
    [InlineData(5_000, 5_000)]
    [InlineData(99_000, 10_000)]
    public void A_seek_stays_within_the_track(int asked, int expected) =>
        MediaState.NormalizePosition(asked, new Track("Song", "Artist", "Album", null, 10_000)).ShouldBe(expected);

    [Fact]
    public void With_no_track_there_is_nowhere_to_seek_but_the_start() =>
        MediaState.NormalizePosition(5_000, null).ShouldBe(0);

    [Theory]
    [InlineData("spotify:track:abc123", MediaItemKind.Track)]
    [InlineData("spotify:album:abc123", MediaItemKind.Album)]
    [InlineData("spotify:artist:abc123", MediaItemKind.Artist)]
    [InlineData("spotify:playlist:abc123", MediaItemKind.Playlist)]
    [InlineData(MediaItem.LikedSongsUri, MediaItemKind.Playlist)]
    [InlineData("spotify:episode:abc123", null)]
    [InlineData("spotify:track:abc/../x", null)]
    [InlineData("spotify:track:", null)]
    [InlineData("spotify:track:a:b", null)]
    [InlineData("https://open.spotify.com/track/abc", null)]
    [InlineData(null, null)]
    public void Only_spotify_music_uris_name_something_to_play(string? uri, MediaItemKind? kind) =>
        MediaItem.KindOf(uri).ShouldBe(kind);
}

public class IntegrationsTests
{
    [Fact]
    public void Every_integration_has_a_distinct_id_and_name()
    {
        Integrations.All.Select(i => i.Id).ShouldBeUnique();
        Integrations.All.Select(i => i.Name).ShouldBeUnique();
        Integrations.All.ShouldAllBe(i => i.Id.Length > 0 && i.Name.Length > 0);
    }

    [Fact]
    public void Reporting_by_integration_uses_its_id_and_name()
    {
        var store = new StateStore();
        new IntegrationRegistry(store).Report(Integrations.Hue, IntegrationStatus.Ok);

        store.Current.System.Integrations.ShouldBe([new Integration("hue", "Philips Hue", IntegrationStatus.Ok, null)]);
    }
}
