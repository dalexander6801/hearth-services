<#
.SYNOPSIS
  Connects one person's Strava account to Hearth's Health page, and stores the refresh token without showing it.

.DESCRIPTION
  Uses Strava's Authorization Code flow. Opens the Strava sign-in page in your browser; after the person approves,
  Strava sends the browser back to http://127.0.0.1:<Port>/callback, where this script is listening, and the
  script trades the code for tokens.

  Set up once: make an API application at https://www.strava.com/settings/api with the Authorization Callback
  Domain 127.0.0.1, then store its id and secret:
    dotnet user-secrets set Strava:ClientId <id> --project src/Hearth.Api
    .\deploy\set-secret.ps1 Strava:ClientSecret

  Run it once per person, with -Person set to their place in Health:People (0 for the first). The browser must be
  signed in to that person's Strava account: for the second person, sign out of Strava first, or open the printed
  address in a private window.

  The refresh token is written to .NET user secrets for src/Hearth.Api (in your profile, outside the repo) as
  Health:People:<Person>:StravaRefreshToken; with -EnvFile, as a Health__People__<Person>__StravaRefreshToken line
  in that file instead. Then deploy/push-env.ps1 takes it to the Pi. Tokens are never printed.

.EXAMPLE
  .\deploy\strava-auth.ps1 -Person 0
#>
param(
    [Parameter(Mandatory)] [int] $Person,
    [string] $ClientId,
    [int] $Port = 8889,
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
if (-not $ClientId) { $ClientId = $secrets['Strava:ClientId'] }
if (-not $ClientId) { throw 'No client id. Pass -ClientId, or: dotnet user-secrets set Strava:ClientId <id> --project src/Hearth.Api' }
$clientSecret = $secrets['Strava:ClientSecret']
if (-not $clientSecret) { throw 'No client secret. Store it first: .\deploy\set-secret.ps1 Strava:ClientSecret' }

$name = $secrets["Health:People:${Person}:Name"]
$who = if ($name) { $name } else { "person $Person" }

function New-RandomText([int] $length) {
    $alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'
    $bytes = New-Object byte[] $length
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })
}

$state = New-RandomText 24
$redirect = "http://127.0.0.1:$Port/callback"

# activity:read_all: the person's activities, the private ones included (GET /athlete/activities). Nothing else.
$query = @{
    client_id       = $ClientId
    response_type   = 'code'
    redirect_uri    = $redirect
    approval_prompt = 'force'
    scope           = 'activity:read_all'
    state           = $state
}.GetEnumerator() | ForEach-Object { "$($_.Key)=$([Uri]::EscapeDataString($_.Value))" }
$authorizeUrl = 'https://www.strava.com/oauth/authorize?' + ($query -join '&')

# A bare TCP listener: HttpListener needs administrator rights for 127.0.0.1 on Windows.
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
$listener.Start()
try {
    Write-Host "Opening the Strava sign-in page. Sign in as $who and approve Hearth there."
    Write-Host "If no browser opens, or it is signed in as someone else, visit in a private window: $authorizeUrl"
    Start-Process $authorizeUrl

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $params = $null
    while (-not $params) {
        if ((Get-Date) -gt $deadline) { throw 'Timed out waiting for Strava to send the browser back.' }
        if (-not $listener.Pending()) { Start-Sleep -Milliseconds 200; continue }

        $client = $listener.AcceptTcpClient()
        try {
            $stream = $client.GetStream()
            $reader = [IO.StreamReader]::new($stream)
            $requestLine = $reader.ReadLine()
            $target = ($requestLine -split ' ')[1]
            $ok = $target -like '/callback?*'
            $message = if ($ok) { 'Hearth is connected to Strava. You can close this tab.' } else { 'Not found.' }
            $html = "<!doctype html><meta charset=utf-8><title>Hearth</title><p style='font:20px system-ui;margin:40px'>$message</p>"
            $status = if ($ok) { '200 OK' } else { '404 Not Found' }
            $response = [Text.Encoding]::UTF8.GetBytes("HTTP/1.1 $status`r`nContent-Type: text/html; charset=utf-8`r`nContent-Length: $([Text.Encoding]::UTF8.GetByteCount($html))`r`nConnection: close`r`n`r`n$html")
            $stream.Write($response, 0, $response.Length)
            if ($ok) {
                $params = @{}
                foreach ($pair in ($target.Split('?', 2)[1] -split '&')) {
                    $key, $value = $pair.Split('=', 2)
                    $params[$key] = [Uri]::UnescapeDataString(($value -replace '\+', ' '))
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

if ($params['state'] -ne $state) { throw 'The answer from Strava did not match this request; nothing was stored.' }
if ($params['error']) { throw "Strava did not connect: $($params['error'])" }
if (($params['scope'] -split ',') -notcontains 'activity:read_all') {
    throw 'The box to share activities was unticked on Strava''s page; run this again and leave it ticked. Nothing was stored.'
}

$tokens = Invoke-RestMethod -Method Post -Uri 'https://www.strava.com/oauth/token' -ContentType 'application/x-www-form-urlencoded' -Body @{
    client_id     = $ClientId
    client_secret = $clientSecret
    code          = $params['code']
    grant_type    = 'authorization_code'
}
if (-not $tokens.refresh_token) { throw 'Strava returned no refresh token; nothing was stored.' }

if ($EnvFile) {
    $line = "Health__People__${Person}__StravaRefreshToken"
    $kept = if (Test-Path $EnvFile) { Get-Content $EnvFile | Where-Object { $_ -notmatch "^$line=" } } else { @() }
    Set-Content -Path $EnvFile -Encoding ascii -Value (@($kept) + @("$line=$($tokens.refresh_token)"))
    Write-Host "Connected $who. Setting written to $EnvFile."
}
else {
    $secrets["Health:People:${Person}:StravaRefreshToken"] = $tokens.refresh_token
    New-Item -ItemType Directory -Force (Split-Path $secretsFile) | Out-Null
    [IO.File]::WriteAllText($secretsFile, ($secrets | ConvertTo-Json))
    Write-Host "Connected $who. Refresh token stored in user secrets for Hearth.Api; run deploy/push-env.ps1 to take it to the Pi."
}
