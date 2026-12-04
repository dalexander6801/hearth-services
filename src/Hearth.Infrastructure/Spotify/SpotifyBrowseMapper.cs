using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hearth.Domain;
using static Hearth.Infrastructure.Spotify.SpotifyMapper;

namespace Hearth.Infrastructure.Spotify;

/// <summary>
/// Spotify Web API responses to the music browser's records, and the request bodies for playing what
/// was chosen. Pure, so it can be tested against captured responses.
///
/// Written for a Development-mode app under the rules Spotify applied from February 2026
/// (https://developer.spotify.com/documentation/web-api/references/changes/february-2026):
/// <list type="bullet">
/// <item>Search returns at most 10 of each kind (was 50).</item>
/// <item>A playlist's songs are listed only for playlists the account owns or collaborates on; others
/// give their name and picture but no items. Playing them by context URI still works.</item>
/// <item>Playlist objects call their song list <c>items</c> (was <c>tracks</c>), and each entry's song
/// <c>item</c> (was <c>track</c>). Apps created before February 2026 may still get the old names, so
/// both are read.</item>
/// <item>Artist top tracks, batch lookups and browse categories are gone; an artist opens to its albums
/// (at most 10 per request now).</item>
/// <item>Liked Songs has no documented context URI, so it plays as a list of track URIs.</item>
/// </list>
/// </summary>
internal static class SpotifyBrowseMapper
{
    /// <summary>
    /// The scopes the browser needs on top of the player's: playlists (private and collaborative),
    /// saved albums and liked songs, and recent plays. deploy/spotify-auth.ps1 asks for exactly these.
    /// Search, albums and artists need none.
    /// </summary>
    public static IReadOnlyList<string> BrowseScopes { get; } =
        ["playlist-read-private", "playlist-read-collaborative", "user-library-read", "user-read-recently-played"];

    /// <summary>Page sizes are each endpoint's maximum, so one request per list.</summary>
    public const string PlaylistsPath = "me/playlists?limit=50";

    public const string SavedAlbumsPath = "me/albums?limit=50";

    public const string LikedSongsPath = "me/tracks?limit=50";

    public const string RecentPath = "me/player/recently-played?limit=50";

    /// <summary>How many recent tracks the library shows, each once.</summary>
    public const int RecentCount = 20;

    /// <summary>The smallest picture at least this wide; Spotify usually lists 640, 300 and 64 px.</summary>
    public const int ArtMinWidth = 200;

    /// <summary>The API path that opens <paramref name="uri"/>, or null for a URI the browser can't open (a track).</summary>
    public static string? CollectionPath(string uri)
    {
        if (uri == MediaItem.LikedSongsUri)
        {
            return LikedSongsPath;
        }

        var id = Uri.EscapeDataString(uri.Split(':')[^1]);
        return MediaItem.KindOf(uri) switch
        {
            // The playlist with its first 100 entries (owned playlists only; see the class notes).
            MediaItemKind.Playlist => $"playlists/{id}?additional_types=track",
            MediaItemKind.Album => $"albums/{id}",
            MediaItemKind.Artist => $"artists/{id}",
            _ => null,
        };
    }

    /// <summary>An artist's albums and singles; 10 is the most a Development-mode app may ask for.</summary>
    public static string ArtistAlbumsPath(string artistUri) =>
        $"artists/{Uri.EscapeDataString(artistUri.Split(':')[^1])}/albums?include_groups=album,single&limit=10";

    public static string SearchPath(string query) =>
        $"search?q={Uri.EscapeDataString(query)}&type=track,album,artist,playlist&limit={MediaSearchResults.PerKind}";

    /// <summary>Which of <see cref="BrowseScopes"/> a sign-in with <paramref name="granted"/> (space-separated) lacks.</summary>
    public static IReadOnlyList<string> MissingScopes(string? granted) => MissingScopes(granted, BrowseScopes);

    /// <summary>Which of <paramref name="needed"/> a sign-in with <paramref name="granted"/> (space-separated) lacks.</summary>
    public static IReadOnlyList<string> MissingScopes(string? granted, IReadOnlyList<string> needed)
    {
        var have = (granted ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return [.. needed.Where(s => !have.Contains(s, StringComparer.Ordinal))];
    }

    /// <summary>
    /// Whether a refusal means the sign-in lacks a scope: a 401 that survived a fresh access token, or a
    /// 403 whose message says so ("Insufficient client scope", "Permissions missing"). A 403 for a
    /// playlist the account doesn't own, or a user who isn't on the app's allowlist, is something else.
    /// </summary>
    public static bool IsMissingScope(HttpStatusCode status, string? body)
    {
        if (status == HttpStatusCode.Unauthorized)
        {
            return true;
        }

        if (status != HttpStatusCode.Forbidden || string.IsNullOrEmpty(body))
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(body);
            var message = json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                ? Text(error, "message") ?? ""
                : "";
            return message.Contains("scope", StringComparison.OrdinalIgnoreCase) || message.Contains("permission", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Liked Songs first, then the account's playlists, saved albums and recent plays.</summary>
    public static MediaLibrary ToLibrary(JsonElement playlists, JsonElement albums, JsonElement recent) =>
        new([LikedSongs, .. Entries(playlists).Select(ToPlaylistItem).OfType<MediaItem>()],
            [.. Entries(albums).Select(e => Object(e, "album")).OfType<JsonElement>().Select(ToAlbumItem).OfType<MediaItem>()],
            ToRecent(recent));

    /// <summary>What Liked Songs looks like in the library; Spotify has no picture for it.</summary>
    public static MediaItem LikedSongs { get; } = new(MediaItem.LikedSongsUri, MediaItemKind.Playlist, "Liked Songs", "Songs you liked", null, null, null);

    /// <summary>Recently played tracks, newest first, each once, with the album or playlist they were played from.</summary>
    public static IReadOnlyList<MediaItem> ToRecent(JsonElement root) =>
        [.. Entries(root)
            .Select(e => Object(e, "track") is { } track
                ? ToTrackItem(track, Object(e, "context") is { } context && MediaItem.KindOf(Text(context, "uri")) is MediaItemKind.Album or MediaItemKind.Playlist ? Text(context, "uri") : null)
                : null)
            .OfType<MediaItem>()
            .DistinctBy(i => i.Uri)
            .Take(RecentCount)];

    /// <summary>The tracks of Liked Songs (newest first), from <c>GET /me/tracks</c>.</summary>
    public static MediaDetail ToLikedSongs(JsonElement root)
    {
        var tracks = Entries(root).Select(e => Object(e, "track")).OfType<JsonElement>().Select(t => ToTrackItem(t, MediaItem.LikedSongsUri)).OfType<MediaItem>().ToList();
        var total = Total(root) ?? tracks.Count;
        return new MediaDetail(LikedSongs with { Subtitle = Songs(total) }, tracks,
            total > tracks.Count ? $"Showing your {tracks.Count} newest liked songs; Play plays these." : null);
    }

    /// <summary>
    /// A playlist from <c>GET /playlists/{id}</c>: its first page of songs when Spotify lists them (owned
    /// or collaborative playlists), otherwise none, with <see cref="MediaDetail.NotOwnedNote"/>.
    /// Local files and episodes are left out, since they can't be started by URI.
    /// </summary>
    public static MediaDetail? ToPlaylist(JsonElement root)
    {
        if (ToPlaylistItem(root) is not { } playlist)
        {
            return null;
        }

        var page = Object(root, "items") ?? Object(root, "tracks");
        var listed = page is { } p && p.TryGetProperty("items", out var entries) && entries.ValueKind == JsonValueKind.Array;
        var entryList = page is { } withEntries ? Entries(withEntries) : [];
        var tracks = entryList
            .Select(e => Object(e, "item") ?? Object(e, "track"))
            .OfType<JsonElement>()
            .Select(t => ToTrackItem(t, playlist.Uri))
            .OfType<MediaItem>()
            .ToList();
        var total = page is { } counted ? Total(counted) : null;
        var note = !listed || (entryList.Count == 0 && total > 0) ? MediaDetail.NotOwnedNote
            : total > entryList.Count ? $"Showing the first {entryList.Count} songs; Play plays them all."
            : null;
        return new MediaDetail(playlist, tracks, note);
    }

    /// <summary>An album from <c>GET /albums/{id}</c>, with its tracks (which carry no pictures of their own).</summary>
    public static MediaDetail? ToAlbum(JsonElement root)
    {
        if (ToAlbumItem(root) is not { } album)
        {
            return null;
        }

        var page = Object(root, "tracks");
        var tracks = page is { } p
            ? Entries(p).Select(t => ToTrackItem(t, album.Uri, album.ArtUrl)).OfType<MediaItem>().ToList()
            : [];
        var total = page is { } counted ? Total(counted) : null;
        return new MediaDetail(album, tracks, total > tracks.Count ? $"Showing the first {tracks.Count} songs; Play plays them all." : null);
    }

    /// <summary>An artist from <c>GET /artists/{id}</c>, opened to its albums from <c>GET /artists/{id}/albums</c>.</summary>
    public static MediaDetail? ToArtist(JsonElement artist, JsonElement albums) =>
        ToArtistItem(artist) is { } item
            ? new MediaDetail(item, [.. Entries(albums).Select(ToAlbumItem).OfType<MediaItem>()], null)
            : null;

    /// <summary>Results from <c>GET /search</c>. Spotify sometimes puts nulls among the playlists; they are skipped.</summary>
    public static MediaSearchResults ToSearchResults(JsonElement root)
    {
        IEnumerable<JsonElement> Found(string kind) => Object(root, kind) is { } page ? Entries(page) : [];
        return new MediaSearchResults(
            [.. Found("tracks").Select(t => ToTrackItem(t, Object(t, "album") is { } album ? Text(album, "uri") : null)).OfType<MediaItem>()],
            [.. Found("albums").Select(ToAlbumItem).OfType<MediaItem>()],
            [.. Found("artists").Select(ToArtistItem).OfType<MediaItem>()],
            [.. Found("playlists").Select(ToPlaylistItem).OfType<MediaItem>()]);
    }

    /// <summary>
    /// The body for <c>PUT /me/player/play</c>, or null when the choice can't be played:
    /// <list type="bullet">
    /// <item>An album or playlist plays as its context, from <paramref name="trackUri"/> when one is given.</item>
    /// <item>An artist plays as its context; Spotify takes no starting track for one, so a track chosen within it plays alone.</item>
    /// <item>Liked Songs plays as the list <paramref name="likedTrackUris"/>, from the chosen track.</item>
    /// <item>A track with no context plays alone.</item>
    /// </list>
    /// </summary>
    public static JsonObject? PlayBody(string? contextUri, string? trackUri, IReadOnlyList<string> likedTrackUris)
    {
        ArgumentNullException.ThrowIfNull(likedTrackUris);
        if (trackUri is not null && MediaItem.KindOf(trackUri) != MediaItemKind.Track)
        {
            return null;
        }

        JsonObject Alone(string track) => new() { ["uris"] = new JsonArray(track) };
        JsonObject From(string track) => new() { ["uri"] = track };

        if (contextUri is null)
        {
            return trackUri is null ? null : Alone(trackUri);
        }

        if (contextUri == MediaItem.LikedSongsUri)
        {
            if (trackUri is not null && !likedTrackUris.Contains(trackUri))
            {
                return Alone(trackUri);
            }

            if (likedTrackUris.Count == 0)
            {
                return null;
            }

            var body = new JsonObject { ["uris"] = new JsonArray([.. likedTrackUris.Select(u => (JsonNode)JsonValue.Create(u))]) };
            if (trackUri is not null)
            {
                body["offset"] = From(trackUri);
            }

            return body;
        }

        switch (MediaItem.KindOf(contextUri))
        {
            case MediaItemKind.Album or MediaItemKind.Playlist:
                var context = new JsonObject { ["context_uri"] = contextUri };
                if (trackUri is not null)
                {
                    context["offset"] = From(trackUri);
                }

                return context;
            case MediaItemKind.Artist:
                return trackUri is null ? new JsonObject { ["context_uri"] = contextUri } : Alone(trackUri);
            default:
                return null;
        }
    }

    internal static MediaItem? ToTrackItem(JsonElement track, string? contextUri, string? artUrl = null)
    {
        if (track.ValueKind != JsonValueKind.Object || Text(track, "uri") is not { } uri || MediaItem.KindOf(uri) != MediaItemKind.Track)
        {
            return null;
        }

        var art = Object(track, "album") is { } album ? SmallArt(album) : null;
        var duration = track.TryGetProperty("duration_ms", out var ms) && ms.ValueKind == JsonValueKind.Number ? ms.GetInt32() : (int?)null;
        return new MediaItem(uri, MediaItemKind.Track, Text(track, "name") ?? "", Artists(track), art ?? artUrl, duration, contextUri);
    }

    private static MediaItem? ToAlbumItem(JsonElement album) =>
        album.ValueKind == JsonValueKind.Object && Text(album, "uri") is { } uri && MediaItem.KindOf(uri) == MediaItemKind.Album
            ? new MediaItem(uri, MediaItemKind.Album, Text(album, "name") ?? "", Artists(album), SmallArt(album), null, null)
            : null;

    private static MediaItem? ToArtistItem(JsonElement artist) =>
        artist.ValueKind == JsonValueKind.Object && Text(artist, "uri") is { } uri && MediaItem.KindOf(uri) == MediaItemKind.Artist
            ? new MediaItem(uri, MediaItemKind.Artist, Text(artist, "name") ?? "", "Artist", SmallArt(artist), null, null)
            : null;

    /// <summary>A playlist; its song count is under <c>items.total</c> now, <c>tracks.total</c> before February 2026.</summary>
    private static MediaItem? ToPlaylistItem(JsonElement playlist)
    {
        if (playlist.ValueKind != JsonValueKind.Object || Text(playlist, "uri") is not { } uri || MediaItem.KindOf(uri) != MediaItemKind.Playlist)
        {
            return null;
        }

        var total = (Object(playlist, "items") ?? Object(playlist, "tracks")) is { } page ? Total(page) : null;
        return new MediaItem(uri, MediaItemKind.Playlist, Text(playlist, "name") ?? "", total is { } n ? Songs(n) : "Playlist", SmallArt(playlist), null, null);
    }

    /// <summary>
    /// The smallest picture at least <see cref="ArtMinWidth"/> wide, else the largest there is. Playlist
    /// pictures often come without sizes; then the first, which Spotify lists widest first. Playlist
    /// picture links expire within a day, so they are only cached briefly.
    /// </summary>
    internal static string? SmallArt(JsonElement owner)
    {
        if (!owner.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var all = images.EnumerateArray()
            .Where(i => i.ValueKind == JsonValueKind.Object && Text(i, "url") is not null)
            .Select(i => (Url: Text(i, "url")!, Width: i.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : (int?)null))
            .ToList();
        return all.Where(i => i.Width >= ArtMinWidth).OrderBy(i => i.Width).Select(i => i.Url).FirstOrDefault()
            ?? all.OrderByDescending(i => i.Width ?? int.MaxValue).Select(i => i.Url).FirstOrDefault();
    }

    private static string Artists(JsonElement owner) =>
        owner.TryGetProperty("artists", out var a) && a.ValueKind == JsonValueKind.Array
            ? string.Join(", ", a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Select(x => Text(x, "name")).OfType<string>())
            : "";

    private static string Songs(int count) => count == 1 ? "1 song" : $"{count} songs";

    /// <summary>The entries of a paged list (<c>{ "items": [...] }</c>); none when it isn't one.</summary>
    private static List<JsonElement> Entries(JsonElement page) =>
        page.ValueKind == JsonValueKind.Object && page.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            ? [.. items.EnumerateArray()]
            : [];

    private static int? Total(JsonElement page) =>
        page.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number ? total.GetInt32() : null;

    private static JsonElement? Object(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;
}
