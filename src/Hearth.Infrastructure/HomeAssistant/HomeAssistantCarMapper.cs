using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Hearth.Application;
using Hearth.Domain;

namespace Hearth.Infrastructure.HomeAssistant;

internal enum CarPresence { NotFound, Unavailable, Available }

/// <summary>The car's entities by what they are for (the <c>Role</c> constants), and whether Home Assistant speaks Celsius.</summary>
internal sealed record CarEntities(ImmutableDictionary<string, string> Roles, bool Celsius)
{
    public static CarEntities None { get; } = new(ImmutableDictionary<string, string>.Empty, false);

    public string? this[string role] => Roles.GetValueOrDefault(role);
}

internal sealed record CarReport(CarState State, CarEntities Entities, CarPresence Presence);

/// <summary>One Home Assistant action on one entity.</summary>
internal sealed record HaCall(string Domain, string Service, string EntityId, JsonObject? Data = null);

/// <summary>
/// A Tesla, as Home Assistant's Tesla Fleet integration (or Teslemetry, which shares its entities) shows it, read into
/// <see cref="CarState"/>; and the panel's car commands as Home Assistant actions. Entities are known by their
/// translation keys, which stay the same whatever the car or its entities are called. Pure: no I/O, no clock.
/// </summary>
internal static class HomeAssistantCarMapper
{
    public static readonly ImmutableArray<string> Platforms = ["tesla_fleet", "teslemetry"];

    // Roles: what each entity is for.
    public const string Lock = "lock";
    public const string CableLatch = "cable-latch";
    public const string Climate = "climate";
    public const string Defrost = "defrost";
    public const string Sentry = "sentry";
    public const string ChargeSwitch = "charge-switch";
    public const string ChargeLimit = "charge-limit";
    public const string ChargeAmps = "charge-amps";
    public const string Windows = "windows";
    public const string Frunk = "frunk";
    public const string Trunk = "trunk";
    public const string ChargePort = "charge-port";
    public const string Battery = "battery";
    public const string Range = "range";
    public const string Charging = "charging";
    public const string ChargerPower = "charger-power";
    public const string EnergyAdded = "energy-added";
    public const string FullAt = "full-at";
    public const string Inside = "inside";
    public const string Outside = "outside";
    public const string Status = "status";
    public const string Cable = "cable";
    public const string Location = "location";
    public const string Media = "media";
    public const string Update = "update";

    // Diagnostics.
    public const string Odometer = "odometer";
    public const string UsableBattery = "usable-battery";
    public const string BatteryHeater = "battery-heater";
    public const string ChargerVolts = "charger-volts";
    public const string ChargerAmps = "charger-amps";
    public const string ChargeRate = "charge-rate";
    public const string CableType = "cable-type";
    public const string FastCharger = "fast-charger";
    public const string ScheduledCharging = "scheduled-charging";
    public const string Preconditioning = "preconditioning";
    public const string OverheatCooling = "overheat-cooling";
    public const string Dashcam = "dashcam";
    public const string DriverPresent = "driver-present";
    private const string PressurePrefix = "pressure:";
    private const string LowPrefix = "low:";

    private const string HeaterPrefix = "heater:";
    private const string AutoPrefix = "auto:";
    private const string ActionPrefix = "action:";
    private const string OpeningPrefix = "opening:";

    private const double KmPerMile = 1.609344;
    private const double PsiPerBar = 14.5038;
    private const double KpaPerPsi = 6.89476;

    /// <summary>The tyres by the end of their keys: <c>vehicle_state_tpms_pressure_fl</c> and so on.</summary>
    private static readonly string[] Wheels = ["fl", "fr", "rl", "rr"];

    private static readonly HeatLevel[] SeatLevels = [HeatLevel.Off, HeatLevel.Low, HeatLevel.Medium, HeatLevel.High];
    private static readonly HeatLevel[] WheelLevels = [HeatLevel.Off, HeatLevel.Low, HeatLevel.High];

    /// <summary>The heaters in the order the panel shows them: id, name, the select's key and its Auto switch's key.</summary>
    private static readonly (string Id, string Name, string Key, string? AutoKey)[] HeaterKeys =
    [
        ("seat-front-left", "Front left seat", "climate_state_seat_heater_left", "climate_state_auto_seat_climate_left"),
        ("seat-front-right", "Front right seat", "climate_state_seat_heater_right", "climate_state_auto_seat_climate_right"),
        ("seat-rear-left", "Rear left seat", "climate_state_seat_heater_rear_left", null),
        ("seat-rear-center", "Rear middle seat", "climate_state_seat_heater_rear_center", null),
        ("seat-rear-right", "Rear right seat", "climate_state_seat_heater_rear_right", null),
        ("steering-wheel", "Steering wheel", "climate_state_steering_wheel_heat_level", "climate_state_auto_steering_wheel_heat"),
    ];

    private static readonly (string Key, string Name)[] OpeningKeys =
    [
        ("vehicle_state_df", "Front driver door"),
        ("vehicle_state_pf", "Front passenger door"),
        ("vehicle_state_dr", "Rear driver door"),
        ("vehicle_state_pr", "Rear passenger door"),
        ("vehicle_state_fd_window", "Front driver window"),
        ("vehicle_state_fp_window", "Front passenger window"),
        ("vehicle_state_rd_window", "Rear driver window"),
        ("vehicle_state_rp_window", "Rear passenger window"),
    ];

    private static readonly (string Key, CarAction Action)[] ButtonKeys =
    [
        ("wake", CarAction.Wake),
        ("flash_lights", CarAction.FlashLights),
        ("honk", CarAction.Honk),
        ("boombox", CarAction.Boombox),
        ("homelink", CarAction.Homelink),
        ("enable_keyless_driving", CarAction.KeylessDriving),
    ];

    private static readonly Dictionary<(string Domain, string Key), string> RoleOf = BuildRoles();

    private static Dictionary<(string Domain, string Key), string> BuildRoles()
    {
        var roles = new Dictionary<(string, string), string>
        {
            [("lock", "vehicle_state_locked")] = Lock,
            [("lock", "charge_state_charge_port_latch")] = CableLatch,
            [("climate", "driver_temp")] = Climate,
            [("switch", "climate_state_defrost_mode")] = Defrost,
            [("switch", "vehicle_state_sentry_mode")] = Sentry,
            [("switch", "charge_state_charging_state")] = ChargeSwitch,
            [("number", "charge_state_charge_limit_soc")] = ChargeLimit,
            [("number", "charge_state_charge_current_request")] = ChargeAmps,
            [("cover", "windows")] = Windows,
            [("cover", "vehicle_state_ft")] = Frunk,
            [("cover", "vehicle_state_rt")] = Trunk,
            [("cover", "charge_state_charge_port_door_open")] = ChargePort,
            [("sensor", "charge_state_battery_level")] = Battery,
            [("sensor", "charge_state_battery_range")] = Range,
            [("sensor", "charge_state_charging_state")] = Charging,
            [("sensor", "charge_state_charger_power")] = ChargerPower,
            [("sensor", "charge_state_charge_energy_added")] = EnergyAdded,
            [("sensor", "charge_state_minutes_to_full_charge")] = FullAt,
            [("sensor", "climate_state_inside_temp")] = Inside,
            [("sensor", "climate_state_outside_temp")] = Outside,
            [("binary_sensor", "state")] = Status,
            [("binary_sensor", "charge_state_conn_charge_cable")] = Cable,
            [("device_tracker", "location")] = Location,
            [("media_player", "media")] = Media,
            [("update", "vehicle_state_software_update_status")] = Update,
            [("sensor", "vehicle_state_odometer")] = Odometer,
            [("sensor", "charge_state_usable_battery_level")] = UsableBattery,
            [("binary_sensor", "charge_state_battery_heater_on")] = BatteryHeater,
            [("sensor", "charge_state_charger_voltage")] = ChargerVolts,
            [("sensor", "charge_state_charger_actual_current")] = ChargerAmps,
            [("sensor", "charge_state_charge_rate")] = ChargeRate,
            [("sensor", "charge_state_conn_charge_cable")] = CableType,
            [("sensor", "charge_state_fast_charger_type")] = FastCharger,
            [("binary_sensor", "charge_state_scheduled_charging_pending")] = ScheduledCharging,
            [("binary_sensor", "climate_state_is_preconditioning")] = Preconditioning,
            [("binary_sensor", "climate_state_cabin_overheat_protection_actively_cooling")] = OverheatCooling,
            [("binary_sensor", "vehicle_state_dashcam_state")] = Dashcam,
            [("binary_sensor", "vehicle_state_is_user_present")] = DriverPresent,
        };
        foreach (var wheel in Wheels)
        {
            roles[("sensor", "vehicle_state_tpms_pressure_" + wheel)] = PressurePrefix + wheel;
            roles[("binary_sensor", "vehicle_state_tpms_soft_warning_" + wheel)] = LowPrefix + wheel;
        }

        foreach (var (id, _, key, autoKey) in HeaterKeys)
        {
            roles[("select", key)] = HeaterPrefix + id;
            if (autoKey is not null)
            {
                roles[("switch", autoKey)] = AutoPrefix + id;
            }
        }

        foreach (var (key, _) in OpeningKeys)
        {
            roles[("binary_sensor", key)] = OpeningPrefix + key;
        }

        foreach (var (key, action) in ButtonKeys)
        {
            roles[("button", key)] = ActionPrefix + action;
        }

        return roles;
    }

    // --- Reading ---

    /// <summary>
    /// The car named <paramref name="name"/> in Home Assistant, or else the first car (a device with a Tesla door
    /// lock). <see cref="CarState.Problem"/> is left null: it is the adapter's to keep.
    /// </summary>
    public static CarReport Car(HaSnapshot snapshot, string? name)
    {
        var cars = snapshot.Entities.Values
            .Where(e => Platforms.Contains(e.Platform) && e.DeviceId is not null && !e.Hidden)
            .GroupBy(e => e.DeviceId!, StringComparer.Ordinal)
            .Select(g => (Name: snapshot.Devices.GetValueOrDefault(g.Key)?.Name ?? g.Key, Entities: g.ToList()))
            .Where(d => d.Entities.Any(e => RoleFor(e) == Lock))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var car = string.IsNullOrWhiteSpace(name)
            ? cars.FirstOrDefault()
            : cars.FirstOrDefault(d => string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        if (car.Entities is null)
        {
            return new CarReport(CarState.None, CarEntities.None, CarPresence.NotFound);
        }

        var roles = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var entity in car.Entities.OrderBy(e => e.EntityId, StringComparer.Ordinal))
        {
            if (RoleFor(entity) is { } role)
            {
                roles.TryAdd(role, entity.EntityId);
            }
        }

        var climate = snapshot.StateOf(roles.GetValueOrDefault(Climate));
        var entities = new CarEntities(roles.ToImmutable(), climate?.Attribute("temperature_unit") == "°C");
        HaState? Of(string role) => snapshot.StateOf(entities[role]);

        var charging = ChargingOf(Of(Charging));
        var cable = Of(Cable);
        var pluggedIn = cable is { IsAvailable: true } ? cable.State == "on" : charging != CarCharging.Disconnected;
        var amps = Of(ChargeAmps);
        var heaters = new List<CarHeater>();
        foreach (var (id, heaterName, _, _) in HeaterKeys)
        {
            if (Of(HeaterPrefix + id) is not { IsAvailable: true } select)
            {
                continue;
            }

            var levels = id == "steering-wheel" ? WheelLevels : SeatLevels;
            var auto = Of(AutoPrefix + id) is { IsAvailable: true } autoSwitch ? autoSwitch.State == "on" : (bool?)null;
            heaters.Add(new CarHeater(id, heaterName, LevelOf(select.State) ?? HeatLevel.Off, levels, auto));
        }

        var actions = ButtonKeys.Where(b => entities[ActionPrefix + b.Action] is not null).Select(b => b.Action).ToList();
        if (entities[CableLatch] is not null)
        {
            actions.Add(CarAction.UnlockChargeCable);
        }

        var media = MediaOf(Of(Media));
        if (media is not null)
        {
            actions.AddRange([CarAction.NextTrack, CarAction.PreviousTrack]);
        }

        var state = new CarState(
            Present: true,
            Name: car.Name,
            Awake: Of(Status)?.State == "on",
            Locked: Of(Lock)?.State == "locked",
            BatteryPercent: Number(Of(Battery)) is { } battery ? (int)Math.Round(battery) : null,
            RangeMiles: Miles(Of(Range)),
            Charging: charging,
            PluggedIn: pluggedIn,
            ChargerKw: charging is CarCharging.Charging or CarCharging.Starting ? Number(Of(ChargerPower)) : null,
            EnergyAddedKwh: Number(Of(EnergyAdded)),
            FullAt: charging == CarCharging.Charging ? Timestamp(Of(FullAt)?.State) : null,
            ChargeLimit: Number(Of(ChargeLimit)) is { } limit ? CarState.NormalizeChargeLimit((int)Math.Round(limit)) : CarState.None.ChargeLimit,
            ChargeAmps: Number(amps) is { } requested ? (int)Math.Round(requested) : null,
            ChargeAmpsMax: Number(amps?.Attribute("max")) is { } max ? (int)Math.Round(max) : 0,
            ClimateOn: climate is { IsAvailable: true } && climate.State != "off",
            Keeper: KeeperOf(climate?.Attribute("preset_mode")),
            TargetF: Number(climate?.Attribute("temperature")) is { } target ? Round(entities.Celsius ? Fahrenheit(target) : target) : CarState.None.TargetF,
            InsideF: Degrees(Of(Inside)),
            OutsideF: Degrees(Of(Outside)),
            Defrost: Of(Defrost)?.State == "on",
            Heaters: heaters,
            Sentry: Of(Sentry)?.State == "on",
            FrunkOpen: IsOpen(Of(Frunk)),
            TrunkOpen: IsOpen(Of(Trunk)),
            ChargePortOpen: IsOpen(Of(ChargePort)),
            WindowsOpen: IsOpen(Of(Windows)),
            Open: [.. OpeningKeys.Where(o => Of(OpeningPrefix + o.Key)?.State == "on").Select(o => o.Name)],
            Location: LocationOf(Of(Location)),
            Media: media,
            Actions: actions,
            SoftwareVersion: Of(Update)?.Attribute("installed_version"),
            Problem: null,
            Diagnostics: DiagnosticsOf(Of));

        var reachable = car.Entities.Any(e => snapshot.StateOf(e.EntityId) is { State: not "unavailable" });
        return new CarReport(state, entities, reachable ? CarPresence.Available : CarPresence.Unavailable);
    }

    public static (IntegrationStatus Status, string? Detail) CarHealth(CarReport report, string? name) => report.Presence switch
    {
        CarPresence.Available => (IntegrationStatus.Ok, report.State.Awake ? null : "Asleep"),
        CarPresence.Unavailable => (IntegrationStatus.Degraded, "The car is unavailable in Home Assistant"),
        _ when !string.IsNullOrWhiteSpace(name) => (IntegrationStatus.Degraded, $"No Tesla named \"{name.Trim()}\" in Home Assistant"),
        _ => (IntegrationStatus.Degraded, "No Tesla in Home Assistant: add the Tesla Fleet integration there"),
    };

    // --- Commands ---

    /// <summary>The actions for <paramref name="command"/>, in its fields' order; a field whose entity the car lacks is skipped.</summary>
    public static List<HaCall> Calls(CarEntities entities, CarState current, CarCommand command)
    {
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(command);
        var calls = new List<HaCall>();
        void Add(string role, string domain, string service, JsonObject? data = null)
        {
            if (entities[role] is { } entityId)
            {
                calls.Add(new HaCall(domain, service, entityId, data));
            }
        }

        if (command.Locked is { } locked)
        {
            Add(Lock, "lock", locked ? "lock" : "unlock");
        }

        if (command.Climate is { } climate)
        {
            Add(Climate, "climate", climate ? "turn_on" : "turn_off");
        }

        if (command.Keeper is { } keeper)
        {
            Add(Climate, "climate", "set_preset_mode", new JsonObject { ["preset_mode"] = keeper.ToString().ToLowerInvariant() });
        }

        if (command.TargetF is { } targetF)
        {
            var target = CarState.NormalizeTarget(targetF);
            // Tesla sets the cabin in half degrees Celsius.
            var value = entities.Celsius ? Math.Round((target - 32) * 5 / 9 * 2, MidpointRounding.AwayFromZero) / 2 : target;
            Add(Climate, "climate", "set_temperature", new JsonObject { ["temperature"] = value });
        }

        if (command.Defrost is { } defrost)
        {
            Add(Defrost, "switch", defrost ? "turn_on" : "turn_off");
        }

        if (command.Sentry is { } sentry)
        {
            Add(Sentry, "switch", sentry ? "turn_on" : "turn_off");
        }

        if (command.Charging is { } charging)
        {
            Add(ChargeSwitch, "switch", charging ? "turn_on" : "turn_off");
        }

        if (command.ChargeLimit is { } limit)
        {
            Add(ChargeLimit, "number", "set_value", new JsonObject { ["value"] = CarState.NormalizeChargeLimit(limit) });
        }

        if (command.ChargeAmps is { } amps)
        {
            Add(ChargeAmps, "number", "set_value", new JsonObject { ["value"] = CarState.NormalizeChargeAmps(amps, current.ChargeAmpsMax) });
        }

        if (command.FrunkOpen == true)
        {
            Add(Frunk, "cover", "open_cover");
        }

        if (command.TrunkOpen is { } trunk)
        {
            Add(Trunk, "cover", trunk ? "open_cover" : "close_cover");
        }

        if (command.ChargePortOpen is { } port)
        {
            Add(ChargePort, "cover", port ? "open_cover" : "close_cover");
        }

        if (command.WindowsOpen is { } windows)
        {
            Add(Windows, "cover", windows ? "open_cover" : "close_cover");
        }

        if (command.Volume is { } volume)
        {
            Add(Media, "media_player", "volume_set", new JsonObject { ["volume_level"] = MediaState.NormalizeVolume(volume) / 100.0 });
        }

        if (command.Playing is { } playing)
        {
            Add(Media, "media_player", playing ? "media_play" : "media_pause");
        }

        return calls;
    }

    /// <summary>The actions for one heater; empty when the car has no such heater.</summary>
    public static List<HaCall> HeaterCalls(CarEntities entities, string heaterId, CarHeaterCommand command)
    {
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(command);
        var calls = new List<HaCall>();
        if (entities[HeaterPrefix + heaterId] is not { } select)
        {
            return calls;
        }

        if (command.Level is { } level && (heaterId == "steering-wheel" ? WheelLevels : SeatLevels).Contains(level))
        {
            calls.Add(new HaCall("select", "select_option", select, new JsonObject { ["option"] = level.ToString().ToLowerInvariant() }));
        }

        if (command.Auto is { } auto && entities[AutoPrefix + heaterId] is { } autoSwitch)
        {
            calls.Add(new HaCall("switch", auto ? "turn_on" : "turn_off", autoSwitch));
        }

        return calls;
    }

    /// <summary>The action for a one-off; null when the car doesn't offer it.</summary>
    public static HaCall? ActionCall(CarEntities entities, CarAction action)
    {
        ArgumentNullException.ThrowIfNull(entities);
        return action switch
        {
            CarAction.UnlockChargeCable => entities[CableLatch] is { } latch ? new HaCall("lock", "unlock", latch) : null,
            CarAction.NextTrack => entities[Media] is { } player ? new HaCall("media_player", "media_next_track", player) : null,
            CarAction.PreviousTrack => entities[Media] is { } player ? new HaCall("media_player", "media_previous_track", player) : null,
            _ => entities[ActionPrefix + action] is { } button ? new HaCall("button", "press", button) : null,
        };
    }

    /// <summary>The readouts the car has turned on in Home Assistant; the rest are null.</summary>
    private static CarDiagnostics DiagnosticsOf(Func<string, HaState?> of)
    {
        CarTyre Tyre(string wheel) => new(Psi(of(PressurePrefix + wheel)), Flag(of(LowPrefix + wheel)));
        var update = of(Update);
        return new CarDiagnostics(
            new CarTyres(Tyre("fl"), Tyre("fr"), Tyre("rl"), Tyre("rr")),
            OdometerMiles: Miles(of(Odometer)) is { } miles ? Math.Round(miles) : null,
            UsableBatteryPercent: Number(of(UsableBattery)) is { } usable ? (int)Math.Round(usable) : null,
            BatteryHeater: Flag(of(BatteryHeater)),
            ChargerVolts: Number(of(ChargerVolts)) is { } volts ? Math.Round(volts) : null,
            ChargerAmps: Number(of(ChargerAmps)) is { } amps ? Round(amps) : null,
            ChargeRateMph: Miles(of(ChargeRate)),
            ChargeCable: Named(of(CableType)),
            FastCharger: Named(of(FastCharger)),
            ScheduledCharging: Flag(of(ScheduledCharging)),
            Preconditioning: Flag(of(Preconditioning)),
            OverheatCooling: Flag(of(OverheatCooling)),
            Dashcam: Flag(of(Dashcam)),
            DriverPresent: Flag(of(DriverPresent)),
            LatestVersion: update is { State: "on" } ? NonEmpty(update.Attribute("latest_version")) : null);
    }

    // --- Helpers ---

    private static string? RoleFor(HaEntity entity) =>
        entity.TranslationKey is { } key && RoleOf.TryGetValue((entity.Domain, key), out var role) ? role : null;

    private static CarCharging ChargingOf(HaState? sensor) => sensor?.State switch
    {
        "starting" => CarCharging.Starting,
        "charging" => CarCharging.Charging,
        "stopped" => CarCharging.Stopped,
        "complete" => CarCharging.Complete,
        "no_power" => CarCharging.NoPower,
        _ => CarCharging.Disconnected,
    };

    private static HeatLevel? LevelOf(string? option) => option switch
    {
        "off" => HeatLevel.Off,
        "low" => HeatLevel.Low,
        "medium" => HeatLevel.Medium,
        "high" => HeatLevel.High,
        _ => null,
    };

    private static CarKeeper KeeperOf(string? preset) => preset switch
    {
        "keep" => CarKeeper.Keep,
        "dog" => CarKeeper.Dog,
        "camp" => CarKeeper.Camp,
        _ => CarKeeper.Off,
    };

    private static bool? IsOpen(HaState? cover) =>
        cover is { IsAvailable: true } ? cover.State is "open" or "opening" : null;

    private static string? LocationOf(HaState? tracker) => tracker switch
    {
        null or { IsAvailable: false } => null,
        { State: "home" } => "Home",
        { State: "not_home" } => "Away",
        // Any other zone shows under its name.
        _ => tracker.State,
    };

    private static CarMedia? MediaOf(HaState? player)
    {
        if (player is not { IsAvailable: true })
        {
            return null;
        }

        var volume = Number(player.Attribute("volume_level")) is { } level ? (int)Math.Round(level * 100) : 0;
        return new CarMedia(
            player.State == "playing",
            NonEmpty(player.Attribute("media_title")),
            NonEmpty(player.Attribute("media_artist")),
            NonEmpty(player.Attribute("source")),
            MediaState.NormalizeVolume(volume));
    }

    private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>A distance in miles, or a speed in mph: Home Assistant may give km or km/h.</summary>
    private static double? Miles(HaState? sensor) =>
        Number(sensor) is { } value ? Math.Round(sensor!.Attribute("unit_of_measurement") is "km" or "km/h" ? value / KmPerMile : value, 1) : null;

    /// <summary>A tyre pressure in psi: Tesla reports bar, and Home Assistant may show it in psi or kPa.</summary>
    private static double? Psi(HaState? sensor) => Number(sensor) is { } value
        ? Math.Round(sensor!.Attribute("unit_of_measurement") switch
        {
            "bar" => value * PsiPerBar,
            "kPa" => value / KpaPerPsi,
            _ => value,
        }, 1)
        : null;

    private static bool? Flag(HaState? sensor) => sensor is { IsAvailable: true } ? sensor.State == "on" : null;

    /// <summary>A name the car gives, such as a cable type; null for none, which the car calls <c>&lt;invalid&gt;</c>.</summary>
    private static string? Named(HaState? sensor) =>
        sensor is { IsAvailable: true } && NonEmpty(sensor.State) is { } name && !name.StartsWith('<') ? name : null;

    private static double? Degrees(HaState? sensor) =>
        Number(sensor) is { } value ? Round(sensor!.Attribute("unit_of_measurement") == "°C" ? Fahrenheit(value) : value) : null;

    private static double Fahrenheit(double celsius) => (celsius * 9 / 5) + 32;

    private static double Round(double value) => Math.Round(value, 1);

    private static double? Number(HaState? state) => state is { IsAvailable: true } ? Number(state.State) : null;

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    private static DateTimeOffset? Timestamp(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value : null;
}
