using System.Net.Http.Headers;
using Hearth.Application;
using Hearth.Infrastructure.Bluetooth;
using Hearth.Infrastructure.Calendars;
using Hearth.Infrastructure.Health;
using Hearth.Infrastructure.HomeAssistant;
using Hearth.Infrastructure.Hue;
using Hearth.Infrastructure.Nest;
using Hearth.Infrastructure.News;
using Hearth.Infrastructure.Simulated;
using Hearth.Infrastructure.Spotify;
using Hearth.Infrastructure.Strava;
using Hearth.Infrastructure.Traffic;
using Hearth.Infrastructure.Weather;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers one provider per integration: the real adapter when its settings are present,
    /// otherwise a simulated one, so the panel always has a complete home to show.
    /// </summary>
    public static IServiceCollection AddHearthInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<WeatherOptions>(configuration.GetSection(WeatherOptions.Section));
        services.Configure<HueOptions>(configuration.GetSection(HueOptions.Section));
        services.Configure<TomTomOptions>(configuration.GetSection(TomTomOptions.Section));
        services.Configure<SpotifyOptions>(configuration.GetSection(SpotifyOptions.Section));
        services.Configure<NestOptions>(configuration.GetSection(NestOptions.Section));
        services.Configure<BluetoothOptions>(configuration.GetSection(BluetoothOptions.Section));
        services.Configure<HomeAssistantOptions>(configuration.GetSection(HomeAssistantOptions.Section));
        services.Configure<NewsOptions>(configuration.GetSection(NewsOptions.Section));
        services.Configure<CalendarOptions>(configuration.GetSection(CalendarOptions.Section));
        services.Configure<HealthOptions>(configuration.GetSection(HealthOptions.Section));
        services.Configure<StravaOptions>(configuration.GetSection(StravaOptions.Section));

        var hue = configuration.GetSection(HueOptions.Section).Get<HueOptions>() ?? new HueOptions();
        if (hue.IsConfigured)
        {
            services.AddHttpClient(HueLighting.HttpClientName, client =>
                {
                    client.BaseAddress = new Uri($"https://{hue.BridgeAddress}/");
                    client.DefaultRequestHeaders.Add("hue-application-key", hue.AppKey);
                    // The event stream stays open indefinitely; individual commands set their own deadline.
                    client.Timeout = Timeout.InfiniteTimeSpan;
                })
                .ConfigurePrimaryHttpMessageHandler(() => HueLighting.CreateHandler(hue));
            services.AddProvider<ILightingProvider, HueLighting>();
        }
        else
        {
            services.AddProvider<ILightingProvider, SimulatedLighting>();
        }

        // Plugs (Tuya), the Ring doorbell and the car (Tesla Fleet) come through Home Assistant, over one shared connection.
        var homeAssistant = configuration.GetSection(HomeAssistantOptions.Section).Get<HomeAssistantOptions>() ?? new HomeAssistantOptions();
        if (homeAssistant.IsConfigured)
        {
            services.AddHttpClient(HomeAssistantConnection.HttpClientName, client =>
            {
                client.BaseAddress = homeAssistant.BaseUri;
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", homeAssistant.Token!.Trim());
                // Ring's still is drawn from a recording with ffmpeg, which can take several seconds on a Pi.
                client.Timeout = TimeSpan.FromSeconds(20);
            });
            services.AddSingleton<HomeAssistantConnection>();
            services.AddHostedService(provider => provider.GetRequiredService<HomeAssistantConnection>());
            services.AddProvider<IPlugProvider, HomeAssistantPlugs>();
            services.AddProvider<IDoorCamera, HomeAssistantDoorbell>();
            services.AddProvider<ICameras, HomeAssistantCameras>();
            services.AddProvider<ICarProvider, HomeAssistantCar>();
        }
        else
        {
            services.AddProvider<IPlugProvider, SimulatedPlugs>();
            services.AddProvider<IDoorCamera, SimulatedDoorbell>();
            services.AddProvider<ICameras, SimulatedCameras>();
            services.AddProvider<ICarProvider, SimulatedCar>();
        }

        var spotify = configuration.GetSection(SpotifyOptions.Section).Get<SpotifyOptions>() ?? new SpotifyOptions();
        if (spotify.IsConfigured)
        {
            services.AddHttpClient(SpotifyMedia.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
            services.AddSingleton<SpotifyTokens>();
            services.AddProvider<IMediaProvider, SpotifyMedia>();
            services.AddSingleton<IMediaLibrary>(provider => provider.GetRequiredService<SpotifyMedia>());
            services.AddSingleton<IPanelPlayer>(provider => provider.GetRequiredService<SpotifyMedia>());
        }
        else
        {
            services.AddProvider<IMediaProvider, SimulatedMedia>();
            services.AddSingleton<IMediaLibrary>(provider => provider.GetRequiredService<SimulatedMedia>());
            services.AddSingleton<IPanelPlayer>(provider => provider.GetRequiredService<SimulatedMedia>());
        }
        var bluetooth = configuration.GetSection(BluetoothOptions.Section).Get<BluetoothOptions>() ?? new BluetoothOptions();
        if (bluetooth.Enabled)
        {
            services.AddProvider<IBluetoothProvider, BluezBluetooth>();
        }
        else
        {
            services.AddProvider<IBluetoothProvider, SimulatedBluetooth>();
        }

        var nest = configuration.GetSection(NestOptions.Section).Get<NestOptions>() ?? new NestOptions();
        if (nest.IsConfigured)
        {
            services.AddHttpClient(NestClimate.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
            services.AddSingleton<NestTokens>();
            services.AddProvider<IClimateProvider, NestClimate>();
        }
        else
        {
            services.AddProvider<IClimateProvider, SimulatedClimate>();
        }

        var calendar = configuration.GetSection(CalendarOptions.Section).Get<CalendarOptions>() ?? new CalendarOptions();
        if (calendar.IsConfigured)
        {
            services.AddHttpClient(IcsCalendar.HttpClientName, IcsCalendar.ConfigureClient);
            services.AddHostedService<IcsCalendar>();
        }
        else
        {
            services.AddHostedService<SimulatedHousehold>();
        }

        var news = configuration.GetSection(NewsOptions.Section).Get<NewsOptions>() ?? new NewsOptions();
        if (news.IsConfigured)
        {
            services.AddHttpClient(RssNews.HttpClientName, RssNews.ConfigureClient);
            services.AddHostedService<RssNews>();
        }
        else
        {
            services.AddHostedService<SimulatedNews>();
        }

        // Health: the people come from the settings. Apple Health arrives through Home Assistant, workouts from
        // Strava; a source that isn't set up leaves its part of the page empty. With nobody set, two made-up people.
        var health = configuration.GetSection(HealthOptions.Section).Get<HealthOptions>() ?? new HealthOptions();

        // Apple Health by the day, posted by each phone; it answers "unknown key" to everyone when nobody has one.
        services.AddSingleton<HealthFeed>();
        services.AddSingleton<IHealthFeed>(provider => provider.GetRequiredService<HealthFeed>());
        if (health.IsConfigured)
        {
            // First, so the people are there before either source fills them in.
            services.AddHostedService<HealthRoster>();
            if (homeAssistant.IsConfigured && health.AnyAppleHealth)
            {
                services.AddHostedService<HomeAssistantHealth>();
            }

            var strava = configuration.GetSection(StravaOptions.Section).Get<StravaOptions>() ?? new StravaOptions();
            if (strava.IsConfigured && health.AnyStrava)
            {
                services.AddHttpClient(StravaTokens.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
                services.AddHttpClient(StravaWorkouts.HttpClientName, StravaWorkouts.ConfigureClient);
                services.AddSingleton<StravaTokens>();
                services.AddHostedService<StravaWorkouts>();
            }
        }
        else
        {
            services.AddHostedService<SimulatedHealth>();
        }

        services.AddHttpClient(OpenMeteoWeather.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddHostedService<OpenMeteoWeather>();

        // Map tiles need only the key; TomTomTiles answers "not available" without one.
        services.AddHttpClient(TomTomTiles.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddSingleton<TomTomTiles>();

        var tomTom = configuration.GetSection(TomTomOptions.Section).Get<TomTomOptions>() ?? new TomTomOptions();
        if (tomTom.IsConfigured)
        {
            services.AddHttpClient(TomTomCommute.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
            services.AddHostedService<TomTomCommute>();
        }
        else
        {
            services.AddHostedService<SimulatedCommute>();
        }

        return services;
    }

    /// <summary>One instance serves as both the command port and the background worker that keeps its slice current.</summary>
    private static void AddProvider<TPort, TProvider>(this IServiceCollection services)
        where TPort : class
        where TProvider : class, TPort, IHostedService
    {
        services.AddSingleton<TProvider>();
        services.AddSingleton<TPort>(provider => provider.GetRequiredService<TProvider>());
        services.AddHostedService(provider => provider.GetRequiredService<TProvider>());
    }
}
