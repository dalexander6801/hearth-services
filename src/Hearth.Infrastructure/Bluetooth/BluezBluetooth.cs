using System.Text.Json;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tmds.DBus.Protocol;

namespace Hearth.Infrastructure.Bluetooth;

public sealed class BluetoothOptions
{
    public const string Section = "Bluetooth";

    /// <summary>Use the host's BlueZ. Set on the Pi by deploy/docker-compose.yml; off, the panel shows demo speakers.</summary>
    public bool Enabled { get; set; }

    public string Adapter { get; set; } = "hci0";

    /// <summary>The system bus; null for the standard one (DBUS_SYSTEM_BUS_ADDRESS, else /run/dbus/system_bus_socket).</summary>
    public string? BusAddress { get; set; }

    /// <summary>
    /// Where the panel remembers, across restarts, which speaker to reconnect and which were disconnected
    /// on purpose. Null keeps that in memory only: after a restart nothing is reconnected until a speaker
    /// is chosen again.
    /// </summary>
    public string? StateFile { get; set; }
}

/// <summary>
/// The Pi's Bluetooth adapter, through BlueZ. Polls BlueZ's objects (often while something is under
/// way, rarely otherwise), runs pairing and connecting in the background, and reconnects the last
/// speaker by itself when it comes back in range. The audio itself is not handled here: the kiosk
/// session's PipeWire carries it, and the kiosk browser's Spotify player plays into it
/// (deploy/pi/provision.sh sets PipeWire up for Bluetooth).
/// </summary>
public sealed partial class BluezBluetooth(
    StateStore store,
    IntegrationRegistry integrations,
    IOptions<BluetoothOptions> options,
    TimeProvider time,
    ILogger<BluezBluetooth> logger) : BackgroundService, IBluetoothProvider
{
    private const string DeviceInterface = BluezMapper.DeviceInterface;
    private const string AdapterInterface = BluezMapper.AdapterInterface;

    /// <summary>Nobody owns the org.bluez name: bluetoothd is starting, restarting or stopped.</summary>
    private const string ServiceUnknown = "org.freedesktop.DBus.Error.ServiceUnknown";

    /// <summary>Guards the fields below it that commands, background work and the poll loop share.</summary>
    private readonly Lock _gate = new();
    private readonly HashSet<string> _busy = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _problems = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Speakers someone disconnected on purpose; the panel does not reconnect those by itself.</summary>
    private readonly HashSet<string> _leftAlone = new(StringComparer.OrdinalIgnoreCase);

    private DateTimeOffset? _scanUntil;

    /// <summary>The speaker to reconnect by itself; null until one has been connected.</summary>
    private string? _lastConnected;

    /// <summary>One pairing or connection at a time: BlueZ copes badly with several at once on one adapter.</summary>
    private readonly SemaphoreSlim _work = new(1, 1);

    private readonly SemaphoreSlim _wake = new(0);

    /// <summary>One save at a time, so the newest state is always the one left in the file.</summary>
    private readonly Lock _saveGate = new();
    private string? _saved;

    private IBluezBus? _bus;
    private BluezSnapshot _snapshot = BluezSnapshot.NoAdapter;
    private DateTimeOffset _nextReconnect;
    private bool _triedPowerOn;
    private CancellationToken _stopping;

    internal Func<CancellationToken, Task<IBluezBus>> ConnectBus { get; set; } = token =>
        BluezBus.ConnectAsync(options.Value.BusAddress ?? DBusAddress.System ?? "unix:path=/run/dbus/system_bus_socket", token);

    /// <summary>How often BlueZ is read while a search, pairing or connection is under way.</summary>
    internal TimeSpan FastPoll { get; set; } = TimeSpan.FromSeconds(1);

    internal TimeSpan SlowPoll { get; set; } = TimeSpan.FromSeconds(10);

    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often to try the last speaker again while none is connected.</summary>
    internal TimeSpan ReconnectEvery { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>A trusted speaker usually reconnects by itself when the Pi starts; the panel only steps in after this.</summary>
    internal TimeSpan ReconnectAfterStart { get; set; } = TimeSpan.FromSeconds(20);

    internal TimeSpan ScanLength { get; set; } = BluetoothState.ScanLength;

    internal TimeSpan PairTimeout { get; set; } = TimeSpan.FromSeconds(60);

    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        _nextReconnect = time.GetUtcNow() + ReconnectAfterStart;
        Load();
        integrations.Report(Integrations.Bluetooth, IntegrationStatus.Offline, "Connecting to the Pi's Bluetooth service");
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = await PollOnceAsync(stoppingToken);
            if (wait is null)
            {
                lock (_gate)
                {
                    wait = _busy.Count > 0 || _snapshot.Discovering || _scanUntil is not null ? FastPoll : SlowPoll;
                }
            }

            // A command wakes the loop early, so the panel sees its effect within a moment.
            await _wake.WaitAsync(wait.Value, stoppingToken);
        }
    }

    /// <summary>Reads BlueZ once. Returns how long to wait after a failure, or null to go on at the usual pace.</summary>
    private async Task<TimeSpan?> PollOnceAsync(CancellationToken token)
    {
        if (_bus is null)
        {
            try
            {
                _bus = await ConnectBus(token);
            }
            catch (Exception ex) when (ex.IsRecoverable(token))
            {
                Unreachable(ex);
                return RetryDelay;
            }
        }

        try
        {
            await PollAsync(_bus, token);
            return null;
        }
        catch (DBusErrorReplyException ex) when (ex.ErrorName == ServiceUnknown)
        {
            // The bus is fine; BlueZ is not on it. Its adapter comes back as a new object when it starts.
            LogBluezNotRunning();
            _triedPowerOn = false;
            Publish(BluezSnapshot.NoAdapter);
            integrations.Report(Integrations.Bluetooth, IntegrationStatus.Offline, "The Pi's Bluetooth service isn't running");
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or TimeoutException && ex.IsRecoverable(token))
        {
            // BlueZ is there but slow or refused the read: keep showing what it said last.
            LogReadFailed(ex is DBusErrorReplyException reply ? reply.ErrorName : "no answer in time");
            integrations.Report(Integrations.Bluetooth, IntegrationStatus.Degraded, "Bluetooth isn't answering");
        }
        catch (Exception ex) when (ex.IsRecoverable(token))
        {
            // The connection to the bus broke (or something unexpected happened): start over with a new one.
            Unreachable(ex);
        }

        return RetryDelay;
    }

    private void Unreachable(Exception exception)
    {
        LogUnavailable(exception);
        DropBus();
        Publish(BluezSnapshot.NoAdapter);
        integrations.Report(Integrations.Bluetooth, IntegrationStatus.Offline, "Can't reach the Pi's Bluetooth service");
    }

    private async Task PollAsync(IBluezBus bus, CancellationToken token)
    {
        var snapshot = BluezMapper.Read(await bus.GetObjectsAsync(token), options.Value.Adapter);
        if (snapshot.AdapterPath is null)
        {
            integrations.Report(Integrations.Bluetooth, IntegrationStatus.Offline, "No Bluetooth adapter on this panel");
            Publish(snapshot);
            return;
        }

        var adapter = snapshot.AdapterPath;
        if (!snapshot.Powered && !_triedPowerOn)
        {
            _triedPowerOn = true;
            try
            {
                await bus.SetFlagAsync(adapter, AdapterInterface, "Powered", true, token);
                snapshot = BluezMapper.Read(await bus.GetObjectsAsync(token), options.Value.Adapter);
            }
            catch (DBusErrorReplyException ex)
            {
                // Blocked by rfkill, typically; reported below as switched off.
                LogCommandFailed("Powered", ex.ErrorName);
            }
        }

        var now = time.GetUtcNow();
        bool searchOver;
        lock (_gate)
        {
            searchOver = _scanUntil is { } until && now >= until;
            if (searchOver)
            {
                _scanUntil = null;
            }
        }

        if (searchOver && snapshot.Discovering)
        {
            await StopDiscoveryAsync(bus, adapter, token);
            snapshot = snapshot with { Discovering = false };
        }

        lock (_gate)
        {
            foreach (var device in snapshot.Devices.Where(d => d.Connected))
            {
                // Connected after all (another attempt worked, or it came back by itself): nothing to report.
                _problems.Remove(device.Address);
            }

            if (snapshot.Devices.FirstOrDefault(d => d.Connected && d.Audio) is { } connected)
            {
                _lastConnected = connected.Address;
            }
        }

        Publish(snapshot);
        SaveIfChanged();
        integrations.Report(
            Integrations.Bluetooth,
            snapshot.Powered ? IntegrationStatus.Ok : IntegrationStatus.Degraded,
            snapshot.Powered ? null : "Bluetooth is switched off (check rfkill on the Pi)");

        if (snapshot.Powered && now >= _nextReconnect)
        {
            _nextReconnect = now + ReconnectEvery;
            StartReconnect(bus, snapshot);
        }
    }

    public async Task ScanAsync(bool on, CancellationToken cancellationToken)
    {
        if (_bus is not { } bus || _snapshot.AdapterPath is not { } adapter)
        {
            return;
        }

        lock (_gate)
        {
            _scanUntil = on ? time.GetUtcNow() + ScanLength : null;
        }

        try
        {
            if (on)
            {
                await bus.CallAsync(adapter, AdapterInterface, "StartDiscovery", ConnectTimeout, cancellationToken);
            }
            else
            {
                await StopDiscoveryAsync(bus, adapter, cancellationToken);
            }
        }
        catch (DBusErrorReplyException ex) when (ex.ErrorName == "org.bluez.Error.InProgress")
        {
            // Already searching (another client started it); this panel's deadline still applies.
        }
        catch (DBusErrorReplyException ex)
        {
            LogCommandFailed(on ? "StartDiscovery" : "StopDiscovery", ex.ErrorName);
        }
        catch (Exception ex) when (ex.IsRecoverable(cancellationToken))
        {
            // The bus went away; the poll loop notices and reports it.
            LogUnavailable(ex);
        }

        Wake();
    }

    public Task<bool> ConnectAsync(string deviceId, CancellationToken cancellationToken) =>
        StartAsync(deviceId, ConnectDeviceAsync);

    public Task<bool> DisconnectAsync(string deviceId, CancellationToken cancellationToken) =>
        StartAsync(deviceId, async (bus, device, token) =>
        {
            lock (_gate)
            {
                _leftAlone.Add(device.Address);
            }

            await IgnoringAsync(bus.CallAsync(device.Path, DeviceInterface, "Disconnect", ConnectTimeout, token), "org.bluez.Error.NotConnected");
        });

    public Task<bool> ForgetAsync(string deviceId, CancellationToken cancellationToken) =>
        StartAsync(deviceId, async (bus, device, token) =>
        {
            if (_snapshot.AdapterPath is not { } adapter)
            {
                return;
            }

            await bus.RemoveDeviceAsync(adapter, device.Path, token);
            lock (_gate)
            {
                _leftAlone.Remove(device.Address);
                if (string.Equals(_lastConnected, device.Address, StringComparison.OrdinalIgnoreCase))
                {
                    _lastConnected = null;
                }
            }
        });

    /// <summary>
    /// Pairs and keeps the pairing. While the adapter isn't pairable (BlueZ's switch for bonding,
    /// which nothing turns on without a desktop) the kernel pairs without storing a key, and the
    /// speaker is forgotten the moment it disconnects. So the adapter is pairable for exactly this
    /// pairing, and not otherwise: nobody else can pair with the panel.
    /// </summary>
    private async Task PairAsync(IBluezBus bus, BluezDevice device, CancellationToken token)
    {
        var adapter = _snapshot.AdapterPath;
        if (adapter is not null)
        {
            await bus.SetFlagAsync(adapter, AdapterInterface, "Pairable", true, token);
        }

        try
        {
            await IgnoringAsync(bus.CallAsync(device.Path, DeviceInterface, "Pair", PairTimeout, token), "org.bluez.Error.AlreadyExists");
        }
        finally
        {
            if (adapter is not null)
            {
                try
                {
                    // Not the caller's token: a cancelled pairing must still close the window.
                    await bus.SetFlagAsync(adapter, AdapterInterface, "Pairable", false, CancellationToken.None);
                }
                catch (DBusErrorReplyException ex)
                {
                    // Logged, not thrown: the pairing's own outcome is what the panel shows.
                    LogCommandFailed("Pairable", ex.ErrorName);
                }
            }
        }
    }

    private async Task ConnectDeviceAsync(IBluezBus bus, BluezDevice device, CancellationToken token)
    {
        lock (_gate)
        {
            _leftAlone.Remove(device.Address);
        }

        if (!device.Paired)
        {
            // Pairing while a search runs fails on many adapters, so the search ends here.
            lock (_gate)
            {
                _scanUntil = null;
            }

            if (_snapshot is { Discovering: true, AdapterPath: { } adapter })
            {
                await StopDiscoveryAsync(bus, adapter, token);
            }

            await PairAsync(bus, device, token);
        }

        if (!device.Trusted)
        {
            // Trusted devices may reconnect to the Pi by themselves when they are switched on.
            await bus.SetFlagAsync(device.Path, DeviceInterface, "Trusted", true, token);
        }

        await IgnoringAsync(bus.CallAsync(device.Path, DeviceInterface, "Connect", ConnectTimeout, token), "org.bluez.Error.AlreadyConnected");
        lock (_gate)
        {
            _lastConnected = device.Address;
        }

        // The panel plays through one speaker; PipeWire sends the sound to the newest connection.
        // Read afresh: pairing and connecting can take a minute, and other speakers come and go meanwhile.
        var current = BluezMapper.Read(await bus.GetObjectsAsync(token), options.Value.Adapter);
        foreach (var other in current.Devices.Where(d => d.Connected && d.Audio && !string.Equals(d.Address, device.Address, StringComparison.OrdinalIgnoreCase)))
        {
            await IgnoringAsync(bus.CallAsync(other.Path, DeviceInterface, "Disconnect", ConnectTimeout, token), "org.bluez.Error.NotConnected");
        }
    }

    /// <summary>
    /// Marks the device busy, runs <paramref name="work"/> in the background (one piece of work at a
    /// time), and reports any failure on the device.
    /// </summary>
    private Task<bool> StartAsync(string deviceId, Func<IBluezBus, BluezDevice, CancellationToken, Task> work)
    {
        if (Find(deviceId) is not { } device || _bus is not { } bus)
        {
            return Task.FromResult(false);
        }

        lock (_gate)
        {
            if (!_busy.Add(device.Address))
            {
                return Task.FromResult(true);
            }

            _problems.Remove(device.Address);
        }

        Publish(_snapshot);
        _ = Task.Run(async () =>
        {
            try
            {
                await _work.WaitAsync(_stopping);
                try
                {
                    await work(bus, device, _stopping);
                }
                finally
                {
                    _work.Release();
                }
            }
            catch (DBusErrorReplyException ex)
            {
                LogCommandFailed(device.Address, ex.ErrorName);
                SetProblem(device.Address, BluezMapper.Problem(ex.ErrorName, ex.ErrorMessage));
            }
            catch (TimeoutException)
            {
                SetProblem(device.Address, "It didn't answer. Try again.");
            }
            catch (Exception ex) when (ex.IsRecoverable(_stopping))
            {
                LogUnavailable(ex);
                SetProblem(device.Address, "Couldn't connect. Try again.");
            }
            finally
            {
                // Before the device stops showing busy, so what the panel shows next is already saved.
                SaveIfChanged();
                lock (_gate)
                {
                    _busy.Remove(device.Address);
                }

                Wake();
            }
        });
        return Task.FromResult(true);
    }

    /// <summary>
    /// While no speaker is connected, tries the last one quietly in the background: a speaker that is
    /// off or away just doesn't answer. Nothing is tried before a speaker has been connected (the panel
    /// doesn't guess which one is wanted), nor one that was disconnected on purpose.
    /// </summary>
    private void StartReconnect(IBluezBus bus, BluezSnapshot snapshot)
    {
        BluezDevice? last;
        lock (_gate)
        {
            if (_busy.Count > 0 || snapshot.Discovering || snapshot.Devices.Any(d => d.Connected && d.Audio)
                || _lastConnected is not { } address || _leftAlone.Contains(address))
            {
                return;
            }

            last = snapshot.Devices.FirstOrDefault(d => d.Audio && d.Paired && string.Equals(d.Address, address, StringComparison.OrdinalIgnoreCase));
        }

        if (last is null || !_work.Wait(0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await bus.CallAsync(last.Path, DeviceInterface, "Connect", ConnectTimeout, _stopping);
            }
            catch (Exception ex) when (ex is DBusErrorReplyException or TimeoutException)
            {
                // Off or out of range; try again later.
            }
            catch (Exception ex) when (ex.IsRecoverable(_stopping))
            {
                LogUnavailable(ex);
            }
            finally
            {
                _work.Release();
                Wake();
            }
        });
    }

    private static async Task StopDiscoveryAsync(IBluezBus bus, string adapter, CancellationToken token)
    {
        try
        {
            await bus.CallAsync(adapter, AdapterInterface, "StopDiscovery", TimeSpan.FromSeconds(10), token);
        }
        catch (DBusErrorReplyException)
        {
            // Not searching any more (it ended, or another client stopped it): nothing to do.
        }
    }

    private static async Task IgnoringAsync(Task call, string harmlessError)
    {
        try
        {
            await call;
        }
        catch (DBusErrorReplyException ex) when (ex.ErrorName == harmlessError)
        {
        }
    }

    private BluezDevice? Find(string deviceId) =>
        BluetoothState.IsAddress(deviceId)
            ? _snapshot.Devices.FirstOrDefault(d => string.Equals(d.Address, deviceId, StringComparison.OrdinalIgnoreCase))
            : null;

    private void SetProblem(string address, string problem)
    {
        lock (_gate)
        {
            _problems[address] = problem;
        }

        Publish(_snapshot);
    }

    private void Publish(BluezSnapshot snapshot)
    {
        BluetoothState next;
        lock (_gate)
        {
            _snapshot = snapshot;
            next = BluezMapper.State(snapshot, _busy, _problems);
        }

        // Polling rereads everything; only a real change goes out to the panels.
        store.Update(state => Same(state.Bluetooth, next) ? state : state with { Bluetooth = next });
    }

    private static bool Same(BluetoothState a, BluetoothState b) =>
        a.Available == b.Available && a.Scanning == b.Scanning && a.Devices.SequenceEqual(b.Devices);

    private void Wake()
    {
        if (_wake.CurrentCount == 0)
        {
            _wake.Release();
        }
    }

    private void DropBus()
    {
        _bus?.Dispose();
        _bus = null;
        _triedPowerOn = false;
    }

    /// <summary>What <see cref="BluetoothOptions.StateFile"/> holds; addresses only, no names.</summary>
    private sealed record Remembered(string? LastConnected, IReadOnlyList<string>? LeftAlone);

    private string RememberedJson()
    {
        lock (_gate)
        {
            return JsonSerializer.Serialize(new Remembered(_lastConnected, [.. _leftAlone.Order(StringComparer.Ordinal)]));
        }
    }

    private void Load()
    {
        if (options.Value.StateFile is not { Length: > 0 } path)
        {
            return;
        }

        try
        {
            var saved = JsonSerializer.Deserialize<Remembered>(File.ReadAllText(path));
            lock (_gate)
            {
                _lastConnected = saved?.LastConnected is { } last && BluetoothState.IsAddress(last) ? last.ToUpperInvariant() : null;
                _leftAlone.UnionWith((saved?.LeftAlone ?? []).Where(BluetoothState.IsAddress).Select(a => a.ToUpperInvariant()));
            }

            _saved = RememberedJson();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Nothing remembered yet.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LogStateFileUnreadable(ex.GetType().Name);
        }
    }

    private void SaveIfChanged()
    {
        if (options.Value.StateFile is not { Length: > 0 } path)
        {
            return;
        }

        lock (_saveGate)
        {
            var json = RememberedJson();
            if (json == _saved)
            {
                return;
            }

            // Marked saved even if the write fails: it is tried again at the next change, not at every poll.
            _saved = json;
            try
            {
                AtomicFile.Write(path, json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogStateFileFailed(ex.GetType().Name);
            }
        }
    }

    public override void Dispose()
    {
        DropBus();
        _work.Dispose();
        _wake.Dispose();
        base.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bluetooth (BlueZ) is unavailable")]
    private partial void LogUnavailable(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bluetooth: BlueZ (bluetoothd) is not running on the Pi")]
    private partial void LogBluezNotRunning();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bluetooth: BlueZ did not answer a read ({Reason})")]
    private partial void LogReadFailed(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Bluetooth {Target}: BlueZ answered {Error}")]
    private partial void LogCommandFailed(string target, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the Bluetooth state file ({Failure}); no speaker is reconnected until one is chosen")]
    private partial void LogStateFileUnreadable(string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save the Bluetooth state file ({Failure})")]
    private partial void LogStateFileFailed(string failure);
}
