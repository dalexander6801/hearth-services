using Hearth.Application;
using Hearth.Domain;
using Microsoft.AspNetCore.SignalR;

namespace Hearth.Api;

/// <summary>What the server pushes to panels.</summary>
public interface IHomeClient
{
    Task SliceChanged(string name, object value);
}

/// <summary>The realtime channel: a panel asks for the whole state once, then receives each slice as it changes.</summary>
public sealed class HomeHub(StateStore store) : Hub<IHomeClient>
{
    public HomeState GetState() => store.Current;
}

/// <summary>Forwards every state change to all connected panels.</summary>
public sealed partial class HubBroadcaster(StateStore store, IHubContext<HomeHub, IHomeClient> hub, ILogger<HubBroadcaster> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Changed += OnChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        store.Changed -= OnChanged;
        return Task.CompletedTask;
    }

    private void OnChanged(object? sender, SliceChangedEventArgs e) => _ = SendAsync(e);

    private async Task SendAsync(SliceChangedEventArgs e)
    {
        try
        {
            await hub.Clients.All.SliceChanged(e.Name, e.Value);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException)
        {
            // A panel that missed a push asks for the full state when it reconnects.
            LogPushFailed(logger, ex, e.Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not push the {Slice} slice")]
    private static partial void LogPushFailed(ILogger logger, Exception exception, string slice);
}
