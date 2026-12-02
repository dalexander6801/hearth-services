using Hearth.Application;
using Hearth.Infrastructure.Nest;
using Hearth.Infrastructure.Simulated;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

/// <summary>Which adapter each integration gets. Services are only resolved, never started, so nothing touches the network.</summary>
public class RegistrationTests
{
    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<StateStore>()
            .AddSingleton<IntegrationRegistry>();
        services.AddHearthInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Without_nest_settings_the_thermostat_is_simulated()
    {
        using var provider = Build([]);

        provider.GetRequiredService<IClimateProvider>().ShouldBeOfType<SimulatedClimate>();
    }

    [Fact]
    public void With_nest_settings_the_thermostat_is_the_real_nest()
    {
        using var provider = Build(new()
        {
            ["Nest:ProjectId"] = "project",
            ["Nest:ClientId"] = "client",
            ["Nest:ClientSecret"] = "secret",
            ["Nest:RefreshToken"] = "refresh",
        });

        provider.GetRequiredService<IClimateProvider>().ShouldBeOfType<NestClimate>();
    }

    [Fact]
    public void Half_finished_nest_settings_keep_the_simulated_thermostat()
    {
        using var provider = Build(new() { ["Nest:ProjectId"] = "project", ["Nest:ClientId"] = "client" });

        provider.GetRequiredService<IClimateProvider>().ShouldBeOfType<SimulatedClimate>();
    }

    [Fact]
    public void Configured_routines_are_checked_at_startup()
    {
        using var provider = BuildApplication(new()
        {
            ["Routines:Items:0:Id"] = "kettle",
            ["Routines:Items:0:Name"] = "Kettle",
            ["Routines:Items:0:Actions:0:Kind"] = "Plug",
            ["Routines:Items:0:Actions:0:On"] = "true",
        });

        // What the host runs for ValidateOnStart before it starts any service.
        var ex = Should.Throw<OptionsValidationException>(provider.GetRequiredService<IStartupValidator>().Validate);

        ex.Message.ShouldContain("TargetId (the plug id) is required");
    }

    [Fact]
    public void Valid_routines_pass_the_startup_check()
    {
        using var provider = BuildApplication(new()
        {
            ["Routines:Items:0:Id"] = "kettle",
            ["Routines:Items:0:Name"] = "Kettle",
            ["Routines:Items:0:Actions:0:Kind"] = "Plug",
            ["Routines:Items:0:Actions:0:TargetId"] = "kettle-plug",
            ["Routines:Items:0:Actions:0:On"] = "true",
        });

        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    private static ServiceProvider BuildApplication(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddLogging().AddHearthApplication(configuration).BuildServiceProvider();
    }
}
