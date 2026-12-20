using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

// The Home Assistant connection, plugs and doorbell against a scripted Home Assistant: a fake WebSocket that
// answers like the real one with the fixtures in Fixtures/HomeAssistant, and a fake REST API. No network.
public sealed class HomeAssistantAdapterTests : IAsyncDisposable
{
    private const string Token = "test-token";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly StateStore _store = new();
    private readonly FakeHomeAssistant _homeAssistant = new();
    private readonly FakeRest _rest = new();
    private readonly HomeAssistantOptions _options = new() { Token = Token };
    private readonly HomeAssistantConnection _connection;
    private readonly HomeAssistantPlugs _plugs;
    private readonly HomeAssistantDoorbell _doorbell;
    private readonly HomeAssistantCar _car;
    private readonly HomeAssistantCameras _cameras;

    public HomeAssistantAdapterTests()
    {
        var options = Options.Create(_options);
        var integrations = new IntegrationRegistry(_store);
        _connection = new HomeAssistantConnection(_rest, options, TimeProvider.System, NullLogger<HomeAssistantConnection>.Instance)
        {
            OpenSocket = _homeAssistant.OpenAsync,
            FirstReconnectDelay = TimeSpan.FromMilliseconds(20),
            RegistryReloadDelay = TimeSpan.Zero,
        };
        _plugs = new HomeAssistantPlugs(_connection, _store, integrations, options);
        _doorbell = new HomeAssistantDoorbell(_connection, _store, integrations, options, TimeProvider.System, NullLogger<HomeAssistantDoorbell>.Instance);
        _car = new HomeAssistantCar(_connection, _store, integrations, options);
        _cameras = new HomeAssistantCameras(_connection, _store, integrations, TimeProvider.System, NullLogger<HomeAssistantCameras>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _plugs.StopAsync(CancellationToken.None);
        await _doorbell.StopAsync(CancellationToken.None);
        await _car.StopAsync(CancellationToken.None);
        await _cameras.StopAsync(CancellationToken.None);
        await _connection.StopAsync(CancellationToken.None);
        _connection.Dispose();
        _doorbell.Dispose();
        _car.Dispose();
        _cameras.Dispose();
    }

    private async Task StartAsync()
    {
        await _plugs.StartAsync(Ct);
        await _doorbell.StartAsync(Ct);
        await _car.StartAsync(Ct);
        await _cameras.StartAsync(Ct);
        await _connection.StartAsync(Ct);
    }

    private Integration Health(IntegrationInfo integration) =>
        _store.Current.System.Integrations.Single(i => i.Id == integration.Id);

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition did not come true in time.");
            }

            await Task.Delay(10, Ct);
        }
    }

    private Task ConnectedAsync() => EventuallyAsync(() => _connection.Current.Status == HomeAssistantStatus.Connected && _store.Current.Plugs.Plugs.Count > 0);

    // --- Connecting ---

    [Fact]
    public async Task Before_connecting_both_say_so_and_show_nothing_made_up()
    {
        _homeAssistant.Silent = true;

        await StartAsync();

        Health(Integrations.Plugs).ShouldBe(new Integration("plugs", "Smart plugs", IntegrationStatus.Offline, "Connecting to Home Assistant"));
        Health(Integrations.Ring).Detail.ShouldBe("Connecting to Home Assistant");
        _store.Current.Plugs.Plugs.ShouldBeEmpty();
        _store.Current.Door.ShouldBe(new DoorState(null, null, null));
    }

    [Fact]
    public async Task Signs_in_with_the_token_then_loads_plugs_and_door()
    {
        await StartAsync();
        await ConnectedAsync();

        _homeAssistant.Sent[0]["type"]!.GetValue<string>().ShouldBe("auth");
        _homeAssistant.Sent[0]["access_token"]!.GetValue<string>().ShouldBe(Token);
        _homeAssistant.Sent.Select(m => m["type"]!.GetValue<string>()).ShouldContain("subscribe_events");

        _store.Current.Plugs.Plugs.Select(p => p.Name).ShouldBe(["Lamp plug", "Plug 1", "Power strip Socket 1", "Power strip Socket 2"]);
        _store.Current.Door.LastEventKind.ShouldBe(DoorEventKind.Motion);
        _store.Current.Door.SnapshotUrl.ShouldBe("/api/door/snapshot?v=7412345678901234567");
        Health(Integrations.Plugs).ShouldBe(new Integration("plugs", "Smart plugs", IntegrationStatus.Degraded, "Not responding: Lamp plug"));
        Health(Integrations.Ring).ShouldBe(new Integration("ring", "Ring", IntegrationStatus.Ok, null));
    }

    [Fact]
    public async Task Changes_arrive_as_they_happen()
    {
        await StartAsync();
        await ConnectedAsync();

        _homeAssistant.Current!.Push(HomeAssistantMapperTests.Fixture("state-changed.json"));
        _homeAssistant.Current.Push(StateChanged("switch.plug_1_socket_1", "off"));

        await EventuallyAsync(() => _store.Current.Door.LastEventKind == DoorEventKind.Ring);
        await EventuallyAsync(() => !_store.Current.Plugs.Plugs.Single(p => p.Id == "switch.plug_1_socket_1").On);
    }

    [Fact]
    public async Task A_refused_token_shows_on_both_and_is_not_retried_at_once()
    {
        _homeAssistant.RefuseToken = true;

        await StartAsync();
        await EventuallyAsync(() => _connection.Current.Status == HomeAssistantStatus.Unauthorized);

        Health(Integrations.Plugs).Detail.ShouldBe("Home Assistant refused the token: make a new one (deploy/.env.example)");
        Health(Integrations.Ring).Status.ShouldBe(IntegrationStatus.Offline);
        await Task.Delay(200, Ct);
        _homeAssistant.Connections.ShouldBe(1);
    }

    [Fact]
    public async Task A_token_of_a_user_who_is_not_an_administrator_counts_as_refused()
    {
        _homeAssistant.RegistryForAdminsOnly = true;

        await StartAsync();

        await EventuallyAsync(() => _connection.Current.Status == HomeAssistantStatus.Unauthorized);
    }

    [Fact]
    public async Task An_unreachable_home_assistant_is_tried_again()
    {
        _homeAssistant.Unreachable = true;

        await StartAsync();
        await EventuallyAsync(() => _homeAssistant.Connections >= 2);

        Health(Integrations.Plugs).ShouldBe(new Integration("plugs", "Smart plugs", IntegrationStatus.Offline, "Home Assistant unreachable"));
        Health(Integrations.Ring).Detail.ShouldBe("Home Assistant unreachable");

        _homeAssistant.Unreachable = false;
        await ConnectedAsync();
    }

    [Fact]
    public async Task A_restart_of_home_assistant_reconnects_and_keeps_the_plugs_meanwhile()
    {
        await StartAsync();
        await ConnectedAsync();

        _homeAssistant.Unreachable = true;
        _homeAssistant.Current!.Close();
        await EventuallyAsync(() => _connection.Current.Status == HomeAssistantStatus.Unreachable);
        _store.Current.Plugs.Plugs.Count.ShouldBe(4);
        Health(Integrations.Plugs).Status.ShouldBe(IntegrationStatus.Offline);

        _homeAssistant.Unreachable = false;
        await EventuallyAsync(() => _connection.Current.Status == HomeAssistantStatus.Connected);
        Health(Integrations.Plugs).Status.ShouldBe(IntegrationStatus.Degraded);
    }

    [Fact]
    public async Task A_new_plug_shows_up_when_the_registry_changes()
    {
        await StartAsync();
        await ConnectedAsync();

        _homeAssistant.ExtraPlug = true;
        _homeAssistant.Current!.Push(Json("""{"id": 2, "type": "event", "event": {"event_type": "entity_registry_updated", "data": {"action": "create", "entity_id": "switch.plug_4_socket_1"}}}"""));

        await EventuallyAsync(() => _store.Current.Plugs.Plugs.Any(p => p.Id == "switch.plug_4_socket_1"));
        _store.Current.Plugs.Plugs.Single(p => p.Id == "switch.plug_4_socket_1").Name.ShouldBe("Plug 4");
    }

    [Fact]
    public async Task An_unexpected_answer_is_survived()
    {
        _homeAssistant.Garbled = true;

        await StartAsync();
        await EventuallyAsync(() => _homeAssistant.Connections >= 2);

        _homeAssistant.Garbled = false;
        await ConnectedAsync();
    }

    // --- Plug commands ---

    [Fact]
    public async Task A_plug_is_switched_with_a_home_assistant_action()
    {
        await StartAsync();
        await ConnectedAsync();

        (await _plugs.SetAsync("switch.plug_1_socket_1", false, Ct)).ShouldBeTrue();

        var request = _rest.Requests.Single();
        request.Method.ShouldBe(HttpMethod.Post);
        request.Uri.ShouldBe(new Uri("http://ha.test:8123/api/services/switch/turn_off"));
        JsonNode.Parse(request.Body!)!["entity_id"]!.AsArray().Select(n => n!.GetValue<string>()).ShouldBe(["switch.plug_1_socket_1"]);
    }

    [Fact]
    public async Task An_unknown_plug_is_not_found_and_home_assistant_is_not_asked()
    {
        await StartAsync();
        await ConnectedAsync();

        (await _plugs.SetAsync("switch.front_door_motion_detection", true, Ct)).ShouldBeFalse();

        _rest.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task All_plugs_are_switched_in_one_call()
    {
        await StartAsync();
        await ConnectedAsync();

        await _plugs.SetAllAsync(true, Ct);

        var request = _rest.Requests.Single();
        request.Uri.AbsolutePath.ShouldBe("/api/services/switch/turn_on");
        JsonNode.Parse(request.Body!)!["entity_id"]!.AsArray().Count.ShouldBe(4);
    }

    [Fact]
    public async Task A_refused_command_fails()
    {
        await StartAsync();
        await ConnectedAsync();
        _rest.Status = HttpStatusCode.InternalServerError;

        await Should.ThrowAsync<HomeAssistantException>(() => _plugs.SetAsync("switch.plug_1_socket_1", true, Ct));
    }

    // --- Door camera ---

    [Fact]
    public async Task The_snapshot_comes_from_the_camera_proxy_and_is_reused_for_a_while()
    {
        await StartAsync();
        await ConnectedAsync();

        var first = await _doorbell.SnapshotAsync(Ct);
        var second = await _doorbell.SnapshotAsync(Ct);

        first.ShouldNotBeNull();
        first.ContentType.ShouldBe("image/jpeg");
        first.Content.ShouldBe(FakeRest.Jpeg);
        second.ShouldBeSameAs(first);
        _rest.Requests.Single().Uri.ShouldBe(new Uri("http://ha.test:8123/api/camera_proxy/camera.front_door_live_view"));
    }

    [Fact]
    public async Task Anything_but_an_image_is_not_served()
    {
        await StartAsync();
        await ConnectedAsync();
        _rest.CameraType = "text/html";

        (await _doorbell.SnapshotAsync(Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task A_failed_fetch_serves_the_last_still()
    {
        await StartAsync();
        await ConnectedAsync();
        _doorbell.StillMaxAge = TimeSpan.Zero;
        var first = await _doorbell.SnapshotAsync(Ct);

        _rest.Status = HttpStatusCode.InternalServerError;

        (await _doorbell.SnapshotAsync(Ct)).ShouldBeSameAs(first);
    }

    [Fact]
    public async Task Without_a_camera_there_is_no_snapshot()
    {
        _options.Doorbell = "Back yard";

        await StartAsync();
        await ConnectedAsync();

        (await _doorbell.SnapshotAsync(Ct)).ShouldBeNull();
        _rest.Requests.ShouldBeEmpty();
    }

    // --- Cameras ---

    private const string FrontDoor = "dev-front-door";

    [Fact]
    public async Task Every_camera_is_published_and_its_still_comes_from_its_own_proxy()
    {
        await StartAsync();
        await ConnectedAsync();
        // The cameras publish after the plugs that ConnectedAsync waits for, and report their health last.
        await EventuallyAsync(() => Health(Integrations.Cameras).Status == IntegrationStatus.Ok);

        _store.Current.Cameras.Cameras.Select(c => c.Name).ShouldBe(["Front door", "Back yard"]);
        Health(Integrations.Cameras).Status.ShouldBe(IntegrationStatus.Ok);
        (await _cameras.SnapshotAsync(FrontDoor, Ct)).ShouldNotBeNull().Content.ShouldBe(FakeRest.Jpeg);
        (await _cameras.SnapshotAsync(FrontDoor, Ct)).ShouldNotBeNull();
        (await _cameras.SnapshotAsync("dev-back-yard", Ct)).ShouldBeNull();
        (await _cameras.SnapshotAsync("camera.front_door_live_view", Ct)).ShouldBeNull();
        _rest.Requests.Single().Uri.ShouldBe(new Uri("http://ha.test:8123/api/camera_proxy/camera.front_door_live_view"));
    }

    private List<JsonObject> SentOfType(string type) => [.. _homeAssistant.Sent.Where(m => m["type"]!.GetValue<string>() == type)];

    [Fact]
    public async Task Live_view_passes_the_offer_and_candidates_both_ways_and_ends_in_home_assistant()
    {
        await StartAsync();
        await ConnectedAsync();

        var config = await _cameras.LiveConfigAsync(FrontDoor, Ct);
        config.ShouldNotBeNull().IceServers.Single().Urls.ShouldBe(["stun:stun.example.test:3478"]);

        var signals = new List<LiveSignal>();
        await foreach (var signal in _cameras.LiveAsync(FrontDoor, "v=0 offer", Ct))
        {
            signals.Add(signal);
            if (signal.Kind == LiveSignalKind.Session)
            {
                (await _cameras.LiveCandidateAsync(FrontDoor, signal.SessionId!, new IceCandidate("candidate:panel", "0", 0, null), Ct)).ShouldBeTrue();
            }

            if (signal.Kind == LiveSignalKind.Candidate)
            {
                break;
            }
        }

        signals.ShouldBe(
        [
            new LiveSignal(LiveSignalKind.Session, SessionId: "01JSESSION"),
            new LiveSignal(LiveSignalKind.Answer, Answer: "v=0 answer"),
            new LiveSignal(LiveSignalKind.Candidate, Candidate: new IceCandidate("candidate:camera", null, 0, null)),
        ]);
        var offer = SentOfType("camera/webrtc/offer").Single();
        offer["entity_id"]!.GetValue<string>().ShouldBe("camera.front_door_live_view");
        offer["offer"]!.GetValue<string>().ShouldBe("v=0 offer");
        SentOfType("camera/webrtc/candidate").Single()["candidate"]!["candidate"]!.GetValue<string>().ShouldBe("candidate:panel");
        // Stopping watching ends the session in Home Assistant, which closes Ring's stream.
        await EventuallyAsync(() => SentOfType("unsubscribe_events").Count == 1);
        SentOfType("unsubscribe_events").Single()["subscription"]!.GetValue<int>().ShouldBe(offer["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_camera_that_cannot_start_live_view_says_why_and_that_ends_it()
    {
        await StartAsync();
        await ConnectedAsync();
        _homeAssistant.RefuseLive = "Camera is offline";

        var signals = await ToListAsync(_cameras.LiveAsync(FrontDoor, "v=0 offer", Ct));

        signals.Select(s => s.Kind).ShouldBe([LiveSignalKind.Session, LiveSignalKind.Error]);
        signals[^1].Error.ShouldBe("Camera is offline");
    }

    [Fact]
    public async Task Losing_home_assistant_ends_live_view_with_an_error()
    {
        await StartAsync();
        await ConnectedAsync();
        _homeAssistant.SilentLive = true;

        await using var live = _cameras.LiveAsync(FrontDoor, "v=0 offer", Ct).GetAsyncEnumerator(Ct);
        var next = live.MoveNextAsync();
        await EventuallyAsync(() => SentOfType("camera/webrtc/offer").Count == 1);
        _homeAssistant.Current!.Close();

        (await next).ShouldBeTrue();
        live.Current.ShouldBe(new LiveSignal(LiveSignalKind.Error, Error: "The connection to Home Assistant closed."));
        (await live.MoveNextAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task Live_view_of_an_unknown_camera_or_too_many_at_once_is_refused_without_asking_home_assistant()
    {
        await StartAsync();
        await ConnectedAsync();
        _homeAssistant.SilentLive = true;

        (await ToListAsync(_cameras.LiveAsync("camera.front_door_live_view", "v=0", Ct))).Single().Kind.ShouldBe(LiveSignalKind.Error);
        (await _cameras.LiveConfigAsync("nope", Ct)).ShouldBeNull();
        (await _cameras.LiveCandidateAsync("nope", "s", new IceCandidate("candidate:1", null, 0, null), Ct)).ShouldBeFalse();

        var open = new List<(IAsyncEnumerator<LiveSignal> Live, Task<bool> Next)>();
        for (var i = 0; i < HomeAssistantCameras.MaxLiveViews; i++)
        {
            var live = _cameras.LiveAsync(FrontDoor, "v=0", Ct).GetAsyncEnumerator(Ct);
            open.Add((live, live.MoveNextAsync().AsTask()));
        }

        await EventuallyAsync(() => SentOfType("camera/webrtc/offer").Count == HomeAssistantCameras.MaxLiveViews);
        (await ToListAsync(_cameras.LiveAsync(FrontDoor, "v=0", Ct))).Single().Error.ShouldBe("Too many live views are open. Close one and try again.");
        SentOfType("camera/webrtc/offer").Count.ShouldBe(HomeAssistantCameras.MaxLiveViews);
        _homeAssistant.Current!.Close();
        foreach (var (live, next) in open)
        {
            (await next).ShouldBeTrue();
            live.Current.Kind.ShouldBe(LiveSignalKind.Error);
            await live.DisposeAsync();
        }
    }

    private static async Task<List<LiveSignal>> ToListAsync(IAsyncEnumerable<LiveSignal> signals)
    {
        var list = new List<LiveSignal>();
        await foreach (var signal in signals)
        {
            list.Add(signal);
        }

        return list;
    }

    // --- The car ---

    private List<JsonObject> ActionsSent() => [.. _homeAssistant.Sent.Where(m => m["type"]!.GetValue<string>() == "call_service")];

    [Fact]
    public async Task The_car_loads_and_its_commands_go_over_the_websocket_with_their_data()
    {
        await StartAsync();
        await ConnectedAsync();
        await EventuallyAsync(() => _store.Current.Car.Present);

        _store.Current.Car.Name.ShouldBe("Model 3");
        Health(Integrations.Car).ShouldBe(new Integration("car", "Tesla", IntegrationStatus.Ok, null));

        (await _car.SetAsync(new CarCommand(Locked: false, TargetF: 68), Ct)).ShouldBeTrue();
        (await _car.SetHeaterAsync("seat-front-right", new CarHeaterCommand(HeatLevel.Low), Ct)).ShouldBeTrue();
        (await _car.RunAsync(CarAction.Honk, Ct)).ShouldBeTrue();
        (await _car.RunAsync(CarAction.Boombox, Ct)).ShouldBeFalse();
        (await _car.SetHeaterAsync("seat-rear-left", new CarHeaterCommand(HeatLevel.Low), Ct)).ShouldBeFalse();

        // Ids depend on how many requests the load took.
        ActionsSent().Select(m => { m.Remove("id"); return m.ToJsonString(); }).ShouldBe(
        [
            """{"type":"call_service","domain":"lock","service":"unlock","target":{"entity_id":"lock.model_3_lock"}}""",
            """{"type":"call_service","domain":"climate","service":"set_temperature","target":{"entity_id":"climate.model_3_climate"},"service_data":{"temperature":68}}""",
            """{"type":"call_service","domain":"select","service":"select_option","target":{"entity_id":"select.model_3_seat_heater_front_right"},"service_data":{"option":"low"}}""",
            """{"type":"call_service","domain":"button","service":"press","target":{"entity_id":"button.model_3_honk_horn"}}""",
        ]);
    }

    [Fact]
    public async Task A_refused_command_shows_the_cars_reason_until_a_command_works()
    {
        const string Reason = "Command failed: Vehicle did not recognize the key used to authorize command.";
        await StartAsync();
        await ConnectedAsync();
        await EventuallyAsync(() => _store.Current.Car.Present);

        _homeAssistant.RefuseActions = Reason;
        (await _car.SetAsync(new CarCommand(Locked: false, Climate: true), Ct)).ShouldBeTrue();

        _store.Current.Car.Problem.ShouldBe(Reason);
        // The rest of the command is not sent once the car has refused.
        ActionsSent().Count.ShouldBe(1);

        _homeAssistant.RefuseActions = null;
        await _car.RunAsync(CarAction.FlashLights, Ct);
        _store.Current.Car.Problem.ShouldBeNull();
    }

    [Fact]
    public async Task A_car_command_before_connecting_is_no_car()
    {
        _homeAssistant.Silent = true;
        await StartAsync();

        (await _car.SetAsync(new CarCommand(Locked: true), Ct)).ShouldBeFalse();
        Health(Integrations.Car).Detail.ShouldBe("Connecting to Home Assistant");
    }

    // --- Helpers ---

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement StateChanged(string entityId, string state) => Json($$$"""
        {"id": 1, "type": "event", "event": {"event_type": "state_changed", "data": {"entity_id": "{{{entityId}}}",
         "new_state": {"entity_id": "{{{entityId}}}", "state": "{{{state}}}", "attributes": {}, "last_changed": "2026-12-03T16:00:00+00:00", "last_updated": "2026-12-03T16:00:00+00:00"} } } }
        """);

    /// <summary>Answers the way Home Assistant's WebSocket API does, from the fixtures.</summary>
    private sealed class FakeHomeAssistant
    {
        private readonly Lock _gate = new();
        private readonly List<JsonObject> _sent = [];
        private int _connections;

        public volatile bool Unreachable;
        public volatile bool RefuseToken;
        public volatile bool RegistryForAdminsOnly;
        public volatile bool Silent;
        public volatile bool Garbled;
        public volatile bool ExtraPlug;

        /// <summary>When set, every action fails with this message, as a car that refuses does.</summary>
        public volatile string? RefuseActions;

        /// <summary>When set, a live view's offer gets its session, then this error, as a camera that cannot stream does.</summary>
        public volatile string? RefuseLive;

        /// <summary>A live view's offer is taken and nothing follows.</summary>
        public volatile bool SilentLive;

        public FakeSocket? Current { get; private set; }

        public int Connections => Volatile.Read(ref _connections);

        public IReadOnlyList<JsonObject> Sent
        {
            get
            {
                lock (_gate)
                {
                    return [.. _sent];
                }
            }
        }

        public Task<IHomeAssistantSocket> OpenAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _connections);
            if (Unreachable)
            {
                return Task.FromException<IHomeAssistantSocket>(new HttpRequestException("Connection refused"));
            }

            var socket = new FakeSocket(this);
            Current = socket;
            if (!Silent)
            {
                socket.Push(Json(Garbled ? """{"type": "hello"}""" : """{"type": "auth_required", "ha_version": "2026.12.0"}"""));
            }

            return Task.FromResult<IHomeAssistantSocket>(socket);
        }

        public JsonElement? Answer(JsonObject message)
        {
            lock (_gate)
            {
                _sent.Add(message);
            }

            var id = message["id"]?.GetValue<int>() ?? 0;
            return message["type"]!.GetValue<string>() switch
            {
                "auth" when !RefuseToken && message["access_token"]?.GetValue<string>() == Token => Json("""{"type": "auth_ok", "ha_version": "2026.12.0"}"""),
                "auth" => Json("""{"type": "auth_invalid", "message": "Invalid access token or password"}"""),
                "subscribe_events" => Result(id, "null"),
                "config/entity_registry/list" when RegistryForAdminsOnly =>
                    Json($$$"""{"id": {{{id}}}, "type": "result", "success": false, "error": {"code": "unauthorized", "message": "Unauthorized"}}"""),
                "config/entity_registry/list" => Result(id, Registry()),
                "config/device_registry/list" => Result(id, Devices()),
                "get_states" => Result(id, States()),
                "call_service" when RefuseActions is { } reason =>
                    Json($$$"""{"id": {{{id}}}, "type": "result", "success": false, "error": {"code": "home_assistant_error", "message": {{{JsonValue.Create(reason).ToJsonString()}}}}}"""),
                "call_service" => Result(id, """{"context": {"id": "01J0000000000000000000000"}, "response": null}"""),
                "camera/webrtc/get_client_config" => Result(id, """{"configuration": {"iceServers": [{"urls": "stun:stun.example.test:3478"}]}}"""),
                "camera/webrtc/offer" or "camera/webrtc/candidate" or "unsubscribe_events" => Result(id, "null"),
                _ => Json($$$"""{"id": {{{id}}}, "type": "result", "success": false, "error": {"code": "unknown_command", "message": "Unknown command."}}"""),
            };
        }

        private string Registry() => Extra(Merge("entity-registry.json", "tesla-entity-registry.json"),
            """{"device_id": "dev-plug-4", "disabled_by": null, "entity_category": null, "entity_id": "switch.plug_4_socket_1", "hidden_by": null, "name": null, "platform": "tuya", "translation_key": "socket", "unique_id": "tuya.plug4switch_1"}""");

        private string Devices() => Extra(Merge("device-registry.json", "tesla-device-registry.json"), """{"id": "dev-plug-4", "name_by_user": null, "name": "Plug 4"}""");

        private string States() => Extra(Merge("states.json", "tesla-states.json"),
            """{"entity_id": "switch.plug_4_socket_1", "state": "off", "attributes": {"friendly_name": "Plug 4 Socket 1"}, "last_changed": "2026-12-03T12:00:00+00:00", "last_updated": "2026-12-03T12:00:00+00:00"}""");

        private string Extra(JsonElement fixture, string extra) =>
            ExtraPlug ? fixture.GetRawText().TrimEnd().TrimEnd(']') + "," + extra + "]" : fixture.GetRawText();

        /// <summary>The house's fixture and the garage's, as one list.</summary>
        private static JsonElement Merge(string house, string garage) =>
            Json(new JsonArray([.. JsonNode.Parse(HomeAssistantMapperTests.Fixture(house).GetRawText())!.AsArray().Select(n => n?.DeepClone()), .. JsonNode.Parse(HomeAssistantMapperTests.Fixture(garage).GetRawText())!.AsArray().Select(n => n?.DeepClone())]).ToJsonString());

        /// <summary>What a subscription sends after its answer, under its id: for a live view's offer, as Ring does.</summary>
        public IEnumerable<JsonElement> EventsAfter(JsonObject message)
        {
            if (message["type"]!.GetValue<string>() != "camera/webrtc/offer" || SilentLive)
            {
                yield break;
            }

            var id = message["id"]!.GetValue<int>();
            yield return Event(id, """{"type": "session", "session_id": "01JSESSION"}""");
            if (RefuseLive is { } reason)
            {
                yield return Event(id, $$$"""{"type": "error", "code": "webrtc_offer_failed", "message": {{{JsonValue.Create(reason).ToJsonString()}}}}""");
                yield break;
            }

            yield return Event(id, """{"type": "answer", "answer": "v=0 answer"}""");
            yield return Event(id, """{"type": "candidate", "candidate": {"candidate": "candidate:camera", "sdpMLineIndex": 0}}""");
        }

        private static JsonElement Event(int id, string @event) =>
            Json($$$"""{"id": {{{id}}}, "type": "event", "event": {{{@event}}}}""");

        private static JsonElement Result(int id, string result) =>
            Json($$$"""{"id": {{{id}}}, "type": "result", "success": true, "result": {{{result}}}}""");
    }

    private sealed class FakeSocket(FakeHomeAssistant homeAssistant) : IHomeAssistantSocket
    {
        private readonly Channel<JsonElement> _toClient = Channel.CreateUnbounded<JsonElement>();

        public void Push(JsonElement message) => _toClient.Writer.TryWrite(message);

        public void Close() => _toClient.Writer.TryComplete();

        public Task SendAsync(JsonObject message, CancellationToken cancellationToken)
        {
            // Sent as text and read back, as over the wire.
            var copy = JsonNode.Parse(message.ToJsonString())!.AsObject();
            if (homeAssistant.Answer(copy) is { } answer)
            {
                Push(answer);
            }

            foreach (var @event in homeAssistant.EventsAfter(copy))
            {
                Push(@event);
            }

            return Task.CompletedTask;
        }

        public async Task<JsonElement?> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (!await _toClient.Reader.WaitToReadAsync(cancellationToken))
            {
                return null;
            }

            return await _toClient.Reader.ReadAsync(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            Close();
            return ValueTask.CompletedTask;
        }
    }

    private sealed record RestCall(HttpMethod Method, Uri Uri, string? Body);

    /// <summary>Home Assistant's REST API: actions answer 200, the camera proxy a small JPEG.</summary>
    private sealed class FakeRest : HttpMessageHandler, IHttpClientFactory
    {
        public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];

        private readonly Lock _gate = new();
        private readonly List<RestCall> _requests = [];

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string CameraType { get; set; } = "image/jpeg";

        public IReadOnlyList<RestCall> Requests
        {
            get
            {
                lock (_gate)
                {
                    return [.. _requests];
                }
            }
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("http://ha.test:8123/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_gate)
            {
                _requests.Add(new RestCall(request.Method, request.RequestUri!, body));
            }

            if (Status != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(Status) { Content = new StringContent("500: Internal Server Error") };
            }

            if (request.RequestUri!.AbsolutePath.StartsWith("/api/camera_proxy/", StringComparison.Ordinal))
            {
                var image = new ByteArrayContent(Jpeg);
                image.Headers.ContentType = new MediaTypeHeaderValue(CameraType);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = image };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
        }
    }
}
