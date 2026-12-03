using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hearth.Domain;
using Hearth.Infrastructure.Spotify;

namespace Hearth.Infrastructure.Tests;

// Fixtures/Spotify/browse is written by hand from Spotify's reference pages as they stood in December
// 2026 (the shapes after the February 2026 changes), with generic names, ids and image links. Unlike
// the player fixtures, these were not captured from a real account: the sign-in on hand had no
// browsing scopes. Where an app made before February 2026 may still see the old names (tracks/track),
// a fixture carries one of each.
public class SpotifyBrowseTests
{
    private static JsonElement Fixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Spotify", "browse", name))).RootElement;

    [Fact]
    public void The_library_lists_liked_songs_then_playlists_albums_and_recent_plays()
    {
        var library = SpotifyBrowseMapper.ToLibrary(Fixture("me-playlists.json"), Fixture("me-albums.json"), Fixture("recently-played.json"));

        library.Playlists.ShouldBe(
        [
            SpotifyBrowseMapper.LikedSongs,
            new MediaItem("spotify:playlist:x00000000000000000p001", MediaItemKind.Playlist, "Example Mix", "42 songs", "https://image-cdn.example/mosaic-300", null, null),
            // The count under its old name; a picture without a size is used as it is.
            new MediaItem("spotify:playlist:x00000000000000000p002", MediaItemKind.Playlist, "Old Shape", "1 song", "https://image-cdn.example/single-cover", null, null),
        ]);
        library.Albums.ShouldBe(
        [
            new MediaItem("spotify:album:x00000000000000000a001", MediaItemKind.Album, "Example Album", "Example Artist, Second Artist", "https://i.scdn.co/image/example-album-300", null, null),
        ]);
    }

    [Fact]
    public void Recent_plays_are_each_listed_once_with_the_album_or_playlist_they_came_from()
    {
        var recent = SpotifyBrowseMapper.ToRecent(Fixture("recently-played.json"));

        // The repeat of the first song is dropped; a local file can't be started, so it is left out.
        recent.Select(r => r.Title).ShouldBe(["First Song", "Second Song"]);
        recent[0].ContextUri.ShouldBe("spotify:playlist:x00000000000000000p001");
        recent[0].DurationMs.ShouldBe(201000);
        // An artist takes no starting track, so a song played from one plays alone.
        recent[1].ContextUri.ShouldBeNull();
    }

    [Fact]
    public void An_owned_playlist_lists_its_songs_without_episodes_or_gaps()
    {
        var playlist = SpotifyBrowseMapper.ToPlaylist(Fixture("playlist-owned.json")).ShouldNotBeNull();

        playlist.Item.Title.ShouldBe("Example Mix");
        playlist.Items.Select(t => t.Uri).ShouldBe(["spotify:track:x00000000000000000t001", "spotify:track:x00000000000000000t002"]);
        playlist.Items.ShouldAllBe(t => t.Kind == MediaItemKind.Track && t.ContextUri == "spotify:playlist:x00000000000000000p001");
        playlist.Items[0].ArtUrl.ShouldBe("https://i.scdn.co/image/example-album-300");
        playlist.Note.ShouldBeNull();
    }

    [Fact]
    public void A_followed_playlist_says_why_its_songs_are_missing()
    {
        var playlist = SpotifyBrowseMapper.ToPlaylist(Fixture("playlist-followed.json")).ShouldNotBeNull();

        playlist.Item.Uri.ShouldBe("spotify:playlist:x00000000000000000p003");
        playlist.Item.Subtitle.ShouldBe("Playlist");
        playlist.Items.ShouldBeEmpty();
        playlist.Note.ShouldBe(MediaDetail.NotOwnedNote);
    }

    [Fact]
    public void An_album_lists_its_tracks_with_the_albums_picture()
    {
        var album = SpotifyBrowseMapper.ToAlbum(Fixture("album.json")).ShouldNotBeNull();

        album.Item.ArtUrl.ShouldBe("https://i.scdn.co/image/example-album-300");
        album.Items.Select(t => (t.Title, t.Subtitle, t.ArtUrl, t.DurationMs, t.ContextUri)).ShouldBe(
        [
            ("First Song", "Example Artist", "https://i.scdn.co/image/example-album-300", 201000, "spotify:album:x00000000000000000a001"),
            ("Second Song", "Example Artist", "https://i.scdn.co/image/example-album-300", 187000, "spotify:album:x00000000000000000a001"),
        ]);
        album.Note.ShouldBeNull();
    }

    [Fact]
    public void An_artist_opens_to_its_albums()
    {
        var artist = SpotifyBrowseMapper.ToArtist(Fixture("artist.json"), Fixture("artist-albums.json")).ShouldNotBeNull();

        artist.Item.ShouldBe(new MediaItem("spotify:artist:x00000000000000000r001", MediaItemKind.Artist, "Example Artist", "Artist", "https://i.scdn.co/image/example-artist-320", null, null));
        artist.Items.Select(a => a.Title).ShouldBe(["Example Album", "Example Single"]);
        artist.Items.ShouldAllBe(a => a.Kind == MediaItemKind.Album);
    }

    [Fact]
    public void Liked_songs_say_when_only_the_newest_are_shown()
    {
        var liked = SpotifyBrowseMapper.ToLikedSongs(Fixture("me-tracks.json"));

        liked.Item.Uri.ShouldBe(MediaItem.LikedSongsUri);
        liked.Item.Subtitle.ShouldBe("120 songs");
        liked.Items.Count.ShouldBe(2);
        liked.Items.ShouldAllBe(t => t.ContextUri == MediaItem.LikedSongsUri);
        liked.Note.ShouldNotBeNull().ShouldContain("2 newest");
    }

    [Fact]
    public void Search_results_skip_the_nulls_Spotify_sometimes_returns()
    {
        var results = SpotifyBrowseMapper.ToSearchResults(Fixture("search.json"));

        results.Tracks.ShouldHaveSingleItem().ContextUri.ShouldBe("spotify:album:x00000000000000000a001");
        results.Artists.ShouldHaveSingleItem().ArtUrl.ShouldBeNull();
        // Only a 64 px picture: the largest there is.
        results.Albums.ShouldHaveSingleItem().ArtUrl.ShouldBe("https://i.scdn.co/image/example-album-64");
        results.Playlists.ShouldHaveSingleItem().Subtitle.ShouldBe("1 song");
    }

    [Fact]
    public void Search_asks_for_the_most_a_development_mode_app_may_have()
    {
        SpotifyBrowseMapper.SearchPath("low tide & co").ShouldBe("search?q=low%20tide%20%26%20co&type=track,album,artist,playlist&limit=10");
    }

    [Theory]
    [InlineData("spotify:playlist:abc", "playlists/abc?additional_types=track")]
    [InlineData("spotify:album:abc", "albums/abc")]
    [InlineData("spotify:artist:abc", "artists/abc")]
    [InlineData(MediaItem.LikedSongsUri, "me/tracks?limit=50")]
    [InlineData("spotify:track:abc", null)]
    public void Each_kind_opens_from_its_own_endpoint(string uri, string? path) =>
        SpotifyBrowseMapper.CollectionPath(uri).ShouldBe(path);

    [Fact]
    public void An_album_or_playlist_plays_as_a_context_from_the_chosen_track()
    {
        Body(SpotifyBrowseMapper.PlayBody("spotify:album:a1", "spotify:track:t2", []))
            .ShouldBe("""{"context_uri":"spotify:album:a1","offset":{"uri":"spotify:track:t2"}}""");
        Body(SpotifyBrowseMapper.PlayBody("spotify:playlist:p1", null, [])).ShouldBe("""{"context_uri":"spotify:playlist:p1"}""");
    }

    [Fact]
    public void Liked_songs_play_as_a_list_of_tracks()
    {
        string[] liked = ["spotify:track:t1", "spotify:track:t2"];

        Body(SpotifyBrowseMapper.PlayBody(MediaItem.LikedSongsUri, "spotify:track:t2", liked))
            .ShouldBe("""{"uris":["spotify:track:t1","spotify:track:t2"],"offset":{"uri":"spotify:track:t2"}}""");
        Body(SpotifyBrowseMapper.PlayBody(MediaItem.LikedSongsUri, null, liked)).ShouldBe("""{"uris":["spotify:track:t1","spotify:track:t2"]}""");
        // No longer among the newest liked: it plays on its own.
        Body(SpotifyBrowseMapper.PlayBody(MediaItem.LikedSongsUri, "spotify:track:t9", liked)).ShouldBe("""{"uris":["spotify:track:t9"]}""");
        SpotifyBrowseMapper.PlayBody(MediaItem.LikedSongsUri, null, []).ShouldBeNull();
    }

    [Fact]
    public void An_artist_plays_as_a_context_but_a_track_chosen_within_it_plays_alone()
    {
        Body(SpotifyBrowseMapper.PlayBody("spotify:artist:r1", null, [])).ShouldBe("""{"context_uri":"spotify:artist:r1"}""");
        Body(SpotifyBrowseMapper.PlayBody("spotify:artist:r1", "spotify:track:t1", [])).ShouldBe("""{"uris":["spotify:track:t1"]}""");
        Body(SpotifyBrowseMapper.PlayBody(null, "spotify:track:t1", [])).ShouldBe("""{"uris":["spotify:track:t1"]}""");
    }

    [Fact]
    public void Nothing_playable_gives_no_body()
    {
        SpotifyBrowseMapper.PlayBody(null, null, []).ShouldBeNull();
        SpotifyBrowseMapper.PlayBody("spotify:album:a1", "spotify:album:a2", []).ShouldBeNull();
        SpotifyBrowseMapper.PlayBody("spotify:show:s1", null, []).ShouldBeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"status":403,"message":"Insufficient client scope"}}""", true)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"status":403,"message":"Permissions missing"}}""", true)]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":{"status":401,"message":"Permissions missing"}}""", true)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"status":403,"message":"Forbidden"}}""", false)]
    [InlineData(HttpStatusCode.Forbidden, "not json", false)]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"status":404,"message":"Insufficient client scope"}}""", false)]
    public void A_refusal_for_a_missing_scope_is_told_apart_from_other_refusals(HttpStatusCode status, string body, bool missing) =>
        SpotifyBrowseMapper.IsMissingScope(status, body).ShouldBe(missing);

    [Fact]
    public void A_sign_in_from_before_browsing_lacks_its_scopes()
    {
        SpotifyBrowseMapper.MissingScopes("user-read-playback-state user-modify-playback-state").ShouldBe(SpotifyBrowseMapper.BrowseScopes);
        SpotifyBrowseMapper.MissingScopes("user-read-playback-state user-modify-playback-state " + string.Join(' ', SpotifyBrowseMapper.BrowseScopes)).ShouldBeEmpty();
    }

    [Fact]
    public void The_cache_forgets_answers_when_they_expire_and_when_it_is_full()
    {
        var cache = new BrowseCache();
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        cache.Set("library", "answer", now, TimeSpan.FromMinutes(2));

        cache.TryGet<string>("library", now.AddMinutes(1), out var kept).ShouldBeTrue();
        kept.ShouldBe("answer");
        cache.TryGet<string>("library", now.AddMinutes(2), out _).ShouldBeFalse();

        for (var i = 0; i < BrowseCache.Capacity + 10; i++)
        {
            cache.Set($"search:{i}", "found", now, TimeSpan.FromMinutes(5 + i));
        }

        cache.Count.ShouldBe(BrowseCache.Capacity);
        // The newest stays; the soonest to expire went first.
        cache.TryGet<string>($"search:{BrowseCache.Capacity + 9}", now, out _).ShouldBeTrue();
        cache.TryGet<string>("search:0", now, out _).ShouldBeFalse();
    }

    private static string Body(JsonObject? body) => body.ShouldNotBeNull().ToJsonString();
}
