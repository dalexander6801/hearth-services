using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Hearth.Application;
using Hearth.Domain;
using Microsoft.AspNetCore.SignalR;

namespace Hearth.Api;

/// <summary>What the server pushes to panels.</summary>
public interface IHomeClient
{
    Task SliceChanged(string name, object value);
}

/// <summary>
/// The realtime channel: a panel asks for the whole state once, then receives each slice as it changes. Camera live
/// view is set up here too: <see cref="GetLiveConfig"/>, then <see cref="WatchLive"/> with the panel's offer,
/// streaming the camera's side until the panel stops it, and <see cref="AddLiveCandidate"/> for each of the panel's
/// candidates.
/// </summary>
public sealed class HomeHub(StateStore store, ICameras cameras) : Hub<IHomeClient>
{
    /// <summary>An offer is a few kilobytes of SDP; this is well past any of them and inside SignalR's message limit.</summary>
    private const int MaxSdpLength = 24 * 1024;

    public HomeState GetState() => store.Current;

    public Task<LiveConfig?> GetLiveConfig(string cameraId) => cameras.LiveConfigAsync(cameraId, Context.ConnectionAborted);

    public async IAsyncEnumerable<LiveSignal> WatchLive(string cameraId, string offer, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(offer) || offer.Length > MaxSdpLength)
        {
            yield return new LiveSignal(LiveSignalKind.Error, Error: "The offer was empty or too long.");
            yield break;
        }

        await foreach (var signal in cameras.LiveAsync(cameraId, offer, cancellationToken))
        {
            yield return signal;
        }
    }

    public Task<bool> AddLiveCandidate(string cameraId, string sessionId, IceCandidate candidate) =>
        candidate is null || string.IsNullOrWhiteSpace(sessionId) || candidate.Candidate.Length > MaxSdpLength
            ? Task.FromResult(false)
            : cameras.LiveCandidateAsync(cameraId, sessionId, candidate, Context.ConnectionAborted);
}

/// <summary>
/// Forwards every state change to all connected panels. Changes are announced outside the store's
/// lock, so two writers' announcements can arrive in either order; pushes therefore go out one at a
/// time and carry the slice's value at the moment of sending, never the value in the announcement.
/// The last push for a slice is then always its latest value.
/// </summary>
public sealed partial class HubBroadcaster(StateStore store, IHubContext<HomeHub, IHomeClient> hub, ILogger<HubBroadcaster> logger)
    : IHostedService, IDisposable
{
    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

    // Slices waiting in the queue: a burst of changes to one slice sends it once.
    private readonly ConcurrentDictionary<string, bool> _queued = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _sending = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Changed += OnChanged;
        _sending = SendAllAsync(_stopping.Token);
        return Task.CompletedTask;
    }

    /// <summary>Sends what is already queued, then stops; gives up on the rest if <paramref name="cancellationToken"/> fires first.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        store.Changed -= OnChanged;
        _queue.Writer.TryComplete();
        using (cancellationToken.Register(_stopping.Cancel))
        {
            await _sending;
        }
    }

    public void Dispose() => _stopping.Dispose();

    private void OnChanged(object? sender, SliceChangedEventArgs e)
    {
        if (_queued.TryAdd(e.Name, true))
        {
            _queue.Writer.TryWrite(e.Name);
        }
    }

    private async Task SendAllAsync(CancellationToken stopping)
    {
        try
        {
            await foreach (var name in _queue.Reader.ReadAllAsync(stopping))
            {
                // Dequeue before reading, so a change made from here on queues the slice again.
                _queued.TryRemove(name, out _);
                try
                {
                    await hub.Clients.All.SliceChanged(name, store.Slice(name)).WaitAsync(stopping);
                }
                catch (Exception ex) when (ex.IsRecoverable(stopping))
                {
                    // A panel that missed a push asks for the full state when it reconnects.
                    LogPushFailed(logger, ex, name);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not push the {Slice} slice")]
    private static partial void LogPushFailed(ILogger logger, Exception exception, string slice);
}
