using System.Text.Json;
using Hearth.Domain;
using Hearth.Infrastructure.Spotify;

namespace Hearth.Infrastructure.Tests;

// Fixtures/Spotify comes from a real account on 2026-12-01, with names, ids and image links made
// generic. player-episode-paused.json is a real GET /me/player?additional_types=track,episode with a
// podcast paused on a PC. player-track-playing.json is that same response with its item swapped for a
// real track object from the account's saved tracks, since nothing was playing music at the time.
public class SpotifyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 23, 0, 0, TimeSpan.Zero);

    private static JsonElement Fixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Spotify", name))).RootElement;

    private static IReadOnlyList<MediaDevice> Devices() => SpotifyMapper.ToDevices(Fixture("devices.json"));

    [Fact]
    public void Devices_map_to_speakers_the_panel_can_play_on()
    {
        Devices().ShouldBe(
        [
            new MediaDevice("x000000000000000000000000000000000000001", "Desk PC", MediaDeviceKind.Computer, false),
            new MediaDevice("00000000-0000-4000-8000-000000000001_amzn_1", "Kitchen speaker", MediaDeviceKind.Speaker, false),
        ]);
    }

    [Fact]
    public void Restricted_devices_and_devices_without_an_id_are_left_out()
    {
        var json = JsonDocument.Parse("""
            { "devices": [
              { "id": "a", "is_active": true, "is_restricted": true, "name": "Locked", "type": "Speaker" },
              { "id": null, "is_active": false, "is_restricted": false, "name": "No id", "type": "Speaker" },
              { "id": "b", "is_active": false, "is_restricted": false, "name": "Lounge", "type": "CastAudio" }
            ] }
            """).RootElement;

        SpotifyMapper.ToDevices(json).ShouldBe([new MediaDevice("b", "Lounge", MediaDeviceKind.Speaker, false)]);
    }

    [Fact]
    public void A_playing_track_maps_to_the_media_slice()
    {
        var media = SpotifyMapper.ToMediaState(Fixture("player-track-playing.json"), Devices(), HomeState.Empty.Media, Now);

        media.IsPlaying.ShouldBeTrue();
        media.Track.ShouldNotBeNull();
        media.Track.Title.ShouldBe("Example Track");
        media.Track.Artist.ShouldBe("Example Artist");
        media.Track.Album.ShouldBe("Example Album");
        media.Track.ArtUrl.ShouldBe("https://i.scdn.co/image/example-album-640");
        media.Track.DurationMs.ShouldBeGreaterThan(0);
        media.ProgressMs.ShouldBe(61234);
        media.ProgressAt.ShouldBe(Now);
        media.Volume.ShouldBe(89);
        media.Repeat.ShouldBe(RepeatMode.Off);
        media.Devices.Single(d => d.Active).Name.ShouldBe("Desk PC");
        media.Disallowed.ShouldBe([MediaAction.Play]);
        media.Track.Uri.ShouldStartWith("spotify:track:");
        media.ContextUri.ShouldBe("spotify:playlist:x000000000000000000004");
    }

    [Theory]
    [InlineData("spotify:album:abc123", "spotify:album:abc123")]
    [InlineData("spotify:playlist:abc123", "spotify:playlist:abc123")]
    [InlineData("spotify:artist:abc123", "spotify:artist:abc123")]
    [InlineData("spotify:user:someone:collection", MediaItem.LikedSongsUri)]
    [InlineData("spotify:show:abc123", null)]
    [InlineData(null, null)]
    public void The_players_context_is_named_as_the_browser_names_it(string? context, string? expected) =>
        SpotifyMapper.ToContextUri(context).ShouldBe(expected);

    [Fact]
    public void A_podcast_episode_shows_its_show_in_place_of_the_artist()
    {
        var media = SpotifyMapper.ToMediaState(Fixture("player-episode-paused.json"), Devices(), HomeState.Empty.Media, Now);

        media.IsPlaying.ShouldBeFalse();
        media.Track.ShouldNotBeNull();
        media.Track.Title.ShouldBe("Example Episode");
        media.Track.Artist.ShouldBe("Example Show");
        media.Track.Album.ShouldBe("Podcast");
        media.Track.ArtUrl.ShouldBe("https://i.scdn.co/image/example-episode-640");
        // The real response disallowed pausing (it was already paused) and going back within the episode.
        media.Disallowed.ShouldBe([MediaAction.Pause, MediaAction.Previous]);
    }

    [Fact]
    public void Nothing_active_keeps_the_speakers_and_the_volume()
    {
        var before = SpotifyMapper.ToMediaState(Fixture("player-track-playing.json"), Devices(), HomeState.Empty.Media, Now);

        var media = SpotifyMapper.ToMediaState(null, Devices(), before, Now.AddSeconds(5));

        media.IsPlaying.ShouldBeFalse();
        media.Track.ShouldBeNull();
        media.Volume.ShouldBe(89);
        media.Devices.Count.ShouldBe(2);
        media.Devices.ShouldAllBe(d => !d.Active);
        media.Disallowed.ShouldBeEmpty();
    }

    [Fact]
    public void Repeat_states_map_to_the_panels_names()
    {
        static RepeatMode Repeat(string state) => SpotifyMapper.ToMediaState(
            JsonDocument.Parse($$"""{ "is_playing": false, "repeat_state": "{{state}}" }""").RootElement, [], HomeState.Empty.Media, Now).Repeat;

        Repeat("off").ShouldBe(RepeatMode.Off);
        Repeat("context").ShouldBe(RepeatMode.All);
        Repeat("track").ShouldBe(RepeatMode.One);
    }

    [Fact]
    public void A_poll_that_says_nothing_new_leaves_the_slice_as_it_was()
    {
        var first = SpotifyMapper.ToMediaState(Fixture("player-track-playing.json"), Devices(), HomeState.Empty.Media, Now);
        var player = Fixture("player-track-playing.json");

        // A second later Spotify reports the position one second on: the same as the panel's own clock.
        var later = Now.AddSeconds(1);
        var next = SpotifyMapper.ToMediaState(player, Devices(), first, later) with { ProgressMs = 62234 };
        SpotifyMapper.Settle(first, next, later, SpotifyMapper.ProgressTolerance).ShouldBeSameAs(first);

        // Someone seeks: the position jumps, so the slice is replaced.
        var seeked = next with { ProgressMs = 120_000 };
        SpotifyMapper.Settle(first, seeked, later, SpotifyMapper.ProgressTolerance).ShouldNotBeSameAs(first);

        // A pause is news even with the position unchanged.
        var paused = next with { IsPlaying = false };
        SpotifyMapper.Settle(first, paused, later, SpotifyMapper.ProgressTolerance).IsPlaying.ShouldBeFalse();
    }

    [Fact]
    public void Settling_keeps_the_previous_lists_when_their_contents_match()
    {
        var first = SpotifyMapper.ToMediaState(Fixture("player-track-playing.json"), Devices(), HomeState.Empty.Media, Now);
        var louder = SpotifyMapper.ToMediaState(Fixture("player-track-playing.json"), Devices(), first, Now) with { Volume = 95 };

        var settled = SpotifyMapper.Settle(first, louder, Now, SpotifyMapper.ProgressTolerance);

        settled.Volume.ShouldBe(95);
        settled.Devices.ShouldBeSameAs(first.Devices);
        settled.Disallowed.ShouldBeSameAs(first.Disallowed);
    }

    [Fact]
    public void A_refresh_token_Spotify_replaced_is_used_until_the_configured_one_changes()
    {
        var saved = SpotifyTokens.SavedTokenJson("configured-1", "rotated-1");

        SpotifyTokens.ChooseRefreshToken("configured-1", saved).ShouldBe("rotated-1");
        // Signed in again: the new configured token wins over the old rotated one.
        SpotifyTokens.ChooseRefreshToken("configured-2", saved).ShouldBe("configured-2");
        SpotifyTokens.ChooseRefreshToken("configured-1", null).ShouldBe("configured-1");
        SpotifyTokens.ChooseRefreshToken("configured-1", "not json").ShouldBe("configured-1");
        saved.ShouldNotContain("configured-1");
    }

    [Fact]
    public void The_sign_in_warns_two_weeks_before_its_six_months_run_out()
    {
        var authorized = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        SpotifyTokens.ExpiryNotice(null, Now).ShouldBeNull();
        SpotifyTokens.ExpiryNotice(authorized, authorized.AddDays(100)).ShouldBeNull();
        SpotifyTokens.ExpiryNotice(authorized, authorized.AddDays(175)).ShouldBe("Spotify sign-in expires in 7 days. Run deploy/spotify-auth.ps1 on the PC.");
        SpotifyTokens.ExpiryNotice(authorized, authorized.AddDays(200)).ShouldBe("Spotify sign-in has expired. Run deploy/spotify-auth.ps1 on the PC.");
    }
}
