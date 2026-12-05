using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hearth.Infrastructure.Health;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Strava;

/// <summary>Strava refused a refresh token: the person removed Hearth's access, or the token is wrong. Only signing in again helps.</summary>
public sealed class StravaSignInExpiredException : Exception
{
    public StravaSignInExpiredException()
    {
    }

    public StravaSignInExpiredException(string message)
        : base(message)
    {
    }

    public StravaSignInExpiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Hands out each person's access token (they last six hours), refreshing it with their refresh token. Strava may
/// answer a refresh with a new refresh token and retire the old one, so the newest is kept in
/// <see cref="StravaOptions.TokenFile"/>, filed under a hash of the configured token it replaces: signing in again
/// (a new configured token) starts afresh.
/// </summary>
public sealed partial class StravaTokens(
    IHttpClientFactory httpClients,
    IOptions<StravaOptions> options,
    IOptions<HealthOptions> health,
    TimeProvider time,
    ILogger<StravaTokens> logger) : IDisposable
{
    public const string HttpClientName = "strava-auth";

    private static readonly Uri TokenUri = new("https://www.strava.com/oauth/token");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (string Token, DateTimeOffset ExpiresAt)> _access = new(StringComparer.Ordinal);
    private Dictionary<string, string>? _latest;

    /// <summary>An access token for the person whose configured refresh token is <paramref name="configured"/>.</summary>
    /// <exception cref="StravaSignInExpiredException">Strava refused the refresh token.</exception>
    public async Task<string> GetAsync(string configured, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configured);
        var key = Hash(configured.Trim());
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_access.TryGetValue(key, out var known) && time.GetUtcNow() < known.ExpiresAt)
            {
                return known.Token;
            }

            var access = await RefreshAsync(configured.Trim(), key, cancellationToken);
            _access[key] = access;
            return access.Token;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets the access token after Strava refuses it, so the next call refreshes.</summary>
    public void Invalidate(string configured)
    {
        ArgumentNullException.ThrowIfNull(configured);
        _gate.Wait();
        try
        {
            _access.Remove(Hash(configured.Trim()));
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    internal static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>The refresh token to send: the newest Strava gave in its place, or the configured one.</summary>
    internal static string Choose(string configured, IReadOnlyDictionary<string, string> latest) =>
        latest.TryGetValue(Hash(configured), out var newer) && newer.Length > 0 ? newer : configured;

    /// <summary>The token file's contents; empty when they aren't a saved set of tokens.</summary>
    internal static Dictionary<string, string> ParseTokenFile(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) is { } saved
                ? new Dictionary<string, string>(saved.Where(entry => entry.Value is { Length: > 0 }), StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// <summary>The newest tokens, without those of anyone no longer configured.</summary>
    internal static string TokenFileJson(IReadOnlyDictionary<string, string> latest, IEnumerable<string> configured)
    {
        var current = configured.Select(token => Hash(token.Trim())).ToHashSet(StringComparer.Ordinal);
        return JsonSerializer.Serialize(latest.Where(entry => current.Contains(entry.Key)).OrderBy(entry => entry.Key, StringComparer.Ordinal).ToDictionary());
    }

    private Dictionary<string, string> Latest(string path)
    {
        if (_latest is not null)
        {
            return _latest;
        }

        try
        {
            return _latest = ParseTokenFile(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return _latest = new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read again next time; the configured tokens are tried meanwhile.
            LogTokenFileUnreadable(logger, ex.GetType().Name);
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private async Task<(string Token, DateTimeOffset ExpiresAt)> RefreshAsync(string configured, string key, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var latest = Latest(settings.TokenFilePath);
        var refreshToken = Choose(configured, latest);

        // Not cancellable once sent (the client's timeout still bounds it): Strava may answer with a new refresh
        // token and retire the one just sent, so a reply dropped at shutdown would lose the sign-in.
        using var client = httpClients.CreateClient(HttpClientName);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = settings.ClientId!.Trim(),
            ["client_secret"] = settings.ClientSecret!.Trim(),
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        });
        using var response = await client.PostAsync(TokenUri, body, CancellationToken.None);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            throw new StravaSignInExpiredException("Strava refused the refresh token.");
        }

        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<TokenResponse>(CancellationToken.None)
            ?? throw new JsonException("Empty token response.");
        var access = tokens.AccessToken ?? throw new JsonException("No access token in the response.");

        if (tokens.RefreshToken is { Length: > 0 } rotated && rotated != refreshToken)
        {
            latest[key] = rotated;
            _latest = latest;
            try
            {
                // Not cancellable: the token just sent may no longer work, so this one must not be lost to a shutdown.
                AtomicFile.Write(settings.TokenFilePath, TokenFileJson(latest, health.Value.Named
                    .Select(entry => entry.Person.StravaRefreshToken)
                    .OfType<string>()
                    .Where(token => token.Trim().Length > 0)));
                LogRotated(logger);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still usable until the process restarts; after that the configured token may be refused.
                LogTokenFileFailed(logger, ex.GetType().Name);
            }
        }

        // Refresh a minute early, so a request never goes out with a token about to lapse.
        var expiresAt = tokens.ExpiresAt > 0
            ? DateTimeOffset.FromUnixTimeSeconds(tokens.ExpiresAt).AddMinutes(-1)
            : time.GetUtcNow().AddMinutes(30);
        return (access, expiresAt);
    }

    // The token file's path holds the user's account name, so failures log only their type.
    [LoggerMessage(Level = LogLevel.Information, Message = "Strava issued a new refresh token; saved it to the token file")]
    private static partial void LogRotated(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save Strava's new refresh token ({Failure}); sign in again if Strava stops working after a restart")]
    private static partial void LogTokenFileFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the Strava token file ({Failure}); using the configured refresh tokens for now")]
    private static partial void LogTokenFileUnreadable(ILogger logger, string failure);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_at")] long ExpiresAt,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken);
}
