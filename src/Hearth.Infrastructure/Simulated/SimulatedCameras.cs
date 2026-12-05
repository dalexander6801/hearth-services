using System.Runtime.CompilerServices;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>Stand-in cameras with no pictures and no live view, until Home Assistant brings the Ring cameras.</summary>
public sealed class SimulatedCameras(StateStore store, IntegrationRegistry integrations, HomeClock clock) : ICameras, IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        store.Update(state => state with
        {
            Cameras = new CamerasState(
            [
                new CameraState("front-door", "Front door", DoorEventKind.Person, now.AddMinutes(-12), null, false, true),
                new CameraState("garden", "Garden", DoorEventKind.Motion, now.AddHours(-3), null, false, true),
                new CameraState("garage", "Garage", null, null, null, false, true),
            ]),
        });
        integrations.Report(Integrations.Cameras, IntegrationStatus.Simulated, HomeAssistantOptions.NotConnectedDetail);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<CameraImage?> SnapshotAsync(string cameraId, CancellationToken cancellationToken) => Task.FromResult<CameraImage?>(null);

    public Task<LiveConfig?> LiveConfigAsync(string cameraId, CancellationToken cancellationToken) => Task.FromResult<LiveConfig?>(null);

    public async IAsyncEnumerable<LiveSignal> LiveAsync(string cameraId, string offer, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield return new LiveSignal(LiveSignalKind.Error, Error: "Live view needs Home Assistant with the Ring integration.");
    }

    public Task<bool> LiveCandidateAsync(string cameraId, string sessionId, IceCandidate candidate, CancellationToken cancellationToken) => Task.FromResult(false);
}
