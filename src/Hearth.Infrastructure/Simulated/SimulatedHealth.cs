using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>
/// Two made-up people with a week of Apple Health and a few workouts, so the Health page has something to show
/// while nobody is set up. Only used with no people in the settings: a real person never gets made-up numbers.
/// </summary>
public sealed class SimulatedHealth(StateStore store, IntegrationRegistry integrations, HomeClock clock) : IHostedService
{
    internal const string Detail = "No people set: add Health__People (deploy/.env.example)";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Update(state => state with { Health = Demo(clock.LocalNow) });
        integrations.Report(Integrations.AppleHealth, IntegrationStatus.Simulated, Detail);
        integrations.Report(Integrations.Strava, IntegrationStatus.Simulated, Detail);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static HealthState Demo(DateTimeOffset localNow)
    {
        var today = DateOnly.FromDateTime(localNow.DateTime);
        var morning = new DateTimeOffset(localNow.Date, localNow.Offset);
        var synced = localNow.AddMinutes(-12);

        IReadOnlyList<HealthDay> Week(int[] steps, int[] exercise, int[] active, int[] stand, double[] sleep, int[] resting, int[] hrv, int?[] eaten, double?[] weight) =>
            [.. Enumerable.Range(0, 7).Select(day => new HealthDay(
                today.AddDays(day - 6), steps[day], exercise[day], active[day], stand[day], sleep[day], resting[day], hrv[day], eaten[day], weight[day]))];

        HealthReading Nutrient(string id, string name, double value, string unit) => new(id, name, value, unit, synced);

        var alex = new HealthPerson(
            "person-1",
            "Alex",
            new HealthActivity(6420, 380, 1240, 24, 0, 8, 41, 2.9, 0, 0, 6, 47),
            new HealthHeart(58, 71, 52, 138, 96, 48, 15.5, 97, synced),
            new HealthSleep(7.4, 4.3, 1.1, 2.0, 0.4, null, morning.AddHours(7)),
            new HealthNutrition(1520, 96.5, 162.0, 54.2, 17.8, 24.1, 41.0, 1840, 210, 48.0, 180, 1,
            [
                Nutrient("vitamin_c", "Vitamin C", 62, "mg"),
                Nutrient("vitamin_d", "Vitamin D", 4.2, "mcg"),
                Nutrient("folate", "Folate", 260, "mcg"),
                Nutrient("calcium", "Calcium", 640, "mg"),
                Nutrient("iron", "Iron", 11.4, "mg"),
                Nutrient("magnesium", "Magnesium", 210, "mg"),
                Nutrient("potassium", "Potassium", 2140, "mg"),
                Nutrient("zinc", "Zinc", 7.8, "mg"),
            ]),
            new HealthMobility(3.1, 28.4, 2.1, 27.5, 1.6, 1.9, 2130, 71.2, 2.4, synced),
            new HealthBody(172.6, morning.AddDays(-1).AddHours(7), 18.4, 24.1),
            [new HealthReading("number_of_times_fallen", "Number of times fallen", 0, "count", synced)],
            Week(
                [9120, 11840, 7310, 12650, 8040, 10230, 6420],
                [34, 52, 18, 61, 27, 45, 24],
                [520, 710, 390, 760, 450, 610, 380],
                [11, 12, 9, 13, 10, 12, 8],
                [7.1, 6.6, 7.9, 6.2, 7.5, 8.1, 7.4],
                [59, 58, 60, 57, 58, 57, 58],
                [44, 51, 39, 56, 47, 52, 48],
                [2140, 1980, 2310, 2050, 1890, 2420, 1520],
                [173.4, null, 173.0, null, 172.8, 172.6, null]),
            [
                new Workout("demo-1", WorkoutKind.Run, "Morning Run", morning.AddDays(-1).AddHours(6.5), 1984, 3.51, 112, 152),
                new Workout("demo-2", WorkoutKind.Ride, "Lunch Ride", morning.AddDays(-3).AddHours(12), 3720, 14.2, 486, 138),
                new Workout("demo-3", WorkoutKind.Strength, "Evening Weights", morning.AddDays(-4).AddHours(18), 2700, null, null, 121),
                new Workout("demo-4", WorkoutKind.Run, "Long Run", morning.AddDays(-6).AddHours(7), 4380, 7.8, 268, 149),
                new Workout("demo-5", WorkoutKind.Run, "Easy Run", morning.AddDays(-9).AddHours(6.5), 2210, 3.9, 98, 144),
            ],
            synced,
            AppleHealth: true,
            Strava: true);

        var samSynced = localNow.AddMinutes(-31);
        var sam = new HealthPerson(
            "person-2",
            "Sam",
            new HealthActivity(8810, 450, 1380, 38, 0, 10, 52, 3.8, 0, 0, 11, 64),
            new HealthHeart(64, 76, 55, 151, 101, 39, 16.0, 98, samSynced),
            new HealthSleep(6.8, 3.9, 0.9, 1.6, 0.6, null, morning.AddHours(6.5)),
            HealthNutrition.None,
            new HealthMobility(3.4, 29.6, 1.2, 25.8, 1.8, 2.1, 2280, 66.4, 3.1, samSynced),
            HealthBody.None,
            [],
            Week(
                [10420, 7660, 12980, 9310, 6120, 11750, 8810],
                [41, 22, 63, 35, 15, 48, 38],
                [560, 410, 740, 520, 330, 650, 450],
                [12, 10, 13, 11, 9, 12, 10],
                [6.9, 7.3, 6.1, 7.0, 7.8, 6.4, 6.8],
                [63, 64, 65, 63, 62, 64, 64],
                [41, 37, 35, 42, 44, 38, 39],
                [null, null, null, null, null, null, null],
                [null, null, null, null, null, null, null]),
            [
                new Workout("demo-6", WorkoutKind.Walk, "Afternoon Walk", morning.AddDays(-1).AddHours(13), 2460, 2.4, 41, null),
                new Workout("demo-7", WorkoutKind.Yoga, "Yoga", morning.AddDays(-2).AddHours(19), 3600, null, null, 96),
                new Workout("demo-8", WorkoutKind.Hike, "Ridge Trail", morning.AddDays(-5).AddHours(9), 8940, 6.3, 1420, 128),
            ],
            samSynced,
            AppleHealth: true,
            Strava: true);

        return new HealthState([alex, sam]);
    }
}
