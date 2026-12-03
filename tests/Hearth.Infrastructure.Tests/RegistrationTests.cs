using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Hue;
using Hearth.Infrastructure.Nest;
using Hearth.Infrastructure.Simulated;
using Hearth.Infrastructure.Spotify;
using Hearth.Infrastructure.Traffic;
using Hearth.Infrastructure.Weather;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

/// <summary>
/// Which adapter each integration gets, registered as the API does it. Services are only resolved,
/// or started with every HTTP client refused before it reaches the network.
/// </summary>
public class RegistrationTests
{
    private static IServiceCollection Services(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddHearthApplication(configuration)
            .AddHearthInfrastructure(configuration);
        return services;
    }

    private static ServiceProvider Build(Dictionary<string, string?> settings) => Services(settings).BuildServiceProvider();

    private static List<Type?> HostedServiceTypes(Dictionary<string, string?> settings) =>
        [.. Services(settings).Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType)];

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
    public void Without_hue_settings_the_lights_are_simulated()
    {
        using var provider = Build([]);

        provider.GetRequiredService<ILightingProvider>().ShouldBeOfType<SimulatedLighting>();
    }

    [Fact]
    public void With_hue_settings_the_lights_are_the_real_bridge()
    {
        using var provider = Build(new() { ["Hue:BridgeAddress"] = "192.0.2.10", ["Hue:AppKey"] = "app-key" });

        provider.GetRequiredService<ILightingProvider>().ShouldBeOfType<HueLighting>();
        // The same instance answers commands and runs as the background worker.
        provider.GetServices<IHostedService>().ShouldContain(provider.GetRequiredService<HueLighting>());
    }

    [Theory]
    [InlineData("Hue:BridgeAddress", "192.0.2.10")]
    [InlineData("Hue:AppKey", "app-key")]
    public void Half_finished_hue_settings_keep_the_simulated_lights(string key, string value)
    {
        using var provider = Build(new() { [key] = value, ["Hue:CertificateSha256"] = "00" });

        provider.GetRequiredService<ILightingProvider>().ShouldBeOfType<SimulatedLighting>();
    }

    [Fact]
    public void Without_spotify_settings_the_music_is_simulated()
    {
        using var provider = Build([]);

        provider.GetRequiredService<IMediaProvider>().ShouldBeOfType<SimulatedMedia>();
        // One instance plays and browses, so what the browser lists is what the player can start.
        provider.GetRequiredService<IMediaLibrary>().ShouldBeSameAs(provider.GetRequiredService<IMediaProvider>());
    }

    [Fact]
    public void With_spotify_settings_the_music_is_the_real_spotify()
    {
        using var provider = Build(new() { ["Spotify:ClientId"] = "client", ["Spotify:RefreshToken"] = "refresh" });

        provider.GetRequiredService<IMediaProvider>().ShouldBeOfType<SpotifyMedia>();
        provider.GetRequiredService<IMediaLibrary>().ShouldBeSameAs(provider.GetRequiredService<IMediaProvider>());
    }

    [Theory]
    [InlineData("Spotify:ClientId", "client")]
    [InlineData("Spotify:RefreshToken", "refresh")]
    public void Half_finished_spotify_settings_keep_the_simulated_music(string key, string value)
    {
        using var provider = Build(new() { [key] = value });

        provider.GetRequiredService<IMediaProvider>().ShouldBeOfType<SimulatedMedia>();
    }

    [Fact]
    public void Plugs_are_simulated()
    {
        using var provider = Build([]);

        provider.GetRequiredService<IPlugProvider>().ShouldBeOfType<SimulatedPlugs>();
    }

    [Fact]
    public void Without_a_tomtom_key_the_commute_is_simulated()
    {
        var hosted = HostedServiceTypes(new()
        {
            ["TomTom:Origin:Latitude"] = "1",
            ["TomTom:Origin:Longitude"] = "1",
            ["TomTom:Destinations:0:Id"] = "work",
            ["TomTom:Destinations:0:Latitude"] = "2",
            ["TomTom:Destinations:0:Longitude"] = "2",
        });

        hosted.ShouldContain(typeof(SimulatedCommute));
        hosted.ShouldNotContain(typeof(TomTomCommute));
    }

    [Fact]
    public void With_a_key_and_origin_but_unplaced_destinations_the_commute_stays_simulated()
    {
        // appsettings.json names the destinations; until their coordinates are set, there is nowhere to route to.
        var hosted = HostedServiceTypes(new()
        {
            ["TomTom:ApiKey"] = "key",
            ["TomTom:Origin:Latitude"] = "1",
            ["TomTom:Origin:Longitude"] = "1",
            ["TomTom:Destinations:0:Id"] = "downtown",
            ["TomTom:Destinations:0:Name"] = "Downtown",
        });

        hosted.ShouldContain(typeof(SimulatedCommute));
        hosted.ShouldNotContain(typeof(TomTomCommute));
    }

    [Fact]
    public void With_a_key_origin_and_placed_destinations_the_commute_is_tomtom()
    {
        var hosted = HostedServiceTypes(new()
        {
            ["TomTom:ApiKey"] = "key",
            ["TomTom:Origin:Latitude"] = "1",
            ["TomTom:Origin:Longitude"] = "1",
            ["TomTom:Destinations:0:Id"] = "downtown",
            ["TomTom:Destinations:0:Latitude"] = "2",
            ["TomTom:Destinations:0:Longitude"] = "2",
        });

        hosted.ShouldContain(typeof(TomTomCommute));
        hosted.ShouldNotContain(typeof(SimulatedCommute));
    }

    [Fact]
    public void Without_settings_the_commute_is_simulated()
    {
        var hosted = HostedServiceTypes([]);

        hosted.ShouldContain(typeof(SimulatedCommute));
        hosted.ShouldNotContain(typeof(TomTomCommute));
    }

    [Fact]
    public void Weather_comes_from_open_meteo_by_default()
    {
        using var provider = Build([]);

        provider.GetRequiredService<IOptions<WeatherOptions>>().Value.Provider.ShouldBe("openMeteo");
        HostedServiceTypes([]).ShouldContain(typeof(OpenMeteoWeather));
    }

    [Fact]
    public async Task With_no_settings_every_integration_starts_simulated_without_the_network()
    {
        var network = new RefusedNetwork();
        using var provider = Build(new() { ["Weather:Provider"] = "simulated" }, network);

        await RunAllAsync(provider, async () =>
        {
            var store = provider.GetRequiredService<StateStore>();
            await EventuallyAsync(() => store.Current.System.Integrations.Count >= Integrations.All.Count);

            var integrations = store.Current.System.Integrations;
            integrations.Select(i => i.Id).ShouldBe(Integrations.All.Select(i => i.Id), ignoreOrder: true);
            integrations.ShouldAllBe(i => i.Status == IntegrationStatus.Simulated);
        });

        network.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task With_the_open_meteo_provider_the_weather_asks_open_meteo()
    {
        var network = new RefusedNetwork();
        using var provider = Build([], network);

        await RunAllAsync(provider, async () =>
        {
            var request = await network.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            request.Host.ShouldBe("api.open-meteo.com");
            provider.GetRequiredService<StateStore>().Current.System.Integrations
                .Single(i => i.Id == Integrations.Weather.Id).Status.ShouldNotBe(IntegrationStatus.Simulated);
        });
    }

    [Fact]
    public void Configured_routines_are_checked_at_startup()
    {
        using var provider = Build(new()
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
        using var provider = Build(new()
        {
            ["Routines:Items:0:Id"] = "kettle",
            ["Routines:Items:0:Name"] = "Kettle",
            ["Routines:Items:0:Actions:0:Kind"] = "Plug",
            ["Routines:Items:0:Actions:0:TargetId"] = "kettle-plug",
            ["Routines:Items:0:Actions:0:On"] = "true",
        });

        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    /// <summary>Every HTTP client the infrastructure creates gets <paramref name="network"/> as its only way out.</summary>
    private static ServiceProvider Build(Dictionary<string, string?> settings, RefusedNetwork network)
    {
        var services = Services(settings);
        services.ConfigureHttpClientDefaults(client => client.ConfigurePrimaryHttpMessageHandler(() => network));
        return services.BuildServiceProvider();
    }

    private static async Task RunAllAsync(ServiceProvider provider, Func<Task> whileRunning)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var hosted = provider.GetServices<IHostedService>().ToList();
        foreach (var service in hosted)
        {
            await service.StartAsync(cancellationToken);
        }

        try
        {
            await whileRunning();
        }
        finally
        {
            foreach (var service in Enumerable.Reverse(hosted))
            {
                await service.StopAsync(cancellationToken);
            }
        }
    }

    /// <summary>Background services run on their own threads, so give them a moment to report.</summary>
    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Records each request and fails it as an unreachable network would.</summary>
    private sealed class RefusedNetwork : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly List<Uri> _requests = [];

        public TaskCompletionSource<Uri> FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<Uri> Requests
        {
            get
            {
                lock (_gate)
                {
                    return [.. _requests];
                }
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _requests.Add(request.RequestUri!);
            }

            FirstRequest.TrySetResult(request.RequestUri!);
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("No network in tests"));
        }
    }
}
