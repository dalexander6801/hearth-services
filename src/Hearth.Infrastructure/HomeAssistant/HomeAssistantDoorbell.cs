using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>
/// The Ring doorbell through Home Assistant's Ring integration: its press and motion event entities give the
/// last event, and its camera's still is served at <see cref="DoorSnapshot.Path"/>, fetched here so Home
/// Assistant's token never reaches the browser.
/// </summary>
public sealed partial class HomeAssistantDoorbell(
    HomeAssistantConnection homeAssistant,
    StateStore store,
    IntegrationRegistry integrations,
    IOptions<HomeAssistantOptions> options,
    TimeProvider time,
    ILogger<HomeAssistantDoorbell> logger) : IDoorCamera, IHostedService, IDisposable
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _fetching = new(1, 1);
    private DoorState? _door;
    private string? _camera;
    private CachedStill? _cached;

    /// <summary>
    /// How long a still is served from memory. Home Assistant draws Ring's still from the latest recording with
    /// ffmpeg, which is slow on a Pi; the snapshot address changes when the recording does.
    /// </summary>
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

    public async Task<CameraImage?> SnapshotAsync(CancellationToken cancellationToken)
    {
        string? camera;
        string? url;
        lock (_gate)
        {
            camera = _camera;
            url = _door?.SnapshotUrl;
        }

        if (camera is null || url is null)
        {
            return null;
        }

        if (Fresh(url) is { } hit)
        {
            return hit;
        }

        // Several panels opening at once ask Home Assistant once.
        await _fetching.WaitAsync(cancellationToken);
        try
        {
            if (Fresh(url) is { } fetched)
            {
                return fetched;
            }

            CameraImage? image = null;
            try
            {
                image = await homeAssistant.CameraImageAsync(camera, cancellationToken);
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
                    return _cached?.Image;
                }

                _cached = new CachedStill(url, image, time.GetUtcNow());
                return image;
            }
        }
        finally
        {
            _fetching.Release();
        }
    }

    private CameraImage? Fresh(string url)
    {
        lock (_gate)
        {
            return _cached is { } cached && cached.Url == url && time.GetUtcNow() - cached.At < StillMaxAge ? cached.Image : null;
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
                integrations.Report(Integrations.Ring, offline, why);
                return;
            }

            var doorbell = options.Value.Doorbell;
            var report = HomeAssistantMapper.Door(view.Snapshot, doorbell);
            _camera = report.CameraEntityId;
            if (report.State != _door)
            {
                _door = report.State;
                store.Update(state => state with { Door = report.State });
            }

            var (status, detail) = HomeAssistantMapper.DoorHealth(report, doorbell);
            integrations.Report(Integrations.Ring, status, detail);
        }
    }

    private sealed record CachedStill(string Url, CameraImage Image, DateTimeOffset At);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not fetch the door camera's still from Home Assistant ({Failure})")]
    private static partial void LogStillFailed(ILogger logger, string failure);
}
