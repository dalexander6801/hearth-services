using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Nest;

/// <summary>
/// A Nest thermostat through Google's Smart Device Management API. The thermostat is read once a
/// minute (SDM allows 5 device lists a minute) and again a few seconds after each change.
///
/// SDM allows a thermostat only 5 commands a minute, and a hand on the + button can easily beat
/// that. So a new target shows on the panel at once, and only the latest one is sent, once the
/// presses stop and no sooner than 12 seconds after the previous command. Until Nest reports it
/// back, the panel keeps showing the target that was asked for.
///
/// Checked against a real thermostat in HEATCOOL on 2026-12-01: reading it, and moving its heat
/// setpoint from 64°F to 65°F and back (SetRange, accepted; the Nest started and stopped heating).
/// Eco, HEAT-only and COOL-only have not been tried on a real thermostat.
/// </summary>
public sealed partial class NestClimate(
    StateStore store,
    IntegrationRegistry integrations,
    NestTokens tokens,
    IOptions<NestOptions> options,
    IHttpClientFactory httpClients,
    TimeProvider time,
    ILogger<NestClimate> logger) : BackgroundService, IClimateProvider
{
    public const string HttpClientName = "nest";
    private const string Id = "nest";
    private const string Name = "Nest thermostat";
    private static readonly Uri Api = new("https://smartdevicemanagement.googleapis.com/v1/");
    private static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SettleAfterPress = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan BetweenCommands = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ReadAfterCommand = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan HoldAskedTarget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan AfterRateLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AfterSignInExpired = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _poke = new(0, 1);
    private NestThermostat? _thermostat;

    // The target waiting to be sent, and when it was last changed.
    private double? _pending;
    private DateTimeOffset _pendingAt;

    // A target that was sent, held on the panel until Nest reports it (or HoldAskedTarget passes).
    private double? _asked;
    private DateTimeOffset _askedUntil;

    private DateTimeOffset _nextCommandAt;
    private DateTimeOffset _nextReadAt;

    public Task SetTargetAsync(double targetF, CancellationToken cancellationToken)
    {
        var target = Math.Clamp(Math.Round(targetF), NestMapper.MinTargetF, NestMapper.MaxTargetF);
        lock (_gate)
        {
            _pending = target;
            _pendingAt = time.GetUtcNow();
        }

        // Shown at once, as the panel itself predicts it; the next read brings the thermostat's own view.
        store.Update(state =>
        {
            var climate = state.Climate;
            var action = climate.Mode switch
            {
                ClimateMode.Heat when target > climate.CurrentF => ClimateAction.Heating,
                ClimateMode.Cool when target < climate.CurrentF => ClimateAction.Cooling,
                _ => ClimateAction.Idle,
            };
            return state with { Climate = climate with { TargetF = target, Action = action } };
        });
        Poke();
        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        integrations.Report(Id, Name, IntegrationStatus.Offline, "Connecting to Google");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SendPendingAsync(stoppingToken);
                if (time.GetUtcNow() >= _nextReadAt)
                {
                    await ReadAsync(stoppingToken);
                }
            }
            catch (NestSignInExpiredException ex)
            {
                LogSignInExpired(logger, ex.Message);
                integrations.Report(Id, Name, IntegrationStatus.Offline, "Nest sign-in expired. Run deploy/nest-auth.ps1 on the PC.");
                _nextReadAt = time.GetUtcNow() + AfterSignInExpired;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                LogRateLimited(logger);
                _nextReadAt = time.GetUtcNow() + AfterRateLimit;
                _nextCommandAt = _nextReadAt;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                || (ex is OperationCanceledException && !stoppingToken.IsCancellationRequested))
            {
                LogReadFailed(logger, ex.GetType().Name);
                integrations.Report(Id, Name, IntegrationStatus.Degraded, "Google unreachable");
                _nextReadAt = time.GetUtcNow() + PollEvery;
            }

            try
            {
                await _poke.WaitAsync(NextWait(), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public override void Dispose()
    {
        _poke.Dispose();
        base.Dispose();
    }

    /// <summary>Until the next read, or until the pending target may be sent, whichever comes first.</summary>
    private TimeSpan NextWait()
    {
        var now = time.GetUtcNow();
        var wakeAt = _nextReadAt;
        lock (_gate)
        {
            if (_pending is not null)
            {
                var sendAt = _pendingAt + SettleAfterPress > _nextCommandAt ? _pendingAt + SettleAfterPress : _nextCommandAt;
                wakeAt = sendAt < wakeAt ? sendAt : wakeAt;
            }
        }

        var wait = wakeAt - now;
        return wait < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : wait;
    }

    private async Task SendPendingAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        double target;
        lock (_gate)
        {
            if (_pending is not { } pending || now < _pendingAt + SettleAfterPress || now < _nextCommandAt)
            {
                return;
            }

            target = pending;
        }

        if (_thermostat is null)
        {
            await ReadAsync(cancellationToken);
        }

        var commands = _thermostat is { } thermostat ? NestMapper.SetpointCommands(thermostat, target) : [];
        _nextCommandAt = time.GetUtcNow() + BetweenCommands;
        var accepted = true;
        foreach (var command in commands)
        {
            if (!await RunCommandAsync(command, cancellationToken))
            {
                accepted = false;
                break;
            }
        }

        lock (_gate)
        {
            // A press that came in while this was being sent goes out next time.
            if (_pending == target)
            {
                _pending = null;
            }

            _asked = accepted && commands.Count > 0 ? target : null;
            _askedUntil = time.GetUtcNow() + HoldAskedTarget;
        }

        // Off: nothing can be sent, and the panel keeps the asked-for target until Nest is switched on.
        if (commands.Count > 0)
        {
            _nextReadAt = time.GetUtcNow() + ReadAfterCommand;
        }
    }

    private async Task ReadAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var response = await SendAsync(HttpMethod.Get, $"enterprises/{settings.ProjectId}/devices", null, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        _nextReadAt = time.GetUtcNow() + PollEvery;

        var thermostat = NestMapper.Pick(NestMapper.ToThermostats(json.RootElement), settings.DeviceId);
        _thermostat = thermostat;
        if (thermostat is null)
        {
            integrations.Report(Id, Name, IntegrationStatus.Degraded, string.IsNullOrWhiteSpace(settings.DeviceId)
                ? "No thermostat on the Google account"
                : "The configured Nest:DeviceId was not found");
            return;
        }

        var now = time.GetUtcNow();
        store.Update(state =>
        {
            var climate = NestMapper.ToClimate(thermostat, state.Climate);
            lock (_gate)
            {
                if (_pending is { } pending)
                {
                    climate = climate with { TargetF = pending };
                }
                else if (_asked is { } asked)
                {
                    if (climate.TargetF == asked || now >= _askedUntil)
                    {
                        _asked = null;
                    }
                    else
                    {
                        climate = climate with { TargetF = asked };
                    }
                }
            }

            return climate == state.Climate ? state : state with { Climate = climate };
        });

        integrations.Report(
            Id,
            Name,
            thermostat.Online ? IntegrationStatus.Ok : IntegrationStatus.Degraded,
            !thermostat.Online ? "Thermostat is offline"
                : thermostat.Eco ? "Eco mode is on"
                : null);
    }

    /// <summary>One command. Nest's refusals (Eco, the wrong mode) are logged, not thrown: the next read shows the truth.</summary>
    private async Task<bool> RunCommandAsync(JsonObject command, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, $"{_thermostat!.Name}:executeCommand", command, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        var status = NestMapper.ErrorStatus(await response.Content.ReadAsStringAsync(cancellationToken));
        LogCommandRefused(logger, (string?)command["command"] ?? "command", (int)response.StatusCode, status ?? "no status");
        return false;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient(HttpClientName);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(Api, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(cancellationToken));
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                tokens.Invalidate();
                continue;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                response.Dispose();
                throw new HttpRequestException("Nest rate limit", null, HttpStatusCode.TooManyRequests);
            }

            return response;
        }
    }

    private void Poke()
    {
        if (_poke.CurrentCount == 0)
        {
            try
            {
                _poke.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already poked.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nest sign-in no longer works: {Reason}")]
    private static partial void LogSignInExpired(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Google asked us to slow down; waiting a minute before reading or changing the Nest")]
    private static partial void LogRateLimited(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the Nest thermostat ({Failure})")]
    private static partial void LogReadFailed(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "Nest refused {Command} ({Status}, {Reason})")]
    private static partial void LogCommandRefused(ILogger logger, string command, int status, string reason);
}
