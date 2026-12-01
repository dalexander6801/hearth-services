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
    internal static string ChooseRefreshToken(string configured, string? tokenFileJson)
    {
        if (tokenFileJson is null)
        {
            return configured;
        }

        try
        {
            var saved = JsonSerializer.Deserialize<SavedToken>(tokenFileJson);
            return saved is { RefreshToken.Length: > 0 } && saved.ConfiguredHash == Hash(configured) ? saved.RefreshToken : configured;
        }
        catch (JsonException)
        {
            return configured;
        }
    }

    internal static string SavedTokenJson(string configured, string refreshToken) =>
        JsonSerializer.Serialize(new SavedToken(Hash(configured), refreshToken));

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var configured = settings.RefreshToken!;
        _refreshToken ??= ChooseRefreshToken(configured, File.Exists(settings.TokenFilePath) ? await File.ReadAllTextAsync(settings.TokenFilePath, cancellationToken) : null);

        using var client = httpClients.CreateClient(SpotifyMedia.HttpClientName);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = _refreshToken,
            ["client_id"] = settings.ClientId!,
        });
        using var response = await client.PostAsync(TokenUri, body, cancellationToken);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            var error = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken);
            throw new SpotifySignInExpiredException($"Spotify refused the refresh token ({error?.Error ?? "no reason given"}).");
        }

        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken)
            ?? throw new JsonException("Empty token response.");
        _accessToken = tokens.AccessToken ?? throw new JsonException("No access token in the response.");
        // Refresh a minute early, so a request never goes out with a token about to lapse.
        _expiresAt = time.GetUtcNow().AddSeconds(Math.Max(60, tokens.ExpiresIn) - 60);

        if (tokens.RefreshToken is { Length: > 0 } rotated && rotated != _refreshToken)
        {
            _refreshToken = rotated;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settings.TokenFilePath)!);
                await File.WriteAllTextAsync(settings.TokenFilePath, SavedTokenJson(configured, rotated), cancellationToken);
                LogRotated(logger);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still usable until the process restarts; after that the configured token may be refused.
                LogTokenFileFailed(logger, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Spotify issued a new refresh token; saved it to the token file")]
    private static partial void LogRotated(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save Spotify's new refresh token; sign in again if Spotify stops working after a restart")]
    private static partial void LogTokenFileFailed(ILogger logger, Exception exception);

    private sealed record SavedToken(string ConfiguredHash, string RefreshToken);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("error")] string? Error);
}
