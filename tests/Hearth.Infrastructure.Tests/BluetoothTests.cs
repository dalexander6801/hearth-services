using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Bluetooth;
using Hearth.Infrastructure.Simulated;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tmds.DBus.Protocol;

namespace Hearth.Infrastructure.Tests;

public class BluezMapperTests
{
    private const string Adapter = "/org/bluez/hci0";
    private const string A2dpSink = "0000110b-0000-1000-8000-00805f9b34fb";

    internal static BluezObject AdapterObject(bool powered = true, bool discovering = false) =>
        new(Adapter, new Dictionary<string, IReadOnlyDictionary<string, object>>
        {
            [BluezMapper.AdapterInterface] = new Dictionary<string, object> { ["Powered"] = powered, ["Discovering"] = discovering },
        });

    internal static BluezObject DeviceObject(string address, string? name, bool paired = false, bool connected = false, bool trusted = false, bool nearby = false, string[]? uuids = null, uint? deviceClass = null, string adapter = Adapter)
    {
        var properties = new Dictionary<string, object>
        {
            ["Address"] = address,
            ["Alias"] = name ?? address.Replace(':', '-'),
            ["Paired"] = paired,
            ["Trusted"] = trusted,
            ["Connected"] = connected,
            ["UUIDs"] = uuids ?? [A2dpSink],
        };
        if (name is not null)
        {
            properties["Name"] = name;
        }

        if (nearby)
        {
            properties["RSSI"] = -60;
        }

        if (deviceClass is { } c)
        {
            properties["Class"] = c;
        }

        return new BluezObject($"{adapter}/dev_{address.Replace(':', '_')}", new Dictionary<string, IReadOnlyDictionary<string, object>>
        {
            [BluezMapper.DeviceInterface] = properties,
        });
    }

    [Fact]
    public void Reads_the_adapter_and_its_audio_devices()
    {
        var snapshot = BluezMapper.Read(
        [
            AdapterObject(discovering: true),
            DeviceObject("aa:bb:cc:00:00:01", "Speaker", paired: true, connected: true, trusted: true),
            DeviceObject("AA:BB:CC:00:00:02", "Keyboard", uuids: ["00001124-0000-1000-8000-00805f9b34fb"]),
            DeviceObject("AA:BB:CC:00:00:03", "Old radio", uuids: [], deviceClass: 0x240404),
            DeviceObject("AA:BB:CC:00:00:04", null, nearby: true),
            DeviceObject("AA:BB:CC:00:00:05", "Other adapter's", adapter: "/org/bluez/hci1"),
        ], "hci0");

        snapshot.AdapterPath.ShouldBe(Adapter);
        snapshot.Powered.ShouldBeTrue();
        snapshot.Discovering.ShouldBeTrue();
        snapshot.Devices.Select(d => (d.Address, d.Name, d.Audio)).ShouldBe(
        [
            ("AA:BB:CC:00:00:01", "Speaker", true),
            ("AA:BB:CC:00:00:02", "Keyboard", false),
            ("AA:BB:CC:00:00:03", "Old radio", true),
        ]);
        snapshot.Devices[0].Path.ShouldBe("/org/bluez/hci0/dev_aa_bb_cc_00_00_01");
    }

    [Fact]
    public void Falls_back_to_the_first_adapter_and_reports_none_when_there_is_none()
    {
        BluezMapper.Read([AdapterObject()], "hci7").AdapterPath.ShouldBe(Adapter);
        BluezMapper.Read([], "hci0").ShouldBe(BluezSnapshot.NoAdapter);
        BluezMapper.State(BluezSnapshot.NoAdapter, new HashSet<string>(), new Dictionary<string, string>()).ShouldBe(new BluetoothState(false, false, []));
    }

    [Fact]
    public void Lists_paired_devices_always_and_new_ones_only_while_a_search_sees_them()
    {
        BluezObject[] objects =
        [
            DeviceObject("AA:BB:CC:00:00:01", "Bedroom", paired: true),
            DeviceObject("AA:BB:CC:00:00:02", "Attic", connected: true, paired: true),
            DeviceObject("AA:BB:CC:00:00:03", "Nearby", nearby: true),
            DeviceObject("AA:BB:CC:00:00:04", "Seen an hour ago"),
            DeviceObject("AA:BB:CC:00:00:05", "Keyboard", paired: true, uuids: ["00001124-0000-1000-8000-00805f9b34fb"]),
        ];
        var none = new HashSet<string>();
        var noProblems = new Dictionary<string, string>();

        var searching = BluezMapper.State(BluezMapper.Read([AdapterObject(discovering: true), .. objects], "hci0"), none, noProblems);
        var idle = BluezMapper.State(BluezMapper.Read([AdapterObject(), .. objects], "hci0"), none, noProblems);

        searching.Scanning.ShouldBeTrue();
        searching.Devices.Select(d => d.Name).ShouldBe(["Attic", "Bedroom", "Nearby"]);
        idle.Devices.Select(d => d.Name).ShouldBe(["Attic", "Bedroom"]);
    }

    [Fact]
    public void Keeps_a_device_the_panel_is_working_on_and_shows_its_problem()
    {
        var snapshot = BluezMapper.Read([AdapterObject(), DeviceObject("AA:BB:CC:00:00:03", "New one")], "hci0");

        var state = BluezMapper.State(snapshot, new HashSet<string> { "AA:BB:CC:00:00:03" }, new Dictionary<string, string> { ["AA:BB:CC:00:00:03"] = "Nope" });

        state.Devices.ShouldBe([new BluetoothDevice("AA:BB:CC:00:00:03", "New one", false, false, true, "Nope")]);
    }

    [Fact]
    public void A_powered_off_adapter_is_not_available()
    {
        BluezMapper.State(BluezMapper.Read([AdapterObject(powered: false)], "hci0"), new HashSet<string>(), new Dictionary<string, string>())
            .Available.ShouldBeFalse();
    }

    [Theory]
    [InlineData("org.bluez.Error.AuthenticationFailed", null, "Pairing failed")]
    [InlineData("org.bluez.Error.AuthenticationRejected", "Authentication Rejected", "Pairing failed")]
    // BlueZ before 5.65: the system's error text.
    [InlineData("org.bluez.Error.Failed", "Host is down", "Couldn't reach it")]
    [InlineData("org.bluez.Error.Failed", "Connection refused", "Couldn't reach it")]
    // BlueZ 5.65 and later (Raspberry Pi OS Bookworm has 5.66): a code in the message.
    [InlineData("org.bluez.Error.Failed", "br-connection-page-timeout", "Couldn't reach it")]
    [InlineData("org.bluez.Error.Failed", "br-connection-refused", "Couldn't reach it")]
    [InlineData("org.bluez.Error.Failed", "br-connection-abort-by-remote", "Couldn't reach it")]
    [InlineData("org.bluez.Error.Failed", "br-connection-profile-unavailable", "sound service")]
    [InlineData("org.bluez.Error.NotAvailable", "br-connection-profile-unavailable", "sound service")]
    [InlineData("org.bluez.Error.InProgress", "br-connection-busy", "Still connecting")]
    [InlineData("org.bluez.Error.InProgress", "In Progress", "Still connecting")]
    [InlineData("org.bluez.Error.Failed", "br-connection-key-missing", "pair again")]
    [InlineData("org.bluez.Error.NotReady", "br-connection-adapter-not-powered", "switched off")]
    [InlineData("org.bluez.Error.Failed", "br-connection-not-supported", "can't play sound")]
    [InlineData("org.freedesktop.DBus.Error.AccessDenied", null, "isn't allowed")]
    [InlineData("org.bluez.Error.Failed", "br-connection-unknown", "Couldn't connect")]
    [InlineData("org.bluez.Error.Whatever", "x", "Couldn't connect")]
    public void Explains_BlueZ_errors_in_words(string error, string? message, string expected)
    {
        BluezMapper.Problem(error, message).ShouldContain(expected);
    }

    [Theory]
    [InlineData("AA:BB:CC:DD:EE:FF", true)]
    [InlineData("aa:bb:cc:dd:ee:0f", true)]
    [InlineData("AA:BB:CC:DD:EE", false)]
    [InlineData("AA:BB:CC:DD:EE:FG", false)]
    [InlineData("../../org/bluez", false)]
    public void Only_a_Bluetooth_address_is_a_device_id(string id, bool valid)
    {
        BluetoothState.IsAddress(id).ShouldBe(valid);
    }
}

public sealed class BluezBluetoothTests : IAsyncLifetime
{
    private const string Speaker = "AA:BB:CC:00:00:01";
    private const string Other = "AA:BB:CC:00:00:02";

    private readonly StateStore _store = new();
    private readonly FakeBluez _bus = new();
    private readonly BluezBluetooth _bluetooth;
    private int _connects;

    public BluezBluetoothTests()
    {
        _bluetooth = Create(new BluetoothOptions { Enabled = true });
    }

    private BluezBluetooth Create(BluetoothOptions options) =>
        new(_store, new IntegrationRegistry(_store), Options.Create(options), TimeProvider.System, NullLogger<BluezBluetooth>.Instance)
        {
            ConnectBus = _ =>
            {
                Interlocked.Increment(ref _connects);
                return Task.FromResult<IBluezBus>(_bus);
            },
            FastPoll = TimeSpan.FromMilliseconds(20),
            SlowPoll = TimeSpan.FromMilliseconds(50),
            RetryDelay = TimeSpan.FromMilliseconds(50),
            ReconnectEvery = TimeSpan.FromHours(1),
            ReconnectAfterStart = TimeSpan.FromHours(1),
        };

    private Integration BluetoothHealth => _store.Current.System.Integrations.Single(i => i.Id == "bluetooth");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _bluetooth.StopAsync(CancellationToken.None);
        _bluetooth.Dispose();
    }

    private async Task StartAsync()
    {
        await _bluetooth.StartAsync(Ct);
        await EventuallyAsync(() => _store.Current.Bluetooth.Available);
    }

    private BluetoothDevice? Device(string id) => _store.Current.Bluetooth.Devices.FirstOrDefault(d => d.Id == id);

    [Fact]
    public async Task Pairing_a_new_speaker_trusts_it_connects_it_and_disconnects_the_other_one()
    {
        _bus.Add(Other, "Old speaker", paired: true, connected: true, trusted: true);
        _bus.Add(Speaker, "New speaker", nearby: true);
        _bus.Discovering = true;
        await StartAsync();

        (await _bluetooth.ConnectAsync(Speaker, Ct)).ShouldBeTrue();
        await EventuallyAsync(() => Device(Speaker) is { Connected: true, Busy: false });

        _bus.Calls.ShouldBe(
        [
            "StopDiscovery /org/bluez/hci0",
            // Pairable only for the pairing itself: without it BlueZ keeps no key, and the speaker
            // is forgotten when it disconnects.
            "Pairable=True /org/bluez/hci0",
            $"Pair {FakeBluez.PathOf(Speaker)}",
            "Pairable=False /org/bluez/hci0",
            $"Trusted=True {FakeBluez.PathOf(Speaker)}",
            $"Connect {FakeBluez.PathOf(Speaker)}",
            $"Disconnect {FakeBluez.PathOf(Other)}",
        ]);
        Device(Speaker).ShouldBe(new BluetoothDevice(Speaker, "New speaker", true, true, false, null));
        Device(Other)!.Connected.ShouldBeFalse();
    }

    [Fact]
    public async Task A_failed_pairing_still_leaves_the_panel_unpairable()
    {
        _bus.Add(Speaker, "New speaker", nearby: true);
        _bus.Fail("Pair", new DBusErrorReplyException("org.bluez.Error.AuthenticationFailed", "Authentication Failed"));
        await StartAsync();

        await _bluetooth.ConnectAsync(Speaker, Ct);
        await EventuallyAsync(() => Device(Speaker)?.Problem is not null);

        _bus.Calls.ShouldBe(
        [
            "Pairable=True /org/bluez/hci0",
            $"Pair {FakeBluez.PathOf(Speaker)}",
            "Pairable=False /org/bluez/hci0",
        ]);
    }

    [Fact]
    public async Task Shows_the_device_busy_while_it_connects()
    {
        _bus.Add(Speaker, "Speaker", paired: true, trusted: true);
        var release = _bus.Hold("Connect");
        await StartAsync();

        await _bluetooth.ConnectAsync(Speaker, Ct);
        await EventuallyAsync(() => Device(Speaker)?.Busy == true);
        release.SetResult();

        await EventuallyAsync(() => Device(Speaker) is { Busy: false, Connected: true });
    }

    [Fact]
    public async Task A_failure_shows_on_the_device_until_the_next_attempt()
    {
        _bus.Add(Speaker, "Speaker", paired: true, trusted: true);
        _bus.Fail("Connect", new DBusErrorReplyException("org.bluez.Error.Failed", "Host is down"));
        await StartAsync();

        await _bluetooth.ConnectAsync(Speaker, Ct);
        await EventuallyAsync(() => Device(Speaker)?.Problem is not null);
        Device(Speaker)!.Problem!.ShouldContain("Couldn't reach it");
        Device(Speaker)!.Busy.ShouldBeFalse();

        _bus.Fail("Connect", null);
        await _bluetooth.ConnectAsync(Speaker, Ct);
        await EventuallyAsync(() => Device(Speaker) is { Connected: true, Problem: null });
    }

    [Fact]
    public async Task Unknown_or_malformed_ids_are_not_found()
    {
        _bus.Add(Speaker, "Speaker", paired: true);
        await StartAsync();

        (await _bluetooth.ConnectAsync("AA:BB:CC:99:99:99", Ct)).ShouldBeFalse();
        (await _bluetooth.DisconnectAsync("../../hci0", Ct)).ShouldBeFalse();
        (await _bluetooth.ForgetAsync("nope", Ct)).ShouldBeFalse();
        _bus.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Forgetting_removes_the_pairing()
    {
        _bus.Add(Speaker, "Speaker", paired: true);
        await StartAsync();

        (await _bluetooth.ForgetAsync(Speaker, Ct)).ShouldBeTrue();

        await EventuallyAsync(() => Device(Speaker) is null);
        _bus.Calls.ShouldBe([$"RemoveDevice {FakeBluez.PathOf(Speaker)}"]);
    }

    [Fact]
    public async Task A_search_stops_by_itself()
    {
        _bluetooth.ScanLength = TimeSpan.FromMilliseconds(100);
        await StartAsync();

        await _bluetooth.ScanAsync(true, Ct);
        await EventuallyAsync(() => _store.Current.Bluetooth.Scanning);
        await EventuallyAsync(() => !_store.Current.Bluetooth.Scanning);

        _bus.Calls.ShouldBe(["StartDiscovery /org/bluez/hci0", "StopDiscovery /org/bluez/hci0"]);
    }

    [Fact]
    public async Task Reconnects_the_last_speaker_by_itself_but_not_one_disconnected_on_purpose()
    {
        _bluetooth.ReconnectEvery = TimeSpan.FromMilliseconds(30);
        _bluetooth.ReconnectAfterStart = TimeSpan.Zero;
        _bus.Add(Speaker, "Speaker", paired: true, trusted: true);
        _bus.Add(Other, "Other", paired: true, trusted: true);
        await StartAsync();

        // None chosen yet: the panel doesn't guess which speaker is wanted.
        await Task.Delay(200, Ct);
        _bus.IsConnected(Speaker).ShouldBeFalse();
        _bus.IsConnected(Other).ShouldBeFalse();

        await _bluetooth.ConnectAsync(Speaker, Ct);
        await EventuallyAsync(() => Device(Speaker) is { Connected: true, Busy: false });

        // It goes out of range, then comes back.
        _bus.Add(Speaker, "Speaker", paired: true, trusted: true);
        await EventuallyAsync(() => _bus.Calls.Count(c => c == $"Connect {FakeBluez.PathOf(Speaker)}") == 2);
        await EventuallyAsync(() => Device(Speaker)?.Connected == true);
        _bus.IsConnected(Other).ShouldBeFalse();

        await _bluetooth.DisconnectAsync(Speaker, Ct);
        await EventuallyAsync(() => Device(Speaker) is { Connected: false, Busy: false });
        await Task.Delay(200, Ct);
        _bus.IsConnected(Speaker).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remembers_which_speaker_to_reconnect_across_a_restart(bool disconnectedOnPurpose)
    {
        var file = Path.Combine(Path.GetTempPath(), $"hearth-bluetooth-{Guid.NewGuid():N}.json");
        try
        {
            _bus.Add(Speaker, "Speaker", paired: true, trusted: true);
            _bus.Add(Other, "Other", paired: true, trusted: true);
            var options = new BluetoothOptions { Enabled = true, StateFile = file };

            var before = Create(options);
            await before.StartAsync(Ct);
            await EventuallyAsync(() => Device(Speaker) is not null);
            await before.ConnectAsync(Speaker, Ct);
            await EventuallyAsync(() => Device(Speaker) is { Connected: true, Busy: false });
            if (disconnectedOnPurpose)
            {
                await before.DisconnectAsync(Speaker, Ct);
                await EventuallyAsync(() => Device(Speaker) is { Connected: false, Busy: false });
            }

            await before.StopAsync(CancellationToken.None);
            before.Dispose();

            // The panel restarts; the speaker lost its connection meanwhile.
            _bus.Add(Speaker, "Speaker", paired: true, trusted: true);
            var after = Create(options);
            after.ReconnectAfterStart = TimeSpan.Zero;
            after.ReconnectEvery = TimeSpan.FromMilliseconds(30);
            await after.StartAsync(Ct);
            try
            {
                if (disconnectedOnPurpose)
                {
                    await Task.Delay(300, Ct);
                    _bus.IsConnected(Speaker).ShouldBeFalse();
                }
                else
                {
                    await EventuallyAsync(() => _bus.IsConnected(Speaker));
                }

                _bus.IsConnected(Other).ShouldBeFalse();
            }
            finally
            {
                await after.StopAsync(CancellationToken.None);
                after.Dispose();
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_stopped_BlueZ_is_reported_and_picked_up_again_on_the_same_bus()
    {
        _bus.Add(Speaker, "Speaker", paired: true);
        await StartAsync();

        _bus.FailReads(new DBusErrorReplyException("org.freedesktop.DBus.Error.ServiceUnknown", "The name is not activatable"));
        await EventuallyAsync(() => !_store.Current.Bluetooth.Available);
        BluetoothHealth.Detail.ShouldBe("The Pi's Bluetooth service isn't running");

        _bus.FailReads(null);
        await EventuallyAsync(() => _store.Current.Bluetooth.Available && Device(Speaker) is not null);
        _connects.ShouldBe(1);
    }

    [Fact]
    public async Task A_slow_read_keeps_what_the_panel_shows()
    {
        _bus.Add(Speaker, "Speaker", paired: true);
        await StartAsync();

        _bus.FailReads(new TimeoutException());
        await EventuallyAsync(() => BluetoothHealth.Status == IntegrationStatus.Degraded);
        _store.Current.Bluetooth.Available.ShouldBeTrue();
        Device(Speaker).ShouldNotBeNull();

        _bus.FailReads(null);
        await EventuallyAsync(() => BluetoothHealth.Status == IntegrationStatus.Ok);
        _connects.ShouldBe(1);
    }

    [Fact]
    public async Task Without_the_Bluetooth_service_the_panel_shows_none()
    {
        _bluetooth.ConnectBus = _ => throw new DBusConnectionException("No such file");
        await _bluetooth.StartAsync(Ct);

        await EventuallyAsync(() => _store.Current.System.Integrations.Any(i => i.Id == "bluetooth" && i.Status == IntegrationStatus.Offline && i.Detail!.Contains("Can't reach", StringComparison.Ordinal)));
        _store.Current.Bluetooth.Available.ShouldBeFalse();
    }

    internal static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition never became true.");
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>A BlueZ with one adapter, whose devices behave like the real ones when called.</summary>
    private sealed class FakeBluez : IBluezBus
    {
        private const string AdapterPath = "/org/bluez/hci0";
        private readonly Lock _gate = new();
        private readonly Dictionary<string, (string Name, bool Paired, bool Connected, bool Trusted, bool Nearby)> _devices = [];
        private readonly Dictionary<string, Exception?> _failures = [];
        private readonly Dictionary<string, TaskCompletionSource> _holds = [];
        private readonly List<string> _calls = [];
        private Exception? _readFailure;

        public bool Discovering { get; set; }

        public bool IsConnected(string address)
        {
            lock (_gate)
            {
                return _devices.TryGetValue(address, out var device) && device.Connected;
            }
        }

        /// <summary>Makes every read of BlueZ's objects fail with <paramref name="exception"/>, or work again with null.</summary>
        public void FailReads(Exception? exception)
        {
            lock (_gate)
            {
                _readFailure = exception;
            }
        }

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_gate)
                {
                    return [.. _calls];
                }
            }
        }

        public static string PathOf(string address) => $"{AdapterPath}/dev_{address.Replace(':', '_')}";

        public void Add(string address, string name, bool paired = false, bool connected = false, bool trusted = false, bool nearby = false)
        {
            lock (_gate)
            {
                _devices[address] = (name, paired, connected, trusted, nearby);
            }
        }

        public void Fail(string member, Exception? exception)
        {
            lock (_gate)
            {
                _failures[member] = exception;
            }
        }

        public TaskCompletionSource Hold(string member)
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _holds[member] = hold;
            }

            return hold;
        }

        public Task<IReadOnlyList<BluezObject>> GetObjectsAsync(CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_readFailure is { } failure)
                {
                    return Task.FromException<IReadOnlyList<BluezObject>>(failure);
                }

                IReadOnlyList<BluezObject> objects =
                [
                    BluezMapperTests.AdapterObject(discovering: Discovering),
                    .. _devices.Select(d => BluezMapperTests.DeviceObject(d.Key, d.Value.Name, d.Value.Paired, d.Value.Connected, d.Value.Trusted, d.Value.Nearby)),
                ];
                return Task.FromResult(objects);
            }
        }

        public async Task CallAsync(string path, string @interface, string member, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Task? hold;
            lock (_gate)
            {
                _calls.Add($"{member} {path}");
                hold = _holds.GetValueOrDefault(member)?.Task;
                if (_failures.GetValueOrDefault(member) is { } failure)
                {
                    throw failure;
                }
            }

            if (hold is not null)
            {
                await hold.WaitAsync(cancellationToken);
            }

            lock (_gate)
            {
                var address = _devices.Keys.FirstOrDefault(a => PathOf(a) == path);
                switch (member)
                {
                    case "StartDiscovery":
                        Discovering = true;
                        break;
                    case "StopDiscovery":
                        Discovering = false;
                        break;
                    case "Pair" when address is not null:
                        _devices[address] = _devices[address] with { Paired = true };
                        break;
                    case "Connect" when address is not null:
                        _devices[address] = _devices[address] with { Connected = true };
                        break;
                    case "Disconnect" when address is not null:
                        _devices[address] = _devices[address] with { Connected = false };
                        break;
                }
            }
        }

        public Task SetFlagAsync(string path, string @interface, string property, bool value, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _calls.Add($"{property}={value} {path}");
                var address = _devices.Keys.FirstOrDefault(a => PathOf(a) == path);
                if (address is not null && property == "Trusted")
                {
                    _devices[address] = _devices[address] with { Trusted = value };
                }
            }

            return Task.CompletedTask;
        }

        public Task RemoveDeviceAsync(string adapterPath, string devicePath, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _calls.Add($"RemoveDevice {devicePath}");
                _devices.Remove(_devices.Keys.First(a => PathOf(a) == devicePath));
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}

public sealed class SimulatedBluetoothTests : IAsyncLifetime
{
    private readonly StateStore _store = new();
    private readonly SimulatedBluetooth _bluetooth;

    public SimulatedBluetoothTests()
    {
        _bluetooth = new SimulatedBluetooth(_store, new IntegrationRegistry(_store), TimeProvider.System)
        {
            Step = TimeSpan.FromMilliseconds(20),
            ScanLength = TimeSpan.FromMilliseconds(200),
        };
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _bluetooth.StartAsync(Ct);

    public async ValueTask DisposeAsync()
    {
        await _bluetooth.StopAsync(CancellationToken.None);
        _bluetooth.Dispose();
    }

    private IReadOnlyList<BluetoothDevice> Devices => _store.Current.Bluetooth.Devices;

    [Fact]
    public async Task A_search_finds_speakers_and_they_go_again_when_it_ends()
    {
        var paired = Devices.Count;

        await _bluetooth.ScanAsync(true, Ct);
        _store.Current.Bluetooth.Scanning.ShouldBeTrue();
        await BluezBluetoothTests.EventuallyAsync(() => Devices.Count > paired);
        await BluezBluetoothTests.EventuallyAsync(() => !_store.Current.Bluetooth.Scanning);

        Devices.Count.ShouldBe(paired);
    }

    [Fact]
    public async Task Connecting_pairs_and_keeps_one_speaker_connected()
    {
        await _bluetooth.ScanAsync(true, Ct);
        await BluezBluetoothTests.EventuallyAsync(() => Devices.Any(d => !d.Paired));
        var first = Devices.First(d => d.Paired).Id;
        var found = Devices.First(d => !d.Paired).Id;

        (await _bluetooth.ConnectAsync(first, Ct)).ShouldBeTrue();
        await BluezBluetoothTests.EventuallyAsync(() => Devices.Single(d => d.Id == first).Connected);
        (await _bluetooth.ConnectAsync(found, Ct)).ShouldBeTrue();
        Devices.Single(d => d.Id == found).Busy.ShouldBeTrue();
        await BluezBluetoothTests.EventuallyAsync(() => Devices.Single(d => d.Id == found) is { Connected: true, Paired: true, Busy: false });

        Devices.Count(d => d.Connected).ShouldBe(1);
        Devices[0].Id.ShouldBe(found);
    }

    [Fact]
    public async Task Forgetting_a_paired_speaker_removes_it()
    {
        var id = Devices[0].Id;

        (await _bluetooth.ForgetAsync(id, Ct)).ShouldBeTrue();
        (await _bluetooth.ConnectAsync("02:00:00:00:99:99", Ct)).ShouldBeFalse();

        Devices.ShouldNotContain(d => d.Id == id);
    }
}
