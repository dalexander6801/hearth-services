using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;
using Hearth.Infrastructure.Hue;
using Hearth.Infrastructure.Nest;
using Hearth.Infrastructure.Calendars;
using Hearth.Infrastructure.Health;
using Hearth.Infrastructure.News;
using Hearth.Infrastructure.Simulated;
using Hearth.Infrastructure.Spotify;
using Hearth.Infrastructure.Strava;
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
    public void Without_a_home_assistant_token_the_plugs_and_doorbell_are_simulated()
    {
        using var provider = Build(new() { ["HomeAssistant:Url"] = "http://192.0.2.20:8123" });

        provider.GetRequiredService<IPlugProvider>().ShouldBeOfType<SimulatedPlugs>();
        provider.GetRequiredService<IDoorCamera>().ShouldBeOfType<SimulatedDoorbell>();
        provider.GetService<HomeAssistantConnection>().ShouldBeNull();
    }

    [Fact]
    public void With_a_home_assistant_token_the_plugs_and_doorbell_come_from_home_assistant()
    {
        using var provider = Build(new() { ["HomeAssistant:Token"] = "token" });

        provider.GetRequiredService<IPlugProvider>().ShouldBeOfType<HomeAssistantPlugs>();
        provider.GetRequiredService<IDoorCamera>().ShouldBeOfType<HomeAssistantDoorbell>();
        // One connection, which runs as a background worker; the adapters too, so they follow its changes.
        var hosted = provider.GetServices<IHostedService>().ToList();
        hosted.ShouldContain(provider.GetRequiredService<HomeAssistantConnection>());
        hosted.ShouldContain(provider.GetRequiredService<HomeAssistantPlugs>());
        hosted.ShouldContain(provider.GetRequiredService<HomeAssistantDoorbell>());
        HostedServiceTypes([]).ShouldContain(typeof(SimulatedHousehold));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://192.0.2.20")]
    public void A_home_assistant_address_that_is_not_http_keeps_them_simulated(string url)
    {
        using var provider = Build(new() { ["HomeAssistant:Token"] = "token", ["HomeAssistant:Url"] = url });

        provider.GetRequiredService<IPlugProvider>().ShouldBeOfType<SimulatedPlugs>();
    }

    [Fact]
    public void Home_assistant_settings_read_the_plug_list_and_doorbell_name()
    {
        using var provider = Build(new()
        {
            ["HomeAssistant:Token"] = "token",
            ["HomeAssistant:Plugs:0"] = "switch.plug_1_socket_1",
            ["HomeAssistant:Plugs:1"] = "switch.plug_2_socket_1",
            ["HomeAssistant:Doorbell"] = "Front door",
        });

        var options = provider.GetRequiredService<IOptions<HomeAssistantOptions>>().Value;
        options.Url.ShouldBe("http://127.0.0.1:8123");
        options.WebSocketUri.ShouldBe(new Uri("ws://127.0.0.1:8123/api/websocket"));
        options.Plugs.ShouldBe(["switch.plug_1_socket_1", "switch.plug_2_socket_1"]);
        options.Doorbell.ShouldBe("Front door");
    }

    [Fact]
    public async Task Home_assistant_commands_carry_the_token_to_the_configured_address()
    {
        var network = new RefusedNetwork();
        using var provider = Build(new() { ["HomeAssistant:Token"] = "token", ["HomeAssistant:Url"] = "https://ha.example.test:8443/" }, network);

        await Should.ThrowAsync<HttpRequestException>(() =>
            provider.GetRequiredService<HomeAssistantConnection>().CallServiceAsync("switch", "turn_on", ["switch.plug_1_socket_1"], TestContext.Current.CancellationToken));

        network.Requests.ShouldBe([new Uri("https://ha.example.test:8443/api/services/switch/turn_on")]);
        network.Authorizations.ShouldBe(["Bearer token"]);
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
    public void Without_calendars_the_calendar_is_simulated()
    {
        var hosted = HostedServiceTypes([]);

        hosted.ShouldContain(typeof(SimulatedHousehold));
        hosted.ShouldNotContain(typeof(IcsCalendar));
    }

    [Fact]
    public void With_calendar_addresses_the_calendar_is_read_from_them()
    {
        var hosted = HostedServiceTypes(new()
        {
            ["Calendar:Calendars:0:Name"] = "Family",
            ["Calendar:Calendars:0:Url"] = "https://calendar.example.com/family.ics",
            ["Calendar:Calendars:1:Name"] = "Work",
            ["Calendar:Calendars:1:Url"] = "webcal://calendar.example.com/work.ics",
        });

        hosted.ShouldContain(typeof(IcsCalendar));
        hosted.ShouldNotContain(typeof(SimulatedHousehold));
    }

    [Fact]
    public void Calendar_switched_off_stays_simulated_with_addresses_set()
    {
        var hosted = HostedServiceTypes(new()
        {
            ["Calendar:Provider"] = "simulated",
            ["Calendar:Calendars:0:Name"] = "Family",
            ["Calendar:Calendars:0:Url"] = "https://calendar.example.com/family.ics",
        });

        hosted.ShouldContain(typeof(SimulatedHousehold));
        hosted.ShouldNotContain(typeof(IcsCalendar));
    }

    [Fact]
    public void Without_news_feeds_the_news_is_simulated()
    {
        var hosted = HostedServiceTypes([]);

        hosted.ShouldContain(typeof(SimulatedNews));
        hosted.ShouldNotContain(typeof(RssNews));
    }

    [Fact]
    public void With_a_news_feed_the_news_is_read_from_it()
    {
        var hosted = HostedServiceTypes(new() { ["News:Feeds:0:Name"] = "Example News", ["News:Feeds:0:Url"] = "https://news.example.com/rss.xml" });

        hosted.ShouldContain(typeof(RssNews));
        hosted.ShouldNotContain(typeof(SimulatedNews));
    }

    [Fact]
    public void News_switched_off_stays_simulated_with_feeds_set()
    {
        var hosted = HostedServiceTypes(new()
        {
            ["News:Provider"] = "simulated",
            ["News:Feeds:0:Name"] = "Example News",
            ["News:Feeds:0:Url"] = "https://news.example.com/rss.xml",
        });

        hosted.ShouldContain(typeof(SimulatedNews));
        hosted.ShouldNotContain(typeof(RssNews));
    }

    [Fact]
    public void Without_people_the_health_page_shows_made_up_people()
    {
        var hosted = HostedServiceTypes([]);

        hosted.ShouldContain(typeof(SimulatedHealth));
        hosted.ShouldNotContain(typeof(HealthRoster));
    }

    [Fact]
    public void With_people_each_health_source_is_read_only_when_it_is_set_up()
    {
        var people = new Dictionary<string, string?> { ["Health:People:0:Name"] = "Alex", ["Health:People:1:Name"] = "Sam" };
        var bare = HostedServiceTypes(people);
        bare.ShouldContain(typeof(HealthRoster));
        bare.ShouldNotContain(typeof(SimulatedHealth));
        bare.ShouldNotContain(typeof(HomeAssistantHealth));
        bare.ShouldNotContain(typeof(StravaWorkouts));

        var everything = HostedServiceTypes(new(people)
        {
            ["HomeAssistant:Token"] = "token",
            ["Health:People:0:AppleHealth"] = "Health Metrics",
            ["Health:People:1:StravaRefreshToken"] = "refresh",
            ["Strava:ClientId"] = "1",
            ["Strava:ClientSecret"] = "secret",
        });
        everything.ShouldContain(typeof(HomeAssistantHealth));
        everything.ShouldContain(typeof(StravaWorkouts));
        everything.IndexOf(typeof(HealthRoster)).ShouldBeLessThan(everything.IndexOf(typeof(StravaWorkouts)), "the people are there before their workouts");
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
        private readonly List<string?> _authorizations = [];

        public TaskCompletionSource<Uri> FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string?> Authorizations
        {
            get
            {
                lock (_gate)
                {
                    return [.. _authorizations];
                }
            }
        }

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
                _authorizations.Add(request.Headers.Authorization?.ToString());
            }

            FirstRequest.TrySetResult(request.RequestUri!);
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("No network in tests"));
        }
    }
}
