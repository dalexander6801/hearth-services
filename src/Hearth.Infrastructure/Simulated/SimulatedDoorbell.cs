using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>A made-up front-door event and no camera, until Home Assistant brings the Ring doorbell.</summary>
public sealed class SimulatedDoorbell(StateStore store, IntegrationRegistry integrations, HomeClock clock) : IDoorCamera, IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Update(state => state with { Door = new DoorState(DoorEventKind.Person, clock.UtcNow.AddMinutes(-12), null) });
        integrations.Report(Integrations.Ring, IntegrationStatus.Simulated, HomeAssistantOptions.NotConnectedDetail);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<CameraImage?> SnapshotAsync(CancellationToken cancellationToken) => Task.FromResult<CameraImage?>(null);
}
