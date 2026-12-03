using Hearth.Domain;

namespace Hearth.Application;

// What the application needs from each integration. A provider also keeps its slice of the
// StateStore current on its own (from an event stream or by polling); these methods are only
// the commands. Each returns false when the target does not exist.

public interface ILightingProvider
{
    Task<bool> SetRoomAsync(string roomId, RoomCommand command, CancellationToken cancellationToken);

    Task<bool> SetLightAsync(string lightId, LightCommand command, CancellationToken cancellationToken);

    Task SetAllAsync(bool on, CancellationToken cancellationToken);
}

public interface IPlugProvider
{
    Task<bool> SetAsync(string plugId, bool on, CancellationToken cancellationToken);

    Task SetAllAsync(bool on, CancellationToken cancellationToken);
}

public interface IMediaProvider
{
    Task ControlAsync(MediaAction action, CancellationToken cancellationToken);

    Task SetVolumeAsync(int volume, CancellationToken cancellationToken);

    Task<bool> TransferAsync(string deviceId, CancellationToken cancellationToken);
}

/// <summary>
/// The panel's own Bluetooth speakers. Pairing and connecting take seconds, so the device commands
/// only start the work: the device shows as busy, then connected or with a problem, through the state.
/// </summary>
public interface IBluetoothProvider
{
    /// <summary>Starts looking for nearby devices for <see cref="BluetoothState.ScanLength"/>, or stops.</summary>
    Task ScanAsync(bool on, CancellationToken cancellationToken);

    /// <summary>Pairs first when needed, then connects; other speakers are disconnected, since the panel plays through one.</summary>
    Task<bool> ConnectAsync(string deviceId, CancellationToken cancellationToken);

    Task<bool> DisconnectAsync(string deviceId, CancellationToken cancellationToken);

    /// <summary>Removes the pairing.</summary>
    Task<bool> ForgetAsync(string deviceId, CancellationToken cancellationToken);
}

public interface IClimateProvider
{
    Task SetTargetAsync(double targetF, CancellationToken cancellationToken);
}
