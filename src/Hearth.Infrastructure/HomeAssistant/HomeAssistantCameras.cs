using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>
/// Every Ring camera through Home Assistant's Ring integration. Stills are fetched here, so Home Assistant's token
/// never reaches the browser. Live view is WebRTC between the panel and Ring: Hearth passes the panel's offer and
/// candidates to Home Assistant and its answer and candidates back, and ends the session in Home Assistant when
/// the panel stops watching.
/// </summary>
public sealed partial class HomeAssistantCameras(
    HomeAssistantConnection homeAssistant,
    StateStore store,
    IntegrationRegistry integrations,
    TimeProvider time,
    ILogger<HomeAssistantCameras> logger) : ICameras, IHostedService, IDisposable
{
    /// <summary>Live views at once, across all panels: enough for every panel to watch one, and a bound on a page that keeps asking.</summary>
    internal const int MaxLiveViews = 3;

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _fetching = new(1, 1);
    private ImmutableDictionary<string, CameraEntry> _cameras = ImmutableDictionary<string, CameraEntry>.Empty;
    private CamerasState? _published;
    private ImmutableDictionary<string, CachedStill> _stills = ImmutableDictionary<string, CachedStill>.Empty;
    private int _liveViews;

    /// <summary>How long a still is served from memory; Home Assistant draws it with ffmpeg, which is slow on a Pi.</summary>
    internal TimeSpan StillMaxAge { get; set; } = TimeSpan.FromMinutes(1);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        homeAssistant.Changed += OnChanged;
        Refresh();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        homeAssistant.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    public void Dispose() => _fetching.Dispose();

    public async Task<CameraImage?> SnapshotAsync(string cameraId, CancellationToken cancellationToken)
    {
        if (Camera(cameraId) is not { StillEntityId: { } entityId, State.SnapshotUrl: { } url })
        {
            return null;
        }

        if (Fresh(cameraId, url) is { } hit)
        {
            return hit;
        }

        // Several panels opening the screen at once ask Home Assistant once per camera.
        await _fetching.WaitAsync(cancellationToken);
        try
        {
            if (Fresh(cameraId, url) is { } fetched)
            {
                return fetched;
            }

            CameraImage? image = null;
            try
            {
                image = await homeAssistant.CameraImageAsync(entityId, cancellationToken);
            }
            catch (Exception ex) when (ex.IsRecoverable(cancellationToken))
            {
                LogStillFailed(logger, ex.GetType().Name);
            }

            lock (_gate)
            {
                if (image is null)
                {
                    // An older still beats none.
                    return _stills.GetValueOrDefault(cameraId)?.Image;
                }

                _stills = _stills.SetItem(cameraId, new CachedStill(url, image, time.GetUtcNow()));
                return image;
            }
        }
        finally
        {
            _fetching.Release();
        }
    }

    public async Task<LiveConfig?> LiveConfigAsync(string cameraId, CancellationToken cancellationToken)
    {
        if (Camera(cameraId)?.LiveEntityId is not { } entityId)
        {
            return null;
        }

        try
        {
            return HomeAssistantLiveMapper.ParseClientConfig(await homeAssistant.RequestAsync(HomeAssistantLiveMapper.ClientConfigRequest(entityId), cancellationToken));
        }
        catch (HomeAssistantException ex)
        {
            // The browser's own defaults still find a way on most networks.
            LogLiveFailed(logger, "get the connection settings", ex.Message);
            return new LiveConfig([], null);
        }
    }

    public async IAsyncEnumerable<LiveSignal> LiveAsync(string cameraId, string offer, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Camera(cameraId)?.LiveEntityId is not { } entityId)
        {
            yield return Failed("This camera has no live view.");
            yield break;
        }

        if (Interlocked.Increment(ref _liveViews) > MaxLiveViews)
        {
            Interlocked.Decrement(ref _liveViews);
            yield return Failed("Too many live views are open. Close one and try again.");
            yield break;
        }

        try
        {
            await using var events = homeAssistant.SubscribeAsync(HomeAssistantLiveMapper.OfferRequest(entityId, offer), cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                LiveSignal? signal;
                try
                {
                    if (!await events.MoveNextAsync())
                    {
                        yield break;
                    }

                    signal = HomeAssistantLiveMapper.ParseSignal(events.Current);
                }
                catch (Exception ex) when (ex.IsRecoverable(cancellationToken))
                {
                    LogLiveFailed(logger, "watch live", ex.Message);
                    signal = Failed(ex is HomeAssistantException ? ex.Message : "The connection to Home Assistant closed.");
                }

                if (signal is null)
                {
                    continue;
                }

                if (signal.Kind == LiveSignalKind.Error)
                {
                    LogLiveRefused(logger, signal.Error ?? "");
                }

                yield return signal;
                if (signal.Kind == LiveSignalKind.Error)
                {
                    yield break;
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _liveViews);
        }
    }

    public async Task<bool> LiveCandidateAsync(string cameraId, string sessionId, IceCandidate candidate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (Camera(cameraId)?.LiveEntityId is not { } entityId)
        {
            return false;
        }

        try
        {
            await homeAssistant.RequestAsync(HomeAssistantLiveMapper.CandidateRequest(entityId, sessionId, candidate), cancellationToken);
        }
        catch (HomeAssistantException ex)
        {
            // One candidate the camera did not take leaves the others to find the way.
            LogLiveFailed(logger, "pass on a network candidate", ex.Message);
        }

        return true;
    }

    private static LiveSignal Failed(string why) => new(LiveSignalKind.Error, Error: why);

    private CameraEntry? Camera(string cameraId)
    {
        lock (_gate)
        {
            return _cameras.GetValueOrDefault(cameraId);
        }
    }

    private CameraImage? Fresh(string cameraId, string url)
    {
        lock (_gate)
        {
            return _stills.GetValueOrDefault(cameraId) is { } cached && cached.Url == url && time.GetUtcNow() - cached.At < StillMaxAge ? cached.Image : null;
        }
    }

    private void OnChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        lock (_gate)
        {
            var view = homeAssistant.Current;
            if (view.Status != HomeAssistantStatus.Connected)
            {
                var (offline, why) = HomeAssistantMapper.ConnectionHealth(view.Status);
                integrations.Report(Integrations.Cameras, offline, why);
                return;
            }

            var cameras = HomeAssistantMapper.Cameras(view.Snapshot);
            _cameras = cameras.ToImmutableDictionary(c => c.State.Id, StringComparer.Ordinal);
            var state = new CamerasState([.. cameras.Select(c => c.State)]);
            if (state != _published)
            {
                _published = state;
                store.Update(home => home with { Cameras = state });
            }

            var (status, detail) = HomeAssistantMapper.CamerasHealth(cameras);
            integrations.Report(Integrations.Cameras, status, detail);
        }
    }

    private sealed record CachedStill(string Url, CameraImage Image, DateTimeOffset At);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not fetch a camera's still from Home Assistant ({Failure})")]
    private static partial void LogStillFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live view: could not {What}: {Reason}")]
    private static partial void LogLiveFailed(ILogger logger, string what, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live view: the camera's side ended it: {Reason}")]
    private static partial void LogLiveRefused(ILogger logger, string reason);
}
