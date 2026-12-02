using System.Globalization;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Simulated;

/// <summary>Made-up calendar entries and a front-door event, so those cards have something to show.</summary>
public sealed class SimulatedHousehold(StateStore store, IntegrationRegistry integrations, HomeClock clock) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var midnight = new DateTimeOffset(clock.LocalNow.Date, clock.LocalNow.Offset);
        store.Update(state => state with
        {
            Calendar = new CalendarState(
            [
                Event("1", "Team standup", midnight.AddHours(9), 30, null),
                Event("2", "Dentist", midnight.AddHours(11.5), 60, "Leave by 11:05"),
                Event("3", "School pickup", midnight.AddHours(15.25), 30, null),
                Event("4", "Dinner with Sam", midnight.AddHours(18.5), 90, "Home"),
                Event("5", "Team standup", midnight.AddDays(1).AddHours(9), 30, null),
            ]),
            Door = new DoorState(DoorEventKind.Person, clock.UtcNow.AddMinutes(-12), null),
        });
        integrations.Report(Integrations.Calendar, IntegrationStatus.Simulated, "No calendar connected");
        integrations.Report(Integrations.Ring, IntegrationStatus.Simulated, "Needs Home Assistant");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static CalendarEvent Event(string id, string title, DateTimeOffset start, int minutes, string? note) =>
        new(id, title, start.ToUniversalTime(), start.AddMinutes(minutes).ToUniversalTime(), false, note);
}

/// <summary>Plausible commute times that respect the commute window, until TomTom has a key and route coordinates.</summary>
public sealed class SimulatedCommute(
    StateStore store,
    IntegrationRegistry integrations,
    HomeClock clock,
    TimeProvider time,
    IOptions<CommuteOptions> options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        integrations.Report(Integrations.Traffic, IntegrationStatus.Simulated, "TomTom needs a key and route coordinates");
        Refresh();

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            Refresh();
        }
    }

    private void Refresh()
    {
        var now = clock.LocalNow;
        var active = CommuteSchedule.IsActive(options.Value, now);
        store.Update(state =>
        {
            if (!active)
            {
                return state.Commute.Active ? state with { Commute = new CommuteState(false, [], null, clock.UtcNow) } : state;
            }

            // Traffic builds through the window, so the numbers move a little as the morning goes on.
            var swell = (int)Math.Round(3 * Math.Sin(now.TimeOfDay.TotalMinutes / 20));
            var downtown = 19 + 5 + swell;
            var leaveBy = now.AddMinutes(25 - (now.Minute % 5)).ToString("h:mm", CultureInfo.InvariantCulture);
            return state with
            {
                Commute = new CommuteState(
                    true,
                    [
                        new CommuteRoute("downtown", "Downtown", downtown, 19, downtown - 19, downtown > 21 ? "Slower than usual" : "Usual traffic", []),
                        new CommuteRoute("boulders", "Boulders", 17, 17, 0, "Usual traffic", []),
                    ],
                    leaveBy,
                    clock.UtcNow),
            };
        });
    }
}
