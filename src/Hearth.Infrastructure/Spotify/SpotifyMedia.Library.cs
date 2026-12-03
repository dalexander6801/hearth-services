using System.Net;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Logging;

namespace Hearth.Infrastructure.Spotify;

// The music browser: the library, an opened album, playlist or artist, and search. Each answer is
// kept for a few minutes (BrowseCache), and nothing is asked while Spotify has said to slow down, so
// browsing stays well inside the rate limit. See SpotifyBrowseMapper for what a Development-mode app
// may still read since February 2026.
public sealed partial class SpotifyMedia
{
    /// <summary>What the health screen and the browser say when the sign-in predates browsing.</summary>
    internal const string BrowseSignInNotice = "Spotify sign-in is missing the browsing permissions. Run deploy/spotify-auth.ps1 again to allow browsing.";

    private const string SlowDownNotice = "Spotify asked Hearth to slow down. Try again in a minute.";
    private const string UnreachableNotice = "Spotify isn't answering. Try again in a moment.";
    private const string SignInExpiredNotice = "Spotify sign-in expired. Run deploy/spotify-auth.ps1 on the PC.";

    private static readonly TimeSpan LibraryLifetime = TimeSpan.FromMinutes(2);

    /// <summary>Playlist picture links expire within a day; this is well inside that.</summary>
    private static readonly TimeSpan CollectionLifetime = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan SearchLifetime = TimeSpan.FromMinutes(5);

    private readonly BrowseCache _cache = new();
    private DateTimeOffset _quietUntil = DateTimeOffset.MinValue;
    private volatile bool _browseRefused;

    public async Task<MediaLibrary> GetLibraryAsync(CancellationToken cancellationToken)
    {
        var library = await BrowseAsync("library", LibraryLifetime, async ct =>
        {
            using var playlists = await BrowseGetAsync(SpotifyBrowseMapper.PlaylistsPath, ct);
            using var albums = await BrowseGetAsync(SpotifyBrowseMapper.SavedAlbumsPath, ct);
            using var recent = await BrowseGetAsync(SpotifyBrowseMapper.RecentPath, ct);
            return SpotifyBrowseMapper.ToLibrary(Root(playlists), Root(albums), Root(recent));
        }, cancellationToken);

        // Every browsing scope just worked.
        _browseRefused = false;
        return library!;
    }

    public Task<MediaDetail?> GetCollectionAsync(string uri, CancellationToken cancellationToken)
    {
        if (SpotifyBrowseMapper.CollectionPath(uri) is not { } path)
        {
            return Task.FromResult<MediaDetail?>(null);
        }

        return BrowseAsync($"collection:{uri}", CollectionLifetime, async ct =>
        {
            using var json = await BrowseGetAsync(path, ct);
            if (json is null)
            {
                return null;
            }

            switch (MediaItem.KindOf(uri))
            {
                case MediaItemKind.Artist:
                    using (var albums = await BrowseGetAsync(SpotifyBrowseMapper.ArtistAlbumsPath(uri), ct))
                    {
                        return SpotifyBrowseMapper.ToArtist(json.RootElement, Root(albums));
                    }

                case MediaItemKind.Album:
                    return SpotifyBrowseMapper.ToAlbum(json.RootElement);
                default:
                    return uri == MediaItem.LikedSongsUri ? SpotifyBrowseMapper.ToLikedSongs(json.RootElement) : SpotifyBrowseMapper.ToPlaylist(json.RootElement);
            }
        }, cancellationToken);
    }

    public async Task<MediaSearchResults> SearchAsync(string query, CancellationToken cancellationToken)
    {
        var trimmed = query.Trim();
        if (trimmed.Length == 0)
        {
            return MediaSearchResults.Empty;
        }

        return await BrowseAsync($"search:{trimmed.ToLowerInvariant()}", SearchLifetime, async ct =>
        {
            using var json = await BrowseGetAsync(SpotifyBrowseMapper.SearchPath(trimmed), ct);
            return json is null ? MediaSearchResults.Empty : SpotifyBrowseMapper.ToSearchResults(json.RootElement);
        }, cancellationToken) ?? MediaSearchResults.Empty;
    }

    /// <summary>
    /// The health screen's word on browsing: a sign-in from before browsing existed lacks its scopes,
    /// which shows either in the scopes Spotify listed with the access token or in a refusal.
    /// </summary>
    private string? BrowseNotice() =>
        _browseRefused || (tokens.GrantedScopes is { } granted && SpotifyBrowseMapper.MissingScopes(granted).Count > 0)
            ? BrowseSignInNotice
            : null;

    /// <summary>A cached answer, or <paramref name="read"/>'s, kept for <paramref name="lifetime"/>. Failures become a <see cref="MediaBrowseException"/> in words for the panel.</summary>
    private async Task<T?> BrowseAsync<T>(string key, TimeSpan lifetime, Func<CancellationToken, Task<T?>> read, CancellationToken cancellationToken)
        where T : class
    {
        if (_cache.TryGet<T>(key, time.GetUtcNow(), out var cached))
        {
            return cached;
        }

        if (time.GetUtcNow() < _quietUntil)
        {
            throw new MediaBrowseException(SlowDownNotice);
        }

        try
        {
            var value = await read(cancellationToken);
            if (value is not null)
            {
                _cache.Set(key, value, time.GetUtcNow(), lifetime);
            }

            return value;
        }
        catch (SpotifyScopeMissingException)
        {
            _browseRefused = true;
            LogBrowseNeedsSignIn(logger);
            integrations.Report(Integrations.Spotify, IntegrationStatus.Degraded, BrowseSignInNotice);
            throw new MediaBrowseException(BrowseSignInNotice);
        }
        catch (SpotifySignInExpiredException ex)
        {
            throw new MediaBrowseException(SignInExpiredNotice, ex);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new MediaBrowseException(SlowDownNotice, ex);
        }
        catch (Exception ex) when (ex is not MediaBrowseException && ex.IsRecoverable(cancellationToken))
        {
            // The type and status only: messages can carry request URLs, and a search URL carries what was typed.
            LogBrowseFailed(logger, ex is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" : ex.GetType().Name);
            throw new MediaBrowseException(UnreachableNotice, ex);
        }
    }

    /// <summary>
    /// A browser GET. Null when Spotify has no such thing (400, 404) or won't show it (a 403 that isn't
    /// about scopes); <see cref="SpotifyScopeMissingException"/> when the sign-in lacks a scope.
    /// </summary>
    private async Task<JsonDocument?> BrowseGetAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.NoContent)
        {
            return null;
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (SpotifyBrowseMapper.IsMissingScope(response.StatusCode, body))
            {
                throw new SpotifyScopeMissingException();
            }

            return null;
        }

        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
    }

    /// <summary>A missing list reads as an empty one.</summary>
    private static JsonElement Root(JsonDocument? json) => json?.RootElement ?? default;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Spotify refused a browsing request for lack of a scope; run deploy/spotify-auth.ps1 again")]
    private static partial void LogBrowseNeedsSignIn(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read from Spotify for the music browser ({Failure})")]
    private static partial void LogBrowseFailed(ILogger logger, string failure);
}

/// <summary>Spotify refused a request because the sign-in wasn't approved with the scope it needs.</summary>
internal sealed class SpotifyScopeMissingException : Exception
{
    public SpotifyScopeMissingException()
    {
    }

    public SpotifyScopeMissingException(string message)
        : base(message)
    {
    }

    public SpotifyScopeMissingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
