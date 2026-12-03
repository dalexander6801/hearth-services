using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;

namespace Hearth.Infrastructure.Simulated;

/// <summary>
/// Stand-in Bluetooth for the PC, where there is no BlueZ to talk to. The Pi uses the real adapter
/// (Bluetooth__Enabled in deploy/docker-compose.yml). Behaves like it: a search finds two speakers
/// after a moment, and pairing or connecting takes a second or two.
/// </summary>
public sealed class SimulatedBluetooth(StateStore store, IntegrationRegistry integrations, TimeProvider time) : IBluetoothProvider, IHostedService, IDisposable
{
    private static readonly BluetoothDevice[] Paired =
    [
        new("02:00:00:00:00:01", "Bedroom speaker", true, false, false, null),
        new("02:00:00:00:00:02", "Porch speaker", true, false, false, null),
    ];

    private static readonly BluetoothDevice[] Nearby =
    [
        new("02:00:00:00:00:03", "Kitchen soundbar", false, false, false, null),
        new("02:00:00:00:00:04", "Travel speaker", false, false, false, null),
    ];

    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _gate = new();
    private CancellationTokenSource? _scan;

    /// <summary>How long a search takes to find something, and pairing or connecting takes. Tests shorten it.</summary>
    internal TimeSpan Step { get; set; } = TimeSpan.FromSeconds(1.5);

    internal TimeSpan ScanLength { get; set; } = BluetoothState.ScanLength;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Update(state => state with { Bluetooth = new BluetoothState(true, false, BluetoothState.Ordered(Paired)) });
        integrations.Report(Integrations.Bluetooth, IntegrationStatus.Simulated, "Demo speakers: the real adapter is on the Pi");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _stopping.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The host stops services it has already disposed when a test host shuts down twice.
        }
    }

    public void Dispose()
    {
        _stopping.Dispose();
        _scan?.Dispose();
    }

    public Task ScanAsync(bool on, CancellationToken cancellationToken)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? next = null;
        lock (_gate)
        {
            previous = _scan;
            if (on)
            {
                next = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            }

            _scan = next;
        }

        previous?.Cancel();
        previous?.Dispose();
        if (next is null)
        {
            EndScan();
            return Task.CompletedTask;
        }

        Update(b => b with { Scanning = true });
        _ = RunAsync(async token =>
        {
            await Task.Delay(Step, time, token);
            Update(b => b with
            {
                Devices = BluetoothState.Ordered(b.Devices.Concat(Nearby.Where(n => b.Devices.All(d => d.Id != n.Id)))),
            });
            await Task.Delay(ScanLength - Step, time, token);
            EndScan();
        }, next.Token);
        return Task.CompletedTask;
    }

    public Task<bool> ConnectAsync(string deviceId, CancellationToken cancellationToken) =>
        Start(deviceId, device => device with { Paired = true, Connected = true }, others: d => d with { Connected = false });

    public Task<bool> DisconnectAsync(string deviceId, CancellationToken cancellationToken) =>
        Start(deviceId, device => device with { Connected = false });

    public Task<bool> ForgetAsync(string deviceId, CancellationToken cancellationToken)
    {
        var found = false;
        Update(b =>
        {
            found = b.Devices.Any(d => d.Id == deviceId && d.Paired);
            return found ? b with { Devices = [.. b.Devices.Where(d => d.Id != deviceId)] } : b;
        });
        return Task.FromResult(found);
    }

    /// <summary>Marks the device busy, then after a <see cref="Step"/> applies <paramref name="done"/> to it (and <paramref name="others"/> to the rest).</summary>
    private Task<bool> Start(string deviceId, Func<BluetoothDevice, BluetoothDevice> done, Func<BluetoothDevice, BluetoothDevice>? others = null)
    {
        var found = false;
        Update(b =>
        {
            found = b.Devices.Any(d => d.Id == deviceId);
            return found ? b with { Devices = [.. b.Devices.Select(d => d.Id == deviceId ? d with { Busy = true, Problem = null } : d)] } : b;
        });
        if (found)
        {
            _ = RunAsync(async token =>
            {
                await Task.Delay(Step, time, token);
                Update(b => b with
                {
                    Devices = BluetoothState.Ordered(b.Devices.Select(d => d.Id == deviceId ? done(d) with { Busy = false } : others?.Invoke(d) ?? d)),
                });
            }, _stopping.Token);
        }

        return Task.FromResult(found);
    }

    /// <summary>The search is over: the devices it found go again, unless one of them is being paired.</summary>
    private void EndScan() =>
        Update(b => b with { Scanning = false, Devices = [.. b.Devices.Where(d => d.Paired || d.Busy)] });

    private void Update(Func<BluetoothState, BluetoothState> change) =>
        store.Update(state => state with { Bluetooth = change(state.Bluetooth) });

    private static async Task RunAsync(Func<CancellationToken, Task> work, CancellationToken token)
    {
        try
        {
            await work(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stopped: a newer search replaced this one, or the app is shutting down.
        }
    }
}
