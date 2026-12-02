using System.Text.Json;
using Hearth.Domain;
using Hearth.Infrastructure.Nest;

namespace Hearth.Infrastructure.Tests;

// Fixtures/Nest/devices.json follows the shapes in Google's SDM documentation (the thermostat API and
// trait pages, read 2026-12-01), with placeholder ids. It has not been captured from a real account
// yet: replace it with a real GET enterprises/{project}/devices response, made generic, once the
// Nest is connected.
public class NestTests
{
    private static readonly ClimateState Previous = new(66, 68, ClimateMode.Heat, ClimateAction.Idle);

    private static JsonElement Fixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Nest", name))).RootElement;

    private static NestThermostat Thermostat(
        string mode = "HEAT",
        bool eco = false,
        string hvac = "OFF",
        double? ambientC = 20,
        double? heatC = 21.11,
        double? coolC = null,
        double? ecoHeatC = 15.55,
        double? ecoCoolC = 26.66) =>
        new("enterprises/p/devices/t", true, ambientC, mode, eco, ecoHeatC, ecoCoolC, hvac, heatC, coolC);

    private static string[] Json(IReadOnlyList<System.Text.Json.Nodes.JsonObject> commands) =>
        [.. commands.Select(c => c.ToJsonString())];

    [Fact]
    public void The_device_list_yields_its_thermostats_and_skips_other_devices()
    {
        var thermostats = NestMapper.ToThermostats(Fixture("devices.json"));

        thermostats.ShouldBe(
        [
            new NestThermostat(
                "enterprises/00000000-0000-4000-8000-000000000000/devices/thermostat-1",
                true, 20.28, "HEAT", false, 15.55, 26.66, "HEATING", 21.11, null),
        ]);
    }

    [Fact]
    public void A_heating_thermostat_maps_to_the_climate_slice_in_fahrenheit()
    {
        var thermostat = NestMapper.ToThermostats(Fixture("devices.json"))[0];

        NestMapper.ToClimate(thermostat, Previous).ShouldBe(new ClimateState(68.5, 70, ClimateMode.Heat, ClimateAction.Heating));
    }

    [Fact]
    public void An_empty_or_missing_device_list_has_no_thermostats()
    {
        NestMapper.ToThermostats(JsonDocument.Parse("{}").RootElement).ShouldBeEmpty();
    }

    [Fact]
    public void Missing_traits_fall_back_to_off_and_keep_the_last_readings()
    {
        var json = JsonDocument.Parse("""
            { "devices": [ { "name": "enterprises/p/devices/t", "type": "sdm.devices.types.THERMOSTAT", "traits": {} } ] }
            """).RootElement;
        var thermostat = NestMapper.ToThermostats(json).Single();

        thermostat.Online.ShouldBeTrue();
        NestMapper.ToClimate(thermostat, Previous).ShouldBe(new ClimateState(66, 68, ClimateMode.Off, ClimateAction.Idle));
    }

    [Fact]
    public void An_offline_thermostat_is_marked_offline()
    {
        var json = JsonDocument.Parse("""
            { "devices": [ { "name": "enterprises/p/devices/t", "type": "sdm.devices.types.THERMOSTAT",
              "traits": { "sdm.devices.traits.Connectivity": { "status": "OFFLINE" } } } ] }
            """).RootElement;

        NestMapper.ToThermostats(json).Single().Online.ShouldBeFalse();
    }

    [Fact]
    public void A_configured_device_id_picks_that_thermostat()
    {
        IReadOnlyList<NestThermostat> thermostats = [Thermostat() with { Name = "enterprises/p/devices/a" }, Thermostat() with { Name = "enterprises/p/devices/b" }];

        NestMapper.Pick(thermostats, null)!.Name.ShouldEndWith("/a");
        NestMapper.Pick(thermostats, "b")!.Name.ShouldEndWith("/b");
        NestMapper.Pick(thermostats, "missing").ShouldBeNull();
    }

    [Fact]
    public void Eco_shows_the_eco_setpoint()
    {
        var climate = NestMapper.ToClimate(Thermostat(eco: true, heatC: null), Previous);

        climate.Mode.ShouldBe(ClimateMode.Heat);
        climate.TargetF.ShouldBe(60);
    }

    [Fact]
    public void Off_keeps_the_last_target()
    {
        NestMapper.ToClimate(Thermostat(mode: "OFF", heatC: null), Previous)
            .ShouldBe(new ClimateState(68, 68, ClimateMode.Off, ClimateAction.Idle));
    }

    [Fact]
    public void Heat_cool_shows_the_side_that_is_running()
    {
        var cooling = Thermostat(mode: "HEATCOOL", hvac: "COOLING", heatC: 20, coolC: 23.33);
        NestMapper.ToClimate(cooling, Previous).ShouldBe(new ClimateState(68, 74, ClimateMode.Cool, ClimateAction.Cooling));
    }

    [Fact]
    public void Heat_cool_shows_the_nearer_side_while_idle()
    {
        var warmRoom = Thermostat(mode: "HEATCOOL", ambientC: 23, heatC: 20, coolC: 23.33);
        var coolRoom = Thermostat(mode: "HEATCOOL", ambientC: 20.5, heatC: 20, coolC: 23.33);

        NestMapper.ToClimate(warmRoom, Previous).Mode.ShouldBe(ClimateMode.Cool);
        NestMapper.ToClimate(coolRoom, Previous).Mode.ShouldBe(ClimateMode.Heat);
    }

    [Fact]
    public void Setting_a_target_in_heat_sends_set_heat_in_celsius()
    {
        Json(NestMapper.SetpointCommands(Thermostat(), 72)).ShouldBe(
            ["""{"command":"sdm.devices.commands.ThermostatTemperatureSetpoint.SetHeat","params":{"heatCelsius":22.22}}"""]);
    }

    [Fact]
    public void Setting_a_target_in_cool_sends_set_cool()
    {
        Json(NestMapper.SetpointCommands(Thermostat(mode: "COOL", heatC: null, coolC: 23.33), 70)).ShouldBe(
            ["""{"command":"sdm.devices.commands.ThermostatTemperatureSetpoint.SetCool","params":{"coolCelsius":21.11}}"""]);
    }

    [Fact]
    public void Targets_are_kept_to_the_panel_range()
    {
        Json(NestMapper.SetpointCommands(Thermostat(), 95)).Single().ShouldContain("\"heatCelsius\":32.22");
        Json(NestMapper.SetpointCommands(Thermostat(), 20)).Single().ShouldContain("\"heatCelsius\":10");
    }

    [Fact]
    public void Eco_is_switched_off_before_the_setpoint_changes()
    {
        Json(NestMapper.SetpointCommands(Thermostat(eco: true, heatC: null), 70)).ShouldBe(
        [
            """{"command":"sdm.devices.commands.ThermostatEco.SetMode","params":{"mode":"OFF"}}""",
            """{"command":"sdm.devices.commands.ThermostatTemperatureSetpoint.SetHeat","params":{"heatCelsius":21.11}}""",
        ]);
    }

    [Fact]
    public void Nothing_is_sent_while_the_thermostat_is_off()
    {
        NestMapper.SetpointCommands(Thermostat(mode: "OFF"), 70).ShouldBeEmpty();
        NestMapper.SetpointCommands(Thermostat(mode: "OFF", eco: true), 70).ShouldBeEmpty();
    }

    [Fact]
    public void Heat_cool_moves_the_heat_side_and_keeps_cool_above_it()
    {
        // Heat 68°F, cool 70°F, room 66°F: the heat side is shown. Raising it to 69 pushes cool to 72.
        var thermostat = Thermostat(mode: "HEATCOOL", ambientC: 19, heatC: 20, coolC: 21.11);

        Json(NestMapper.SetpointCommands(thermostat, 69)).ShouldBe(
            ["""{"command":"sdm.devices.commands.ThermostatTemperatureSetpoint.SetRange","params":{"heatCelsius":20.56,"coolCelsius":22.22}}"""]);
    }

    [Fact]
    public void Heat_cool_moves_the_cool_side_and_keeps_heat_below_it()
    {
        // Heat 68°F, cool 74°F, cooling: lowering cool to 70 pulls heat down to 67.
        var thermostat = Thermostat(mode: "HEATCOOL", hvac: "COOLING", heatC: 20, coolC: 23.33);

        Json(NestMapper.SetpointCommands(thermostat, 70)).ShouldBe(
            ["""{"command":"sdm.devices.commands.ThermostatTemperatureSetpoint.SetRange","params":{"heatCelsius":19.44,"coolCelsius":21.11}}"""]);
    }

    [Fact]
    public void Error_responses_give_their_status()
    {
        NestMapper.ErrorStatus("""{"error":{"code":400,"message":"Command not allowed when thermostat in MANUAL_ECO mode.","status":"FAILED_PRECONDITION"}}""")
            .ShouldBe("FAILED_PRECONDITION");
        NestMapper.ErrorStatus("not json").ShouldBeNull();
    }
}
