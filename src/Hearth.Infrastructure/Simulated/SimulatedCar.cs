using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>A stand-in car parked at home, until Home Assistant brings the Tesla. Commands change it at once.</summary>
public sealed class SimulatedCar(StateStore store, IntegrationRegistry integrations) : ICarProvider, IHostedService
{
    private static readonly HeatLevel[] SeatLevels = [HeatLevel.Off, HeatLevel.Low, HeatLevel.Medium, HeatLevel.High];
    private static readonly HeatLevel[] WheelLevels = [HeatLevel.Off, HeatLevel.Low, HeatLevel.High];

    public static CarState Parked { get; } = new(
        Present: true,
        Name: "Car",
        Awake: true,
        Locked: true,
        BatteryPercent: 76,
        RangeMiles: 214,
        Charging: CarCharging.Stopped,
        PluggedIn: true,
        ChargerKw: null,
        EnergyAddedKwh: 12.4,
        FullAt: null,
        ChargeLimit: 80,
        ChargeAmps: 32,
        ChargeAmpsMax: 48,
        ClimateOn: false,
        Keeper: CarKeeper.Off,
        TargetF: 70,
        InsideF: 61,
        OutsideF: 48,
        Defrost: false,
        Heaters:
        [
            new CarHeater("seat-front-left", "Front left seat", HeatLevel.Off, SeatLevels, true),
            new CarHeater("seat-front-right", "Front right seat", HeatLevel.Off, SeatLevels, true),
            new CarHeater("steering-wheel", "Steering wheel", HeatLevel.Off, WheelLevels, false),
        ],
        Sentry: false,
        FrunkOpen: false,
        TrunkOpen: false,
        ChargePortOpen: true,
        WindowsOpen: false,
        Open: [],
        Location: "Home",
        Media: new CarMedia(false, null, null, "Radio", 30),
        Actions: [CarAction.Wake, CarAction.FlashLights, CarAction.Honk, CarAction.Boombox, CarAction.Homelink, CarAction.KeylessDriving, CarAction.UnlockChargeCable, CarAction.NextTrack, CarAction.PreviousTrack],
        SoftwareVersion: "2026.44.1",
        Problem: null,
        Diagnostics: new CarDiagnostics(
            new CarTyres(new CarTyre(42, false), new CarTyre(42, false), new CarTyre(41, false), new CarTyre(42, false)),
            OdometerMiles: 18_342,
            UsableBatteryPercent: 75,
            BatteryHeater: false,
            ChargerVolts: 2,
            ChargerAmps: 0,
            ChargeRateMph: 0,
            ChargeCable: "SAE",
            FastCharger: null,
            ScheduledCharging: true,
            Preconditioning: false,
            OverheatCooling: false,
            Dashcam: false,
            DriverPresent: false,
            LatestVersion: null));

    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Update(state => state with { Car = Parked });
        integrations.Report(Integrations.Car, IntegrationStatus.Simulated, HomeAssistantOptions.NotConnectedDetail);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> SetAsync(CarCommand command, CancellationToken cancellationToken)
    {
        store.Update(state =>
        {
            var car = state.Car.With(command);
            // A charge that starts here is under way at once.
            return state with { Car = car.Charging == CarCharging.Starting ? car with { Charging = CarCharging.Charging, ChargerKw = 11 } : car with { ChargerKw = car.Charging == CarCharging.Charging ? car.ChargerKw : null } };
        });
        return Task.FromResult(true);
    }

    public Task<bool> SetHeaterAsync(string heaterId, CarHeaterCommand command, CancellationToken cancellationToken)
    {
        var found = false;
        store.Update(state =>
        {
            found = state.Car.Heaters.Any(heater => heater.Id == heaterId);
            return found ? state with { Car = state.Car.With(heaterId, command) } : state;
        });
        return Task.FromResult(found);
    }

    public Task<bool> RunAsync(CarAction action, CancellationToken cancellationToken)
    {
        if (action == CarAction.Wake)
        {
            store.Update(state => state with { Car = state.Car with { Awake = true } });
        }

        return Task.FromResult(store.Current.Car.Actions.Contains(action));
    }
}
