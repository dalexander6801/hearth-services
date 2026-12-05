using System.Globalization;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Calendars;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Simulated;

/// <summary>Made-up events on two calendars, so the calendar cards have something to show.</summary>
public sealed class SimulatedHousehold(StateStore store, IntegrationRegistry integrations, HomeClock clock, IOptions<CalendarOptions> options) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var midnight = new DateTimeOffset(clock.LocalNow.Date, clock.LocalNow.Offset);
        store.Update(state => state with
        {
            Calendar = new CalendarState(
            [
                Event("1", "Team standup", midnight.AddHours(9), 30, null, Work),
                Event("2", "Dentist", midnight.AddHours(11.5), 60, "Leave by 11:05", Family),
                Event("3", "School pickup", midnight.AddHours(15.25), 30, null, Family),
                Event("4", "Dinner with Sam", midnight.AddHours(18.5), 90, "Home", Family),
                Event("5", "Team standup", midnight.AddDays(1).AddHours(9), 30, null, Work),
            ],
            [new CalendarInfo(Family, "Family"), new CalendarInfo(Work, "Work")]),
        });
        var switchedOff = string.Equals(options.Value.Provider, "simulated", StringComparison.OrdinalIgnoreCase);
        integrations.Report(Integrations.Calendar, IntegrationStatus.Simulated, switchedOff ? "Calendar switched off" : "No calendars set");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private const string Family = "cal1";
    private const string Work = "cal2";

    private static CalendarEvent Event(string id, string title, DateTimeOffset start, int minutes, string? note, string calendarId) =>
        new(id, title, start.ToUniversalTime(), start.AddMinutes(minutes).ToUniversalTime(), false, note, calendarId);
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
        // Routes all day, as TomTom gives them; the window only decides whether Home shows them.
        store.Update(state =>
        {
            // Traffic builds through the window, so the numbers move a little as the morning goes on.
            var swell = (int)Math.Round(3 * Math.Sin(now.TimeOfDay.TotalMinutes / 20));
            var downtown = 19 + 5 + swell;
            var leaveBy = now.AddMinutes(25 - (now.Minute % 5)).ToString("h:mm", CultureInfo.InvariantCulture);
            return state with
            {
                Commute = new CommuteState(
                    active,
                    [
                        new CommuteRoute("downtown", "Downtown", downtown, 19, downtown - 19, downtown > 21 ? "Slower than usual" : "Usual traffic", []),
                        new CommuteRoute("boulders", "Boulders", 17, 17, 0, "Usual traffic", []),
                    ],
                    active ? leaveBy : null,
                    clock.UtcNow),
            };
        });
    }
}
