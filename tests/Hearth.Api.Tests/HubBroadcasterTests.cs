using Hearth.Application;
using Hearth.Domain;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Hearth.Api.Tests;

public sealed class HubBroadcasterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_push_raised_for_an_older_value_sends_the_current_one()
    {
        var store = new StateStore();
        var hub = new RecordingHub();
        // Another writer changes the climate while the first change is still being announced, so
        // the broadcaster hears about 72 before it hears about 68.
        var raced = false;
        store.Changed += (_, _) =>
        {
            if (!raced)
            {
                raced = true;
                store.Update(s => s with { Climate = s.Climate with { TargetF = 72 } });
            }
        };
        var broadcaster = new HubBroadcaster(store, hub, NullLogger<HubBroadcaster>.Instance);
        await broadcaster.StartAsync(Ct);

        store.Update(s => s with { Climate = s.Climate with { TargetF = 68 } });
        await broadcaster.StopAsync(Ct);

        hub.Pushes.ShouldNotBeEmpty();
        hub.Pushes.ShouldAllBe(p => p.Name == Slices.Climate);
        ((ClimateState)hub.Pushes[^1].Value).TargetF.ShouldBe(72);
    }

    [Fact]
    public async Task A_failed_push_does_not_stop_later_ones()
    {
        var store = new StateStore();
        var hub = new RecordingHub { FailNext = true };
        var broadcaster = new HubBroadcaster(store, hub, NullLogger<HubBroadcaster>.Instance);
        await broadcaster.StartAsync(Ct);

        store.Update(s => s with { Climate = s.Climate with { TargetF = 68 } });
        store.Update(s => s with { Door = s.Door with { LastEventKind = DoorEventKind.Ring } });
        await broadcaster.StopAsync(Ct);

        hub.Pushes.Select(p => p.Name).ShouldContain(Slices.Door);
    }

    private sealed class RecordingHub : IHubContext<HomeHub, IHomeClient>, IHubClients<IHomeClient>, IHomeClient
    {
        private readonly List<(string Name, object Value)> _pushes = [];

        public bool FailNext { get; set; }

        public IReadOnlyList<(string Name, object Value)> Pushes
        {
            get
            {
                lock (_pushes)
                {
                    return [.. _pushes];
                }
            }
        }

        IHubClients<IHomeClient> IHubContext<HomeHub, IHomeClient>.Clients => this;

        IGroupManager IHubContext<HomeHub, IHomeClient>.Groups => throw new NotSupportedException();

        public IHomeClient All => this;

        public Task SliceChanged(string name, object value)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("Simulated failure");
            }

            lock (_pushes)
            {
                _pushes.Add((name, value));
            }

            return Task.CompletedTask;
        }

        public IHomeClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();

        public IHomeClient Client(string connectionId) => throw new NotSupportedException();

        public IHomeClient Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();

        public IHomeClient Group(string groupName) => throw new NotSupportedException();

        public IHomeClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();

        public IHomeClient Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();

        public IHomeClient User(string userId) => throw new NotSupportedException();

        public IHomeClient Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }
}
