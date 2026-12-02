using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Nest;

public sealed class NestOptions
{
    public const string Section = "Nest";

    /// <summary>The Device Access project id (a UUID) from the Device Access Console.</summary>
    public string? ProjectId { get; set; }

    /// <summary>The OAuth client from the Google Cloud project that has the Smart Device Management API enabled.</summary>
    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    /// <summary>From <c>deploy/nest-auth.ps1</c>.</summary>
    public string? RefreshToken { get; set; }

    /// <summary>Which thermostat to show when the account has several: the last part of its device name. The first one otherwise.</summary>
    public string? DeviceId { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ProjectId)
        && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret)
        && !string.IsNullOrWhiteSpace(RefreshToken);
}

/// <summary>Google refused the refresh token: it expired or access was removed. Only signing in again helps.</summary>
public sealed class NestSignInExpiredException : Exception
{
    public NestSignInExpiredException()
    {
    }

    public NestSignInExpiredException(string message)
        : base(message)
    {
    }

    public NestSignInExpiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Hands out Google access tokens (they last an hour), refreshing them with the long-lived refresh token.</summary>
public sealed class NestTokens(IHttpClientFactory httpClients, IOptions<NestOptions> options, TimeProvider time) : IDisposable
{
    private static readonly Uri TokenUri = new("https://www.googleapis.com/oauth2/v4/token");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _expiresAt;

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

    /// <summary>Forgets the access token after Google rejects it, so the next call refreshes.</summary>
    public void Invalidate() => _expiresAt = DateTimeOffset.MinValue;

    public void Dispose() => _gate.Dispose();

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var client = httpClients.CreateClient(NestClimate.HttpClientName);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = settings.RefreshToken!,
            ["client_id"] = settings.ClientId!,
            ["client_secret"] = settings.ClientSecret!,
        });
        using var response = await client.PostAsync(TokenUri, body, cancellationToken);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            var error = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken);
            throw new NestSignInExpiredException($"Google refused the refresh token ({error?.Error ?? "no reason given"}).");
        }

        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken)
            ?? throw new JsonException("Empty token response.");
        _accessToken = tokens.AccessToken ?? throw new JsonException("No access token in the response.");
        // Refresh a minute early, so a request never goes out with a token about to lapse.
        _expiresAt = time.GetUtcNow().AddSeconds(Math.Max(60, tokens.ExpiresIn) - 60);
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("error")] string? Error);
}
