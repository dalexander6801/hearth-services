using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>Stand-in smart plugs until Home Assistant is set up. The real ones are Tuya (Smart Life), through Home Assistant.</summary>
public sealed class SimulatedPlugs(StateStore store, IntegrationRegistry integrations) : IPlugProvider, IHostedService
{
    private static readonly Dictionary<string, double> DrawWhenOn = new()
    {
        ["floor-lamp"] = 9,
        ["coffee-maker"] = 950,
        ["desk-fan"] = 32,
    };

    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Update(state => state with
        {
            Plugs = new PlugsState(
            [
                With(new Plug("floor-lamp", "Floor lamp", false, 0), true),
                new Plug("coffee-maker", "Coffee maker", false, 0),
                new Plug("desk-fan", "Desk fan", false, 0),
            ]),
        });
        integrations.Report(Integrations.Plugs, IntegrationStatus.Simulated, HomeAssistantOptions.NotConnectedDetail);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> SetAsync(string plugId, bool on, CancellationToken cancellationToken)
    {
        var found = false;
        store.Update(state =>
        {
            var plugs = state.Plugs.Plugs.Select(plug =>
            {
                if (plug.Id != plugId)
                {
                    return plug;
                }

                found = true;
                return With(plug, on);
            }).ToList();
            return found ? state with { Plugs = new PlugsState(plugs) } : state;
        });
        return Task.FromResult(found);
    }

    public Task SetAllAsync(bool on, CancellationToken cancellationToken)
    {
        store.Update(state => state with { Plugs = new PlugsState([.. state.Plugs.Plugs.Select(plug => With(plug, on))]) });
        return Task.CompletedTask;
    }

    private static Plug With(Plug plug, bool on) =>
        plug with { On = on, Watts = on ? DrawWhenOn.GetValueOrDefault(plug.Id) : 0 };
}
