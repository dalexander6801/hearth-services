using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>
/// The smart plugs, as Home Assistant's Tuya integration (Smart Life) shows them: each plug's switch entity,
/// with the plug's power reading when it has one. Changes arrive through <see cref="HomeAssistantConnection"/>;
/// commands are <c>switch.turn_on</c> and <c>switch.turn_off</c>. A plug Home Assistant can't reach shows as
/// off with no reading, and is named on the health screen.
/// </summary>
public sealed class HomeAssistantPlugs(
    HomeAssistantConnection homeAssistant,
    StateStore store,
    IntegrationRegistry integrations,
    IOptions<HomeAssistantOptions> options) : IPlugProvider, IHostedService
{
    private readonly Lock _gate = new();
    private IReadOnlyList<Plug> _plugs = [];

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

    public async Task<bool> SetAsync(string plugId, bool on, CancellationToken cancellationToken)
    {
        bool known;
        lock (_gate)
        {
            known = _plugs.Any(plug => plug.Id == plugId);
        }

        if (!known)
        {
            return false;
        }

        await homeAssistant.CallServiceAsync("switch", on ? "turn_on" : "turn_off", [plugId], cancellationToken);
        return true;
    }

    public async Task SetAllAsync(bool on, CancellationToken cancellationToken)
    {
        List<string> ids;
        lock (_gate)
        {
            ids = [.. _plugs.Select(plug => plug.Id)];
        }

        // One call: Home Assistant switches them together and skips any it can't reach.
        if (ids.Count > 0)
        {
            await homeAssistant.CallServiceAsync("switch", on ? "turn_on" : "turn_off", ids, cancellationToken);
        }
    }

    private void OnChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        // Changes arrive on the connection's thread, possibly while StartAsync runs.
        lock (_gate)
        {
            var view = homeAssistant.Current;
            if (view.Status != HomeAssistantStatus.Connected)
            {
                // The plugs stay as last seen; the health screen says why they may be stale.
                var (offline, why) = HomeAssistantMapper.ConnectionHealth(view.Status);
                integrations.Report(Integrations.Plugs, offline, why);
                return;
            }

            var report = HomeAssistantMapper.Plugs(view.Snapshot, [.. options.Value.Plugs]);
            if (!report.Plugs.SequenceEqual(_plugs))
            {
                _plugs = report.Plugs;
                store.Update(state => state with { Plugs = new PlugsState(report.Plugs) });
            }

            var (status, detail) = HomeAssistantMapper.PlugsHealth(report);
            integrations.Report(Integrations.Plugs, status, detail);
        }
    }
}
