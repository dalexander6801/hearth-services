using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Health;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>
/// Each person's Apple Health, as their phone's Health Auto Export app sends it into Home Assistant. Today follows
/// every change Home Assistant reports; the week behind it comes from the days the phone posts itself (<see cref="HealthFeed"/>),
/// and from Home Assistant's history, read every quarter hour, for days it hasn't posted.
/// It reads every reading the phone sends, so the person's page shows all that they track.
/// </summary>
public sealed partial class HomeAssistantHealth(
    HomeAssistantConnection homeAssistant,
    HealthFeed feed,
    StateStore store,
    IntegrationRegistry integrations,
    HomeClock clock,
    TimeProvider time,
    IOptions<HealthOptions> options,
    ILogger<HomeAssistantHealth> logger) : BackgroundService
{
    private static readonly TimeSpan HistoryEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan HistoryRetry = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly IReadOnlyList<(string Id, string Name, string Prefix)> _people =
    [
        .. options.Value.Named
            .Where(entry => HealthOptions.HasAppleHealth(entry.Person))
            .Select(entry => (entry.Id, entry.Person.Name.Trim(), HomeAssistantHealthMapper.Prefix(entry.Person.AppleHealth!))),
    ];

    private ImmutableDictionary<string, ImmutableDictionary<(string Metric, DateOnly Date), double>> _highs =
        ImmutableDictionary<string, ImmutableDictionary<(string Metric, DateOnly Date), double>>.Empty;

    private bool _historyFailed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        homeAssistant.Changed += OnChanged;
        feed.Changed += OnChanged;
        try
        {
            Refresh();
            while (true)
            {
                var wait = HistoryRetry;
                if (homeAssistant.Current.Status == HomeAssistantStatus.Connected)
                {
                    try
                    {
                        await LoadHistoryAsync(stoppingToken);
                        SetHistoryFailed(false);
                        wait = HistoryEvery;
                    }
                    catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
                    {
                        LogHistoryFailed(logger, ex.GetType().Name);
                        SetHistoryFailed(true);
                    }
                }

                await Task.Delay(wait, time, stoppingToken);
            }
        }
        finally
        {
            homeAssistant.Changed -= OnChanged;
            feed.Changed -= OnChanged;
        }
    }

    private async Task LoadHistoryAsync(CancellationToken cancellationToken)
    {
        // From the start of the day six days ago, at home. The state each entity already had then is left out
        // (include_start_time_state), as it is the day before's total.
        var today = DateOnly.FromDateTime(clock.LocalNow.DateTime);
        var start = today.AddDays(-6).ToDateTime(TimeOnly.MinValue);
        var startUtc = new DateTimeOffset(start, clock.Zone.GetUtcOffset(start)).ToUniversalTime();
        var ids = new JsonArray();
        foreach (var (_, _, prefix) in _people)
        {
            foreach (var metric in HomeAssistantHealthMapper.WeekMetrics)
            {
                ids.Add(prefix + metric);
            }
        }

        var history = await homeAssistant.RequestAsync(
            new JsonObject
            {
                ["type"] = "history/history_during_period",
                ["start_time"] = startUtc.ToString("O"),
                ["entity_ids"] = ids,
                ["minimal_response"] = true,
                ["no_attributes"] = true,
                ["significant_changes_only"] = false,
                ["include_start_time_state"] = false,
            },
            cancellationToken);

        lock (_gate)
        {
            _highs = _people.ToImmutableDictionary(
                person => person.Id,
                person => HomeAssistantHealthMapper.DailyValues(history, person.Prefix, clock.Zone));
        }

        Refresh();
    }

    private void SetHistoryFailed(bool failed)
    {
        lock (_gate)
        {
            _historyFailed = failed;
        }

        Refresh();
    }

    private void OnChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        lock (_gate)
        {
            var view = homeAssistant.Current;
            if (view.Status != HomeAssistantStatus.Connected)
            {
                var (offline, why) = HomeAssistantMapper.ConnectionHealth(view.Status);
                integrations.Report(Integrations.AppleHealth, offline, why);
                return;
            }

            var today = DateOnly.FromDateTime(clock.LocalNow.DateTime);
            var silent = new List<string>();
            foreach (var (id, name, prefix) in _people)
            {
                var reading = HomeAssistantHealthMapper.Read(view.Snapshot, prefix, today, clock.Zone);
                var highs = _highs.GetValueOrDefault(id) ?? ImmutableDictionary<(string Metric, DateOnly Date), double>.Empty;
                var week = HomeAssistantHealthMapper.Week(highs, feed.Days(id), today, clock.Zone, reading);
                if (!reading.Found)
                {
                    silent.Add(name);
                }

                store.Update(state =>
                {
                    var health = state.Health.Update(id, person => reading.ApplyTo(person, week));
                    return health == state.Health ? state : state with { Health = health };
                });
            }

            var (status, detail) = Health(silent, _people.Count, _historyFailed);
            integrations.Report(Integrations.AppleHealth, status, detail);
        }
    }

    /// <summary>Ok while every person's phone has sent something; who hasn't, otherwise.</summary>
    internal static (IntegrationStatus Status, string? Detail) Health(IReadOnlyList<string> silent, int people, bool historyFailed) =>
        silent.Count == people && people > 0
            ? (IntegrationStatus.Offline, "Nothing from Health Auto Export yet: set it up on each phone (deploy/.env.example)")
            : silent.Count > 0
                ? (IntegrationStatus.Degraded, $"Nothing from {string.Join(" or ", silent)}'s phone yet")
                : historyFailed
                    ? (IntegrationStatus.Degraded, "Couldn't read the week from Home Assistant's history")
                    : (IntegrationStatus.Ok, null);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the week of Apple Health from Home Assistant's history ({Error})")]
    private static partial void LogHistoryFailed(ILogger logger, string error);
}
