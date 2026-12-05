using System.Text.Json;
using Hearth.Domain;
using Hearth.Infrastructure.HomeAssistant;

namespace Hearth.Infrastructure.Tests;

// Home Assistant's camera WebRTC messages, as homeassistant/components/camera/webrtc.py sends and takes them.
public sealed class HomeAssistantLiveMapperTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void The_client_config_gives_each_server_with_one_address_or_several()
    {
        var config = HomeAssistantLiveMapper.ParseClientConfig(Json("""
            {"configuration": {"iceServers": [
                {"urls": "stun:stun.example.test:3478"},
                {"urls": ["turn:turn.example.test:3478", "turns:turn.example.test:5349"], "username": "u", "credential": "c"},
                {"urls": []},
                "not a server"
            ]}, "dataChannel": "dc"}
            """));

        config.IceServers.Count.ShouldBe(2);
        config.IceServers[0].Urls.ShouldBe(["stun:stun.example.test:3478"]);
        config.IceServers[0].Username.ShouldBeNull();
        config.IceServers[1].Urls.ShouldBe(["turn:turn.example.test:3478", "turns:turn.example.test:5349"]);
        config.IceServers[1].Username.ShouldBe("u");
        config.IceServers[1].Credential.ShouldBe("c");
        config.DataChannel.ShouldBe("dc");
    }

    [Fact]
    public void A_client_config_without_servers_is_an_empty_one()
    {
        var config = HomeAssistantLiveMapper.ParseClientConfig(Json("""{"configuration": {}}"""));

        config.IceServers.ShouldBeEmpty();
        config.DataChannel.ShouldBeNull();
        HomeAssistantLiveMapper.ParseClientConfig(Json("null")).IceServers.ShouldBeEmpty();
    }

    [Fact]
    public void Each_event_of_the_offer_becomes_a_signal()
    {
        HomeAssistantLiveMapper.ParseSignal(Json("""{"type": "session", "session_id": "01JSESSION"}"""))
            .ShouldBe(new LiveSignal(LiveSignalKind.Session, SessionId: "01JSESSION"));
        HomeAssistantLiveMapper.ParseSignal(Json("""{"type": "answer", "answer": "v=0\r\n"}"""))
            .ShouldBe(new LiveSignal(LiveSignalKind.Answer, Answer: "v=0\r\n"));
        HomeAssistantLiveMapper.ParseSignal(Json("""{"type": "candidate", "candidate": {"candidate": "candidate:1 1 udp 1 192.0.2.1 5000 typ host", "sdpMLineIndex": 0}}"""))
            .ShouldBe(new LiveSignal(LiveSignalKind.Candidate, Candidate: new IceCandidate("candidate:1 1 udp 1 192.0.2.1 5000 typ host", null, 0, null)));
        HomeAssistantLiveMapper.ParseSignal(Json("""{"type": "error", "code": "webrtc_offer_failed", "message": "Camera is offline"}"""))
            .ShouldBe(new LiveSignal(LiveSignalKind.Error, Error: "Camera is offline"));
        HomeAssistantLiveMapper.ParseSignal(Json("""{"type": "error", "code": "webrtc_offer_failed"}"""))!.Error.ShouldBe("webrtc_offer_failed");
    }

    [Fact]
    public void Events_hearth_does_not_know_are_skipped()
    {
        HomeAssistantLiveMapper.ParseSignal(Json("""{"type": "keepalive"}""")).ShouldBeNull();
        HomeAssistantLiveMapper.ParseSignal(Json("""{"type": "answer"}""")).ShouldBeNull();
        HomeAssistantLiveMapper.ParseSignal(Json("""{"type": "candidate", "candidate": {}}""")).ShouldBeNull();
    }

    [Fact]
    public void The_panels_requests_name_the_camera_and_carry_the_candidate_as_the_browser_gave_it()
    {
        HomeAssistantLiveMapper.OfferRequest("camera.front_door_live_view", "v=0").ToJsonString()
            .ShouldBe("""{"type":"camera/webrtc/offer","entity_id":"camera.front_door_live_view","offer":"v=0"}""");
        HomeAssistantLiveMapper.CandidateRequest("camera.front_door_live_view", "01JSESSION", new IceCandidate("candidate:1", "0", 0, "abcd")).ToJsonString()
            .ShouldBe("""{"type":"camera/webrtc/candidate","entity_id":"camera.front_door_live_view","session_id":"01JSESSION","candidate":{"candidate":"candidate:1","sdpMid":"0","sdpMLineIndex":0,"usernameFragment":"abcd"}}""");
        HomeAssistantLiveMapper.CandidateRequest("camera.x", "s", new IceCandidate("candidate:1", null, null, null)).ToJsonString()
            .ShouldBe("""{"type":"camera/webrtc/candidate","entity_id":"camera.x","session_id":"s","candidate":{"candidate":"candidate:1"}}""");
    }
}
