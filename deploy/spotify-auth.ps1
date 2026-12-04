<#
.SYNOPSIS
  Connects Hearth to a Spotify account once, and stores the refresh token without showing it.

.DESCRIPTION
  Uses Spotify's Authorization Code flow with PKCE, so no client secret is involved. Opens the
  Spotify sign-in page in your browser; after you approve, Spotify sends the browser back to
  http://127.0.0.1:<Port>/callback, where this script is listening, and the script trades the
  code for tokens.

  The redirect URI must be registered on the app's page in the Spotify developer dashboard,
  exactly as http://127.0.0.1:8888/callback (Spotify does not accept "localhost").

  By default the client id is read from, and the refresh token written to, .NET user secrets for
  src/Hearth.Api (in your profile, outside the repo). With -EnvFile they are written as
  Spotify__* lines into that file instead. The tokens are never printed. A refresh token lasts
  six months from approval, so run this again about twice a year.

.EXAMPLE
  .\deploy\spotify-auth.ps1
#>
param(
    [string] $ClientId,
    [int] $Port = 8888,
    [int] $TimeoutSeconds = 300,
    [string] $EnvFile
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$secretsFile = Join-Path $env:APPDATA 'Microsoft\UserSecrets\hearth-services-api\secrets.json'
$secrets = [ordered]@{}
if (Test-Path $secretsFile) {
    (Get-Content $secretsFile -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $secrets[$_.Name] = $_.Value }
}
if (-not $ClientId) { $ClientId = $secrets['Spotify:ClientId'] }
if (-not $ClientId) { throw 'No client id. Pass -ClientId, or: dotnet user-secrets set Spotify:ClientId <id> --project src/Hearth.Api' }

# Only what the backend uses (src/Hearth.Infrastructure/Spotify):
#   user-read-playback-state      the player and the device list (GET me/player, me/player/devices)
#   user-modify-playback-state    play (including choosing an album, playlist or track), pause, next,
#                                 previous, volume, shuffle, repeat, seek, add to queue, and moving
#                                 playback to another speaker (me/player/*)
#   playlist-read-private         the music browser: your playlists and their songs (GET me/playlists,
#   playlist-read-collaborative     playlists/{id}), including collaborative ones
#   user-library-read             saved albums and Liked Songs (GET me/albums, me/tracks)
#   user-read-recently-played     recent plays (GET me/player/recently-played)
#   streaming                     the panel's own speaker: the kiosk browser plays Spotify with the
#   user-read-email                 Web Playback SDK, which requires these three on its token
#   user-read-private               (GET /api/media/player-token hands it the token)
# Search, albums and artists need no scope. SpotifyBrowseMapper.BrowseScopes lists the browser's
# four and SpotifyMedia.PlayerScopes the player's three; the panel's health screen asks for this
# script again while a sign-in lacks them. Add a scope
# here only together with code that calls an endpoint needing it, then run this script again: a
# refresh token keeps the scopes it was approved with.
$scopes = @(
    'user-read-playback-state', 'user-modify-playback-state',
    'playlist-read-private', 'playlist-read-collaborative', 'user-library-read', 'user-read-recently-played',
    'streaming', 'user-read-email', 'user-read-private'
) -join ' '

function New-RandomText([int] $length) {
    $alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~'
    $bytes = New-Object byte[] $length
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
}

function ConvertTo-Base64Url([byte[]] $bytes) {
    [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

$verifier = New-RandomText 64
$challenge = ConvertTo-Base64Url ([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::ASCII.GetBytes($verifier)))
$state = New-RandomText 24
$redirect = "http://127.0.0.1:$Port/callback"

$query = @{
    client_id             = $ClientId
    response_type         = 'code'
    redirect_uri          = $redirect
    code_challenge_method = 'S256'
    code_challenge        = $challenge
    state                 = $state
    scope                 = $scopes
}.GetEnumerator() | ForEach-Object { "$($_.Key)=$([Uri]::EscapeDataString($_.Value))" }
$authorizeUrl = 'https://accounts.spotify.com/authorize?' + ($query -join '&')

# A bare TCP listener: HttpListener needs administrator rights for 127.0.0.1 on Windows.
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
$listener.Start()
try {
    Write-Host 'Opening the Spotify sign-in page. Approve Hearth there.'
    Write-Host "If no browser opens, visit: $authorizeUrl"
    Start-Process $authorizeUrl

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $params = $null
    while (-not $params) {
        if ((Get-Date) -gt $deadline) { throw 'Timed out waiting for Spotify to send the browser back.' }
        if (-not $listener.Pending()) { Start-Sleep -Milliseconds 200; continue }

        $client = $listener.AcceptTcpClient()
        try {
            $stream = $client.GetStream()
            $reader = [IO.StreamReader]::new($stream)
            $requestLine = $reader.ReadLine()
            $target = ($requestLine -split ' ')[1]
            $ok = $target -like '/callback?*'
            $message = if ($ok) { 'Hearth is connected to Spotify. You can close this tab.' } else { 'Not found.' }
            $html = "<!doctype html><meta charset=utf-8><title>Hearth</title><p style='font:20px system-ui;margin:40px'>$message</p>"
            $status = if ($ok) { '200 OK' } else { '404 Not Found' }
            $response = [Text.Encoding]::UTF8.GetBytes("HTTP/1.1 $status`r`nContent-Type: text/html; charset=utf-8`r`nContent-Length: $([Text.Encoding]::UTF8.GetByteCount($html))`r`nConnection: close`r`n`r`n$html")
            $stream.Write($response, 0, $response.Length)
            if ($ok) {
                $params = @{}
                foreach ($pair in ($target.Split('?', 2)[1] -split '&')) {
                    $name, $value = $pair.Split('=', 2)
                    $params[$name] = [Uri]::UnescapeDataString(($value -replace '\+', ' '))
                }
            }
        }
        finally {
            $client.Dispose()
        }
    }
}
finally {
    $listener.Stop()
}

if ($params['state'] -ne $state) { throw 'The answer from Spotify did not match this request; nothing was stored.' }
if ($params['error']) { throw "Spotify did not connect: $($params['error'])" }

$tokens = Invoke-RestMethod -Method Post -Uri 'https://accounts.spotify.com/api/token' -ContentType 'application/x-www-form-urlencoded' -Body @{
    grant_type    = 'authorization_code'
    code          = $params['code']
    redirect_uri  = $redirect
    client_id     = $ClientId
    code_verifier = $verifier
}
if (-not $tokens.refresh_token) { throw 'Spotify returned no refresh token; nothing was stored.' }
# The refresh token lasts six months from now; the panel warns two weeks before.
$authorizedAt = (Get-Date).ToUniversalTime().ToString('o')

if ($EnvFile) {
    $kept = if (Test-Path $EnvFile) { Get-Content $EnvFile | Where-Object { $_ -notmatch '^Spotify__(ClientId|RefreshToken|AuthorizedAt)=' } } else { @() }
    Set-Content -Path $EnvFile -Encoding ascii -Value (@($kept) + @("Spotify__ClientId=$ClientId", "Spotify__RefreshToken=$($tokens.refresh_token)", "Spotify__AuthorizedAt=$authorizedAt"))
    Write-Host "Connected. Settings written to $EnvFile."
}
else {
    $secrets['Spotify:ClientId'] = $ClientId
    $secrets['Spotify:RefreshToken'] = $tokens.refresh_token
    $secrets['Spotify:AuthorizedAt'] = $authorizedAt
    New-Item -ItemType Directory -Force (Split-Path $secretsFile) | Out-Null
    [IO.File]::WriteAllText($secretsFile, ($secrets | ConvertTo-Json))
    Write-Host "Connected (scopes: $($tokens.scope)). Refresh token stored in user secrets for Hearth.Api."
}
