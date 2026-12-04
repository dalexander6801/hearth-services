using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Spotify;

/// <summary>
/// Spotify Connect through the Web API: what is playing and where, and control of it. Spotify has no
/// push, so the player is read once a second while something plays and every five seconds otherwise;
/// a command triggers an immediate read so the panel catches up at once. The media slice only changes
/// when something does, since the panel advances the progress bar itself.
///
/// Checked against a real account on 2026-12-01: reads, start on a device, pause, resume, volume, skip.
/// Not yet checked against a real account: choosing what to play, shuffle, repeat, seek, queue, and
/// the music browser (SpotifyMedia.Library.cs), which were built from Spotify's reference pages.
/// </summary>
public sealed partial class SpotifyMedia(
    StateStore store,
    IntegrationRegistry integrations,
    SpotifyTokens tokens,
    IOptions<SpotifyOptions> options,
    IHttpClientFactory httpClients,
    TimeProvider time,
    ILogger<SpotifyMedia> logger) : BackgroundService, IMediaProvider, IMediaLibrary
{
    public const string HttpClientName = "spotify";
    private static readonly Uri Api = new("https://api.spotify.com/v1/");
    private static readonly TimeSpan WhilePlaying = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WhileIdle = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DevicesEvery = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AfterSignInExpired = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

    private readonly SemaphoreSlim _poke = new(0, 1);
    private IReadOnlyList<MediaDevice> _devices = [];
    private DateTimeOffset _devicesAt = DateTimeOffset.MinValue;
    private string? _lastDeviceId;
    private TimeSpan _retryAfter = TimeSpan.FromSeconds(30);

    public async Task ControlAsync(MediaAction action, CancellationToken cancellationToken)
    {
        var (method, path) = action switch
        {
            MediaAction.Play => (HttpMethod.Put, "me/player/play"),
            MediaAction.Pause => (HttpMethod.Put, "me/player/pause"),
            MediaAction.Next => (HttpMethod.Post, "me/player/next"),
            _ => (HttpMethod.Post, "me/player/previous"),
        };

        var status = await SendAsync(method, path, null, cancellationToken);
        // Nothing active: start again on the speaker that last played, as the Spotify app does, or on the panel's own.
        if (action == MediaAction.Play && status == HttpStatusCode.NotFound && await DeviceToStartAsync(cancellationToken) is { } device)
        {
            await SendAsync(HttpMethod.Put, "me/player", Transfer(device.Id, play: true), cancellationToken);
        }

        Poke();
    }

    public async Task<bool> StartAsync(string? contextUri, string? trackUri, CancellationToken cancellationToken)
    {
        // Liked Songs has no context URI Spotify reliably plays, so it goes as its list of tracks.
        IReadOnlyList<string> liked = contextUri == MediaItem.LikedSongsUri
            ? [.. ((await GetCollectionAsync(MediaItem.LikedSongsUri, cancellationToken))?.Items ?? []).Select(i => i.Uri)]
            : [];
        if (SpotifyBrowseMapper.PlayBody(contextUri, trackUri, liked) is not { } body)
        {
            return false;
        }

        var status = await SendAsync(HttpMethod.Put, "me/player/play", body, cancellationToken);
        // Nothing active: start it on a speaker by name, which also makes that speaker the active one.
        if (status == HttpStatusCode.NotFound && await DeviceToStartAsync(cancellationToken) is { } device)
        {
            await SendAsync(HttpMethod.Put, $"me/player/play?device_id={Uri.EscapeDataString(device.Id)}", body, cancellationToken);
        }

        Poke();
        return true;
    }

    public async Task SetShuffleAsync(bool on, CancellationToken cancellationToken)
    {
        await SendAsync(HttpMethod.Put, $"me/player/shuffle?state={(on ? "true" : "false")}", null, cancellationToken);
        Poke();
    }

    public async Task SetRepeatAsync(RepeatMode repeat, CancellationToken cancellationToken)
    {
        var state = repeat switch
        {
            RepeatMode.One => "track",
            RepeatMode.All => "context",
            _ => "off",
        };
        await SendAsync(HttpMethod.Put, $"me/player/repeat?state={state}", null, cancellationToken);
        Poke();
    }

    public async Task SeekAsync(int positionMs, CancellationToken cancellationToken)
    {
        var position = MediaState.NormalizePosition(positionMs, store.Current.Media.Track);
        await SendAsync(HttpMethod.Put, $"me/player/seek?position_ms={position}", null, cancellationToken);
        Poke();
    }

    public async Task<bool> QueueAsync(string trackUri, CancellationToken cancellationToken)
    {
        if (MediaItem.KindOf(trackUri) != MediaItemKind.Track)
        {
            return false;
        }

        await SendAsync(HttpMethod.Post, $"me/player/queue?uri={Uri.EscapeDataString(trackUri)}", null, cancellationToken);
        return true;
    }

    public async Task SetVolumeAsync(int volume, CancellationToken cancellationToken)
    {
        await SendAsync(HttpMethod.Put, $"me/player/volume?volume_percent={MediaState.NormalizeVolume(volume)}", null, cancellationToken);
        Poke();
    }

    public async Task<bool> TransferAsync(string deviceId, CancellationToken cancellationToken)
    {
        if (!_devices.Any(d => d.Id == deviceId))
        {
            return false;
        }

        // Keep playing on the new speaker; if nothing is playing, start there.
        await SendAsync(HttpMethod.Put, "me/player", Transfer(deviceId, play: true), cancellationToken);
        _devicesAt = DateTimeOffset.MinValue;
        Poke();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        integrations.Report(Integrations.Spotify, IntegrationStatus.Offline, "Connecting to Spotify");
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = WhileIdle;
            try
            {
                wait = await PollAsync(stoppingToken);
                var notice = tokens.ExpiryNotice() ?? BrowseNotice() ?? PlayerNotice();
                integrations.Report(Integrations.Spotify, notice is null ? IntegrationStatus.Ok : IntegrationStatus.Degraded, notice);
            }
            catch (SpotifySignInExpiredException ex)
            {
                LogSignInExpired(logger, ex.Message);
                integrations.Report(Integrations.Spotify, IntegrationStatus.Offline, "Spotify sign-in expired. Run deploy/spotify-auth.ps1 on the PC.");
                wait = AfterSignInExpired;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                LogRateLimited(logger, _retryAfter.TotalSeconds);
                wait = _retryAfter;
            }
            catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
            {
                // The type and status only: messages can carry request URLs.
                LogPollFailed(logger, ex is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" : ex.GetType().Name);
                integrations.Report(Integrations.Spotify, IntegrationStatus.Degraded, "Spotify unreachable");
            }

            try
            {
                // A command cuts the wait short so its result shows at once.
                await _poke.WaitAsync(wait, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Reads the player (and now and then the device list) into the store; returns how long to wait before the next read.</summary>
    private async Task<TimeSpan> PollAsync(CancellationToken cancellationToken)
    {
        if (time.GetUtcNow() - _devicesAt >= DevicesEvery)
        {
            using var devicesJson = await GetAsync(SpotifyMapper.DevicesPath, cancellationToken);
            _devices = devicesJson is null ? [] : SpotifyMapper.ToDevices(devicesJson.RootElement);
            _devicesAt = time.GetUtcNow();
        }

        using var player = await GetAsync(SpotifyMapper.PlayerPath, cancellationToken);
        var now = time.GetUtcNow();
        MediaState? published = null;
        store.Update(state =>
        {
            var next = SpotifyMapper.ToMediaState(player?.RootElement, _devices, state.Media, now);
            published = SpotifyMapper.Settle(state.Media, next, now, SpotifyMapper.ProgressTolerance);
            return ReferenceEquals(published, state.Media) ? state : state with { Media = published };
        });

        if (published?.Devices.FirstOrDefault(d => d.Active) is { } active)
        {
            _lastDeviceId = active.Id;
        }

        return published is { IsPlaying: true } ? WhilePlaying : WhileIdle;
    }

    /// <summary>
    /// How long to wait after a 429, from its Retry-After (seconds or a date). Kept between 5 seconds,
    /// so a "0" can't turn the loop into a flood, and an hour, so a long ban is checked on now and then.
    /// </summary>
    internal static TimeSpan RetryDelay(RetryConditionHeaderValue? retryAfter, DateTimeOffset now)
    {
        var delay = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - now : TimeSpan.FromSeconds(30));
        return delay < MinRetryDelay ? MinRetryDelay : delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }

    /// <summary>A GET with one retry on an expired access token. Null for 204 No Content (nothing active).</summary>
    private async Task<JsonDocument?> GetAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
    }

    /// <summary>A command. Spotify's refusals (no active device, a restriction) are logged, not thrown: the next read shows the truth.</summary>
    private async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        using var response = await SendWithRetryAsync(method, path, body, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var endpoint = path.Split('?')[0];
            LogCommandRefused(logger, method.Method, endpoint, (int)response.StatusCode);
        }

        return response.StatusCode;
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(Api, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(cancellationToken));
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }
            else if (method != HttpMethod.Get)
            {
                // Spotify's player commands want a Content-Length even with no body.
                request.Content = new ByteArrayContent([]);
            }

            var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                tokens.Invalidate();
                continue;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _retryAfter = RetryDelay(response.Headers.RetryAfter, time.GetUtcNow());
                _quietUntil = time.GetUtcNow() + _retryAfter;
                response.Dispose();
                throw new HttpRequestException("Spotify rate limit", null, HttpStatusCode.TooManyRequests);
            }

            return response;
        }
    }

    public override void Dispose()
    {
        _poke.Dispose();
        base.Dispose();
    }

    private static JsonObject Transfer(string deviceId, bool play) =>
        new() { ["device_ids"] = new JsonArray(deviceId), ["play"] = play };

    /// <summary>With nothing active: the speaker to start on, from a fresh device list (<see cref="MediaState.DeviceToStart"/>).</summary>
    private async Task<MediaDevice?> DeviceToStartAsync(CancellationToken cancellationToken)
    {
        using (var devicesJson = await GetAsync(SpotifyMapper.DevicesPath, cancellationToken))
        {
            _devices = devicesJson is null ? [] : SpotifyMapper.ToDevices(devicesJson.RootElement);
            _devicesAt = time.GetUtcNow();
        }

        return MediaState.DeviceToStart(_devices, _lastDeviceId, options.Value.PanelDeviceName);
    }

    private void Poke()
    {
        if (_poke.CurrentCount == 0)
        {
            try
            {
                _poke.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already poked.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Spotify sign-in no longer works: {Reason}")]
    private static partial void LogSignInExpired(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Spotify asked us to slow down; waiting {Seconds} s")]
    private static partial void LogRateLimited(ILogger logger, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the Spotify player ({Failure})")]
    private static partial void LogPollFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "Spotify refused {Method} {Path} ({Status})")]
    private static partial void LogCommandRefused(ILogger logger, string method, string path, int status);
}
