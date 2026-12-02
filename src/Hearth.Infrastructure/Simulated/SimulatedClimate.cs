using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>Stand-in thermostat until the Nest settings are in place (deploy/nest-auth.ps1).</summary>
public sealed class SimulatedClimate(StateStore store, IntegrationRegistry integrations) : IClimateProvider, IHostedService
{
    public const double MinTargetF = 50;
    public const double MaxTargetF = 90;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Update(state => state with { Climate = new ClimateState(68, 70, ClimateMode.Heat, ClimateAction.Heating) });
        integrations.Report("nest", "Nest thermostat", IntegrationStatus.Simulated, "Not connected: run deploy/nest-auth.ps1");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SetTargetAsync(double targetF, CancellationToken cancellationToken)
    {
        store.Update(state =>
        {
            var target = Math.Clamp(Math.Round(targetF), MinTargetF, MaxTargetF);
            var climate = state.Climate;
            var action = climate.Mode switch
            {
                ClimateMode.Heat when target > climate.CurrentF => ClimateAction.Heating,
                ClimateMode.Cool when target < climate.CurrentF => ClimateAction.Cooling,
                _ => ClimateAction.Idle,
            };
            return state with { Climate = climate with { TargetF = target, Action = action } };
        });
        return Task.CompletedTask;
    }
}
