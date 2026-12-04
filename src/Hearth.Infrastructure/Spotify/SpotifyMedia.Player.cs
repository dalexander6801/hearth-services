using Hearth.Application;
using Hearth.Domain;

namespace Hearth.Infrastructure.Spotify;

// The panel's own speaker. Spotify stopped giving audio keys to unofficial players such as
// go-librespot in 2026, so the kiosk browser plays Spotify itself with the Web Playback SDK, under
// SpotifyOptions.PanelDeviceName. The SDK takes an access token in the page; this hands it the
// sign-in's current one. Its sound goes wherever the Pi sends audio: the connected Bluetooth speaker.
public sealed partial class SpotifyMedia : IPanelPlayer
{
    /// <summary>What the health screen says when the sign-in predates the panel's own player.</summary>
    internal const string PlayerSignInNotice = "Spotify sign-in is missing the panel speaker's permissions. Run deploy/spotify-auth.ps1 again so the panel can play.";

    /// <summary>
    /// What the Web Playback SDK requires of the token. deploy/spotify-auth.ps1 asks for these too;
    /// a sign-in from before the panel played music itself lacks them.
    /// </summary>
    public static IReadOnlyList<string> PlayerScopes { get; } = ["streaming", "user-read-email", "user-read-private"];

    public async Task<PlayerToken?> GetTokenAsync(CancellationToken cancellationToken)
    {
        string token;
        DateTimeOffset expiresAt;
        try
        {
            (token, expiresAt) = await tokens.GetWithExpiryAsync(cancellationToken);
        }
        catch (SpotifySignInExpiredException ex)
        {
            throw new MediaBrowseException(SignInExpiredNotice, ex);
        }
        catch (Exception ex) when (ex.IsRecoverable(cancellationToken))
        {
            throw new MediaBrowseException(UnreachableNotice, ex);
        }

        return PlayerNotice() is null ? new PlayerToken(token, expiresAt) : null;
    }

    private string? PlayerNotice() =>
        tokens.GrantedScopes is { } granted && SpotifyBrowseMapper.MissingScopes(granted, PlayerScopes).Count > 0
            ? PlayerSignInNotice
            : null;
}
