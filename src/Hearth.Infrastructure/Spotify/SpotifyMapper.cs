using System.Text.Json;
using Hearth.Domain;

namespace Hearth.Infrastructure.Spotify;

/// <summary>Spotify Web API responses to the media slice. Pure, so it can be tested against captured responses.</summary>
internal static class SpotifyMapper
{
    /// <summary>The player, with podcast episodes included; without the parameter an episode comes back as a null item.</summary>
    public const string PlayerPath = "me/player?additional_types=track,episode";

    public const string DevicesPath = "me/player/devices";

    /// <summary>How far a reported position may drift from the one the panel is already advancing before it is re-sent.</summary>
    public static readonly TimeSpan ProgressTolerance = TimeSpan.FromSeconds(1.5);

    private static readonly Dictionary<string, MediaAction> Disallows = new(StringComparer.Ordinal)
    {
        ["resuming"] = MediaAction.Play,
        ["pausing"] = MediaAction.Pause,
        ["skipping_next"] = MediaAction.Next,
        ["skipping_prev"] = MediaAction.Previous,
    };

    /// <summary>The speakers the panel can play on, from <c>GET /me/player/devices</c>. Restricted devices refuse remote control, so they are left out.</summary>
    public static IReadOnlyList<MediaDevice> ToDevices(JsonElement root) =>
        [.. root.GetProperty("devices").EnumerateArray()
            .Where(d => !Bool(d, "is_restricted") && Text(d, "id") is not null)
            .Select(d => new MediaDevice(Text(d, "id")!, Text(d, "name") ?? "Speaker", Kind(Text(d, "type")), Bool(d, "is_active")))];

    /// <summary>
    /// The media slice from a <c>GET /me/player</c> response, or from no response at all (204: nothing is
    /// active). Volume, shuffle and repeat carry over from <paramref name="previous"/> when the player
    /// doesn't say.
    /// </summary>
    public static MediaState ToMediaState(JsonElement? player, IReadOnlyList<MediaDevice> devices, MediaState previous, DateTimeOffset sampledAt)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(previous);
        if (player is not { } root)
        {
            return previous with
            {
                IsPlaying = false,
                Track = null,
                ProgressMs = 0,
                ProgressAt = sampledAt,
                Devices = [.. devices.Select(d => d with { Active = false })],
                Disallowed = [],
                ContextUri = null,
            };
        }

        var device = root.TryGetProperty("device", out var d) && d.ValueKind == JsonValueKind.Object ? d : (JsonElement?)null;
        var activeId = device is { } active ? Text(active, "id") : null;
        var volume = device is { } withVolume && withVolume.TryGetProperty("volume_percent", out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : previous.Volume;
        var track = root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object ? ToTrack(item) : null;

        return new MediaState(
            Bool(root, "is_playing"),
            track,
            root.TryGetProperty("progress_ms", out var progress) && progress.ValueKind == JsonValueKind.Number ? progress.GetInt32() : 0,
            sampledAt,
            volume,
            root.TryGetProperty("shuffle_state", out var shuffle) && shuffle.ValueKind is JsonValueKind.True or JsonValueKind.False ? shuffle.GetBoolean() : previous.Shuffle,
            Text(root, "repeat_state") switch
            {
                "track" => RepeatMode.One,
                "context" => RepeatMode.All,
                "off" => RepeatMode.Off,
                _ => previous.Repeat,
            },
            [.. devices.Select(x => x with { Active = x.Id == activeId })],
            DisallowedActions(root),
            root.TryGetProperty("context", out var context) && context.ValueKind == JsonValueKind.Object ? ToContextUri(Text(context, "uri")) : null);
    }

    /// <summary>
    /// The player's context as the browser names it: an album, playlist or artist URI as is, Liked
    /// Songs (<c>spotify:user:{id}:collection</c>) as <see cref="MediaItem.LikedSongsUri"/>, anything
    /// else (a show, a radio station) as null.
    /// </summary>
    public static string? ToContextUri(string? uri)
    {
        if (MediaItem.KindOf(uri) is MediaItemKind.Album or MediaItemKind.Playlist or MediaItemKind.Artist)
        {
            return uri;
        }

        return uri?.Split(':') is ["spotify", "user", _, "collection"] ? MediaItem.LikedSongsUri : null;
    }

    /// <summary>A track, or a podcast episode shown with its show in place of the artist.</summary>
    public static Track? ToTrack(JsonElement item)
    {
        var duration = item.TryGetProperty("duration_ms", out var ms) && ms.ValueKind == JsonValueKind.Number ? ms.GetInt32() : 0;
        var title = Text(item, "name") ?? "";
        if (Text(item, "type") == "episode")
        {
            var show = item.TryGetProperty("show", out var s) && s.ValueKind == JsonValueKind.Object ? s : (JsonElement?)null;
            var showName = show is { } named ? Text(named, "name") ?? "" : "";
            return new Track(title, showName, "Podcast", Art(item) ?? (show is { } withArt ? Art(withArt) : null), duration, Text(item, "uri"));
        }

        var artists = item.TryGetProperty("artists", out var a) && a.ValueKind == JsonValueKind.Array
            ? string.Join(", ", a.EnumerateArray().Select(x => Text(x, "name")).OfType<string>())
            : "";
        var album = item.TryGetProperty("album", out var al) && al.ValueKind == JsonValueKind.Object ? al : (JsonElement?)null;
        return new Track(title, artists, album is { } named2 ? Text(named2, "name") ?? "" : "", album is { } withArt2 ? Art(withArt2) : null, duration, Text(item, "uri"));
    }

    /// <summary>
    /// Returns <paramref name="previous"/> itself when <paramref name="next"/> says nothing new, so a poll
    /// every second doesn't push to the panel every second. Positions count as unchanged while they
    /// stay within <paramref name="tolerance"/> of where the panel's own clock has them.
    /// </summary>
    public static MediaState Settle(MediaState previous, MediaState next, DateTimeOffset now, TimeSpan tolerance)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(next);
        var devices = previous.Devices.SequenceEqual(next.Devices) ? previous.Devices : next.Devices;
        var disallowed = previous.Disallowed.SequenceEqual(next.Disallowed) ? previous.Disallowed : next.Disallowed;
        var settled = next with { Devices = devices, Disallowed = disallowed };

        var sameOtherwise = settled with { ProgressMs = previous.ProgressMs, ProgressAt = previous.ProgressAt } == previous;
        var drift = Math.Abs((long)previous.PositionAt(now) - next.PositionAt(now));
        return sameOtherwise && drift <= tolerance.TotalMilliseconds ? previous : settled;
    }

    private static List<MediaAction> DisallowedActions(JsonElement root)
    {
        if (!root.TryGetProperty("actions", out var actions) || !actions.TryGetProperty("disallows", out var disallows)
            || disallows.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return [.. disallows.EnumerateObject()
            .Where(p => p.Value.ValueKind == JsonValueKind.True && Disallows.ContainsKey(p.Name))
            .Select(p => Disallows[p.Name])
            .Order()];
    }

    /// <summary>The largest image; Spotify lists 640, 300 and 64 pixel versions.</summary>
    private static string? Art(JsonElement owner) =>
        owner.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array
            ? images.EnumerateArray()
                .OrderByDescending(i => i.TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : 0)
                .Select(i => Text(i, "url"))
                .FirstOrDefault(url => url is not null)
            : null;

    private static MediaDeviceKind Kind(string? type) => type switch
    {
        "Speaker" or "CastAudio" or "AVR" or "AudioDongle" => MediaDeviceKind.Speaker,
        "Computer" => MediaDeviceKind.Computer,
        "Smartphone" or "Tablet" => MediaDeviceKind.Phone,
        "TV" or "CastVideo" or "STB" => MediaDeviceKind.Tv,
        _ => MediaDeviceKind.Other,
    };

    internal static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    internal static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
