using Hearth.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hearth.Application.Tests;

public class RoutineEngineTests
{
    private readonly FakeHome _home = new();
    private readonly StateStore _store = new();

    private RoutineEngine Engine(RoutineOptions? options = null) => new(
        _store, _home, _home, _home, _home, Options.Create(options ?? new RoutineOptions()), NullLogger<RoutineEngine>.Instance);

    [Fact]
    public async Task Goodnight_turns_off_lights_and_plugs_and_pauses_music()
    {
        var ran = await Engine().RunAsync("goodnight", TestContext.Current.CancellationToken);

        ran.ShouldBeTrue();
        _home.Calls.ShouldBe(["lights all off", "plugs all off", "media Pause"]);
    }

    [Fact]
    public async Task A_failing_integration_does_not_stop_the_rest_of_the_routine()
    {
        _home.FailLights = true;

        var ran = await Engine().RunAsync("goodnight", TestContext.Current.CancellationToken);

        ran.ShouldBeTrue();
        _home.Calls.ShouldBe(["plugs all off", "media Pause"]);
    }

    [Fact]
    public async Task An_unknown_routine_is_reported_and_runs_nothing()
    {
        var ran = await Engine().RunAsync("nope", TestContext.Current.CancellationToken);

        ran.ShouldBeFalse();
        _home.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Configured_routines_replace_the_defaults()
    {
        var options = new RoutineOptions();
        var movie = new RoutineDefinition { Id = "movie", Name = "Movie" };
        movie.Actions.Add(new RoutineAction { Kind = RoutineActionKind.Room, TargetId = "living-room", SceneId = "dimmed" });
        movie.Actions.Add(new RoutineAction { Kind = RoutineActionKind.Climate, TargetF = 69 });
        options.Items.Add(movie);
        var engine = Engine(options);

        engine.Publish();
        await engine.RunAsync("movie", TestContext.Current.CancellationToken);

        _store.Current.Routines.Routines.ShouldBe([new RoutineSummary("movie", "Movie")]);
        _home.Calls.ShouldBe(["room living-room scene dimmed", "climate 69"]);
    }

    private sealed class FakeHome : ILightingProvider, IPlugProvider, IMediaProvider, IClimateProvider
    {
        public List<string> Calls { get; } = [];

        public bool FailLights { get; set; }

        public Task<bool> SetRoomAsync(string roomId, RoomCommand command, CancellationToken cancellationToken)
        {
            Calls.Add($"room {roomId} scene {command.SceneId}");
            return Task.FromResult(true);
        }

        Task ILightingProvider.SetAllAsync(bool on, CancellationToken cancellationToken)
        {
            if (FailLights)
            {
                throw new HttpRequestException("bridge unreachable");
            }

            Calls.Add($"lights all {(on ? "on" : "off")}");
            return Task.CompletedTask;
        }

        public Task<bool> SetAsync(string plugId, bool on, CancellationToken cancellationToken) => Task.FromResult(true);

        Task IPlugProvider.SetAllAsync(bool on, CancellationToken cancellationToken)
        {
            Calls.Add($"plugs all {(on ? "on" : "off")}");
            return Task.CompletedTask;
        }

        public Task ControlAsync(MediaAction action, CancellationToken cancellationToken)
        {
            Calls.Add($"media {action}");
            return Task.CompletedTask;
        }

        public Task SetVolumeAsync(int volume, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> TransferAsync(string deviceId, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task SetTargetAsync(double targetF, CancellationToken cancellationToken)
        {
            Calls.Add($"climate {targetF}");
            return Task.CompletedTask;
        }
    }
}
