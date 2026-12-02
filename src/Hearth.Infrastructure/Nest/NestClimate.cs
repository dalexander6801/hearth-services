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
/// A new target shows on the panel at once; <see cref="SetpointQueue"/> decides when it is sent,
/// and keeps it on the panel until Nest reports it back. While Google fails, a press is tried
/// again no sooner than the next read.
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
    private static readonly Uri Api = new("https://smartdevicemanagement.googleapis.com/v1/");
    private static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReadAfterCommand = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan AfterRateLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AfterSignInExpired = TimeSpan.FromMinutes(5);

    private readonly SetpointQueue _setpoints = new();
    private readonly SemaphoreSlim _poke = new(0, 1);
    private NestThermostat? _thermostat;
    private DateTimeOffset _nextReadAt;

    public Task SetTargetAsync(double targetF, CancellationToken cancellationToken)
    {
        var target = ClimateState.NormalizeTarget(targetF);
        _setpoints.Ask(target, time.GetUtcNow());

        // Shown at once, as the panel itself predicts it; the next read brings the thermostat's own view.
        store.Update(state => state with { Climate = state.Climate.WithTarget(target) });
        Poke();
        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        integrations.Report(Integrations.Nest, IntegrationStatus.Offline, "Connecting to Google");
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
                integrations.Report(Integrations.Nest, IntegrationStatus.Offline, "Nest sign-in expired. Run deploy/nest-auth.ps1 on the PC.");
                _nextReadAt = time.GetUtcNow() + AfterSignInExpired;
                _setpoints.Failed(_nextReadAt);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                LogRateLimited(logger);
                _nextReadAt = time.GetUtcNow() + AfterRateLimit;
                _setpoints.Failed(_nextReadAt);
                _setpoints.PauseUntil(_nextReadAt);
            }
            catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
            {
                LogReadFailed(logger, ex.GetType().Name);
                integrations.Report(Integrations.Nest, IntegrationStatus.Degraded, "Google unreachable");
                _nextReadAt = time.GetUtcNow() + PollEvery;
                _setpoints.Failed(_nextReadAt);
            }

            await WaitAsync(stoppingToken);
        }
    }

    /// <summary>Until <see cref="NextWait"/> passes on <c>time</c>, or a new target pokes the loop awake.</summary>
    private async Task WaitAsync(CancellationToken stoppingToken)
    {
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        await Task.WhenAny(_poke.WaitAsync(wake.Token), Task.Delay(NextWait(), time, wake.Token));
        await wake.CancelAsync();
    }

    public override void Dispose()
    {
        _poke.Dispose();
        base.Dispose();
    }

    /// <summary>Until the next read, or until the pending target may be sent, whichever comes first.</summary>
    private TimeSpan NextWait()
    {
        var wakeAt = _nextReadAt;
        if (_setpoints.DueAt is { } sendAt && sendAt < wakeAt)
        {
            wakeAt = sendAt;
        }

        var wait = wakeAt - time.GetUtcNow();
        return wait < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : wait;
    }

    private async Task SendPendingAsync(CancellationToken cancellationToken)
    {
        if (!_setpoints.TryTake(time.GetUtcNow(), out var target))
        {
            return;
        }

        if (_thermostat is null)
        {
            await ReadAsync(cancellationToken);
        }

        var commands = _thermostat is { } thermostat ? NestMapper.SetpointCommands(thermostat, target) : [];
        var accepted = true;
        foreach (var command in commands)
        {
            if (!await RunCommandAsync(command, cancellationToken))
            {
                accepted = false;
                break;
            }
        }

        _setpoints.Sent(target, accepted && commands.Count > 0, time.GetUtcNow());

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
            integrations.Report(Integrations.Nest, IntegrationStatus.Degraded, string.IsNullOrWhiteSpace(settings.DeviceId)
                ? "No thermostat on the Google account"
                : "The configured Nest:DeviceId was not found");
            return;
        }

        var now = time.GetUtcNow();
        store.Update(state =>
        {
            var climate = _setpoints.Overlay(NestMapper.ToClimate(thermostat, state.Climate), now);
            return climate == state.Climate ? state : state with { Climate = climate };
        });

        integrations.Report(
            Integrations.Nest,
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
