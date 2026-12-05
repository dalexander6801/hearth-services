using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Hearth.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>
/// The one connection to Home Assistant that the plugs, the doorbell and the car share. It keeps a live copy of
/// the entity and device registries and of every entity's state over the WebSocket API (signed in with the
/// long-lived token, then <c>state_changed</c> events), reconnecting with a growing pause when Home Assistant
/// goes away. Camera stills and the plugs' commands go over the REST API. The car's commands and the cameras'
/// live view go over the WebSocket, whose errors carry Home Assistant's own message: a car that refuses says why.
/// </summary>
public sealed partial class HomeAssistantConnection(
    IHttpClientFactory httpClients,
    IOptions<HomeAssistantOptions> options,
    TimeProvider time,
    ILogger<HomeAssistantConnection> logger) : BackgroundService
{
    /// <summary>The REST client: base address and token are set at registration.</summary>
    public const string HttpClientName = "home-assistant";

    /// <summary>A still from a doorbell camera is tens of kilobytes; this is far beyond any of them.</summary>
    private const long MaxImageBytes = 8 * 1024 * 1024;

    private static readonly string[] RegistryEvents = ["entity_registry_updated", "device_registry_updated"];

    private readonly Lock _gate = new();
    private HomeAssistantView _view = HomeAssistantView.Initial;
    private Calls? _calls;

    /// <summary>Raised after every change of <see cref="Current"/>, on the connection's own thread. Handlers must be quick and must not throw.</summary>
    public event EventHandler? Changed;

    internal HomeAssistantView Current
    {
        get
        {
            lock (_gate)
            {
                return _view;
            }
        }
    }

    internal Func<CancellationToken, Task<IHomeAssistantSocket>> OpenSocket { get; set; } = cancellationToken =>
        HomeAssistantWebSocket.ConnectAsync(
            options.Value.WebSocketUri ?? throw new InvalidOperationException("HomeAssistant:Url is not an http(s) address."),
            cancellationToken);

    /// <summary>How long Home Assistant may take to answer one request on the WebSocket.</summary>
    internal TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal TimeSpan FirstReconnectDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Home Assistant is on the same Pi, so asking is cheap; a minute at most lets the panel catch up soon after it restarts.</summary>
    internal TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>A refused token stays refused until someone makes a new one, so there is no point asking often.</summary>
    internal TimeSpan UnauthorizedDelay { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Adding an integration changes the registry many times in a row; one reload after they settle covers them.</summary>
    internal TimeSpan RegistryReloadDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Calls a Home Assistant action (service) on <paramref name="entityIds"/>, such as <c>switch.turn_on</c>.</summary>
    /// <exception cref="HomeAssistantException">Home Assistant refused it.</exception>
    public async Task CallServiceAsync(string domain, string service, IReadOnlyCollection<string> entityIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        using var client = httpClients.CreateClient(HttpClientName);
        var body = new JsonObject { ["entity_id"] = new JsonArray([.. entityIds.Select(id => JsonValue.Create(id))]) };
        using var response = await client.PostAsJsonAsync($"api/services/{Uri.EscapeDataString(domain)}/{Uri.EscapeDataString(service)}", body, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            LogServiceRefused(logger, domain, service, (int)response.StatusCode);
            throw new HomeAssistantException($"Home Assistant answered {(int)response.StatusCode} to {domain}.{service}.");
        }
    }

    /// <summary>
    /// Calls a Home Assistant action on one entity over the WebSocket, with its <paramref name="data"/>, such as
    /// <c>climate.set_temperature</c> with <c>{ "temperature": 70 }</c>, and waits for it to finish.
    /// </summary>
    /// <exception cref="HomeAssistantException">Not connected, or the action failed; the message says why, in Home Assistant's words.</exception>
    public async Task CallServiceAsync(string domain, string service, string entityId, JsonObject? data, CancellationToken cancellationToken)
    {
        var calls = CurrentCalls();
        var message = new JsonObject
        {
            ["type"] = "call_service",
            ["domain"] = domain,
            ["service"] = service,
            ["target"] = new JsonObject { ["entity_id"] = entityId },
        };
        if (data is not null)
        {
            message["service_data"] = data;
        }

        try
        {
            await calls.RequestAsync(message, cancellationToken);
        }
        catch (HomeAssistantException ex)
        {
            LogActionFailed(logger, domain, service, ex.Message);
            throw;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            throw new HomeAssistantException("Home Assistant did not answer.", ex);
        }
    }

    /// <summary>Sends one request over the WebSocket and gives its <c>result</c>.</summary>
    /// <exception cref="HomeAssistantException">Not connected, no answer, or Home Assistant refused it; the message says why.</exception>
    internal async Task<JsonElement> RequestAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var calls = CurrentCalls();
        try
        {
            return await calls.RequestAsync(message, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            throw new HomeAssistantException("Home Assistant did not answer.", ex);
        }
    }

    /// <summary>
    /// Sends a request that Home Assistant answers with a stream of events, such as <c>camera/webrtc/offer</c>, and
    /// gives the events until <paramref name="cancellationToken"/> fires, which ends the subscription in Home
    /// Assistant too. The connection closing ends it with an <see cref="IOException"/>.
    /// </summary>
    /// <exception cref="HomeAssistantException">Not connected, no answer, or Home Assistant refused it.</exception>
    internal async IAsyncEnumerable<JsonElement> SubscribeAsync(JsonObject message, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var calls = CurrentCalls();
        (int Id, ChannelReader<JsonElement> Events) subscription;
        try
        {
            subscription = await calls.SubscribeAsync(message, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            throw new HomeAssistantException("Home Assistant did not answer.", ex);
        }

        try
        {
            await foreach (var @event in subscription.Events.ReadAllAsync(cancellationToken))
            {
                yield return @event;
            }
        }
        finally
        {
            if (calls.EndSubscription(subscription.Id))
            {
                try
                {
                    // The caller has gone, so not its token: the request's own timeout bounds this.
                    await calls.RequestAsync(new JsonObject { ["type"] = "unsubscribe_events", ["subscription"] = subscription.Id }, CancellationToken.None);
                }
                catch (Exception ex) when (ex.IsRecoverable(CancellationToken.None))
                {
                    LogUnsubscribeFailed(logger, ex);
                }
            }
        }
    }

    private Calls CurrentCalls()
    {
        lock (_gate)
        {
            return _calls ?? throw new HomeAssistantException("Not connected to Home Assistant.");
        }
    }

    /// <summary>The camera's current still through Home Assistant's camera proxy; null when it has none or answered with something else.</summary>
    public async Task<CameraImage?> CameraImageAsync(string entityId, CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        using var response = await client.GetAsync($"api/camera_proxy/{Uri.EscapeDataString(entityId)}", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            LogCameraRefused(logger, (int)response.StatusCode);
            return null;
        }

        // Served from the panel's own origin, so only plain raster images: never HTML or SVG.
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif") || response.Content.Headers.ContentLength > MaxImageBytes)
        {
            LogCameraUnexpected(logger, type ?? "no type");
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (copy.Length + read > MaxImageBytes)
            {
                LogCameraUnexpected(logger, "too large");
                return null;
            }

            copy.Write(buffer, 0, read);
        }

        return new CameraImage(copy.ToArray(), type);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = FirstReconnectDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = delay;
            try
            {
                await RunSessionAsync(() => delay = FirstReconnectDelay, stoppingToken);
                LogClosed(logger);
                SetStatus(HomeAssistantStatus.Unreachable);
                wait = delay;
            }
            catch (HomeAssistantAuthException)
            {
                LogUnauthorized(logger);
                SetStatus(HomeAssistantStatus.Unauthorized);
                wait = UnauthorizedDelay;
            }
            catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
            {
                if (Current.Status == HomeAssistantStatus.Unreachable)
                {
                    LogStillUnreachable(logger, ex);
                }
                else
                {
                    LogUnreachable(logger, ex);
                }

                SetStatus(HomeAssistantStatus.Unreachable);
                wait = delay;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxReconnectDelay.Ticks));
            try
            {
                await Task.Delay(wait, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Signs in, loads everything, then follows changes until the connection ends.</summary>
    private async Task RunSessionAsync(Action connected, CancellationToken stoppingToken)
    {
        await using var socket = await OpenSocket(stoppingToken);
        await AuthenticateAsync(socket, stoppingToken);

        using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var registryChanged = new SemaphoreSlim(0);
        var calls = new Calls(socket, time, RequestTimeout);
        lock (_gate)
        {
            _calls = calls;
        }

        var receiving = ReceiveAsync(socket, calls, registryChanged, session.Token);
        try
        {
            // Subscribed first, so nothing that changes during the load is missed.
            await calls.RequestAsync(new JsonObject { ["type"] = "subscribe_events", ["event_type"] = "state_changed" }, session.Token);
            foreach (var eventType in RegistryEvents)
            {
                await calls.RequestAsync(new JsonObject { ["type"] = "subscribe_events", ["event_type"] = eventType }, session.Token);
            }

            await LoadRegistryAsync(calls, session.Token);
            var states = HomeAssistantMapper.ParseStates(await calls.RequestAsync(new JsonObject { ["type"] = "get_states" }, session.Token));
            Update(view => new HomeAssistantView(HomeAssistantStatus.Connected, view.Snapshot.WithAllStates(states)));
            connected();
            LogConnected(logger, states.Count);

            while (true)
            {
                var reload = registryChanged.WaitAsync(session.Token);
                if (await Task.WhenAny(receiving, reload) == receiving)
                {
                    await receiving;
                    return;
                }

                await reload;
                await Task.Delay(RegistryReloadDelay, time, session.Token);
                while (registryChanged.Wait(0, CancellationToken.None))
                {
                }

                await LoadRegistryAsync(calls, session.Token);
            }
        }
        finally
        {
            lock (_gate)
            {
                _calls = null;
            }

            await session.CancelAsync();
            calls.FailAll();
            await receiving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task AuthenticateAsync(IHomeAssistantSocket socket, CancellationToken stoppingToken)
    {
        using var deadline = new CancellationTokenSource(RequestTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);

        var hello = await socket.ReceiveAsync(linked.Token) ?? throw new IOException("Home Assistant closed the connection before signing in.");
        if (TypeOf(hello) != "auth_required")
        {
            throw new InvalidDataException("The address does not answer like Home Assistant's WebSocket API.");
        }

        await socket.SendAsync(new JsonObject { ["type"] = "auth", ["access_token"] = options.Value.Token }, linked.Token);
        var answer = await socket.ReceiveAsync(linked.Token);
        switch (answer is { } message ? TypeOf(message) : null)
        {
            case "auth_ok":
                return;
            case "auth_invalid":
                throw new HomeAssistantAuthException("Home Assistant refused the access token.");
            default:
                throw new IOException("Home Assistant did not finish signing in.");
        }
    }

    private async Task LoadRegistryAsync(Calls calls, CancellationToken cancellationToken)
    {
        var entities = HomeAssistantMapper.ParseEntityRegistry(await calls.RequestAsync(new JsonObject { ["type"] = "config/entity_registry/list" }, cancellationToken));
        var devices = HomeAssistantMapper.ParseDeviceRegistry(await calls.RequestAsync(new JsonObject { ["type"] = "config/device_registry/list" }, cancellationToken));
        Update(view => view with { Snapshot = view.Snapshot.WithRegistry(entities, devices) });
    }

    /// <summary>Reads until the connection closes: answers go to their requests, state changes into the snapshot.</summary>
    private async Task ReceiveAsync(IHomeAssistantSocket socket, Calls calls, SemaphoreSlim registryChanged, CancellationToken cancellationToken)
    {
        while (await socket.ReceiveAsync(cancellationToken) is { } received)
        {
            // Home Assistant sends one message per frame unless asked to bundle them; take either.
            var messages = received.ValueKind == JsonValueKind.Array ? [.. received.EnumerateArray()] : new[] { received };
            foreach (var message in messages)
            {
                if (TypeOf(message) == "event" && message.TryGetProperty("event", out var @event))
                {
                    // An event of a subscription someone is reading (live view) goes to them; the rest are changes.
                    if (!(message.TryGetProperty("id", out var subscription) && subscription.TryGetInt32(out var subscriptionId) && calls.Deliver(subscriptionId, @event)))
                    {
                        OnEvent(@event, registryChanged);
                    }
                }
                else if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("id", out var id) && id.TryGetInt32(out var number))
                {
                    calls.Complete(number, message);
                }
            }
        }
    }

    private void OnEvent(JsonElement @event, SemaphoreSlim registryChanged)
    {
        if (HomeAssistantMapper.ParseStateChanged(@event) is var (entityId, state))
        {
            Update(view => view with { Snapshot = view.Snapshot.WithState(entityId, state) });
        }
        else if (@event.TryGetProperty("event_type", out var type) && RegistryEvents.Contains(type.GetString()))
        {
            registryChanged.Release();
        }
    }

    private void SetStatus(HomeAssistantStatus status) => Update(view => view with { Status = status });

    private void Update(Func<HomeAssistantView, HomeAssistantView> change)
    {
        lock (_gate)
        {
            var next = change(_view);
            if (next == _view)
            {
                return;
            }

            _view = next;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string? TypeOf(JsonElement message) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;

    /// <summary>Requests on one connection, matched to their answers by id.</summary>
    private sealed class Calls(IHomeAssistantSocket socket, TimeProvider time, TimeSpan timeout)
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private readonly ConcurrentDictionary<int, Channel<JsonElement>> _subscriptions = new();
        private int _nextId;

        /// <summary>The answer's <c>result</c>.</summary>
        /// <exception cref="HomeAssistantException">Home Assistant answered with an error.</exception>
        /// <exception cref="TimeoutException">No answer in time; the connection is taken as lost.</exception>
        public Task<JsonElement> RequestAsync(JsonObject message, CancellationToken cancellationToken) =>
            SendAsync(Interlocked.Increment(ref _nextId), message, cancellationToken);

        /// <summary>A request whose events follow its answer under the same id. Listening starts before it is sent, so none is missed.</summary>
        public async Task<(int Id, ChannelReader<JsonElement> Events)> SubscribeAsync(JsonObject message, CancellationToken cancellationToken)
        {
            var id = Interlocked.Increment(ref _nextId);
            var events = Channel.CreateUnbounded<JsonElement>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            _subscriptions[id] = events;
            try
            {
                await SendAsync(id, message, cancellationToken);
            }
            catch
            {
                _subscriptions.TryRemove(id, out _);
                throw;
            }

            return (id, events.Reader);
        }

        public bool Deliver(int id, JsonElement @event) => _subscriptions.TryGetValue(id, out var events) && events.Writer.TryWrite(@event);

        /// <summary>Stops listening; false when the subscription had already ended with the connection.</summary>
        public bool EndSubscription(int id) => _subscriptions.TryRemove(id, out _);

        private async Task<JsonElement> SendAsync(int id, JsonObject message, CancellationToken cancellationToken)
        {
            message["id"] = id;
            var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = answer;
            try
            {
                await socket.SendAsync(message, cancellationToken);
                return await answer.Task.WaitAsync(timeout, time, cancellationToken);
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        public void Complete(int id, JsonElement message)
        {
            if (!_pending.TryRemove(id, out var answer))
            {
                return;
            }

            if (message.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            {
                var error = message.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;
                var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var c) ? c.ToString() : "unknown";
                var reason = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()
                    : null;
                // The registries are for administrators only: a token of an ordinary user signs in, then gets this.
                answer.TrySetException(code == "unauthorized"
                    ? new HomeAssistantAuthException("The token's Home Assistant user is not an administrator.")
                    : new HomeAssistantException(string.IsNullOrWhiteSpace(reason) ? $"Home Assistant refused a request ({code})." : reason));
                return;
            }

            answer.TrySetResult(message.TryGetProperty("result", out var result) ? result : message);
        }

        public void FailAll()
        {
            foreach (var id in _pending.Keys)
            {
                if (_pending.TryRemove(id, out var answer))
                {
                    answer.TrySetException(new IOException("The connection to Home Assistant closed."));
                }
            }

            foreach (var id in _subscriptions.Keys)
            {
                if (_subscriptions.TryRemove(id, out var events))
                {
                    events.Writer.TryComplete(new IOException("The connection to Home Assistant closed."));
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to Home Assistant ({States} entities)")]
    private static partial void LogConnected(ILogger logger, int states);

    [LoggerMessage(Level = LogLevel.Information, Message = "Home Assistant closed the connection; will reconnect")]
    private static partial void LogClosed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Home Assistant unreachable; will keep trying")]
    private static partial void LogUnreachable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Home Assistant still unreachable")]
    private static partial void LogStillUnreachable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Home Assistant refused the access token; make a new long-lived token and set HomeAssistant__Token")]
    private static partial void LogUnauthorized(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Home Assistant answered {Status} to {Domain}.{Service}")]
    private static partial void LogServiceRefused(ILogger logger, string domain, string service, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Home Assistant could not do {Domain}.{Service}: {Reason}")]
    private static partial void LogActionFailed(ILogger logger, string domain, string service, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not end a subscription in Home Assistant")]
    private static partial void LogUnsubscribeFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Home Assistant had no camera still ({Status})")]
    private static partial void LogCameraRefused(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Home Assistant's camera still was not a usable image ({What})")]
    private static partial void LogCameraUnexpected(ILogger logger, string what);
}
