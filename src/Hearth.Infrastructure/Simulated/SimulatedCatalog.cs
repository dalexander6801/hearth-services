using Hearth.Domain;

namespace Hearth.Infrastructure.Simulated;

/// <summary>
/// The made-up music the simulated player plays and browses: a few artists, their albums, some
/// playlists and Liked Songs. Every name is invented. URIs are shaped like Spotify's, so the panel
/// treats them exactly like real ones.
/// </summary>
internal static class SimulatedCatalog
{
    internal sealed record Album(string Uri, string Title, string Artist, string ArtistUri, IReadOnlyList<Track> Tracks);

    /// <param name="Owned">False for a playlist the account only follows: like Spotify, its songs aren't listed, but it plays.</param>
    internal sealed record Playlist(string Uri, string Title, IReadOnlyList<Track> Tracks, bool Owned);

    public static IReadOnlyList<Album> Albums { get; } =
    [
        NewAlbum("Harbour Songs", "The Low Tide", ("Paper Lanterns", 214_000), ("Last Train Home", 228_000), ("Salt Wind", 196_000), ("Lighthouse Keeper", 251_000)),
        NewAlbum("Night Maps", "Marlowe Quartet", ("Slow Orbit", 187_000), ("Blue Hour", 302_000), ("Streetlight Waltz", 219_000)),
        NewAlbum("Small Hours", "Ida Fenn", ("Copper Morning", 242_000), ("Kettle Steam", 176_000), ("Window Seat", 208_000)),
        NewAlbum("Glass Garden", "Northfield", ("Glass Garden", 203_000), ("Fern Light", 233_000), ("Under Glass", 190_000)),
    ];

    /// <summary>What plays when the simulated player starts: the tracks it has always cycled through.</summary>
    public static Playlist Evening { get; } = NewPlaylist("Evening", owned: true, "Paper Lanterns", "Slow Orbit", "Copper Morning", "Glass Garden", "Last Train Home");

    public static IReadOnlyList<Playlist> Playlists { get; } =
    [
        Evening,
        NewPlaylist("Kitchen Radio", owned: true, "Kettle Steam", "Salt Wind", "Streetlight Waltz", "Fern Light", "Window Seat", "Blue Hour"),
        NewPlaylist("Focus", owned: true, "Blue Hour", "Under Glass", "Slow Orbit", "Lighthouse Keeper"),
        NewPlaylist("Shared Mix", owned: false, "Copper Morning", "Fern Light", "Paper Lanterns"),
    ];

    public static Playlist LikedSongs { get; } = new(MediaItem.LikedSongsUri, "Liked Songs", [.. new[] { "Window Seat", "Paper Lanterns", "Blue Hour", "Glass Garden", "Salt Wind" }.Select(TrackNamed)], Owned: true);

    /// <summary>Recently played, newest first.</summary>
    public static IReadOnlyList<(Track Track, string ContextUri)> Recent { get; } =
    [
        (TrackNamed("Copper Morning"), Evening.Uri),
        (TrackNamed("Fern Light"), Albums[3].Uri),
        (TrackNamed("Kettle Steam"), Playlists[1].Uri),
        (TrackNamed("Blue Hour"), Albums[1].Uri),
    ];

    public static Track? FindTrack(string? uri) => Albums.SelectMany(a => a.Tracks).FirstOrDefault(t => t.Uri == uri);

    /// <summary>
    /// What plays, in order, for a context: an album's or playlist's tracks, Liked Songs, or every
    /// track of an artist. Null for an unknown context.
    /// </summary>
    public static IReadOnlyList<Track>? TracksOf(string contextUri)
    {
        return contextUri == LikedSongs.Uri ? LikedSongs.Tracks
            : Albums.FirstOrDefault(a => a.Uri == contextUri)?.Tracks
            ?? Playlists.FirstOrDefault(p => p.Uri == contextUri)?.Tracks
            ?? (Albums.Where(a => a.ArtistUri == contextUri).SelectMany(a => a.Tracks).ToList() is { Count: > 0 } byArtist ? byArtist : null);
    }

    public static MediaLibrary Library() => new(
        [ItemFor(LikedSongs), .. Playlists.Select(ItemFor)],
        [.. Albums.Select(ItemFor)],
        [.. Recent.Select(r => ItemFor(r.Track, r.ContextUri))]);

    public static MediaDetail? Collection(string uri)
    {
        if (Albums.FirstOrDefault(a => a.Uri == uri) is { } album)
        {
            return new MediaDetail(ItemFor(album), [.. album.Tracks.Select(t => ItemFor(t, album.Uri))], null);
        }

        if ((uri == LikedSongs.Uri ? LikedSongs : Playlists.FirstOrDefault(p => p.Uri == uri)) is { } playlist)
        {
            return playlist.Owned
                ? new MediaDetail(ItemFor(playlist), [.. playlist.Tracks.Select(t => ItemFor(t, playlist.Uri))], null)
                : new MediaDetail(ItemFor(playlist), [], MediaDetail.NotOwnedNote);
        }

        var albums = Albums.Where(a => a.ArtistUri == uri).ToList();
        return albums.Count == 0 ? null : new MediaDetail(ArtistItem(albums[0]), [.. albums.Select(ItemFor)], null);
    }

    public static MediaSearchResults Search(string query)
    {
        bool Matches(string text) => text.Contains(query, StringComparison.CurrentCultureIgnoreCase);
        var tracks = Albums.SelectMany(a => a.Tracks.Select(t => (Track: t, Album: a))).Where(x => Matches(x.Track.Title) || Matches(x.Track.Artist));
        return new MediaSearchResults(
            [.. tracks.Take(MediaSearchResults.PerKind).Select(x => ItemFor(x.Track, x.Album.Uri))],
            [.. Albums.Where(a => Matches(a.Title) || Matches(a.Artist)).Take(MediaSearchResults.PerKind).Select(ItemFor)],
            [.. Albums.Where(a => Matches(a.Artist)).DistinctBy(a => a.ArtistUri).Take(MediaSearchResults.PerKind).Select(ArtistItem)],
            [.. Playlists.Where(p => Matches(p.Title) || p.Tracks.Any(t => Matches(t.Artist))).Take(MediaSearchResults.PerKind).Select(ItemFor)]);
    }

    private static MediaItem ItemFor(Track track, string? contextUri) =>
        new(track.Uri!, MediaItemKind.Track, track.Title, track.Artist, null, track.DurationMs, contextUri);

    private static MediaItem ItemFor(Album album) => new(album.Uri, MediaItemKind.Album, album.Title, album.Artist, null, null, null);

    private static MediaItem ItemFor(Playlist playlist) =>
        new(playlist.Uri, MediaItemKind.Playlist, playlist.Title, Songs(playlist.Tracks.Count), null, null, null);

    private static MediaItem ArtistItem(Album album) => new(album.ArtistUri, MediaItemKind.Artist, album.Artist, "Artist", null, null, null);

    private static string Songs(int count) => count == 1 ? "1 song" : $"{count} songs";

    private static Album NewAlbum(string title, string artist, params (string Title, int DurationMs)[] tracks) =>
        new(Uri("album", title), title, artist, Uri("artist", artist), [.. tracks.Select(t => new Track(t.Title, artist, title, null, t.DurationMs, Uri("track", t.Title)))]);

    private static Playlist NewPlaylist(string title, bool owned, params string[] tracks) =>
        new(Uri("playlist", title), title, [.. tracks.Select(TrackNamed)], owned);

    private static Track TrackNamed(string title) => Albums.SelectMany(a => a.Tracks).Single(t => t.Title == title);

    /// <summary>A Spotify-shaped URI from a name: <c>spotify:album:simharboursongs</c>.</summary>
    private static string Uri(string kind, string name) => $"spotify:{kind}:sim{string.Concat(name.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant()}";
}
