using System.Collections.Immutable;
using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;

namespace Hearth.Infrastructure.Tests;

// HomeAssistantMapper against fixtures written from Home Assistant's WebSocket API documentation and the
// Tuya and Ring integrations' entities: three Tuya plugs (one offline, one disabled), a two-outlet Tuya strip,
// a Ring doorbell and a Ring camera, and a few entities of other integrations that must be left alone.
public class HomeAssistantMapperTests
{
    private static readonly DateTimeOffset FrontDoorMotion = new(2026, 12, 3, 14, 5, 0, 500, TimeSpan.Zero);

    internal static JsonElement Fixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "HomeAssistant", name))).RootElement.Clone();

    internal static HaSnapshot Home() => HaSnapshot.Empty
        .WithRegistry(
            HomeAssistantMapper.ParseEntityRegistry(Fixture("entity-registry.json")),
            HomeAssistantMapper.ParseDeviceRegistry(Fixture("device-registry.json")))
        .WithAllStates(HomeAssistantMapper.ParseStates(Fixture("states.json")));

    private static HaSnapshot With(HaSnapshot snapshot, string entityId, string state) =>
        snapshot.WithState(entityId, snapshot.StateOf(entityId)! with { State = state });

    // --- Reading ---

    [Fact]
    public void The_registry_and_states_are_read_whole()
    {
        var home = Home();

        home.Entities.Count.ShouldBe(19);
        home.Devices["dev-plug-2"].Name.ShouldBe("Lamp plug");
        home.Devices["dev-plug-1"].Name.ShouldBe("Plug 1");
        home.Entities["switch.plug_3_socket_1"].Hidden.ShouldBeTrue();
        home.Entities["camera.front_door_last_recording"].Hidden.ShouldBeTrue();
        home.States.Count.ShouldBe(18);
    }

    [Fact]
    public void Single_value_attributes_are_kept_as_text_and_lists_are_left_out()
    {
        var home = Home();

        var camera = home.StateOf("camera.front_door_live_view")!;
        camera.Attribute("last_video_id").ShouldBe("7412345678901234567");
        camera.Attribute("supported_features").ShouldBe("2");
        home.StateOf("camera.back_yard_live_view")!.Attributes.ShouldContainKeyAndValue("last_video_id", null);
        home.StateOf("event.front_door_ding")!.Attributes.ShouldNotContainKey("event_types");
        home.StateOf("sun.sun")!.Attribute("rising").ShouldBe("false");
    }

    [Fact]
    public void A_state_changed_event_gives_the_entity_and_its_new_state()
    {
        var message = Fixture("state-changed.json");

        var (entityId, state) = HomeAssistantMapper.ParseStateChanged(message.GetProperty("event"))!.Value;

        entityId.ShouldBe("event.front_door_ding");
        state!.State.ShouldBe("2026-12-03T15:01:02.000000+00:00");
        state.LastUpdated.ShouldBe(new DateTimeOffset(2026, 12, 3, 15, 1, 2, TimeSpan.Zero));
    }

    [Fact]
    public void A_removed_entity_has_no_new_state()
    {
        var removed = JsonDocument.Parse("""{"event_type": "state_changed", "data": {"entity_id": "switch.gone", "old_state": {"entity_id": "switch.gone", "state": "on"}, "new_state": null}}""").RootElement;

        HomeAssistantMapper.ParseStateChanged(removed).ShouldBe(("switch.gone", (HaState?)null));
    }

    [Fact]
    public void Other_events_are_not_state_changes()
    {
        var other = JsonDocument.Parse("""{"event_type": "entity_registry_updated", "data": {"action": "create", "entity_id": "switch.new"}}""").RootElement;

        HomeAssistantMapper.ParseStateChanged(other).ShouldBeNull();
    }

    [Fact]
    public void An_older_full_load_does_not_undo_a_newer_change()
    {
        var newer = HomeAssistantMapper.ParseState(JsonDocument.Parse(
            """{"entity_id": "switch.plug_1_socket_1", "state": "off", "attributes": {}, "last_changed": "2026-12-03T12:30:00+00:00", "last_updated": "2026-12-03T12:30:00+00:00"}""").RootElement)!;

        var home = HaSnapshot.Empty.WithState(newer.EntityId, newer).WithAllStates(HomeAssistantMapper.ParseStates(Fixture("states.json")));

        home.StateOf("switch.plug_1_socket_1")!.State.ShouldBe("off");
        home.StateOf("switch.power_strip_socket_2")!.State.ShouldBe("on");
    }

    // --- Plugs ---

    [Fact]
    public void Plugs_are_the_tuya_outlets_without_settings_switches_disabled_ones_or_other_integrations()
    {
        var report = HomeAssistantMapper.Plugs(Home(), []);

        report.Plugs.ShouldBe(
        [
            new Plug("switch.plug_2_socket_1", "Lamp plug", false, null),
            new Plug("switch.plug_1_socket_1", "Plug 1", true, 12.4),
            new Plug("switch.power_strip_socket_1", "Power strip Socket 1", false, null),
            new Plug("switch.power_strip_socket_2", "Power strip Socket 2", true, null),
        ]);
        report.Unavailable.ShouldBe(["Lamp plug"]);
        report.Missing.ShouldBeEmpty();
    }

    [Fact]
    public void Configured_plugs_come_in_their_order_and_missing_ones_are_named()
    {
        var report = HomeAssistantMapper.Plugs(Home(), ["switch.power_strip_socket_2", " switch.nowhere ", "switch.plug_1_socket_1", "switch.power_strip_socket_2"]);

        report.Plugs.ShouldBe(
        [
            // One outlet of a strip: the strip's reading covers both, so it is not this outlet's.
            new Plug("switch.power_strip_socket_2", "Power strip Socket 2", true, null),
            new Plug("switch.plug_1_socket_1", "Plug 1", true, 12.4),
        ]);
        report.Missing.ShouldBe(["switch.nowhere"]);
    }

    [Fact]
    public void A_plug_that_comes_back_shows_its_state()
    {
        var home = With(Home(), "switch.plug_2_socket_1", "on");

        var report = HomeAssistantMapper.Plugs(home, []);

        report.Plugs[0].ShouldBe(new Plug("switch.plug_2_socket_1", "Lamp plug", true, null));
        report.Unavailable.ShouldBeEmpty();
    }

    [Fact]
    public void An_unavailable_power_sensor_gives_no_reading()
    {
        var home = With(Home(), "sensor.plug_1_power", "unavailable");

        HomeAssistantMapper.Plugs(home, []).Plugs.Single(p => p.Name == "Plug 1").Watts.ShouldBeNull();
    }

    [Theory]
    [InlineData("12.4", "W", 12.4)]
    [InlineData("0.05", "kW", 50.0)]
    [InlineData("1500", "mW", 1.5)]
    [InlineData("7", null, 7.0)]
    public void Power_readings_are_in_watts(string value, string? unit, double watts)
    {
        var attributes = new Dictionary<string, string?> { ["device_class"] = "power", ["unit_of_measurement"] = unit };
        var sensor = new HaState("sensor.x_power", value, attributes.ToImmutableDictionary(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

        HomeAssistantMapper.Watts(sensor).ShouldBe(watts);
    }

    [Theory]
    [InlineData("current", "105.0")]
    [InlineData("power", "unknown")]
    [InlineData("power", "NaN")]
    public void Anything_else_is_no_reading(string deviceClass, string value)
    {
        var attributes = new Dictionary<string, string?> { ["device_class"] = deviceClass };
        var sensor = new HaState("sensor.x", value, attributes.ToImmutableDictionary(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

        HomeAssistantMapper.Watts(sensor).ShouldBeNull();
    }

    [Fact]
    public void Plug_health_names_what_is_wrong()
    {
        HomeAssistantMapper.PlugsHealth(HomeAssistantMapper.Plugs(Home(), [])).ShouldBe((IntegrationStatus.Degraded, "Not responding: Lamp plug"));
        HomeAssistantMapper.PlugsHealth(HomeAssistantMapper.Plugs(Home(), ["switch.nowhere", "switch.plug_2_socket_1"]))
            .ShouldBe((IntegrationStatus.Degraded, "Not in Home Assistant: switch.nowhere; Not responding: Lamp plug"));
        HomeAssistantMapper.PlugsHealth(HomeAssistantMapper.Plugs(Home(), ["switch.plug_1_socket_1"])).ShouldBe((IntegrationStatus.Ok, null));
        HomeAssistantMapper.PlugsHealth(HomeAssistantMapper.Plugs(HaSnapshot.Empty, []))
            .ShouldBe((IntegrationStatus.Degraded, "No Tuya plugs in Home Assistant: add the Tuya integration there"));
    }

    // --- Cameras ---

    [Fact]
    public void Every_ring_camera_is_listed_the_doorbell_first_with_its_own_last_event_and_still()
    {
        var cameras = HomeAssistantMapper.Cameras(Home());

        cameras.Select(c => c.State).ShouldBe(
        [
            new CameraState("dev-front-door", "Front door", DoorEventKind.Motion, FrontDoorMotion, "/api/cameras/dev-front-door/snapshot?v=7412345678901234567", true, true),
            // No recording yet: no still, but live view still works.
            new CameraState("dev-back-yard", "Back yard", DoorEventKind.Motion, new DateTimeOffset(2026, 12, 3, 14, 30, 0, TimeSpan.Zero), null, true, true),
        ]);
        cameras[0].LiveEntityId.ShouldBe("camera.front_door_live_view");
        cameras[0].StillEntityId.ShouldBe("camera.front_door_live_view");
        cameras[1].StillEntityId.ShouldBeNull();
        HomeAssistantMapper.CamerasHealth(cameras).ShouldBe((IntegrationStatus.Ok, "2 cameras"));
    }

    [Fact]
    public void An_unavailable_camera_is_offline_with_no_live_view()
    {
        var home = Home();
        foreach (var entity in home.Entities.Values.Where(e => e.DeviceId == "dev-back-yard"))
        {
            home = With(home, entity.EntityId, "unavailable");
        }

        var cameras = HomeAssistantMapper.Cameras(home);

        var backYard = cameras.Single(c => c.State.Id == "dev-back-yard");
        backYard.State.Live.ShouldBeFalse();
        backYard.State.Online.ShouldBeFalse();
        backYard.LiveEntityId.ShouldBeNull();
        HomeAssistantMapper.CamerasHealth(cameras).ShouldBe((IntegrationStatus.Degraded, "Unavailable in Home Assistant: Back yard"));
    }

    [Fact]
    public void Without_ring_there_are_no_cameras()
    {
        var cameras = HomeAssistantMapper.Cameras(HaSnapshot.Empty);

        cameras.ShouldBeEmpty();
        HomeAssistantMapper.CamerasHealth(cameras).ShouldBe((IntegrationStatus.Degraded, "No Ring cameras in Home Assistant: add the Ring integration there"));
    }

    [Fact]
    public void A_camera_list_read_again_is_equal()
    {
        var first = new CamerasState([.. HomeAssistantMapper.Cameras(Home()).Select(c => c.State)]);
        var again = new CamerasState([.. HomeAssistantMapper.Cameras(Home()).Select(c => c.State)]);

        again.ShouldBe(first);
        again.ShouldNotBe(new CamerasState([.. first.Cameras.Take(1)]));
    }

    // --- Front door ---

    [Fact]
    public void The_door_is_the_doorbell_with_its_latest_event_and_a_snapshot_that_changes_with_the_recording()
    {
        var report = HomeAssistantMapper.Door(Home(), null);

        // The back yard camera's later motion is not the front door's.
        report.State.ShouldBe(new DoorState(DoorEventKind.Motion, FrontDoorMotion, "/api/door/snapshot?v=7412345678901234567"));
        report.CameraEntityId.ShouldBe("camera.front_door_live_view");
        report.Presence.ShouldBe(DoorbellPresence.Available);
        HomeAssistantMapper.DoorHealth(report, null).ShouldBe((IntegrationStatus.Ok, null));
    }

    [Fact]
    public void A_press_after_the_motion_is_the_last_event()
    {
        var change = HomeAssistantMapper.ParseStateChanged(Fixture("state-changed.json").GetProperty("event"))!.Value;
        var home = Home().WithState(change.EntityId, change.NewState);

        HomeAssistantMapper.Door(home, null).State.ShouldBe(
            new DoorState(DoorEventKind.Ring, new DateTimeOffset(2026, 12, 3, 15, 1, 2, TimeSpan.Zero), "/api/door/snapshot?v=7412345678901234567"));
    }

    [Fact]
    public void Events_that_never_fired_are_no_event()
    {
        var home = With(With(Home(), "event.front_door_ding", "unknown"), "event.front_door_motion", "unknown");

        var report = HomeAssistantMapper.Door(home, null);

        report.State.LastEventKind.ShouldBeNull();
        report.State.LastEventAt.ShouldBeNull();
        report.Presence.ShouldBe(DoorbellPresence.Available);
    }

    /// <summary>The front door with Ring's last-activity sensor reading <paramref name="at"/> as a <paramref name="category"/>.</summary>
    private static HaSnapshot WithLastActivity(HaSnapshot home, string at, string category)
    {
        const string id = "sensor.front_door_last_activity";
        var entity = new HaEntity(id, HomeAssistantMapper.RingPlatform, "dev-front-door", null, "last_activity", "100000001-last_activity", null, false);
        var state = new HaState(id, at, ImmutableDictionary<string, string?>.Empty.Add("category", category).Add("device_class", "timestamp"), FrontDoorMotion, FrontDoorMotion);
        return (home with { Entities = home.Entities.SetItem(id, entity) }).WithState(id, state);
    }

    [Fact]
    public void Before_any_event_since_home_assistant_started_rings_history_gives_the_last_one()
    {
        // Event entities only know what happened since Home Assistant started; the activity sensor knows Ring's history.
        var home = With(With(Home(), "event.front_door_ding", "unknown"), "event.front_door_motion", "unknown");

        HomeAssistantMapper.Door(WithLastActivity(home, "2026-12-02T22:47:08+00:00", "ding"), null).State.ShouldBe(
            new DoorState(DoorEventKind.Ring, new DateTimeOffset(2026, 12, 2, 22, 47, 8, TimeSpan.Zero), "/api/door/snapshot?v=7412345678901234567"));
        // Someone opening the live view is not an event.
        HomeAssistantMapper.Door(WithLastActivity(home, "2026-12-02T22:47:08+00:00", "on_demand"), null).State.LastEventKind.ShouldBeNull();
    }

    [Fact]
    public void The_later_of_the_events_and_rings_history_is_the_last_event()
    {
        var older = HomeAssistantMapper.Door(WithLastActivity(Home(), "2026-12-01T08:00:00+00:00", "ding"), null).State;
        older.LastEventKind.ShouldBe(DoorEventKind.Motion);
        older.LastEventAt.ShouldBe(FrontDoorMotion);

        var newer = HomeAssistantMapper.Door(WithLastActivity(Home(), "2026-12-03T16:00:00+00:00", "ding"), null).State;
        newer.LastEventKind.ShouldBe(DoorEventKind.Ring);
        newer.LastEventAt.ShouldBe(new DateTimeOffset(2026, 12, 3, 16, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void A_named_device_is_used_instead_and_a_camera_without_a_recording_has_no_snapshot()
    {
        var report = HomeAssistantMapper.Door(Home(), " back YARD ");

        report.State.ShouldBe(new DoorState(DoorEventKind.Motion, new DateTimeOffset(2026, 12, 3, 14, 30, 0, TimeSpan.Zero), null));
        report.CameraEntityId.ShouldBeNull();
    }

    [Fact]
    public void Without_the_attribute_the_snapshot_changes_with_the_last_event()
    {
        var home = Home();
        var camera = home.StateOf("camera.front_door_live_view")!;
        home = home.WithState(camera.EntityId, camera with { Attributes = camera.Attributes.Remove("last_video_id") });

        HomeAssistantMapper.Door(home, null).State.SnapshotUrl.ShouldBe($"/api/door/snapshot?v={FrontDoorMotion.ToUnixTimeSeconds()}");
    }

    [Fact]
    public void An_unavailable_doorbell_shows_no_event_or_snapshot()
    {
        // Home Assistant marks every entity of a device it lost as unavailable, the event entities included.
        var home = Home();
        foreach (var entity in home.Entities.Values.Where(e => e.DeviceId == "dev-front-door" && !e.Hidden))
        {
            home = With(home, entity.EntityId, "unavailable");
        }

        var report = HomeAssistantMapper.Door(home, null);

        report.State.ShouldBe(new DoorState(null, null, null));
        report.Presence.ShouldBe(DoorbellPresence.Unavailable);
        HomeAssistantMapper.DoorHealth(report, null).ShouldBe((IntegrationStatus.Degraded, "The Ring doorbell is unavailable in Home Assistant"));
    }

    [Fact]
    public void Without_ring_there_is_no_door()
    {
        var report = HomeAssistantMapper.Door(HaSnapshot.Empty, null);

        report.State.ShouldBe(new DoorState(null, null, null));
        report.Presence.ShouldBe(DoorbellPresence.NotFound);
        HomeAssistantMapper.DoorHealth(report, null).ShouldBe((IntegrationStatus.Degraded, "No Ring doorbell in Home Assistant: add the Ring integration there"));
        HomeAssistantMapper.DoorHealth(HomeAssistantMapper.Door(Home(), "Garage"), "Garage")
            .ShouldBe((IntegrationStatus.Degraded, "No Ring device named \"Garage\" in Home Assistant"));
    }

    [Fact]
    public void Entities_without_translation_keys_are_known_by_their_unique_ids()
    {
        var home = Home();
        foreach (var entity in home.Entities.Values.Where(e => e.Platform == HomeAssistantMapper.RingPlatform).ToList())
        {
            home = home with { Entities = home.Entities.SetItem(entity.EntityId, entity with { TranslationKey = null }) };
        }

        HomeAssistantMapper.Door(home, null).CameraEntityId.ShouldBe("camera.front_door_live_view");
    }

    [Theory]
    [InlineData(HomeAssistantStatus.Connecting, "Connecting to Home Assistant")]
    [InlineData(HomeAssistantStatus.Unreachable, "Home Assistant unreachable")]
    [InlineData(HomeAssistantStatus.Unauthorized, "Home Assistant refused the token: make a new one (deploy/.env.example)")]
    public void Connection_problems_show_as_offline(HomeAssistantStatus status, string detail)
    {
        HomeAssistantMapper.ConnectionHealth(status).ShouldBe((IntegrationStatus.Offline, detail));
    }
}
