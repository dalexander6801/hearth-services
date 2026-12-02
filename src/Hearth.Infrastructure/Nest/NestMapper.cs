using System.Text.Json;
using System.Text.Json.Nodes;
using Hearth.Domain;

namespace Hearth.Infrastructure.Nest;

/// <summary>What the panel needs from one Nest thermostat, read from its SDM traits. Temperatures are Celsius, as the API reports them.</summary>
internal sealed record NestThermostat(
    string Name,
    bool Online,
    double? AmbientC,
    string Mode,
    bool Eco,
    double? EcoHeatC,
    double? EcoCoolC,
    string Hvac,
    double? HeatC,
    double? CoolC);

/// <summary>
/// Google Smart Device Management (SDM) responses to the climate slice, and the commands that set a
/// target. Pure, so it can be tested against captured responses.
///
/// The climate slice has one target and the modes Heat, Cool and Off. Nest's HEATCOOL mode keeps two
/// setpoints; the panel shows and moves the one that matters right now: the side the thermostat is
/// running, or when it's idle, the side the room temperature is closer to.
/// </summary>
internal static class NestMapper
{
    public const string ThermostatType = "sdm.devices.types.THERMOSTAT";

    /// <summary>
    /// How far apart the heat and cool setpoints are kept in HEATCOOL; the API refuses cool at or
    /// below heat. Both stay inside the panel's range, so the side being moved stops short of the
    /// end of the range by this much.
    /// </summary>
    public const double RangeGapF = 3;

    private const string Traits = "sdm.devices.traits.";
    private const string Commands = "sdm.devices.commands.";

    /// <summary>The thermostats in a <c>GET enterprises/{project}/devices</c> response; other devices (cameras, doorbells) are skipped.</summary>
    public static IReadOnlyList<NestThermostat> ToThermostats(JsonElement root)
    {
        if (!root.TryGetProperty("devices", out var devices) || devices.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. devices.EnumerateArray()
            .Where(d => Text(d, "type") == ThermostatType && Text(d, "name") is not null)
            .Select(ToThermostat)];
    }

    /// <summary>The configured thermostat (by the last part of its resource name), or the first one when none is configured.</summary>
    public static NestThermostat? Pick(IReadOnlyList<NestThermostat> thermostats, string? deviceId)
    {
        ArgumentNullException.ThrowIfNull(thermostats);
        return string.IsNullOrWhiteSpace(deviceId)
            ? (thermostats.Count > 0 ? thermostats[0] : null)
            : thermostats.FirstOrDefault(t => t.Name.EndsWith("/devices/" + deviceId.Trim(), StringComparison.Ordinal));
    }

    /// <summary>The climate slice. Anything the thermostat doesn't report (a target while it's off) carries over from <paramref name="previous"/>.</summary>
    public static ClimateState ToClimate(NestThermostat thermostat, ClimateState previous)
    {
        ArgumentNullException.ThrowIfNull(thermostat);
        ArgumentNullException.ThrowIfNull(previous);

        var side = Side(thermostat);
        var targetC = side switch
        {
            ClimateMode.Heat => thermostat.Eco ? thermostat.EcoHeatC : thermostat.HeatC,
            ClimateMode.Cool => thermostat.Eco ? thermostat.EcoCoolC : thermostat.CoolC,
            _ => null,
        };

        return new ClimateState(
            thermostat.AmbientC is { } ambient ? Math.Round(ToF(ambient), 1) : previous.CurrentF,
            targetC is { } target ? Math.Round(ToF(target)) : previous.TargetF,
            side,
            thermostat.Hvac switch
            {
                "HEATING" => ClimateAction.Heating,
                "COOLING" => ClimateAction.Cooling,
                _ => ClimateAction.Idle,
            });
    }

    /// <summary>
    /// The commands that make <paramref name="targetF"/> the target, in order: Eco is switched off
    /// first (Nest refuses setpoint changes in Eco, and someone pressing + or − wants control back).
    /// Empty when the thermostat is off, since a setpoint can't be changed then.
    /// </summary>
    public static IReadOnlyList<JsonObject> SetpointCommands(NestThermostat thermostat, double targetF)
    {
        ArgumentNullException.ThrowIfNull(thermostat);
        if (thermostat.Mode is not ("HEAT" or "COOL" or "HEATCOOL"))
        {
            return [];
        }

        var target = ClimateState.NormalizeTarget(targetF);
        var commands = new List<JsonObject>();
        if (thermostat.Eco)
        {
            commands.Add(Command("ThermostatEco.SetMode", new JsonObject { ["mode"] = "OFF" }));
        }

        switch (thermostat.Mode)
        {
            case "HEAT":
                commands.Add(Command("ThermostatTemperatureSetpoint.SetHeat", new JsonObject { ["heatCelsius"] = ToC(target) }));
                break;
            case "COOL":
                commands.Add(Command("ThermostatTemperatureSetpoint.SetCool", new JsonObject { ["coolCelsius"] = ToC(target) }));
                break;
            default:
                // In Eco the normal setpoints aren't reported, so the Eco ones stand in for the side not being moved.
                var heatF = (thermostat.HeatC ?? thermostat.EcoHeatC) is { } heatC ? Math.Round(ToF(heatC)) : target - RangeGapF;
                var coolF = (thermostat.CoolC ?? thermostat.EcoCoolC) is { } coolC ? Math.Round(ToF(coolC)) : target + RangeGapF;
                if (Side(thermostat) == ClimateMode.Cool)
                {
                    coolF = Math.Max(target, ClimateState.MinTargetF + RangeGapF);
                    heatF = Math.Clamp(heatF, ClimateState.MinTargetF, coolF - RangeGapF);
                }
                else
                {
                    heatF = Math.Min(target, ClimateState.MaxTargetF - RangeGapF);
                    coolF = Math.Clamp(coolF, heatF + RangeGapF, ClimateState.MaxTargetF);
                }

                commands.Add(Command("ThermostatTemperatureSetpoint.SetRange", new JsonObject { ["heatCelsius"] = ToC(heatF), ["coolCelsius"] = ToC(coolF) }));
                break;
        }

        return commands;
    }

    /// <summary>The <c>error.status</c> of an SDM error response, such as <c>FAILED_PRECONDITION</c>, or null.</summary>
    public static string? ErrorStatus(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("error", out var error) ? Text(error, "status") : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static double ToF(double celsius) => (celsius * 9 / 5) + 32;

    /// <summary>Celsius to two places: plenty for a thermostat that works in whole Fahrenheit degrees.</summary>
    public static double ToC(double fahrenheit) => Math.Round((fahrenheit - 32) * 5 / 9, 2);

    /// <summary>Which setpoint the panel shows: Heat or Cool, or Off when the thermostat is off and not in Eco.</summary>
    private static ClimateMode Side(NestThermostat t)
    {
        switch (t.Mode)
        {
            case "HEAT":
                return ClimateMode.Heat;
            case "COOL":
                return ClimateMode.Cool;
            case "HEATCOOL":
                break;
            default:
                if (!t.Eco)
                {
                    return ClimateMode.Off;
                }

                break;
        }

        if (t.Hvac == "COOLING")
        {
            return ClimateMode.Cool;
        }

        if (t.Hvac == "HEATING")
        {
            return ClimateMode.Heat;
        }

        var heat = t.Eco ? t.EcoHeatC : t.HeatC;
        var cool = t.Eco ? t.EcoCoolC : t.CoolC;
        return t.AmbientC is { } ambient && heat is { } h && cool is { } c && ambient >= (h + c) / 2
            ? ClimateMode.Cool
            : ClimateMode.Heat;
    }

    private static NestThermostat ToThermostat(JsonElement device)
    {
        var traits = device.TryGetProperty("traits", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        return new NestThermostat(
            Text(device, "name")!,
            Trait(traits, "Connectivity") is not { } connectivity || Text(connectivity, "status") != "OFFLINE",
            Trait(traits, "Temperature") is { } temperature ? Number(temperature, "ambientTemperatureCelsius") : null,
            (Trait(traits, "ThermostatMode") is { } mode ? Text(mode, "mode") : null) ?? "OFF",
            Trait(traits, "ThermostatEco") is { } eco && Text(eco, "mode") == "MANUAL_ECO",
            Trait(traits, "ThermostatEco") is { } ecoHeat ? Number(ecoHeat, "heatCelsius") : null,
            Trait(traits, "ThermostatEco") is { } ecoCool ? Number(ecoCool, "coolCelsius") : null,
            (Trait(traits, "ThermostatHvac") is { } hvac ? Text(hvac, "status") : null) ?? "OFF",
            Trait(traits, "ThermostatTemperatureSetpoint") is { } heat ? Number(heat, "heatCelsius") : null,
            Trait(traits, "ThermostatTemperatureSetpoint") is { } cool ? Number(cool, "coolCelsius") : null);
    }

    private static JsonObject Command(string name, JsonObject parameters) =>
        new() { ["command"] = Commands + name, ["params"] = parameters };

    private static JsonElement? Trait(JsonElement traits, string name) =>
        traits.ValueKind == JsonValueKind.Object && traits.TryGetProperty(Traits + name, out var trait) && trait.ValueKind == JsonValueKind.Object
            ? trait
            : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : null;
}
