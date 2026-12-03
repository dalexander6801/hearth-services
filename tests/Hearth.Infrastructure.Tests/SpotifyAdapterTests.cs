using System.Net;
using System.Text;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Spotify;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

// SpotifyTokens and SpotifyMedia against a fake HTTP handler and a token file in a temporary folder:
// nothing here reaches Spotify or the user's own application data.
public sealed class SpotifyAdapterTests : IDisposable
{
    private const string Configured = "configured-refresh";
    private const string AccessToken = "access-1";

    private readonly string _folder = Directory.CreateTempSubdirectory("hearth-spotify-").FullName;

    private string TokenFile => Path.Combine(_folder, "spotify-token.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private SpotifyTokens Tokens(FakeSpotify spotify, ListLogger<SpotifyTokens>? logger = null) =>
        new(spotify, Options.Create(new SpotifyOptions { ClientId = "client", RefreshToken = Configured, TokenFile = TokenFile }),
            TimeProvider.System, logger ?? new ListLogger<SpotifyTokens>());

    [Fact]
    public async Task A_corrupt_token_file_falls_back_to_the_configured_token_with_a_warning()
    {
        await File.WriteAllTextAsync(TokenFile, "{ \"ConfiguredHash\": \"AB", TestContext.Current.CancellationToken);
        var spotify = new FakeSpotify();
        var logger = new ListLogger<SpotifyTokens>();
        using var tokens = Tokens(spotify, logger);

        (await tokens.GetAsync(TestContext.Current.CancellationToken)).ShouldBe(AccessToken);

        spotify.RefreshTokensSent.ShouldBe([Configured]);
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning);
        logger.Entries.ShouldAllBe(e => !e.Message.Contains(Configured, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_unreadable_token_file_falls_back_to_the_configured_token_and_is_tried_again_later()
    {
        await File.WriteAllTextAsync(TokenFile, SpotifyTokens.SavedTokenJson(Configured, "saved-refresh"), TestContext.Current.CancellationToken);
        var spotify = new FakeSpotify();
        var logger = new ListLogger<SpotifyTokens>();
        using var tokens = Tokens(spotify, logger);

        using (new FileStream(TokenFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (await tokens.GetAsync(TestContext.Current.CancellationToken)).ShouldBe(AccessToken);
        }

        spotify.RefreshTokensSent.ShouldBe([Configured]);
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning);

        // Readable again: the next refresh uses the token Spotify issued last.
        tokens.Invalidate();
        await tokens.GetAsync(TestContext.Current.CancellationToken);
        spotify.RefreshTokensSent.ShouldBe([Configured, "saved-refresh"]);
    }

    [Fact]
    public async Task A_replaced_refresh_token_is_saved_whole_and_used_after_a_restart()
    {
        var spotify = new FakeSpotify { RotateTo = "rotated-refresh" };
        using (var tokens = Tokens(spotify))
        {
            await tokens.GetAsync(TestContext.Current.CancellationToken);
        }

        Directory.GetFiles(_folder).ShouldBe([TokenFile]);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(TokenFile).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        // Rotated again over the existing file.
        spotify.RotateTo = "rotated-again";
        using (var restarted = Tokens(spotify))
        {
            await restarted.GetAsync(TestContext.Current.CancellationToken);
        }

        Directory.GetFiles(_folder).ShouldBe([TokenFile]);
        using (var restartedAgain = Tokens(spotify))
        {
            await restartedAgain.GetAsync(TestContext.Current.CancellationToken);
        }

        spotify.RefreshTokensSent.ShouldBe([Configured, "rotated-refresh", "rotated-again"]);
    }

    [Fact]
    public async Task The_player_loop_carries_on_after_an_unexpected_failure()
    {
        var spotify = new FakeSpotify { Failure = new NotSupportedException("something odd") };
        var store = new StateStore();
        using var tokens = Tokens(spotify);
        using var media = new SpotifyMedia(store, new IntegrationRegistry(store), tokens, spotify, TimeProvider.System, new ListLogger<SpotifyMedia>());

        await media.StartAsync(TestContext.Current.CancellationToken);
        await Until(() => Status(store) == IntegrationStatus.Degraded);

        media.ExecuteTask!.IsCompleted.ShouldBeFalse();
        await media.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_failed_read_logs_the_http_status_but_no_token()
    {
        var spotify = new FakeSpotify { ApiStatus = HttpStatusCode.BadGateway };
        var store = new StateStore();
        var logger = new ListLogger<SpotifyMedia>();
        using var tokens = Tokens(spotify);
        using var media = new SpotifyMedia(store, new IntegrationRegistry(store), tokens, spotify, TimeProvider.System, logger);

        await media.StartAsync(TestContext.Current.CancellationToken);
        await Until(() => Status(store) == IntegrationStatus.Degraded);
        await media.StopAsync(TestContext.Current.CancellationToken);

        var failure = logger.Entries.ShouldHaveSingleItem();
        failure.Message.ShouldContain("502");
        failure.Message.ShouldNotContain(AccessToken);
        failure.Message.ShouldNotContain(Configured);
    }

    private static IntegrationStatus? Status(StateStore store) =>
        store.Current.System.Integrations.FirstOrDefault(i => i.Id == Integrations.Spotify.Id)?.Status;

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "timed out waiting");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Spotify's token endpoint and Web API, as an HTTP handler and the factory that hands it out.</summary>
    private sealed class FakeSpotify : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Lock _gate = new();
        private readonly List<string> _refreshTokensSent = [];

        public string? RotateTo { get; set; }

        public Exception? Failure { get; set; }

        public HttpStatusCode ApiStatus { get; set; } = HttpStatusCode.NoContent;

        public IReadOnlyList<string> RefreshTokensSent
        {
            get
            {
                lock (_gate)
                {
                    return [.. _refreshTokensSent];
                }
            }
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Failure is { } failure)
            {
                throw failure;
            }

            if (request.RequestUri!.Host == "accounts.spotify.com")
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                var sent = form.Split('&').Select(p => p.Split('=')).Single(p => p[0] == "refresh_token")[1];
                lock (_gate)
                {
                    _refreshTokensSent.Add(Uri.UnescapeDataString(sent));
                }

                var rotated = RotateTo is { } next ? $", \"refresh_token\": \"{next}\"" : "";
                return Json($"{{ \"access_token\": \"{AccessToken}\", \"expires_in\": 3600{rotated} }}");
            }

            return new HttpResponseMessage(ApiStatus);
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly Lock _gate = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            lock (_gate)
            {
                _entries.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception)));
            }
        }
    }
}

public class SpotifyRetryAfterTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, 30)]
    [InlineData(0, 5)]
    [InlineData(12, 12)]
    [InlineData(86400, 3600)]
    public void Waits_as_asked_within_bounds(int? seconds, int expectedSeconds)
    {
        var header = seconds is { } s ? new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(s)) : null;
        SpotifyMedia.RetryDelay(header, Now).ShouldBe(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void Understands_a_date()
    {
        SpotifyMedia.RetryDelay(new System.Net.Http.Headers.RetryConditionHeaderValue(Now.AddMinutes(2)), Now).ShouldBe(TimeSpan.FromMinutes(2));
    }
}
