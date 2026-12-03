namespace Hearth.Infrastructure.Spotify;

/// <summary>
/// Keeps browser answers for a short while, so flicking between lists on the panel doesn't spend
/// Spotify's rate limit (a rolling 30-second window, lower and unpublished for Development-mode apps:
/// https://developer.spotify.com/documentation/web-api/concepts/rate-limits). Holds at most
/// <see cref="Capacity"/> answers; when full, the one that expires soonest goes first.
/// </summary>
internal sealed class BrowseCache
{
    public const int Capacity = 64;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (object Value, DateTimeOffset Expires)> _entries = new(StringComparer.Ordinal);

    public bool TryGet<T>(string key, DateTimeOffset now, out T value)
        where T : class
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.Expires > now && entry.Value is T found)
            {
                value = found;
                return true;
            }
        }

        value = null!;
        return false;
    }

    public void Set(string key, object value, DateTimeOffset now, TimeSpan lifetime)
    {
        lock (_gate)
        {
            foreach (var expired in _entries.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToList())
            {
                _entries.Remove(expired);
            }

            if (_entries.Count >= Capacity && !_entries.ContainsKey(key))
            {
                _entries.Remove(_entries.MinBy(e => e.Value.Expires).Key);
            }

            _entries[key] = (value, now + lifetime);
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }
}
