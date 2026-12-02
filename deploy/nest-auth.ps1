<#
.SYNOPSIS
  Connects Hearth to a Nest thermostat once, through Google's Smart Device Management API, and
  stores the settings without showing the secrets.

.DESCRIPTION
  Before running this you need (see the Nest section of deploy/.env.example):
    - a Device Access project (https://console.nest.google.com/device-access, US$5 one time) and its
      project id;
    - a Google Cloud project with the Smart Device Management API enabled, and an OAuth client of
      type "Web application" with https://www.google.com as an authorized redirect URI.

  The script opens Google's account-linking page. Allow access to the thermostat there. Google then
  sends the browser to https://www.google.com with a code in the address bar: copy the whole
  address and paste it here (it is not shown). The script trades the code for a refresh token, then
  lists the devices once, which Google needs to finish linking, and names the thermostats it found.

  By default everything is read from, and written to, .NET user secrets for src/Hearth.Api (in
  your profile, outside the repo); deploy/push-env.ps1 copies them to the Pi. With -EnvFile the
  settings are written as Nest__* lines into that file instead. Secrets are never printed.

  Run it from your own PowerShell, not from a sandbox: the sandbox sees a different secrets store.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\deploy\nest-auth.ps1 -ProjectId <device-access-project-id> -ClientId <oauth-client-id>
#>
param(
    [string] $ProjectId,
    [string] $ClientId,
    [string] $EnvFile
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$secretsFile = Join-Path $env:APPDATA 'Microsoft\UserSecrets\hearth-services-api\secrets.json'
$secrets = [ordered]@{}
if (Test-Path $secretsFile) {
    (Get-Content $secretsFile -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $secrets[$_.Name] = $_.Value }
}
if (-not $ProjectId) { $ProjectId = $secrets['Nest:ProjectId'] }
if (-not $ClientId) { $ClientId = $secrets['Nest:ClientId'] }
if (-not $ProjectId) { throw 'No Device Access project id. Pass -ProjectId (from the Device Access Console).' }
if (-not $ClientId) { throw 'No OAuth client id. Pass -ClientId (from Google Cloud, APIs & Services, Credentials).' }

function Read-Hidden([string] $prompt) {
    $secure = Read-Host $prompt -AsSecureString
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer).Trim() }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

$clientSecret = $secrets['Nest:ClientSecret']
if (-not $clientSecret) {
    $clientSecret = Read-Hidden 'Paste the OAuth client secret (it will not be shown), then press Enter'
    if (-not $clientSecret) { throw 'No client secret; nothing was stored.' }
}

$redirect = 'https://www.google.com'
$linkParams = [ordered]@{
    redirect_uri  = $redirect
    access_type   = 'offline'
    prompt        = 'consent'
    client_id     = $ClientId
    response_type = 'code'
    scope         = 'https://www.googleapis.com/auth/sdm.service'
}
$query = $linkParams.GetEnumerator() | ForEach-Object { "$($_.Key)=$([Uri]::EscapeDataString($_.Value))" }
$linkUrl = "https://nestservices.google.com/partnerconnections/$ProjectId/auth?" + ($query -join '&')

Write-Host 'Opening Google''s account-linking page. Choose the account, allow the thermostat, then Allow again.'
Write-Host "If no browser opens, visit: $linkUrl"
Start-Process $linkUrl

$answer = Read-Hidden 'When the browser lands on google.com, copy the whole address and paste it here (it will not be shown)'
$code = if ($answer -match '[?&]code=([^&]+)') { [Uri]::UnescapeDataString($Matches[1]) } else { $answer }
if (-not $code -or $code -match '\s') { throw 'That did not look like the address with a code in it; nothing was stored.' }

$tokens = Invoke-RestMethod -Method Post -Uri 'https://www.googleapis.com/oauth2/v4/token' -ContentType 'application/x-www-form-urlencoded' -Body @{
    client_id     = $ClientId
    client_secret = $clientSecret
    code          = $code
    grant_type    = 'authorization_code'
    redirect_uri  = $redirect
}
if (-not $tokens.refresh_token) { throw 'Google returned no refresh token; nothing was stored. Remove Hearth''s access in your Google account and run this again.' }

# Google needs one device list to finish linking; it also shows which thermostats Hearth can see.
$devices = Invoke-RestMethod -Uri "https://smartdevicemanagement.googleapis.com/v1/enterprises/$ProjectId/devices" -Headers @{ Authorization = "Bearer $($tokens.access_token)" }
$thermostats = @($devices.devices | Where-Object { $_.type -eq 'sdm.devices.types.THERMOSTAT' })
if ($thermostats.Count -eq 0) {
    Write-Warning 'Linked, but no thermostat is shared with Hearth. Run this again and allow the thermostat on the linking page.'
}
foreach ($thermostat in $thermostats) {
    $label = $thermostat.traits.'sdm.devices.traits.Info'.customName
    if (-not $label) { $label = ($thermostat.parentRelations | Select-Object -First 1).displayName }
    Write-Host "Found thermostat '$label' (device id $(($thermostat.name -split '/')[-1]))"
}
if ($thermostats.Count -gt 1) {
    Write-Host 'Hearth shows the first one. To pick another, set Nest:DeviceId to its device id with deploy/set-secret.ps1.'
}

$settings = [ordered]@{
    'Nest:ProjectId'    = $ProjectId
    'Nest:ClientId'     = $ClientId
    'Nest:ClientSecret' = $clientSecret
    'Nest:RefreshToken' = $tokens.refresh_token
}
if ($EnvFile) {
    $kept = if (Test-Path $EnvFile) { Get-Content $EnvFile | Where-Object { $_ -notmatch '^Nest__(ProjectId|ClientId|ClientSecret|RefreshToken)=' } } else { @() }
    $lines = $settings.GetEnumerator() | ForEach-Object { "$($_.Key.Replace(':', '__'))=$($_.Value)" }
    Set-Content -Path $EnvFile -Encoding ascii -Value (@($kept) + @($lines))
    Write-Host "Connected. Settings written to $EnvFile."
}
else {
    foreach ($entry in $settings.GetEnumerator()) { $secrets[$entry.Key] = $entry.Value }
    New-Item -ItemType Directory -Force (Split-Path $secretsFile) | Out-Null
    [IO.File]::WriteAllText($secretsFile, ($secrets | ConvertTo-Json))
    Write-Host 'Connected. Settings stored in user secrets for Hearth.Api; run deploy/push-env.ps1 to copy them to the Pi.'
}
