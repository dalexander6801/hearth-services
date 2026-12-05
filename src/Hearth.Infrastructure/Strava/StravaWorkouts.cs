using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Health;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Strava;

/// <summary>
/// Each person's last two weeks of workouts from Strava, read every quarter hour. Someone whose read fails keeps the
/// workouts already shown, and Strava shows why on the health screen until it works again.
/// </summary>
public sealed partial class StravaWorkouts(
    StravaTokens tokens,
    StateStore store,
    IntegrationRegistry integrations,
    TimeProvider time,
    IHttpClientFactory httpClients,
    IOptions<StravaOptions> strava,
    IOptions<HealthOptions> health,
    ILogger<StravaWorkouts> logger) : BackgroundService
{
    public const string HttpClientName = "strava";

    private static readonly Uri ApiBase = new("https://www.strava.com/api/v3/");
    private static readonly TimeSpan MinimumRefresh = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Window = TimeSpan.FromDays(14);

    /// <summary>The configured interval, but at least five minutes: Strava allows an app only so many reads a day.</summary>
    internal static TimeSpan Interval(TimeSpan configured) => configured < MinimumRefresh ? MinimumRefresh : configured;

    /// <summary>30 seconds after a failure, doubling each time, never longer than the usual interval.</summary>
    internal static TimeSpan RetryDelay(int failures, TimeSpan every)
    {
        var delay = FirstRetry * Math.Pow(2, Math.Clamp(failures - 1, 0, 10));
        return delay < every ? delay : every;
    }

    public static void ConfigureClient(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.BaseAddress = ApiBase;
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Hearth", "1.0"));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var people = health.Value.Named
            .Where(entry => HealthOptions.HasStrava(entry.Person))
            .Select(entry => (entry.Id, Name: entry.Person.Name.Trim(), Token: entry.Person.StravaRefreshToken!.Trim()))
            .ToList();
        var every = Interval(strava.Value.RefreshEvery);
        integrations.Report(Integrations.Strava, IntegrationStatus.Offline, "Waiting for the first workouts");
        var failures = 0;
        while (true)
        {
            var problems = new List<string>();
            foreach (var (id, name, token) in people)
            {
                try
                {
                    var workouts = await FetchAsync(token, stoppingToken);
                    store.Update(state =>
                    {
                        var updated = state.Health.Update(id, person => person with { Workouts = workouts });
                        return updated == state.Health ? state : state with { Health = updated };
                    });
                }
                catch (StravaSignInExpiredException)
                {
                    LogSignInExpired(logger, id);
                    problems.Add($"{name} needs to sign in again (deploy/strava-auth.ps1)");
                }
                catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
                {
                    LogReadFailed(logger, id, ex.GetType().Name);
                    problems.Add($"Couldn't read {name}'s workouts");
                }
            }

            integrations.Report(
                Integrations.Strava,
                problems.Count == 0 ? IntegrationStatus.Ok : problems.Count == people.Count ? IntegrationStatus.Offline : IntegrationStatus.Degraded,
                problems.Count == 0 ? null : string.Join("; ", problems));
            failures = problems.Count == people.Count && people.Count > 0 ? failures + 1 : 0;
            await Task.Delay(failures == 0 ? every : RetryDelay(failures, every), time, stoppingToken);
        }
    }

    private async Task<IReadOnlyList<Workout>> FetchAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var after = (time.GetUtcNow() - Window).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        using var client = httpClients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"athlete/activities?after={after}&per_page={StravaMapper.MaxWorkouts}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(refreshToken, cancellationToken));
        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            // An access token Strava no longer takes; the next pass refreshes it.
            tokens.Invalidate(refreshToken);
        }

        response.EnsureSuccessStatusCode();
        return StravaMapper.Workouts(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    // People are logged by id, never by name.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Strava refused {Person}'s refresh token; they need to sign in again with deploy/strava-auth.ps1")]
    private static partial void LogSignInExpired(ILogger logger, string person);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read {Person}'s workouts from Strava ({Error})")]
    private static partial void LogReadFailed(ILogger logger, string person, string error);
}
