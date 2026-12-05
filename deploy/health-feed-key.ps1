<#
.SYNOPSIS
  Makes the key one person's phone sends with its Apple Health by the day, and saves it to Hearth's user secrets.

.DESCRIPTION
  The Health page's week comes from each phone's Health Auto Export app: a "REST API" automation posts each day's
  figures to the Pi (port 8091, POST /api/health/feed) with this key, which says whose they are. The script saves
  the key as Health:People:<n>:FeedKey, shows it once so you can enter it in the app, and copies it to the
  clipboard. Then deploy/push-env.ps1 brings it to the Pi. Running it again makes a new key; the old one stops
  working once the new one is on the Pi.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\deploy\health-feed-key.ps1 -Person 0
#>
param(
    # Their number in the Health settings: 0 for Health:People:0.
    [Parameter(Mandatory)] [ValidateRange(0, 9)] [int] $Person,
    # How the phone reaches the Pi; the same address as its Home Assistant automation.
    [string] $PiAddress = '<pi-address>'
)

$ErrorActionPreference = 'Stop'

# 26 letters and digits without look-alikes (no 0, 1, l, o): easy to type on a phone, about 130 bits.
$alphabet = 'abcdefghijkmnpqrstuvwxyz23456789'
$bytes = [byte[]]::new(26)
# Create().GetBytes, not Fill: Windows PowerShell 5.1 runs on .NET Framework, which has no Fill.
$random = [Security.Cryptography.RandomNumberGenerator]::Create()
try { $random.GetBytes($bytes) } finally { $random.Dispose() }
$key = -join ($bytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })

$name = "Health:People:${Person}:FeedKey"
$file = Join-Path $env:APPDATA 'Microsoft\UserSecrets\hearth-services-api\secrets.json'
$secrets = [ordered]@{}
if (Test-Path $file) {
    (Get-Content $file -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $secrets[$_.Name] = $_.Value }
}
$secrets[$name] = $key
New-Item -ItemType Directory -Force (Split-Path $file) | Out-Null
[IO.File]::WriteAllText($file, ($secrets | ConvertTo-Json))
Set-Clipboard -Value $key

Write-Host "Saved $name to Hearth's user secrets on $env:COMPUTERNAME (also on the clipboard)."
Write-Host ''
Write-Host "  Key: $key"
Write-Host ''
Write-Host 'In Health Auto Export on their iPhone: Automations > + > REST API, then'
Write-Host "  URL:            http://${PiAddress}:8091/api/health/feed"
Write-Host "  Headers:        Authorization = Bearer $key"
Write-Host '  Data type:      Health Metrics; metrics: step count, exercise time, active energy, stand hours,'
Write-Host '                  sleep analysis, resting heart rate, heart rate variability, dietary energy, weight'
Write-Host '  Export format:  JSON; date range: Last 7 Days; summarize data on; time grouping: Days'
Write-Host '  Sync cadence:   every hour or so'
Write-Host ''
Write-Host 'Then run deploy/push-env.ps1 and restart the backend on the Pi.'
