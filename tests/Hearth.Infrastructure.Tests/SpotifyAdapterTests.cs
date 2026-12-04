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
        using var media = new SpotifyMedia(store, new IntegrationRegistry(store), tokens, Options.Create(new SpotifyOptions()), spotify, TimeProvider.System, new ListLogger<SpotifyMedia>());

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
        using var media = new SpotifyMedia(store, new IntegrationRegistry(store), tokens, Options.Create(new SpotifyOptions()), spotify, TimeProvider.System, logger);

        await media.StartAsync(TestContext.Current.CancellationToken);
        await Until(() => Status(store) == IntegrationStatus.Degraded);
        await media.StopAsync(TestContext.Current.CancellationToken);

        var failure = logger.Entries.ShouldHaveSingleItem();
        failure.Message.ShouldContain("502");
        failure.Message.ShouldNotContain(AccessToken);
        failure.Message.ShouldNotContain(Configured);
    }

    private static SpotifyMedia Media(FakeSpotify spotify, StateStore store, SpotifyTokens tokens) =>
        new(store, new IntegrationRegistry(store), tokens, Options.Create(new SpotifyOptions()), spotify, TimeProvider.System, new ListLogger<SpotifyMedia>());

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Spotify", "browse", name));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Browsing_with_a_sign_in_that_lacks_the_scopes_says_to_sign_in_again()
    {
        var spotify = new FakeSpotify
        {
            Api = (_, path) => path.StartsWith("me/playlists", StringComparison.Ordinal)
                ? FakeSpotify.Json("""{"error":{"status":403,"message":"Insufficient client scope"}}""", HttpStatusCode.Forbidden)
                : null,
        };
        var store = new StateStore();
        using var tokens = Tokens(spotify);
        using var media = Media(spotify, store, tokens);

        var refused = await Should.ThrowAsync<MediaBrowseException>(() => media.GetLibraryAsync(Ct));

        refused.Message.ShouldBe(SpotifyMedia.BrowseSignInNotice);
        var health = store.Current.System.Integrations.Single(i => i.Id == Integrations.Spotify.Id);
        health.Status.ShouldBe(IntegrationStatus.Degraded);
        health.Detail.ShouldBe(SpotifyMedia.BrowseSignInNotice);
    }

    private const string PlayerScopes = "user-read-playback-state user-modify-playback-state";
    private const string BrowseScopes = "playlist-read-private playlist-read-collaborative user-library-read user-read-recently-played";
    private const string PanelScopes = "streaming user-read-email user-read-private";

    [Theory]
    [InlineData(PlayerScopes + " " + PanelScopes, SpotifyMedia.BrowseSignInNotice)]
    [InlineData(PlayerScopes + " " + BrowseScopes, SpotifyMedia.PlayerSignInNotice)]
    [InlineData(PlayerScopes + " " + BrowseScopes + " " + PanelScopes, null)]
    public async Task The_health_screen_says_when_the_sign_in_lacks_permissions(string scopes, string? notice)
    {
        var spotify = new FakeSpotify { Scope = scopes };
        var store = new StateStore();
        using var tokens = Tokens(spotify);
        using var media = Media(spotify, store, tokens);

        await media.StartAsync(Ct);
        await Until(() => Status(store) is IntegrationStatus.Ok or IntegrationStatus.Degraded);
        await media.StopAsync(Ct);

        Status(store).ShouldBe(notice is null ? IntegrationStatus.Ok : IntegrationStatus.Degraded);
        store.Current.System.Integrations.Single(i => i.Id == Integrations.Spotify.Id).Detail.ShouldBe(notice);
    }

    [Fact]
    public async Task The_panels_player_gets_the_sign_ins_token_while_it_has_the_playback_permissions()
    {
        var spotify = new FakeSpotify { Scope = PlayerScopes + " " + BrowseScopes + " " + PanelScopes };
        using var tokens = Tokens(spotify);
        using var media = Media(spotify, new StateStore(), tokens);

        var token = (await media.GetTokenAsync(Ct)).ShouldNotBeNull();

        token.AccessToken.ShouldBe(AccessToken);
        // Spotify said an hour; the panel asks again a minute early.
        (token.ExpiresAt - DateTimeOffset.UtcNow).ShouldBeInRange(TimeSpan.FromMinutes(58), TimeSpan.FromMinutes(59));
    }

    [Fact]
    public async Task A_sign_in_without_the_playback_permissions_gives_the_panels_player_no_token()
    {
        var spotify = new FakeSpotify { Scope = PlayerScopes + " " + BrowseScopes };
        using var tokens = Tokens(spotify);
        using var media = Media(spotify, new StateStore(), tokens);

        (await media.GetTokenAsync(Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task When_Spotify_cannot_be_reached_the_panels_player_is_told_so()
    {
        var spotify = new FakeSpotify { Failure = new HttpRequestException("no route") };
        using var tokens = Tokens(spotify);
        using var media = Media(spotify, new StateStore(), tokens);

        await Should.ThrowAsync<MediaBrowseException>(() => media.GetTokenAsync(Ct));
    }

    [Fact]
    public async Task Music_chosen_with_nothing_active_starts_on_the_panels_own_speaker()
    {
        const string Devices = """
            { "devices": [
              { "id": "phone-1", "is_active": false, "is_restricted": false, "name": "Phone", "type": "Smartphone" },
              { "id": "panel-1", "is_active": false, "is_restricted": false, "name": "Hearth panel", "type": "Speaker" }
            ] }
            """;
        var played = 0;
        var spotify = new FakeSpotify
        {
            Api = (method, path) => path switch
            {
                // The first try finds no active device; the second names one.
                "me/player/play" when Interlocked.Increment(ref played) == 1 => new HttpResponseMessage(HttpStatusCode.NotFound),
                "me/player/devices" => FakeSpotify.Json(Devices),
                _ => null,
            },
        };
        var store = new StateStore();
        using var tokens = Tokens(spotify);
        using var media = Media(spotify, store, tokens);

        (await media.StartAsync("spotify:album:a1", "spotify:track:t2", Ct)).ShouldBeTrue();

        const string Body = """{"context_uri":"spotify:album:a1","offset":{"uri":"spotify:track:t2"}}""";
        spotify.Requests.ShouldBe([$"PUT me/player/play {Body}", "GET me/player/devices", $"PUT me/player/play?device_id=panel-1 {Body}"]);
    }

    [Fact]
    public async Task Liked_songs_play_as_their_tracks_from_the_chosen_one()
    {
        var spotify = new FakeSpotify { Api = (_, path) => path == "me/tracks?limit=50" ? FakeSpotify.Json(Fixture("me-tracks.json")) : null };
        var store = new StateStore();
        using var tokens = Tokens(spotify);
        using var media = Media(spotify, store, tokens);

        (await media.StartAsync(MediaItem.LikedSongsUri, "spotify:track:x00000000000000000t002", Ct)).ShouldBeTrue();

        spotify.Requests.ShouldBe([
            "GET me/tracks?limit=50",
            """PUT me/player/play {"uris":["spotify:track:x00000000000000000t001","spotify:track:x00000000000000000t002"],"offset":{"uri":"spotify:track:x00000000000000000t002"}}""",
        ]);
    }

    [Fact]
    public async Task The_library_is_read_once_then_kept_for_a_while()
    {
        var spotify = new FakeSpotify { Api = (_, _) => FakeSpotify.Json("""{ "items": [] }""") };
        var store = new StateStore();
        using var tokens = Tokens(spotify);
        using var media = Media(spotify, store, tokens);

        var first = await media.GetLibraryAsync(Ct);
        var second = await media.GetLibraryAsync(Ct);

        second.ShouldBeSameAs(first);
        spotify.Requests.ShouldBe(["GET me/playlists?limit=50", "GET me/albums?limit=50", "GET me/player/recently-played?limit=50"]);
    }

    [Fact]
    public async Task Shuffle_repeat_seek_and_queue_go_to_their_endpoints()
    {
        var spotify = new FakeSpotify();
        var store = new StateStore();
        store.Update(state => state with { Media = state.Media with { Track = new Track("Song", "Artist", "Album", null, 200_000) } });
        using var tokens = Tokens(spotify);
        using var media = Media(spotify, store, tokens);

        await media.SetShuffleAsync(true, Ct);
        await media.SetRepeatAsync(RepeatMode.One, Ct);
        await media.SeekAsync(900_000, Ct);
        (await media.QueueAsync("spotify:track:t1", Ct)).ShouldBeTrue();
        (await media.QueueAsync("spotify:album:a1", Ct)).ShouldBeFalse();

        spotify.Requests.ShouldBe([
            "PUT me/player/shuffle?state=true",
            "PUT me/player/repeat?state=track",
            // Past the end of the track: to its end.
            "PUT me/player/seek?position_ms=200000",
            "POST me/player/queue?uri=spotify%3Atrack%3At1",
        ]);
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

        /// <summary>The scopes the token endpoint lists, when set.</summary>
        public string? Scope { get; set; }

        /// <summary>Answers Web API requests by method and path (without /v1/); null falls back to <see cref="ApiStatus"/>.</summary>
        public Func<HttpMethod, string, HttpResponseMessage?>? Api { get; set; }

        private readonly List<string> _requests = [];

        /// <summary>Every Web API request: method, path and query without /v1/, and the body if any.</summary>
        public IReadOnlyList<string> Requests
        {
            get
            {
                lock (_gate)
                {
                    return [.. _requests];
                }
            }
        }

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
                var scope = Scope is { } granted ? $", \"scope\": \"{granted}\"" : "";
                return Json($"{{ \"access_token\": \"{AccessToken}\", \"expires_in\": 3600{rotated}{scope} }}");
            }

            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var line = $"{request.Method} {request.RequestUri.PathAndQuery.Replace("/v1/", "", StringComparison.Ordinal)}{(body.Length > 0 ? " " + body : "")}";
            lock (_gate)
            {
                _requests.Add(line);
            }

            return Api?.Invoke(request.Method, request.RequestUri.PathAndQuery.Replace("/v1/", "", StringComparison.Ordinal)) ?? new HttpResponseMessage(ApiStatus);
        }

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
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
