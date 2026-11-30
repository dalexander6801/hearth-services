using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Hue;

public sealed class HueOptions
{
    public const string Section = "Hue";

    /// <summary>IP address or host name of the bridge on the LAN.</summary>
    public string? BridgeAddress { get; set; }

    /// <summary>The application key the bridge issues after its link button is pressed.</summary>
    public string? AppKey { get; set; }

    /// <summary>
    /// SHA-256 fingerprint of the bridge's certificate (hex, colons optional). The bridge's
    /// certificate is not signed by a public authority, so without this any certificate presented
    /// at <see cref="BridgeAddress"/> is accepted.
    /// </summary>
    public string? CertificateSha256 { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BridgeAddress) && !string.IsNullOrWhiteSpace(AppKey);
}

/// <summary>
/// Philips Hue over the bridge's local API v2: a full load of rooms, lights and scenes, then the
/// server-sent event stream for live changes, so a switch or the Hue app shows up on the panel
/// within a second.
///
/// Written from the API documentation and not yet run against a real bridge.
/// </summary>
public sealed partial class HueLighting(
    StateStore store,
    IntegrationRegistry integrations,
    IHttpClientFactory httpClients,
    ILogger<HueLighting> logger) : BackgroundService, ILightingProvider
{
    public const string HttpClientName = "hue";
    private const string Id = "hue";
    private const string Name = "Philips Hue";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);

    private readonly Lock _gate = new();
    private readonly HueResources _resources = new();

    /// <summary>The handler for the "hue" client: validates the bridge's privately signed certificate.</summary>
    public static SocketsHttpHandler CreateHandler(HueOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pinned = options.CertificateSha256?.Replace(":", "", StringComparison.Ordinal).Trim();
        return new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (errors == SslPolicyErrors.None)
                    {
                        return true;
                    }

                    if (certificate is null)
                    {
                        return false;
                    }

                    // The bridge's certificate chains to Signify's private root and names the bridge id, not its
                    // address, so normal validation always fails. Pin it when a fingerprint is configured.
                    using var presented = new X509Certificate2(certificate);
                    return string.IsNullOrEmpty(pinned)
                        || string.Equals(Convert.ToHexString(SHA256.HashData(presented.RawData)), pinned, StringComparison.OrdinalIgnoreCase);
                },
            },
        };
    }

    public async Task<bool> SetRoomAsync(string roomId, RoomCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        string? groupId;
        bool sceneKnown;
        lock (_gate)
        {
            groupId = _resources.GroupedLightFor(roomId);
            sceneKnown = command.SceneId is { } sceneId && _resources.HasScene(sceneId);
        }

        if (groupId is null)
        {
            return false;
        }

        if (sceneKnown)
        {
            await PutAsync($"scene/{command.SceneId}", new JsonObject { ["recall"] = new JsonObject { ["action"] = "active" } }, cancellationToken);
            return true;
        }

        var body = new JsonObject();
        if (command.Brightness is { } brightness)
        {
            body["dimming"] = new JsonObject { ["brightness"] = Math.Clamp(brightness, 1, 100) };
            body["on"] = new JsonObject { ["on"] = true };
        }
        else if (command.On is { } on)
        {
            body["on"] = new JsonObject { ["on"] = on };
        }

        if (body.Count > 0)
        {
            await PutAsync($"grouped_light/{groupId}", body, cancellationToken);
        }

        return true;
    }

    public async Task SetAllAsync(bool on, CancellationToken cancellationToken)
    {
        List<string> groups;
        lock (_gate)
        {
            groups = [.. _resources.RoomGroupedLights()];
        }

        foreach (var groupId in groups)
        {
            await PutAsync($"grouped_light/{groupId}", new JsonObject { ["on"] = new JsonObject { ["on"] = on } }, cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        integrations.Report(Id, Name, IntegrationStatus.Offline, "Connecting to the bridge");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await LoadAsync(stoppingToken);
                integrations.Report(Id, Name, IntegrationStatus.Ok);
                await ListenAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException
                || (ex is OperationCanceledException && !stoppingToken.IsCancellationRequested))
            {
                LogDisconnected(logger, ex);
                integrations.Report(Id, Name, IntegrationStatus.Offline, "Bridge unreachable");
            }

            try
            {
                await Task.Delay(ReconnectDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        var loaded = new Dictionary<string, JsonArray>();
        foreach (var type in HueResources.Types)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CommandTimeout);
            var response = await client.GetFromJsonAsync<JsonObject>($"clip/v2/resource/{type}", timeout.Token);
            loaded[type] = response?["data"] as JsonArray ?? [];
        }

        lock (_gate)
        {
            foreach (var (type, data) in loaded)
            {
                _resources.Load(type, data);
            }
        }

        Publish();
    }

    /// <summary>Reads the event stream until it ends or a change arrives that needs a full reload.</summary>
    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, "eventstream/clip/v2");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken));
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal) || JsonNode.Parse(line.AsSpan(5).Trim().ToString()) is not JsonArray events)
            {
                continue;
            }

            bool merged;
            lock (_gate)
            {
                merged = _resources.Apply(events);
            }

            if (!merged)
            {
                return;
            }

            Publish();
        }
    }

    private void Publish()
    {
        LightsState lights;
        lock (_gate)
        {
            lights = _resources.ToLightsState();
        }

        store.Update(state => state with { Lights = lights });
    }

    private async Task PutAsync(string resource, JsonObject body, CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        using var response = await client.PutAsJsonAsync($"clip/v2/resource/{resource}", body, timeout.Token);
        response.EnsureSuccessStatusCode();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lost the Hue bridge; will reconnect")]
    private static partial void LogDisconnected(ILogger logger, Exception exception);
}
