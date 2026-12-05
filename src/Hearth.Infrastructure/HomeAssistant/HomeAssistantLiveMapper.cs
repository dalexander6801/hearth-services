using System.Text.Json;
using System.Text.Json.Nodes;
using Hearth.Domain;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>
/// Home Assistant's camera WebRTC messages (<c>camera/webrtc/get_client_config</c>, <c>camera/webrtc/offer</c>
/// and its events, <c>camera/webrtc/candidate</c>), to and from Hearth's records. Pure: no I/O.
/// </summary>
internal static class HomeAssistantLiveMapper
{
    public static JsonObject ClientConfigRequest(string entityId) =>
        new() { ["type"] = "camera/webrtc/get_client_config", ["entity_id"] = entityId };

    /// <summary>A subscription: Home Assistant answers at once, then sends the session, the answer and candidates as its events.</summary>
    public static JsonObject OfferRequest(string entityId, string offer) =>
        new() { ["type"] = "camera/webrtc/offer", ["entity_id"] = entityId, ["offer"] = offer };

    public static JsonObject CandidateRequest(string entityId, string sessionId, IceCandidate candidate)
    {
        var init = new JsonObject { ["candidate"] = candidate.Candidate };
        if (candidate.SdpMid is not null)
        {
            init["sdpMid"] = candidate.SdpMid;
        }

        if (candidate.SdpMLineIndex is not null)
        {
            init["sdpMLineIndex"] = candidate.SdpMLineIndex;
        }

        if (candidate.UsernameFragment is not null)
        {
            init["usernameFragment"] = candidate.UsernameFragment;
        }

        return new JsonObject
        {
            ["type"] = "camera/webrtc/candidate",
            ["entity_id"] = entityId,
            ["session_id"] = sessionId,
            ["candidate"] = init,
        };
    }

    /// <summary><c>{ configuration: { iceServers: [{ urls, username?, credential? }] }, dataChannel? }</c>; a server's <c>urls</c> is one address or a list.</summary>
    public static LiveConfig ParseClientConfig(JsonElement result)
    {
        var servers = new List<IceServer>();
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("configuration", out var configuration)
            && configuration.ValueKind == JsonValueKind.Object
            && configuration.TryGetProperty("iceServers", out var iceServers)
            && iceServers.ValueKind == JsonValueKind.Array)
        {
            foreach (var server in iceServers.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object))
            {
                var urls = server.TryGetProperty("urls", out var u)
                    ? u.ValueKind switch
                    {
                        JsonValueKind.String => [u.GetString()!],
                        JsonValueKind.Array => [.. u.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)],
                        _ => new List<string>(),
                    }
                    : [];
                if (urls.Count > 0)
                {
                    servers.Add(new IceServer(urls, Text(server, "username"), Text(server, "credential")));
                }
            }
        }

        return new LiveConfig(servers, Text(result, "dataChannel"));
    }

    /// <summary>One event of the offer's subscription; null for one Hearth does not know.</summary>
    public static LiveSignal? ParseSignal(JsonElement @event) => Text(@event, "type") switch
    {
        "session" when Text(@event, "session_id") is { } session => new LiveSignal(LiveSignalKind.Session, SessionId: session),
        "answer" when Text(@event, "answer") is { } answer => new LiveSignal(LiveSignalKind.Answer, Answer: answer),
        "candidate" when ParseCandidate(@event) is { } candidate => new LiveSignal(LiveSignalKind.Candidate, Candidate: candidate),
        "error" => new LiveSignal(LiveSignalKind.Error, Error: Text(@event, "message") ?? Text(@event, "code") ?? "The camera could not start live view."),
        _ => null,
    };

    private static IceCandidate? ParseCandidate(JsonElement @event)
    {
        if (!@event.TryGetProperty("candidate", out var candidate) || Text(candidate, "candidate") is not { } line)
        {
            return null;
        }

        int? index = candidate.TryGetProperty("sdpMLineIndex", out var i) && i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var n) ? n : null;
        return new IceCandidate(line, Text(candidate, "sdpMid"), index, Text(candidate, "usernameFragment"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
