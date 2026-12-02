using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>Stand-in thermostat until the Nest settings are in place (deploy/nest-auth.ps1).</summary>
public sealed class SimulatedClimate(StateStore store, IntegrationRegistry integrations) : IClimateProvider, IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Update(state => state with { Climate = new ClimateState(68, 70, ClimateMode.Heat, ClimateAction.Heating) });
        integrations.Report(Integrations.Nest, IntegrationStatus.Simulated, "Not connected: run deploy/nest-auth.ps1");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SetTargetAsync(double targetF, CancellationToken cancellationToken)
    {
        store.Update(state => state with { Climate = state.Climate.WithTarget(targetF) });
        return Task.CompletedTask;
    }
}
