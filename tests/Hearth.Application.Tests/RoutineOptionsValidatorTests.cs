using System.Text.Json;
using System.Text.Json.Serialization;
using Hearth.Domain;

namespace Hearth.Application.Tests;

public class RoutineOptionsValidatorTests
{
    // Reads appsettings.json the way the configuration binder does: any casing, enums by name.
    private static readonly JsonSerializerOptions LikeTheBinder = new()
    {
        PropertyNameCaseInsensitive = true,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly RoutineOptionsValidator _validator = new();

    [Fact]
    public void The_built_in_routines_are_valid()
    {
        var options = new RoutineOptions();
        foreach (var routine in DefaultRoutines.Create())
        {
            options.Items.Add(routine);
        }

        _validator.Validate(null, options).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void The_routines_in_appsettings_are_valid()
    {
        var options = AppSettingsRoutines();

        options.Items.Count.ShouldBeGreaterThan(0);
        var result = _validator.Validate(null, options);
        result.Succeeded.ShouldBeTrue(result.FailureMessage);
    }

    [Fact]
    public void A_routine_of_every_kind_with_the_fields_it_needs_is_valid()
    {
        var options = Options(Routine(
            "everything",
            "Everything",
            new RoutineAction { Kind = RoutineActionKind.AllLights, On = true },
            new RoutineAction { Kind = RoutineActionKind.Room, Room = "Front Room", Scene = "Relax", Brightness = 40 },
            new RoutineAction { Kind = RoutineActionKind.Room, TargetId = "room-1", SceneId = "scene-1" },
            new RoutineAction { Kind = RoutineActionKind.Room, Room = "Hall", On = false },
            new RoutineAction { Kind = RoutineActionKind.Room, Room = "Hall", Brightness = RoomCommand.MaxBrightness },
            new RoutineAction { Kind = RoutineActionKind.AllPlugs, On = false },
            new RoutineAction { Kind = RoutineActionKind.Plug, TargetId = "kettle", On = true },
            new RoutineAction { Kind = RoutineActionKind.Media, Media = MediaAction.Play },
            new RoutineAction { Kind = RoutineActionKind.Climate, TargetF = ClimateState.MinTargetF },
            new RoutineAction { Kind = RoutineActionKind.Climate, TargetF = ClimateState.MaxTargetF }));

        var result = _validator.Validate(null, options);

        result.Succeeded.ShouldBeTrue(result.FailureMessage);
    }

    [Fact]
    public void Replacing_a_built_in_routine_is_allowed()
    {
        var options = Options(Routine("GOODNIGHT", "Goodnight", new RoutineAction { Kind = RoutineActionKind.AllLights, On = false }));

        _validator.Validate(null, options).Succeeded.ShouldBeTrue();
    }

    public static TheoryData<RoutineAction, string> BadActions() => new()
    {
        { new RoutineAction { Kind = RoutineActionKind.AllLights }, "On is required" },
        { new RoutineAction { Kind = RoutineActionKind.AllPlugs }, "On is required" },
        { new RoutineAction { Kind = RoutineActionKind.Plug, On = true }, "TargetId (the plug id) is required" },
        { new RoutineAction { Kind = RoutineActionKind.Plug, TargetId = " ", On = true }, "TargetId (the plug id) is required" },
        { new RoutineAction { Kind = RoutineActionKind.Plug, TargetId = "kettle" }, "On is required" },
        { new RoutineAction { Kind = RoutineActionKind.Media }, "Media is required" },
        { new RoutineAction { Kind = RoutineActionKind.Media, Media = (MediaAction)42 }, "Media must be one of Play, Pause, Next, Previous" },
        { new RoutineAction { Kind = RoutineActionKind.Climate }, "TargetF is required" },
        { new RoutineAction { Kind = RoutineActionKind.Climate, TargetF = 49 }, "TargetF must be between 50 and 90" },
        { new RoutineAction { Kind = RoutineActionKind.Climate, TargetF = 91 }, "TargetF must be between 50 and 90" },
        { new RoutineAction { Kind = RoutineActionKind.Climate, TargetF = double.NaN }, "TargetF must be between 50 and 90" },
        { new RoutineAction { Kind = RoutineActionKind.Room, On = true }, "Room (the room name) or TargetId (the room id) is required" },
        { new RoutineAction { Kind = RoutineActionKind.Room, Room = "Hall", TargetId = "room-1", On = true }, "Room or TargetId, not both" },
        { new RoutineAction { Kind = RoutineActionKind.Room, Room = "Hall" }, "On, Brightness or a scene is required" },
        { new RoutineAction { Kind = RoutineActionKind.Room, Room = "Hall", Scene = "Relax", SceneId = "scene-1" }, "Scene or SceneId, not both" },
        { new RoutineAction { Kind = RoutineActionKind.Room, Room = "Hall", Brightness = 0 }, "Brightness must be between 1 and 100" },
        { new RoutineAction { Kind = RoutineActionKind.Room, Room = "Hall", Brightness = 101 }, "Brightness must be between 1 and 100" },
        { new RoutineAction { Kind = RoutineActionKind.Room, Room = "Hall", On = false, Scene = "Relax" }, "On = false turns the room off" },
        { new RoutineAction { Kind = (RoutineActionKind)42 }, "Kind must be one of" },
    };

    [Theory]
    [MemberData(nameof(BadActions))]
    public void An_action_without_the_fields_its_kind_needs_is_refused(RoutineAction action, string expected)
    {
        var good = new RoutineAction { Kind = RoutineActionKind.AllLights, On = true };
        var options = Options(Routine("dinner", "Dinner", good, action));

        var result = _validator.Validate(null, options);

        result.Failed.ShouldBeTrue();
        var failure = result.Failures.ShouldHaveSingleItem();
        failure.ShouldStartWith("Routines:Items:0 (dinner), action 2 (");
        failure.ShouldContain(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_routine_without_an_id_is_refused(string? id)
    {
        var options = Options(Routine(id!, "Dinner", new RoutineAction { Kind = RoutineActionKind.AllLights, On = true }));

        var result = _validator.Validate(null, options);

        result.Failures.ShouldHaveSingleItem().ShouldBe("Routines:Items:0: Id is required.");
    }

    [Fact]
    public void A_routine_without_a_name_is_refused()
    {
        var options = Options(Routine("dinner", " ", new RoutineAction { Kind = RoutineActionKind.AllLights, On = true }));

        var result = _validator.Validate(null, options);

        result.Failures.ShouldHaveSingleItem().ShouldBe("Routines:Items:0 (dinner): Name is required.");
    }

    [Fact]
    public void A_routine_without_actions_is_refused()
    {
        var options = Options(Routine("dinner", "Dinner"));

        var result = _validator.Validate(null, options);

        result.Failures.ShouldHaveSingleItem().ShouldBe("Routines:Items:0 (dinner): at least one action is required.");
    }

    [Fact]
    public void Two_configured_routines_with_the_same_id_are_refused()
    {
        var on = new RoutineAction { Kind = RoutineActionKind.AllLights, On = true };
        var options = Options(Routine("dinner", "Dinner", on), Routine("Dinner", "Supper", on));

        var result = _validator.Validate(null, options);

        result.Failures.ShouldHaveSingleItem().ShouldBe("Routines:Items:1 (Dinner): the id is already used by Routines:Items:0.");
    }

    [Fact]
    public void Every_problem_is_reported_at_once()
    {
        var options = Options(
            Routine("", "Dinner", new RoutineAction { Kind = RoutineActionKind.Plug }),
            Routine("movie", "", new RoutineAction { Kind = RoutineActionKind.Climate, TargetF = 120 }));

        var result = _validator.Validate(null, options);

        result.Failures.ShouldNotBeNull().Count().ShouldBe(5);
    }

    private static RoutineOptions Options(params RoutineDefinition[] routines)
    {
        var options = new RoutineOptions();
        foreach (var routine in routines)
        {
            options.Items.Add(routine);
        }

        return options;
    }

    private static RoutineDefinition Routine(string id, string name, params RoutineAction[] actions)
    {
        var routine = new RoutineDefinition { Id = id, Name = name };
        foreach (var action in actions)
        {
            routine.Actions.Add(action);
        }

        return routine;
    }

    /// <summary>The Routines section of the API's appsettings.json, read the way the configuration binder reads it.</summary>
    private static RoutineOptions AppSettingsRoutines()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Hearth.slnx")))
        {
            directory = directory.Parent;
        }

        directory.ShouldNotBeNull("Could not find the repository root");
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.FullName, "src", "Hearth.Api", "appsettings.json")));
        return json.RootElement.GetProperty(RoutineOptions.Section).Deserialize<RoutineOptions>(LikeTheBinder)!;
    }
}
