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
        _home.LightsFailure = () => new HttpRequestException("bridge unreachable");

        var ran = await Engine().RunAsync("goodnight", TestContext.Current.CancellationToken);

        ran.ShouldBeTrue();
        _home.Calls.ShouldBe(["plugs all off", "media Pause"]);
    }

    [Fact]
    public async Task A_step_that_times_out_does_not_stop_the_rest_of_the_routine()
    {
        // How HttpClient's timeout and a command deadline (CancelAfter) surface: the caller is still running.
        _home.LightsFailure = () => new TaskCanceledException("The request was canceled due to the configured timeout.");

        var ran = await Engine().RunAsync("goodnight", TestContext.Current.CancellationToken);

        ran.ShouldBeTrue();
        _home.Calls.ShouldBe(["plugs all off", "media Pause"]);
    }

    [Fact]
    public async Task Any_other_failure_of_a_step_does_not_stop_the_rest_of_the_routine()
    {
        _home.LightsFailure = () => new SignInExpiredException();

        var ran = await Engine().RunAsync("goodnight", TestContext.Current.CancellationToken);

        ran.ShouldBeTrue();
        _home.Calls.ShouldBe(["plugs all off", "media Pause"]);
    }

    [Fact]
    public async Task A_cancelled_caller_stops_the_routine()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _home.LightsFailure = () =>
        {
            caller.Cancel();
            return new OperationCanceledException(caller.Token);
        };

        await Should.ThrowAsync<OperationCanceledException>(() => Engine().RunAsync("goodnight", caller.Token));

        _home.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unknown_routine_is_reported_and_runs_nothing()
    {
        var ran = await Engine().RunAsync("nope", TestContext.Current.CancellationToken);

        ran.ShouldBeFalse();
        _home.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Configured_routines_follow_the_defaults_and_replace_one_with_the_same_id()
    {
        var options = new RoutineOptions();
        var movie = new RoutineDefinition { Id = "movie", Name = "Movie" };
        movie.Actions.Add(new RoutineAction { Kind = RoutineActionKind.Room, TargetId = "living-room", SceneId = "dimmed" });
        movie.Actions.Add(new RoutineAction { Kind = RoutineActionKind.Climate, TargetF = 69 });
        options.Items.Add(movie);
        var quiet = new RoutineDefinition { Id = "all-off", Name = "Quiet" };
        options.Items.Add(quiet);
        var engine = Engine(options);

        engine.Publish();
        await engine.RunAsync("movie", TestContext.Current.CancellationToken);

        _store.Current.Routines.Routines.Select(r => r.Name).ShouldBe(["Good morning", "Leaving", "Quiet", "Goodnight", "Movie"]);
        _home.Calls.ShouldBe(["room living-room scene dimmed", "climate 69"]);
    }

    [Fact]
    public async Task Rooms_and_scenes_named_in_a_routine_are_looked_up_when_it_runs()
    {
        _store.Update(state => state with
        {
            Lights = new LightsState(
            [
                new Room("id-front", "Front Room", false, 0, null, [], [new LightScene("id-relax", "Relax")]),
                new Room("id-living", "Living room", false, 0, null, [], [new LightScene("id-read", "Read")]),
            ]),
        });
        var options = new RoutineOptions();
        var dinner = new RoutineDefinition { Id = "dinner", Name = "Dinner" };
        dinner.Actions.Add(new RoutineAction { Kind = RoutineActionKind.Room, Room = "front room", Scene = "relax" });
        dinner.Actions.Add(new RoutineAction { Kind = RoutineActionKind.Room, Room = "Living room", Scene = "Read", Brightness = 60 });
        dinner.Actions.Add(new RoutineAction { Kind = RoutineActionKind.Room, Room = "Living room", Scene = "Ibiza" });
        dinner.Actions.Add(new RoutineAction { Kind = RoutineActionKind.Room, Room = "Attic", On = false });
        dinner.Actions.Add(new RoutineAction { Kind = RoutineActionKind.Climate, TargetF = 70 });
        options.Items.Add(dinner);

        await Engine(options).RunAsync("dinner", TestContext.Current.CancellationToken);

        // The missing scene and the missing room are skipped; the rest still runs.
        _home.Calls.ShouldBe(["room id-front scene id-relax", "room id-living scene id-read at 60", "climate 70"]);
    }

    private sealed class FakeHome : ILightingProvider, IPlugProvider, IMediaProvider, IClimateProvider
    {
        public List<string> Calls { get; } = [];

        public Func<Exception>? LightsFailure { get; set; }

        public Task<bool> SetRoomAsync(string roomId, RoomCommand command, CancellationToken cancellationToken)
        {
            Calls.Add($"room {roomId} scene {command.SceneId}{(command.Brightness is { } b ? $" at {b}" : "")}");
            return Task.FromResult(true);
        }

        public Task<bool> SetLightAsync(string lightId, LightCommand command, CancellationToken cancellationToken) => Task.FromResult(true);

        Task ILightingProvider.SetAllAsync(bool on, CancellationToken cancellationToken)
        {
            if (LightsFailure is { } failure)
            {
                throw failure();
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

        public Task<bool> StartAsync(string? contextUri, string? trackUri, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task SetShuffleAsync(bool on, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetRepeatAsync(RepeatMode repeat, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SeekAsync(int positionMs, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> QueueAsync(string trackUri, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task SetTargetAsync(double targetF, CancellationToken cancellationToken)
        {
            Calls.Add($"climate {targetF}");
            return Task.CompletedTask;
        }
    }

    /// <summary>Stands in for an integration's own exception, such as a refused sign-in.</summary>
    private sealed class SignInExpiredException : Exception
    {
    }
}
