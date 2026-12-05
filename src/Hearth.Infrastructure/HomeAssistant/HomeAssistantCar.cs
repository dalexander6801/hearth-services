using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>
/// The car, through Home Assistant's Tesla Fleet integration: its entities give <see cref="CarState"/>, and each
/// command is one or more Home Assistant actions, sent one at a time. A car that refuses (asleep and not waking, or a
/// key it doesn't know) says why in <see cref="CarState.Problem"/> until a command works.
/// </summary>
public sealed class HomeAssistantCar(
    HomeAssistantConnection homeAssistant,
    StateStore store,
    IntegrationRegistry integrations,
    IOptions<HomeAssistantOptions> options) : ICarProvider, IHostedService, IDisposable
{
    private readonly Lock _gate = new();

    // The car takes one command at a time; a second waits for the first.
    private readonly SemaphoreSlim _sending = new(1, 1);
    private CarReport _report = new(CarState.None, CarEntities.None, CarPresence.NotFound);
    private string? _problem;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        homeAssistant.Changed += OnChanged;
        Refresh();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        homeAssistant.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    public void Dispose() => _sending.Dispose();

    public Task<bool> SetAsync(CarCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        CarReport report;
        lock (_gate)
        {
            report = _report;
        }

        return report.Presence == CarPresence.NotFound
            ? Task.FromResult(false)
            : SendAsync(HomeAssistantCarMapper.Calls(report.Entities, report.State, command), cancellationToken);
    }

    public Task<bool> SetHeaterAsync(string heaterId, CarHeaterCommand command, CancellationToken cancellationToken)
    {
        var calls = HomeAssistantCarMapper.HeaterCalls(Entities(), heaterId, command);
        return calls.Count == 0 ? Task.FromResult(false) : SendAsync(calls, cancellationToken);
    }

    public Task<bool> RunAsync(CarAction action, CancellationToken cancellationToken) =>
        HomeAssistantCarMapper.ActionCall(Entities(), action) is { } call
            ? SendAsync([call], cancellationToken)
            : Task.FromResult(false);

    private CarEntities Entities()
    {
        lock (_gate)
        {
            return _report.Entities;
        }
    }

    private async Task<bool> SendAsync(List<HaCall> calls, CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken);
        try
        {
            foreach (var call in calls)
            {
                await homeAssistant.CallServiceAsync(call.Domain, call.Service, call.EntityId, call.Data, cancellationToken);
            }

            SetProblem(null);
        }
        catch (HomeAssistantException ex)
        {
            // The rest of a command that failed part way is not sent: the car's answer is about all of it.
            // The connection has logged it.
            SetProblem(ex.Message);
        }
        finally
        {
            _sending.Release();
        }

        return true;
    }

    private void SetProblem(string? problem)
    {
        lock (_gate)
        {
            if (_problem == problem)
            {
                return;
            }

            _problem = problem;
            Publish();
        }
    }

    private void OnChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        lock (_gate)
        {
            var view = homeAssistant.Current;
            if (view.Status != HomeAssistantStatus.Connected)
            {
                var (offline, why) = HomeAssistantMapper.ConnectionHealth(view.Status);
                integrations.Report(Integrations.Car, offline, why);
                return;
            }

            var name = options.Value.Car;
            var report = HomeAssistantCarMapper.Car(view.Snapshot, name);
            var changed = report.State != _report.State;
            _report = report;
            if (changed)
            {
                Publish();
            }

            var (status, detail) = HomeAssistantCarMapper.CarHealth(report, name);
            integrations.Report(Integrations.Car, status, detail);
        }
    }

    /// <summary>The car as last read, with the last command's problem. Called under the lock.</summary>
    private void Publish()
    {
        var car = _report.State.Present ? _report.State with { Problem = _problem } : _report.State;
        store.Update(state => state.Car == car ? state : state with { Car = car });
    }
}
