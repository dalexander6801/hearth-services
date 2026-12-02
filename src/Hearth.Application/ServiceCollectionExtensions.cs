using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Hearth.Application;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddHearthApplication(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<HomeOptions>(configuration.GetSection(HomeOptions.Section));
        services.Configure<CommuteOptions>(configuration.GetSection(CommuteOptions.Section));
        services.AddOptions<RoutineOptions>().Bind(configuration.GetSection(RoutineOptions.Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RoutineOptions>, RoutineOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<StateStore>();
        services.AddSingleton<HomeClock>();
        services.AddSingleton<IntegrationRegistry>();
        services.AddSingleton<TimerService>();
        services.AddSingleton<RoutineEngine>();
        return services;
    }
}
