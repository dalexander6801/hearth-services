namespace Hearth.Infrastructure.Health;

/// <summary>One person on the Health page. Names live in the settings only, never in the code.</summary>
public sealed class HealthPersonOptions
{
    /// <summary>Shown on their tab.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The name of the automation in the Health Auto Export app on their iPhone that sends Apple Health to Home
    /// Assistant, such as <c>Health Metrics</c>. Home Assistant files the readings under <c>hae.healthmetrics_*</c>.
    /// Empty: no Apple Health for this person.
    /// </summary>
    public string? AppleHealth { get; set; }

    /// <summary>From <c>deploy/strava-auth.ps1</c>, signed in as this person. Empty: no Strava for this person.</summary>
    public string? StravaRefreshToken { get; set; }

    /// <summary>
    /// From <c>deploy/health-feed-key.ps1</c>: the key their phone's Health Auto Export sends with Apple Health by the day
    /// (<c>POST /api/health/feed</c>), which fills in their week. Empty: their week comes from Home Assistant's history only.
    /// </summary>
    public string? FeedKey { get; set; }
}

public sealed class HealthOptions
{
    public const string Section = "Health";

    /// <summary>Everyone with a tab, in order. Someone without a name is skipped.</summary>
    public IList<HealthPersonOptions> People { get; } = [];

    /// <summary>The people to show, each with an id from their place in the list (<c>person-1</c> for the first).</summary>
    internal IReadOnlyList<(string Id, HealthPersonOptions Person)> Named =>
        [.. People.Select((person, index) => ($"person-{index + 1}", person)).Where(entry => entry.person.Name.Trim().Length > 0)];

    public bool IsConfigured => Named.Count > 0;

    internal bool AnyAppleHealth => Named.Any(entry => HasAppleHealth(entry.Person));

    internal bool AnyStrava => Named.Any(entry => HasStrava(entry.Person));

    /// <summary>Where the days each phone posts are kept. Defaults to a file in the user's local application data.</summary>
    public string? FeedFile { get; set; }

    internal string FeedFilePath => string.IsNullOrWhiteSpace(FeedFile)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hearth", "health-days.json")
        : FeedFile;

    internal static bool HasAppleHealth(HealthPersonOptions person) => !string.IsNullOrWhiteSpace(person.AppleHealth);

    internal static bool HasStrava(HealthPersonOptions person) => !string.IsNullOrWhiteSpace(person.StravaRefreshToken);
}

/// <summary>Hearth's app at Strava (strava.com/settings/api). Each person signs in to it once with <c>deploy/strava-auth.ps1</c>.</summary>
public sealed class StravaOptions
{
    public const string Section = "Strava";

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    /// <summary>
    /// Where the refresh tokens Strava hands out in place of the configured ones are kept, since configuration
    /// can't be written back. Defaults to a file in the user's local application data.
    /// </summary>
    public string? TokenFile { get; set; }

    /// <summary>How often each person's workouts are read; at least five minutes.</summary>
    public TimeSpan RefreshEvery { get; set; } = TimeSpan.FromMinutes(15);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    internal string TokenFilePath => string.IsNullOrWhiteSpace(TokenFile)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hearth", "strava-tokens.json")
        : TokenFile;
}
