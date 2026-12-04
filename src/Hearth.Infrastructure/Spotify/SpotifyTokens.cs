using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Spotify;

public sealed class SpotifyOptions
{
    public const string Section = "Spotify";

    /// <summary>The app's client id from the Spotify developer dashboard. Not a secret: no client secret is used (PKCE).</summary>
    public string? ClientId { get; set; }

    /// <summary>From <c>deploy/spotify-auth.ps1</c>. Lasts six months from <see cref="AuthorizedAt"/>.</summary>
    public string? RefreshToken { get; set; }

    /// <summary>When the account approved Hearth; the panel warns before the six months run out.</summary>
    public DateTimeOffset? AuthorizedAt { get; set; }

    /// <summary>
    /// Where a refresh token that Spotify replaces is kept, since configuration can't be written back.
    /// Defaults to a file in the user's local application data.
    /// </summary>
    public string? TokenFile { get; set; }

    /// <summary>
    /// The name of the panel's own Spotify Connect speaker (the kiosk browser's player, see
    /// SpotifyMedia.Player.cs). Music chosen on the panel while no speaker is active starts there
    /// when the speaker that played last is gone.
    /// </summary>
    public string PanelDeviceName { get; set; } = Domain.MediaState.PanelDeviceName;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(RefreshToken);

    internal string TokenFilePath => string.IsNullOrWhiteSpace(TokenFile)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hearth", "spotify-token.json")
        : TokenFile;
}

/// <summary>The refresh token was refused: it expired, or the app's access was removed. Only signing in again helps.</summary>
public sealed class SpotifySignInExpiredException : Exception
{
    public SpotifySignInExpiredException()
    {
    }

    public SpotifySignInExpiredException(string message)
        : base(message)
    {
    }

    public SpotifySignInExpiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Hands out access tokens (they last an hour), refreshing them with the long-lived refresh token.
/// When Spotify returns a new refresh token it is written to <see cref="SpotifyOptions.TokenFile"/>
/// and used from then on, until the configured token itself changes (after signing in again).
/// </summary>
public sealed partial class SpotifyTokens(
    IHttpClientFactory httpClients,
    IOptions<SpotifyOptions> options,
    TimeProvider time,
    ILogger<SpotifyTokens> logger) : IDisposable
{
    private static readonly Uri TokenUri = new("https://accounts.spotify.com/api/token");
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(182);
    private static readonly TimeSpan WarnBefore = TimeSpan.FromDays(14);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _expiresAt;
    private string? _refreshToken;
    private volatile string? _grantedScopes;

    /// <summary>
    /// The scopes the sign-in was approved with, space-separated, as Spotify last listed them with an
    /// access token; null before the first refresh. A refresh token keeps the scopes it was approved with.
    /// </summary>
    public string? GrantedScopes => _grantedScopes;

    public async Task<string> GetAsync(CancellationToken cancellationToken)
    {
        if (_accessToken is { } current && time.GetUtcNow() < _expiresAt)
        {
            return current;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_accessToken is { } refreshed && time.GetUtcNow() < _expiresAt)
            {
                return refreshed;
            }

            await RefreshAsync(cancellationToken);
            return _accessToken!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>An access token and when to ask again (a minute before Spotify's own expiry), for the panel's own player.</summary>
    public async Task<(string Token, DateTimeOffset ExpiresAt)> GetWithExpiryAsync(CancellationToken cancellationToken)
    {
        var token = await GetAsync(cancellationToken);
        return (token, _expiresAt);
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>Forgets the access token after Spotify rejects it, so the next call refreshes.</summary>
    public void Invalidate() => _expiresAt = DateTimeOffset.MinValue;

    /// <summary>A warning for the health screen when the sign-in has under two weeks left, otherwise null.</summary>
    public string? ExpiryNotice() => ExpiryNotice(options.Value.AuthorizedAt, time.GetUtcNow());

    internal static string? ExpiryNotice(DateTimeOffset? authorizedAt, DateTimeOffset now)
    {
        if (authorizedAt is not { } since)
        {
            return null;
        }

        var left = since + Lifetime - now;
        return left > WarnBefore ? null
            : left <= TimeSpan.Zero ? "Spotify sign-in has expired. Run deploy/spotify-auth.ps1 on the PC."
            : $"Spotify sign-in expires in {Math.Max(1, (int)Math.Ceiling(left.TotalDays))} days. Run deploy/spotify-auth.ps1 on the PC.";
    }

    /// <summary>
    /// The refresh token to use: the one Spotify last issued, from the token file, unless the configured
    /// token has changed since that file was written.
    /// </summary>
    internal static string ChooseRefreshToken(string configured, string? tokenFileJson) =>
        ChooseRefreshToken(configured, tokenFileJson is null ? null : ParseSavedToken(tokenFileJson));

    internal static string SavedTokenJson(string configured, string refreshToken) =>
        JsonSerializer.Serialize(new SavedToken(Hash(configured), refreshToken));

    /// <summary>Saves the token file atomically and readable by the owner only (<see cref="AtomicFile.Write"/>).</summary>
    internal static void WriteTokenFile(string path, string json) => AtomicFile.Write(path, json);

    private static string ChooseRefreshToken(string configured, SavedToken? saved) =>
        saved is { RefreshToken.Length: > 0 } && saved.ConfiguredHash == Hash(configured) ? saved.RefreshToken : configured;

    /// <summary>The token file's contents, or null when they aren't a saved token.</summary>
    private static SavedToken? ParseSavedToken(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<SavedToken>(json) is { ConfiguredHash: not null, RefreshToken: not null } saved ? saved : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// The refresh token to send. A token file that can't be read or parsed counts as no file, so the
    /// configured token is tried; an unreadable one is read again at the next refresh.
    /// </summary>
    private async Task<string> RefreshTokenAsync(string configured, string path, CancellationToken cancellationToken)
    {
        if (_refreshToken is { } known)
        {
            return known;
        }

        string json;
        try
        {
            json = await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return _refreshToken = configured;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogTokenFileUnreadable(logger, ex.GetType().Name);
            return configured;
        }

        if (ParseSavedToken(json) is not { } saved)
        {
            LogTokenFileCorrupt(logger);
            return _refreshToken = configured;
        }

        return _refreshToken = ChooseRefreshToken(configured, saved);
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var configured = settings.RefreshToken!;
        var refreshToken = await RefreshTokenAsync(configured, settings.TokenFilePath, cancellationToken);

        // Not cancellable once sent (the client's timeout still bounds it): Spotify may answer with a new
        // refresh token and retire the one just sent, so a reply dropped because a panel's request was
        // abandoned would lose the sign-in.
        using var client = httpClients.CreateClient(SpotifyMedia.HttpClientName);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = settings.ClientId!,
        });
        using var response = await client.PostAsync(TokenUri, body, CancellationToken.None);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            var error = await response.Content.ReadFromJsonAsync<TokenResponse>(CancellationToken.None);
            throw new SpotifySignInExpiredException($"Spotify refused the refresh token ({error?.Error ?? "no reason given"}).");
        }

        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<TokenResponse>(CancellationToken.None)
            ?? throw new JsonException("Empty token response.");
        _accessToken = tokens.AccessToken ?? throw new JsonException("No access token in the response.");
        _grantedScopes = tokens.Scope ?? _grantedScopes;
        // Refresh a minute early, so a request never goes out with a token about to lapse.
        _expiresAt = time.GetUtcNow().AddSeconds(Math.Max(60, tokens.ExpiresIn) - 60);

        if (tokens.RefreshToken is { Length: > 0 } rotated && rotated != refreshToken)
        {
            _refreshToken = rotated;
            try
            {
                // Not cancellable: the token just sent is no longer valid, so this one must not be lost to a shutdown.
                WriteTokenFile(settings.TokenFilePath, SavedTokenJson(configured, rotated));
                LogRotated(logger);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still usable until the process restarts; after that the configured token may be refused.
                LogTokenFileFailed(logger, ex.GetType().Name);
            }
        }
    }

    // The token file's path holds the user's account name, so failures log only their type.
    [LoggerMessage(Level = LogLevel.Information, Message = "Spotify issued a new refresh token; saved it to the token file")]
    private static partial void LogRotated(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save Spotify's new refresh token ({Failure}); sign in again if Spotify stops working after a restart")]
    private static partial void LogTokenFileFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the Spotify token file ({Failure}); using the configured refresh token for now")]
    private static partial void LogTokenFileUnreadable(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Spotify token file is not a saved token; using the configured refresh token")]
    private static partial void LogTokenFileCorrupt(ILogger logger);

    private sealed record SavedToken(string ConfiguredHash, string RefreshToken);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("scope")] string? Scope,
        [property: JsonPropertyName("error")] string? Error);
}
