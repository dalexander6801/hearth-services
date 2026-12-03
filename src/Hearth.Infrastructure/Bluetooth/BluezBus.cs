using Tmds.DBus.Protocol;

namespace Hearth.Infrastructure.Bluetooth;

/// <summary>The few BlueZ calls the panel makes. An interface so the adapter's logic is tested without a Pi.</summary>
internal interface IBluezBus : IDisposable
{
    Task<IReadOnlyList<BluezObject>> GetObjectsAsync(CancellationToken cancellationToken);

    /// <summary>A method that takes no arguments: StartDiscovery, StopDiscovery, Pair, Connect, Disconnect.</summary>
    Task CallAsync(string path, string @interface, string member, TimeSpan timeout, CancellationToken cancellationToken);

    Task SetFlagAsync(string path, string @interface, string property, bool value, CancellationToken cancellationToken);

    Task RemoveDeviceAsync(string adapterPath, string devicePath, CancellationToken cancellationToken);
}

/// <summary>
/// BlueZ on the system bus, over D-Bus. In the container the bus is the host's, through the socket
/// that deploy/docker-compose.yml mounts. BlueZ's default bus policy lets any user call it, and
/// pairing without an agent is "Just Works" (no PIN), which is what speakers use.
/// </summary>
internal sealed class BluezBus : IBluezBus
{
    private const string Service = "org.bluez";
    private static readonly TimeSpan QuickCall = TimeSpan.FromSeconds(10);

    private readonly DBusConnection _connection;

    private BluezBus(DBusConnection connection) => _connection = connection;

    public static async Task<IBluezBus> ConnectAsync(string address, CancellationToken cancellationToken)
    {
        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(QuickCall, cancellationToken);
            return new BluezBus(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void Dispose() => _connection.Dispose();

    public Task<IReadOnlyList<BluezObject>> GetObjectsAsync(CancellationToken cancellationToken) =>
        _connection.CallMethodAsync<IReadOnlyList<BluezObject>>(Call("/", "org.freedesktop.DBus.ObjectManager", "GetManagedObjects"), static (message, _) => ReadObjects(message))
            .WaitAsync(QuickCall, cancellationToken);

    public Task CallAsync(string path, string @interface, string member, TimeSpan timeout, CancellationToken cancellationToken) =>
        _connection.CallMethodAsync(Call(path, @interface, member)).WaitAsync(timeout, cancellationToken);

    public Task SetFlagAsync(string path, string @interface, string property, bool value, CancellationToken cancellationToken) =>
        _connection.CallMethodAsync(SetFlag(path, @interface, property, value)).WaitAsync(QuickCall, cancellationToken);

    public Task RemoveDeviceAsync(string adapterPath, string devicePath, CancellationToken cancellationToken) =>
        _connection.CallMethodAsync(RemoveDevice(adapterPath, devicePath)).WaitAsync(QuickCall, cancellationToken);

    private MessageBuffer Call(string path, string @interface, string member)
    {
        var writer = _connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination: Service, path: path, @interface: @interface, member: member);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private MessageBuffer SetFlag(string path, string @interface, string property, bool value)
    {
        var writer = _connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination: Service, path: path, @interface: "org.freedesktop.DBus.Properties", member: "Set", signature: "ssv");
            writer.WriteString(@interface);
            writer.WriteString(property);
            writer.WriteVariantBool(value);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private MessageBuffer RemoveDevice(string adapterPath, string devicePath)
    {
        var writer = _connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination: Service, path: adapterPath, @interface: BluezMapper.AdapterInterface, member: "RemoveDevice", signature: "o");
            writer.WriteObjectPath(devicePath);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>Reads GetManagedObjects' <c>a{oa{sa{sv}}}</c>, keeping only the properties <see cref="BluezMapper"/> uses.</summary>
    private static List<BluezObject> ReadObjects(Message message)
    {
        var reader = message.GetBodyReader();
        var objects = new List<BluezObject>();
        var objectsEnd = reader.ReadDictionaryStart();
        while (reader.HasNext(objectsEnd))
        {
            var path = reader.ReadObjectPathAsString();
            var interfaces = new Dictionary<string, IReadOnlyDictionary<string, object>>();
            var interfacesEnd = reader.ReadDictionaryStart();
            while (reader.HasNext(interfacesEnd))
            {
                var name = reader.ReadString();
                var properties = new Dictionary<string, object>();
                var propertiesEnd = reader.ReadDictionaryStart();
                while (reader.HasNext(propertiesEnd))
                {
                    var key = reader.ReadString();
                    var value = reader.ReadVariantValue();
                    if (Simplify(key, value) is { } simple)
                    {
                        properties[key] = simple;
                    }
                }

                interfaces[name] = properties;
            }

            objects.Add(new BluezObject(path, interfaces));
        }

        return objects;
    }

    private static object? Simplify(string key, VariantValue value) => (key, value.Type) switch
    {
        ("Address" or "Name" or "Alias" or "Icon", VariantValueType.String) => value.GetString(),
        ("Paired" or "Trusted" or "Connected" or "Powered" or "Discovering", VariantValueType.Bool) => value.GetBool(),
        ("RSSI", VariantValueType.Int16) => (int)value.GetInt16(),
        ("Class", VariantValueType.UInt32) => value.GetUInt32(),
        ("UUIDs", VariantValueType.Array) => value.GetArray<string>(),
        _ => null,
    };
}
