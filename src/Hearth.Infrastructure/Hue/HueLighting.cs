using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
    /// SHA-256 fingerprint of the bridge's certificate (hex, colons optional). When set, only that certificate
    /// is accepted. Without it any certificate presented at <see cref="BridgeAddress"/> is, and the integration
    /// shows as degraded until deploy/hue-pair.ps1 records one.
    /// </summary>
    public string? CertificateSha256 { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BridgeAddress) && !string.IsNullOrWhiteSpace(AppKey);

    internal bool IsPinned => PinnedFingerprint is not null;

    /// <summary>The fingerprint as bare hex, or null when none is configured.</summary>
    internal string? PinnedFingerprint =>
        string.IsNullOrWhiteSpace(CertificateSha256)
            ? null
            : CertificateSha256.Replace(":", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
}

/// <summary>
/// Philips Hue over the bridge's local API v2: a full load of rooms, lights and scenes, then the
/// server-sent event stream for live changes, so a switch or the Hue app shows up on the panel
/// within a second.
///
/// Verified against a BSB002 bridge (API 1.78) on 2026-12-01: load, event stream, dimming and scene recall.
/// </summary>
public sealed partial class HueLighting(
    StateStore store,
    IntegrationRegistry integrations,
    IHttpClientFactory httpClients,
    IOptions<HueOptions> options,
    TimeProvider time,
    ILogger<HueLighting> logger) : BackgroundService, ILightingProvider
{
    public const string HttpClientName = "hue";
    private const string UnpinnedDetail = "Bridge certificate not pinned: run deploy/hue-pair.ps1";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly HueResources _resources = new();
    private readonly bool _pinned = options.Value.IsPinned;
    private bool _warnedUnpinned;

    internal TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long the event stream may take to answer with its response headers.</summary>
    internal TimeSpan StreamConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long the event stream may go without a line before it is given up and the bridge reloaded. A bridge
    /// that loses power, or a Wi-Fi drop, leaves the connection half open and the stream silent for good.
    /// </summary>
    internal TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The handler for the "hue" client: pins the bridge's privately signed certificate.</summary>
    public static SocketsHttpHandler CreateHandler(HueOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var pinned = options.PinnedFingerprint;
        return new SocketsHttpHandler
        {
            ConnectTimeout = ConnectTimeout,
            ConnectCallback = ConnectWithKeepAliveAsync,
            SslOptions = new SslClientAuthenticationOptions
            {
                // The bridge's certificate chains to Signify's private root and names the bridge id, not its
                // address, so the usual validation says nothing either way: only the pin decides.
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null
                    && (pinned is null
                        || string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), pinned, StringComparison.OrdinalIgnoreCase)),
            },
        };
    }

    public async Task<bool> SetRoomAsync(string roomId, RoomCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        string? groupId;
        string? sceneId = null;
        bool roomOn;
        lock (_gate)
        {
            groupId = _resources.GroupedLightFor(roomId);
            roomOn = groupId is not null && _resources.IsGroupOn(groupId);
            if (command.SceneId is { } wanted && _resources.HasScene(wanted))
            {
                sceneId = wanted;
            }
        }

        if (groupId is null)
        {
            return false;
        }

        if (sceneId is not null && HueResources.SceneRecallCommand(command) is { } recall)
        {
            await PutAsync($"scene/{sceneId}", recall, cancellationToken);
            return true;
        }

        if (HueResources.GroupedLightCommand(command, roomOn) is { } body)
        {
            await PutAsync($"grouped_light/{groupId}", body, cancellationToken);
        }

        return true;
    }

    public async Task<bool> SetLightAsync(string lightId, LightCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        lock (_gate)
        {
            if (!_resources.HasLight(lightId))
            {
                return false;
            }
        }

        if (HueResources.LightCommandBody(command) is { } body)
        {
            await PutAsync($"light/{lightId}", body, cancellationToken);
        }

        return true;
    }

    public async Task SetAllAsync(bool on, CancellationToken cancellationToken)
    {
        string? home;
        List<string> rooms;
        lock (_gate)
        {
            home = _resources.HomeGroupedLight();
            rooms = [.. _resources.RoomGroupedLights()];
        }

        if (home is not null)
        {
            await PutAsync($"grouped_light/{home}", OnCommand(on), cancellationToken);
            return;
        }

        // No whole-home group: one room failing must not leave the rest as they were.
        var failures = new List<Exception>();
        foreach (var groupId in rooms)
        {
            try
            {
                await PutAsync($"grouped_light/{groupId}", OnCommand(on), cancellationToken);
            }
            catch (Exception ex) when (ex.IsRecoverable(cancellationToken))
            {
                LogRoomCommandFailed(logger, groupId, ex);
                failures.Add(ex);
            }
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(failures[0]);
        }

        if (failures.Count > 1)
        {
            throw new AggregateException("Some rooms did not answer.", failures);
        }

        static JsonObject OnCommand(bool on) => new() { ["on"] = new JsonObject { ["on"] = on } };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        integrations.Report(Integrations.Hue, IntegrationStatus.Offline, "Connecting to the bridge");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await LoadAsync(stoppingToken);
                ReportConnected();
                await ListenAsync(stoppingToken);
            }
            catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
            {
                LogDisconnected(logger, ex);
                integrations.Report(Integrations.Hue, IntegrationStatus.Offline, "Bridge unreachable");
            }

            try
            {
                await Task.Delay(ReconnectDelay, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void ReportConnected()
    {
        if (_pinned)
        {
            integrations.Report(Integrations.Hue, IntegrationStatus.Ok);
            return;
        }

        if (!_warnedUnpinned)
        {
            _warnedUnpinned = true;
            LogUnpinned(logger);
        }

        integrations.Report(Integrations.Hue, IntegrationStatus.Degraded, UnpinnedDetail);
    }

    internal async Task LoadAsync(CancellationToken cancellationToken)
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

    /// <summary>
    /// Reads the event stream until it ends, goes quiet for <see cref="StreamIdleTimeout"/>, or a change arrives
    /// that needs a full reload. The client has no timeout of its own, since the stream stays open.
    /// </summary>
    /// <exception cref="TimeoutException">The bridge did not answer within <see cref="StreamConnectTimeout"/>.</exception>
    internal async Task ListenAsync(CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, "eventstream/clip/v2");
        request.Headers.Accept.ParseAdd("text/event-stream");

        using var deadline = new CancellationTokenSource(StreamConnectTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var streaming = false;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            response.EnsureSuccessStatusCode();

            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(linked.Token));
            streaming = true;
            deadline.CancelAfter(StreamIdleTimeout);
            while (await reader.ReadLineAsync(linked.Token) is { } line)
            {
                deadline.CancelAfter(StreamIdleTimeout);
                if (HueResources.ParseEventLine(line) is not { } events)
                {
                    continue;
                }

                HueChange change;
                lock (_gate)
                {
                    change = _resources.Apply(events);
                }

                if (change == HueChange.Reload)
                {
                    return;
                }

                if (change == HueChange.Changed)
                {
                    Publish();
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
            && deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (!streaming)
            {
                throw new TimeoutException("The bridge did not open its event stream in time.", ex);
            }

            LogStreamIdle(logger, StreamIdleTimeout);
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

    /// <summary>
    /// Connects with TCP keepalive, so a bridge that vanished without closing the connection (power cut, Wi-Fi
    /// drop) fails the open event stream within a minute or two instead of leaving it waiting.
    /// </summary>
    private static async ValueTask<Stream> ConnectWithKeepAliveAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lost the Hue bridge; will reconnect")]
    private static partial void LogDisconnected(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Nothing from the Hue bridge's event stream for {Idle}; reconnecting")]
    private static partial void LogStreamIdle(ILogger logger, TimeSpan idle);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Hue bridge's certificate is not pinned, so any device at its address is trusted. Run deploy/hue-pair.ps1 to pin it")]
    private static partial void LogUnpinned(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Hue grouped light {GroupId} did not take the command")]
    private static partial void LogRoomCommandFailed(ILogger logger, string groupId, Exception exception);
}
