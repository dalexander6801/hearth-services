using System.Collections.Immutable;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>How the connection to Home Assistant stands.</summary>
public enum HomeAssistantStatus
{
    /// <summary>Not connected yet since the app started.</summary>
    Connecting,

    /// <summary>Home Assistant did not answer, or the connection dropped; it is being tried again.</summary>
    Unreachable,

    /// <summary>Home Assistant refused the access token.</summary>
    Unauthorized,

    /// <summary>Signed in, loaded, and receiving changes.</summary>
    Connected,
}

/// <summary>One entry of Home Assistant's entity registry, reduced to what Hearth uses.</summary>
/// <param name="Platform">The integration that provides it, such as <c>tuya</c> or <c>ring</c>.</param>
/// <param name="Name">The name the user gave the entity in Home Assistant, if any.</param>
/// <param name="TranslationKey">What kind of entity it is within its integration, such as <c>ding</c> or <c>live_view</c>.</param>
/// <param name="EntityCategory"><c>config</c> or <c>diagnostic</c> for settings and readouts; null for the device's main entities.</param>
/// <param name="Hidden">Disabled or hidden by the user or the integration.</param>
internal sealed record HaEntity(
    string EntityId,
    string Platform,
    string? DeviceId,
    string? Name,
    string? TranslationKey,
    string? UniqueId,
    string? EntityCategory,
    bool Hidden)
{
    public string Domain => EntityId[..Math.Max(0, EntityId.IndexOf('.', StringComparison.Ordinal))];
}

/// <summary>One device of Home Assistant's device registry: the user's name for it, or else the integration's.</summary>
internal sealed record HaDevice(string Id, string Name);

/// <summary>One entity's state.</summary>
/// <param name="State">Its state as text: <c>on</c>, <c>off</c>, a number, a timestamp, <c>unavailable</c> or <c>unknown</c>.</param>
/// <param name="Attributes">Its attributes that are single values, as text; a JSON null is kept as null. Lists and objects are left out.</param>
internal sealed record HaState(
    string EntityId,
    string State,
    ImmutableDictionary<string, string?> Attributes,
    DateTimeOffset LastChanged,
    DateTimeOffset LastUpdated)
{
    public bool IsAvailable => State is not ("unavailable" or "unknown");

    public string? Attribute(string name) => Attributes.GetValueOrDefault(name);
}

/// <summary>Everything Hearth knows of Home Assistant at one moment. Immutable, so it can be handed to the adapters as is.</summary>
internal sealed record HaSnapshot(
    ImmutableDictionary<string, HaEntity> Entities,
    ImmutableDictionary<string, HaDevice> Devices,
    ImmutableDictionary<string, HaState> States)
{
    public static HaSnapshot Empty { get; } = new(
        ImmutableDictionary<string, HaEntity>.Empty,
        ImmutableDictionary<string, HaDevice>.Empty,
        ImmutableDictionary<string, HaState>.Empty);

    public HaSnapshot WithRegistry(IEnumerable<HaEntity> entities, IEnumerable<HaDevice> devices) => this with
    {
        Entities = entities.ToImmutableDictionary(e => e.EntityId, StringComparer.Ordinal),
        Devices = devices.ToImmutableDictionary(d => d.Id, StringComparer.Ordinal),
    };

    /// <summary>
    /// All states, as <c>get_states</c> answers. A change that arrived while the answer was on its way, and is
    /// newer than what the answer says, is kept.
    /// </summary>
    public HaSnapshot WithAllStates(IEnumerable<HaState> states)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, HaState>(StringComparer.Ordinal);
        foreach (var state in states)
        {
            builder[state.EntityId] = States.TryGetValue(state.EntityId, out var known) && known.LastUpdated > state.LastUpdated ? known : state;
        }

        return this with { States = builder.ToImmutable() };
    }

    /// <summary>One entity's new state; null when the entity was removed.</summary>
    public HaSnapshot WithState(string entityId, HaState? state) => this with
    {
        States = state is null ? States.Remove(entityId) : States.SetItem(entityId, state),
    };

    public HaState? StateOf(string? entityId) =>
        entityId is not null && States.TryGetValue(entityId, out var state) ? state : null;
}

/// <summary>What the connection hands its listeners.</summary>
internal sealed record HomeAssistantView(HomeAssistantStatus Status, HaSnapshot Snapshot)
{
    public static HomeAssistantView Initial { get; } = new(HomeAssistantStatus.Connecting, HaSnapshot.Empty);
}

/// <summary>Home Assistant answered a command with an error.</summary>
public sealed class HomeAssistantException : Exception
{
    public HomeAssistantException()
    {
    }

    public HomeAssistantException(string message)
        : base(message)
    {
    }

    public HomeAssistantException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Home Assistant refused the access token.</summary>
public sealed class HomeAssistantAuthException : Exception
{
    public HomeAssistantAuthException()
    {
    }

    public HomeAssistantAuthException(string message)
        : base(message)
    {
    }

    public HomeAssistantAuthException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
