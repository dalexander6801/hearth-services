using Hearth.Domain;

namespace Hearth.Application;

// What the application needs from each integration. A provider also keeps its slice of the
// StateStore current on its own (from an event stream or by polling); these methods are only
// the commands. Each returns false when the target does not exist.

public interface ILightingProvider
{
    Task<bool> SetRoomAsync(string roomId, RoomCommand command, CancellationToken cancellationToken);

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

public interface IClimateProvider
{
    Task SetTargetAsync(double targetF, CancellationToken cancellationToken);
}
