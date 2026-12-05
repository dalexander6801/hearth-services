using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Health;

/// <summary>
/// Puts the configured people on the Health page, with nothing read yet, before the adapters that fill in their
/// Apple Health and Strava start. A source nobody has set up says so on the health screen; nobody gets made-up data.
/// </summary>
public sealed class HealthRoster(
    StateStore store,
    IntegrationRegistry integrations,
    IOptions<HealthOptions> health,
    IOptions<HomeAssistantOptions> homeAssistant,
    IOptions<StravaOptions> strava) : IHostedService
{
    internal const string AppleHealthNotSetUp = "Not set up: give someone an AppleHealth automation name (deploy/.env.example)";
    internal const string StravaNotSetUp = "Not set up: add Strava's keys and run deploy/strava-auth.ps1 (deploy/.env.example)";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var appleHealth = homeAssistant.Value.IsConfigured;
        var workouts = strava.Value.IsConfigured;
        var people = People(health.Value, appleHealth, workouts);
        store.Update(state => state with { Health = new HealthState(people) });

        if (!appleHealth)
        {
            integrations.Report(Integrations.AppleHealth, IntegrationStatus.NotConfigured, HomeAssistantOptions.NotConnectedDetail);
        }
        else if (!health.Value.AnyAppleHealth)
        {
            integrations.Report(Integrations.AppleHealth, IntegrationStatus.NotConfigured, AppleHealthNotSetUp);
        }

        if (!workouts || !health.Value.AnyStrava)
        {
            integrations.Report(Integrations.Strava, IntegrationStatus.NotConfigured, StravaNotSetUp);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Everyone named in the settings, each marked with the sources that will fill their page.</summary>
    internal static IReadOnlyList<HealthPerson> People(HealthOptions options, bool homeAssistant, bool strava) =>
    [
        .. options.Named.Select(entry => HealthPerson.Empty(
            entry.Id,
            entry.Person.Name.Trim(),
            appleHealth: homeAssistant && HealthOptions.HasAppleHealth(entry.Person),
            strava: strava && HealthOptions.HasStrava(entry.Person))),
    ];
}
