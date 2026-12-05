using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hearth.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Health;

/// <summary>
/// The days each person's phone posts (see <see cref="IHealthFeed"/>), kept in a file so a restart doesn't empty
/// the week. A post replaces the days it carries; days older than <see cref="KeepDays"/> are let go.
/// </summary>
public sealed partial class HealthFeed : IHealthFeed
{
    /// <summary>Enough for the week, and for a phone that was away for a while to catch up.</summary>
    internal const int KeepDays = 40;

    private static readonly ImmutableDictionary<(string Metric, DateOnly Date), double> None =
        ImmutableDictionary<(string Metric, DateOnly Date), double>.Empty;

    private readonly IReadOnlyList<(string Id, byte[] KeyHash)> _keys;
    private readonly string _path;
    private readonly HomeClock _clock;
    private readonly ILogger<HealthFeed> _logger;
    private readonly Lock _gate = new();
    private ImmutableDictionary<string, ImmutableDictionary<(string Metric, DateOnly Date), double>>? _days;

    public HealthFeed(IOptions<HealthOptions> options, HomeClock clock, ILogger<HealthFeed> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _keys =
        [
            .. options.Value.Named
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Person.FeedKey))
                .Select(entry => (entry.Id, Hash(entry.Person.FeedKey!.Trim()))),
        ];
        _path = options.Value.FeedFilePath;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Raised after a post is kept.</summary>
    public event EventHandler? Changed;

    /// <summary>The person's days as their phone posted them; empty when it never has.</summary>
    public ImmutableDictionary<(string Metric, DateOnly Date), double> Days(string personId)
    {
        lock (_gate)
        {
            return Load().GetValueOrDefault(personId) ?? None;
        }
    }

    public Task<HealthFeedResult> ReceiveAsync(string key, JsonElement payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Owner(key) is not { } id)
        {
            return Task.FromResult(HealthFeedResult.UnknownKey);
        }

        if (HealthAutoExportMapper.Days(payload) is not { } posted)
        {
            return Task.FromResult(HealthFeedResult.NotUnderstood);
        }

        var oldest = DateOnly.FromDateTime(_clock.LocalNow.DateTime).AddDays(-KeepDays);
        lock (_gate)
        {
            var all = Load();
            var mine = (all.GetValueOrDefault(id) ?? None).SetItems(posted);
            mine = mine.RemoveRange([.. mine.Keys.Where(day => day.Date < oldest)]);
            _days = all.SetItem(id, mine);
            Save(_days);
        }

        var dates = posted.Keys.Select(day => day.Date).Distinct().Count();
        LogReceived(_logger, dates, id);
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(HealthFeedResult.Saved);
    }

    /// <summary>Whose key it is, comparing every key in full so the time taken says nothing about any of them.</summary>
    private string? Owner(string key)
    {
        var hash = Hash(key.Trim());
        string? owner = null;
        foreach (var (id, keyHash) in _keys)
        {
            if (CryptographicOperations.FixedTimeEquals(hash, keyHash))
            {
                owner ??= id;
            }
        }

        return owner;
    }

    private static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    private ImmutableDictionary<string, ImmutableDictionary<(string Metric, DateOnly Date), double>> Load()
    {
        if (_days is not null)
        {
            return _days;
        }

        try
        {
            return _days = Parse(File.ReadAllText(_path));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return _days = ImmutableDictionary<string, ImmutableDictionary<(string Metric, DateOnly Date), double>>.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Start afresh; the phones post their week again within the hour.
            LogUnreadable(_logger, ex.GetType().Name);
            return _days = ImmutableDictionary<string, ImmutableDictionary<(string Metric, DateOnly Date), double>>.Empty;
        }
    }

    private void Save(ImmutableDictionary<string, ImmutableDictionary<(string Metric, DateOnly Date), double>> days)
    {
        try
        {
            AtomicFile.Write(_path, Serialize(days));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory meanwhile; the next post tries again.
            LogUnwritable(_logger, ex.GetType().Name);
        }
    }

    /// <summary><c>{"person-1": {"2026-11-29": {"step_count": 4544}}}</c></summary>
    internal static string Serialize(ImmutableDictionary<string, ImmutableDictionary<(string Metric, DateOnly Date), double>> days) =>
        JsonSerializer.Serialize(days
            .OrderBy(person => person.Key, StringComparer.Ordinal)
            .ToDictionary(
                person => person.Key,
                person => person.Value
                    .GroupBy(day => day.Key.Date)
                    .OrderBy(day => day.Key)
                    .ToDictionary(
                        day => day.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        day => day.OrderBy(metric => metric.Key.Metric, StringComparer.Ordinal).ToDictionary(metric => metric.Key.Metric, metric => metric.Value))));

    internal static ImmutableDictionary<string, ImmutableDictionary<(string Metric, DateOnly Date), double>> Parse(string json)
    {
        var saved = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Dictionary<string, double>>>>(json) ?? [];
        return saved.ToImmutableDictionary(
            person => person.Key,
            person => person.Value
                .Where(day => DateOnly.TryParseExact(day.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                .SelectMany(day => day.Value.Select(metric =>
                    KeyValuePair.Create((metric.Key, DateOnly.ParseExact(day.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture)), metric.Value)))
                .ToImmutableDictionary(),
            StringComparer.Ordinal);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Apple Health for {Days} days from {Person}'s phone")]
    private static partial void LogReceived(ILogger logger, int days, string person);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read the Apple Health days file ({Error}); starting afresh")]
    private static partial void LogUnreadable(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save the Apple Health days file ({Error})")]
    private static partial void LogUnwritable(ILogger logger, string error);
}
