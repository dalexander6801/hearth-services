using Hearth.Domain;

namespace Hearth.Application;

/// <summary>Where each integration reports how it is doing; shown on the panel's health screen.</summary>
public sealed class IntegrationRegistry(StateStore store)
{
    public void Report(IntegrationInfo integration, IntegrationStatus status, string? detail = null)
    {
        ArgumentNullException.ThrowIfNull(integration);
        Report(integration.Id, integration.Name, status, detail);
    }

    public void Report(string id, string name, IntegrationStatus status, string? detail = null)
    {
        var entry = new Integration(id, name, status, detail);
        store.Update(state =>
        {
            var others = state.System.Integrations.Where(i => i.Id != id);
            var all = others.Append(entry).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
            // Skip the write when nothing changed, so a provider can report on every poll.
            return state.System.Integrations.SequenceEqual(all) ? state : state with { System = state.System with { Integrations = all } };
        });
    }
}
