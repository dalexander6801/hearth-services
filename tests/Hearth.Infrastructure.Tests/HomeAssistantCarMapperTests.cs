using System.Text.Json.Nodes;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;

namespace Hearth.Infrastructure.Tests;

// The Tesla in Home Assistant against fixtures made from the Tesla Fleet integration's entities (their translation
// keys as Home Assistant 2026.12 has them), with made-up values: a Model 3 charging at home, with the rear seat heaters
// disabled as on a real Model 3, and another integration's lock that must be left alone.
public class HomeAssistantCarMapperTests
{
    internal static HaSnapshot Garage() => HaSnapshot.Empty
        .WithRegistry(
            HomeAssistantMapper.ParseEntityRegistry(HomeAssistantMapperTests.Fixture("tesla-entity-registry.json")),
            HomeAssistantMapper.ParseDeviceRegistry(HomeAssistantMapperTests.Fixture("tesla-device-registry.json")))
        .WithAllStates(HomeAssistantMapper.ParseStates(HomeAssistantMapperTests.Fixture("tesla-states.json")));

    private static HaSnapshot With(HaSnapshot snapshot, string entityId, string state, params (string Name, string Value)[] attributes)
    {
        var current = snapshot.StateOf(entityId)!;
        var all = current.Attributes;
        foreach (var (name, value) in attributes)
        {
            all = all.SetItem(name, value);
        }

        return snapshot.WithState(entityId, current with { State = state, Attributes = all });
    }

    private static CarReport Car(HaSnapshot? snapshot = null) => HomeAssistantCarMapper.Car(snapshot ?? Garage(), null);

    // --- Reading ---

    [Fact]
    public void The_car_is_read_from_its_entities()
    {
        var report = Car();
        var car = report.State;

        report.Presence.ShouldBe(CarPresence.Available);
        car.Present.ShouldBeTrue();
        car.Name.ShouldBe("Model 3");
        car.Awake.ShouldBeTrue();
        car.Locked.ShouldBeTrue();
        car.BatteryPercent.ShouldBe(65);
        car.RangeMiles.ShouldBe(180.4);
        car.Charging.ShouldBe(CarCharging.Charging);
        car.PluggedIn.ShouldBeTrue();
        car.ChargerKw.ShouldBe(7.6);
        car.EnergyAddedKwh.ShouldBe(12.5);
        car.FullAt.ShouldBe(new DateTimeOffset(2026, 12, 5, 6, 30, 0, TimeSpan.Zero));
        car.ChargeLimit.ShouldBe(90);
        car.ChargeAmps.ShouldBe(32);
        car.ChargeAmpsMax.ShouldBe(48);
        car.ClimateOn.ShouldBeTrue();
        car.Keeper.ShouldBe(CarKeeper.Dog);
        car.TargetF.ShouldBe(70);
        car.InsideF.ShouldBe(64);
        car.OutsideF.ShouldBe(41);
        car.Defrost.ShouldBeFalse();
        car.Sentry.ShouldBeTrue();
        car.FrunkOpen.ShouldBe(false);
        car.TrunkOpen.ShouldBe(true);
        car.ChargePortOpen.ShouldBe(true);
        car.WindowsOpen.ShouldBe(false);
        car.Open.ShouldBe(["Rear passenger door", "Rear driver window"]);
        car.Location.ShouldBe("Home");
        car.Media.ShouldBe(new CarMedia(true, "Morning Show", null, "Radio", 25));
        car.SoftwareVersion.ShouldBe("2026.44.1");
        car.Problem.ShouldBeNull();
        HomeAssistantCarMapper.CarHealth(report, null).ShouldBe((IntegrationStatus.Ok, null));
    }

    [Fact]
    public void Diagnostics_are_the_readouts_turned_on_in_home_assistant()
    {
        var diagnostics = Car().State.Diagnostics;

        // Pressures come in bar; the rear right sensor is turned off, and only two tyres have a warning sensor on.
        diagnostics.Tyres.ShouldBe(new CarTyres(new CarTyre(42.1, false), new CarTyre(41.7, null), new CarTyre(34.8, true), CarTyre.Unknown));
        diagnostics.OdometerMiles.ShouldBe(18342);
        diagnostics.UsableBatteryPercent.ShouldBe(63);
        diagnostics.BatteryHeater.ShouldBe(false);
        diagnostics.ChargerVolts.ShouldBe(240);
        diagnostics.ChargerAmps.ShouldBe(31.8);
        diagnostics.ChargeRateMph.ShouldBe(28.4);
        diagnostics.ChargeCable.ShouldBe("SAE");
        diagnostics.FastCharger.ShouldBeNull();
        diagnostics.ScheduledCharging.ShouldBeNull();
        diagnostics.Preconditioning.ShouldBeNull();
        diagnostics.OverheatCooling.ShouldBeNull();
        diagnostics.Dashcam.ShouldBe(true);
        diagnostics.DriverPresent.ShouldBe(false);
        diagnostics.LatestVersion.ShouldBeNull();
    }

    [Fact]
    public void Diagnostics_in_other_units_and_a_waiting_update()
    {
        var home = With(Garage(), "sensor.model_3_tire_pressure_front_left", "290", ("unit_of_measurement", "kPa"));
        home = With(home, "sensor.model_3_tire_pressure_front_right", "42", ("unit_of_measurement", "psi"));
        home = With(home, "sensor.model_3_odometer", "29519.2", ("unit_of_measurement", "km"));
        home = With(home, "sensor.model_3_charge_rate", "45.7", ("unit_of_measurement", "km/h"));
        home = With(home, "update.model_3_update", "on", ("latest_version", "2026.48.2"));

        var diagnostics = Car(home).State.Diagnostics;

        diagnostics.Tyres.FrontLeft.Psi.ShouldBe(42.1);
        diagnostics.Tyres.FrontRight.Psi.ShouldBe(42);
        diagnostics.OdometerMiles.ShouldBe(18342);
        diagnostics.ChargeRateMph.ShouldBe(28.4);
        diagnostics.LatestVersion.ShouldBe("2026.48.2");
        Car(With(Garage(), "sensor.model_3_odometer", "unavailable")).State.Diagnostics.OdometerMiles.ShouldBeNull();
    }

    [Fact]
    public void Heaters_are_the_enabled_ones_in_order_with_their_auto_switches()
    {
        Car().State.Heaters.ShouldBe(
        [
            new CarHeater("seat-front-left", "Front left seat", HeatLevel.Medium, [HeatLevel.Off, HeatLevel.Low, HeatLevel.Medium, HeatLevel.High], true),
            new CarHeater("seat-front-right", "Front right seat", HeatLevel.Off, [HeatLevel.Off, HeatLevel.Low, HeatLevel.Medium, HeatLevel.High], false),
            new CarHeater("steering-wheel", "Steering wheel", HeatLevel.High, [HeatLevel.Off, HeatLevel.Low, HeatLevel.High], false),
        ], ignoreOrder: false);
    }

    [Fact]
    public void Actions_are_the_buttons_it_has_the_cable_latch_and_the_media_controls()
    {
        Car().State.Actions.ShouldBe(
            [CarAction.Wake, CarAction.FlashLights, CarAction.Honk, CarAction.Homelink, CarAction.UnlockChargeCable, CarAction.NextTrack, CarAction.PreviousTrack],
            ignoreOrder: false);
    }

    [Fact]
    public void Celsius_and_kilometres_are_shown_in_fahrenheit_and_miles()
    {
        var home = With(Garage(), "climate.model_3_climate", "heat_cool", ("temperature_unit", "°C"), ("temperature", "21"));
        home = With(home, "sensor.model_3_inside_temperature", "18", ("unit_of_measurement", "°C"));
        home = With(home, "sensor.model_3_battery_range", "321.87", ("unit_of_measurement", "km"));

        var report = Car(home);

        report.Entities.Celsius.ShouldBeTrue();
        report.State.TargetF.ShouldBe(69.8);
        report.State.InsideF.ShouldBe(64.4);
        report.State.RangeMiles.ShouldBe(200);
    }

    [Fact]
    public void An_asleep_car_shows_what_it_last_said_and_says_it_sleeps()
    {
        var report = Car(With(Garage(), "binary_sensor.model_3_status", "off"));

        report.State.Awake.ShouldBeFalse();
        report.State.BatteryPercent.ShouldBe(65);
        HomeAssistantCarMapper.CarHealth(report, null).ShouldBe((IntegrationStatus.Ok, "Asleep"));
    }

    [Fact]
    public void Away_from_home_and_unplugged_shows_no_charge_under_way()
    {
        var home = With(Garage(), "device_tracker.model_3_location", "not_home");
        home = With(home, "sensor.model_3_charging", "disconnected");
        home = With(home, "binary_sensor.model_3_charge_cable", "off");

        var car = Car(home).State;

        car.Location.ShouldBe("Away");
        car.PluggedIn.ShouldBeFalse();
        car.Charging.ShouldBe(CarCharging.Disconnected);
        car.ChargerKw.ShouldBeNull();
        car.FullAt.ShouldBeNull();
        Car(With(Garage(), "device_tracker.model_3_location", "Work")).State.Location.ShouldBe("Work");
    }

    [Fact]
    public void An_unavailable_car_and_no_car_say_so()
    {
        var home = Garage();
        foreach (var entity in home.Entities.Values.Where(e => e.DeviceId == "dev-car" && !e.Hidden))
        {
            home = home.StateOf(entity.EntityId) is null ? home : With(home, entity.EntityId, "unavailable");
        }

        var unavailable = Car(home);
        unavailable.Presence.ShouldBe(CarPresence.Unavailable);
        unavailable.State.FrunkOpen.ShouldBeNull();
        HomeAssistantCarMapper.CarHealth(unavailable, null).ShouldBe((IntegrationStatus.Degraded, "The car is unavailable in Home Assistant"));

        var none = HomeAssistantCarMapper.Car(HomeAssistantMapperTests.Home(), null);
        none.State.ShouldBe(CarState.None);
        HomeAssistantCarMapper.CarHealth(none, null).ShouldBe((IntegrationStatus.Degraded, "No Tesla in Home Assistant: add the Tesla Fleet integration there"));
        HomeAssistantCarMapper.CarHealth(HomeAssistantCarMapper.Car(Garage(), "Truck"), "Truck")
            .ShouldBe((IntegrationStatus.Degraded, "No Tesla named \"Truck\" in Home Assistant"));
        HomeAssistantCarMapper.Car(Garage(), " model 3 ").Presence.ShouldBe(CarPresence.Available);
    }

    // --- Commands ---

    private static string Calls(List<HaCall> calls) =>
        string.Join("; ", calls.Select(c => $"{c.Domain}.{c.Service} {c.EntityId}{(c.Data is null ? "" : " " + c.Data.ToJsonString())}"));

    [Fact]
    public void A_command_is_one_action_per_field_in_order()
    {
        var report = Car();

        var calls = HomeAssistantCarMapper.Calls(report.Entities, report.State, new CarCommand(
            Locked: false, Climate: true, Keeper: CarKeeper.Camp, TargetF: 71.6, Defrost: true, Sentry: false, Charging: false,
            ChargeLimit: 120, ChargeAmps: 60, FrunkOpen: true, TrunkOpen: false, ChargePortOpen: false, WindowsOpen: true, Volume: 40, Playing: false));

        Calls(calls).ShouldBe(string.Join("; ",
            "lock.unlock lock.model_3_lock",
            "climate.turn_on climate.model_3_climate",
            """climate.set_preset_mode climate.model_3_climate {"preset_mode":"camp"}""",
            """climate.set_temperature climate.model_3_climate {"temperature":72}""",
            "switch.turn_on switch.model_3_defrost",
            "switch.turn_off switch.model_3_sentry_mode",
            "switch.turn_off switch.model_3_charge",
            """number.set_value number.model_3_charge_limit {"value":100}""",
            """number.set_value number.model_3_charge_current {"value":48}""",
            "cover.open_cover cover.model_3_frunk",
            "cover.close_cover cover.model_3_trunk",
            "cover.close_cover cover.model_3_charge_port_door",
            "cover.open_cover cover.model_3_windows",
            """media_player.volume_set media_player.model_3_media_player {"volume_level":0.4}""",
            "media_player.media_pause media_player.model_3_media_player"));
    }

    [Fact]
    public void A_target_goes_to_a_celsius_home_assistant_in_half_degrees()
    {
        var report = Car(With(Garage(), "climate.model_3_climate", "heat_cool", ("temperature_unit", "°C")));

        var call = HomeAssistantCarMapper.Calls(report.Entities, report.State, new CarCommand(TargetF: 71)).Single();

        call.Data!["temperature"]!.GetValue<double>().ShouldBe(21.5);
    }

    [Fact]
    public void Closing_the_frunk_and_what_the_car_lacks_are_not_sent()
    {
        var report = Car();
        var entities = report.Entities with { Roles = report.Entities.Roles.Remove(HomeAssistantCarMapper.Sentry) };

        HomeAssistantCarMapper.Calls(entities, report.State, new CarCommand(FrunkOpen: false, Sentry: true)).ShouldBeEmpty();
        HomeAssistantCarMapper.Calls(CarEntities.None, report.State, new CarCommand(Locked: true)).ShouldBeEmpty();
    }

    [Fact]
    public void A_heater_takes_a_level_it_has_and_its_auto_switch()
    {
        var entities = Car().Entities;

        Calls(HomeAssistantCarMapper.HeaterCalls(entities, "steering-wheel", new CarHeaterCommand(HeatLevel.Low, Auto: true))).ShouldBe(
            """select.select_option select.model_3_steering_wheel_heater {"option":"low"}; switch.turn_on switch.model_3_auto_steering_wheel_heater""");
        HomeAssistantCarMapper.HeaterCalls(entities, "steering-wheel", new CarHeaterCommand(HeatLevel.Medium)).ShouldBeEmpty();
        HomeAssistantCarMapper.HeaterCalls(entities, "seat-rear-left", new CarHeaterCommand(HeatLevel.Low)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(CarAction.FlashLights, "button.press button.model_3_flash_lights")]
    [InlineData(CarAction.Homelink, "button.press button.model_3_homelink")]
    [InlineData(CarAction.UnlockChargeCable, "lock.unlock lock.model_3_charge_cable_lock")]
    [InlineData(CarAction.NextTrack, "media_player.media_next_track media_player.model_3_media_player")]
    public void An_action_is_one_call(CarAction action, string expected) =>
        Calls([HomeAssistantCarMapper.ActionCall(Car().Entities, action)!]).ShouldBe(expected);

    [Fact]
    public void An_action_the_car_lacks_has_no_call()
    {
        HomeAssistantCarMapper.ActionCall(Car().Entities, CarAction.Boombox).ShouldBeNull();
        HomeAssistantCarMapper.ActionCall(CarEntities.None, CarAction.NextTrack).ShouldBeNull();
    }

    [Fact]
    public void Volume_is_sent_as_a_fraction()
    {
        var report = Car();

        var data = HomeAssistantCarMapper.Calls(report.Entities, report.State, new CarCommand(Volume: 7)).Single().Data!;

        data.ToJsonString().ShouldBe(new JsonObject { ["volume_level"] = 0.07 }.ToJsonString());
    }
}
