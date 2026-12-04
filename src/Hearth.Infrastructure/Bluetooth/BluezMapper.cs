using Hearth.Domain;

namespace Hearth.Infrastructure.Bluetooth;

/// <summary>One object from BlueZ's object manager: its path and, per interface, the properties the panel reads.</summary>
internal sealed record BluezObject(string Path, IReadOnlyDictionary<string, IReadOnlyDictionary<string, object>> Interfaces);

/// <param name="Nearby">Seen by the current search (BlueZ reports a signal strength only then).</param>
/// <param name="Audio">Something that plays sound: an A2DP sink, or an audio device class or icon.</param>
internal sealed record BluezDevice(string Path, string Address, string Name, bool Paired, bool Trusted, bool Connected, bool Audio, bool Nearby);

/// <param name="AdapterPath">Null when there is no adapter.</param>
internal sealed record BluezSnapshot(string? AdapterPath, bool Powered, bool Discovering, IReadOnlyList<BluezDevice> Devices)
{
    public static BluezSnapshot NoAdapter { get; } = new(null, false, false, []);
}

/// <summary>Turns BlueZ's D-Bus objects into what the panel shows. Pure, so it is tested with fixtures.</summary>
internal static class BluezMapper
{
    public const string AdapterInterface = "org.bluez.Adapter1";
    public const string DeviceInterface = "org.bluez.Device1";

    /// <summary>Advanced Audio Distribution: Audio Sink. Every Bluetooth speaker and headphone has it.</summary>
    private const string A2dpSink = "0000110b-0000-1000-8000-00805f9b34fb";

    /// <summary>The "Audio/Video" major class in the Class of Device field (bits 8 to 12).</summary>
    private const uint AudioVideoMajorClass = 0x04;

    /// <summary>
    /// Reads the adapter called <paramref name="adapter"/> (<c>hci0</c>), or the first one there is,
    /// and the devices under it.
    /// </summary>
    public static BluezSnapshot Read(IEnumerable<BluezObject> objects, string adapter)
    {
        var all = objects.ToList();
        var adapters = all.Where(o => o.Interfaces.ContainsKey(AdapterInterface)).OrderBy(o => o.Path, StringComparer.Ordinal).ToList();
        var chosen = adapters.FirstOrDefault(o => o.Path == $"/org/bluez/{adapter}") ?? adapters.FirstOrDefault();
        if (chosen is null)
        {
            return BluezSnapshot.NoAdapter;
        }

        var properties = chosen.Interfaces[AdapterInterface];
        var devices = all
            .Where(o => o.Path.StartsWith(chosen.Path + "/", StringComparison.Ordinal) && o.Interfaces.ContainsKey(DeviceInterface))
            .Select(o => Device(o.Path, o.Interfaces[DeviceInterface]))
            .OfType<BluezDevice>()
            .ToList();
        return new BluezSnapshot(chosen.Path, Flag(properties, "Powered"), Flag(properties, "Discovering"), devices);
    }

    private static BluezDevice? Device(string path, IReadOnlyDictionary<string, object> properties)
    {
        if (properties.GetValueOrDefault("Address") is not string address)
        {
            return null;
        }

        var paired = Flag(properties, "Paired");
        // A device that never sent its name has an Alias made from its address; only a paired one is worth listing like that.
        var name = properties.GetValueOrDefault("Name") as string
            ?? (paired ? properties.GetValueOrDefault("Alias") as string : null);
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var uuids = properties.GetValueOrDefault("UUIDs") as IReadOnlyList<string> ?? [];
        var audio = uuids.Contains(A2dpSink, StringComparer.OrdinalIgnoreCase)
            || (properties.GetValueOrDefault("Icon") as string)?.StartsWith("audio-", StringComparison.Ordinal) == true
            || (properties.GetValueOrDefault("Class") is uint deviceClass && ((deviceClass >> 8) & 0x1F) == AudioVideoMajorClass);
        return new BluezDevice(
            path,
            address.ToUpperInvariant(),
            name.Trim(),
            paired,
            Flag(properties, "Trusted"),
            Flag(properties, "Connected"),
            audio,
            properties.ContainsKey("RSSI"));
    }

    /// <summary>
    /// What the panel lists: audio devices that are paired or connected, the ones the current search
    /// found, and any the panel is working on or has a problem to report about.
    /// </summary>
    public static BluetoothState State(BluezSnapshot snapshot, IReadOnlySet<string> busy, IReadOnlyDictionary<string, string> problems)
    {
        if (snapshot.AdapterPath is null)
        {
            return new BluetoothState(false, false, []);
        }

        var devices = snapshot.Devices
            .Where(d => d.Audio && (d.Paired || d.Connected || (snapshot.Discovering && d.Nearby) || busy.Contains(d.Address) || problems.ContainsKey(d.Address)))
            .Select(d => new BluetoothDevice(d.Address, d.Name, d.Paired, d.Connected, busy.Contains(d.Address), problems.GetValueOrDefault(d.Address)));
        return new BluetoothState(snapshot.Powered, snapshot.Discovering, BluetoothState.Ordered(devices));
    }

    /// <summary>
    /// A BlueZ error reply, in words for the panel. Since 5.65 BlueZ explains a failed connection with a
    /// code in the message (<c>br-connection-page-timeout</c>, sometimes under NotAvailable or InProgress
    /// rather than Failed); older versions send the system's error text ("Host is down").
    /// </summary>
    public static string Problem(string errorName, string? message)
    {
        var detail = message ?? "";
        if (Mentions(detail, "profile-unavailable", "Protocol not available"))
        {
            // No A2DP source to connect to: the kiosk session's PipeWire is not running on the Pi.
            return "It answered, but the panel's sound service isn't running.";
        }

        if (Mentions(detail, "key-missing"))
        {
            return "It no longer knows the panel. Forget it, then pair again.";
        }

        if (Mentions(detail, "adapter-not-powered"))
        {
            return "The panel's Bluetooth is switched off.";
        }

        if (Mentions(detail, "not-supported"))
        {
            return "It can't play sound from the panel.";
        }

        if (errorName == "org.bluez.Error.InProgress" || Mentions(detail, "connection-busy"))
        {
            return "Still connecting…";
        }

        if (Mentions(detail, "Host is down", "Page Timeout", "page-timeout", "refused", "abort-by-remote", "timed out"))
        {
            return "Couldn't reach it. Is it on and nearby?";
        }

        return errorName switch
        {
            "org.bluez.Error.AuthenticationFailed" or "org.bluez.Error.AuthenticationRejected"
                or "org.bluez.Error.AuthenticationCanceled" or "org.bluez.Error.AuthenticationTimeout"
                => "Pairing failed. Put the speaker in pairing mode and try again.",
            "org.bluez.Error.ConnectionAttemptFailed" or "org.bluez.Error.PageTimeout"
                => "Couldn't reach it. Is it on and nearby?",
            "org.bluez.Error.DoesNotExist" or "org.freedesktop.DBus.Error.UnknownObject"
                => "It's out of range now. Search again.",
            "org.freedesktop.DBus.Error.AccessDenied"
                => "The panel isn't allowed to use Bluetooth.",
            "org.freedesktop.DBus.Error.NoReply" or "org.freedesktop.DBus.Error.Timeout"
                => "It didn't answer. Try again.",
            _ => "Couldn't connect. Try again.",
        };
    }

    private static bool Mentions(string text, params string[] phrases) =>
        phrases.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));

    private static bool Flag(IReadOnlyDictionary<string, object> properties, string name) =>
        properties.GetValueOrDefault(name) is true;
}
