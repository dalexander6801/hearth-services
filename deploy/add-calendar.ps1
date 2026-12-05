<#
.SYNOPSIS
  Adds a calendar to the panel: asks for its private iCal address without showing it and saves it,
  with the name the panel shows, to Hearth's .NET user secrets.

.DESCRIPTION
  The panel shows any number of calendars, each in its own colour, in the order they were added.
  Each is a name and a private iCal address, saved as Calendar:Calendars:<n>:Name and :Url in the
  user-secrets store for src/Hearth.Api (id hearth-services-api), in your profile and outside the
  repo. Then run deploy/push-env.ps1 and deploy/deploy.ps1 to put it on the Pi.

  Where to find the address (it is a secret: anyone who has it can read the calendar):
    Google:  calendar.google.com > Settings > the calendar under "Settings for my calendars" >
             "Integrate calendar" > "Secret address in iCal format".
    Outlook: outlook.com > Settings > Calendar > Shared calendars > Publish a calendar >
             "Can view all details" > Publish > the ICS link.
    iCloud:  the Calendar app > the calendar's share button > "Public Calendar" > Copy Link
             (a webcal:// address; the panel reads it over https).

  -List shows the names already saved; -Remove <name> takes one away from this PC's secrets. On
  the Pi, push-env.ps1 keeps lines this PC doesn't have, so remove it from /opt/hearth/.env too.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\deploy\add-calendar.ps1 -Name Family

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\deploy\add-calendar.ps1 -List
#>
[CmdletBinding(DefaultParameterSetName = 'Add')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Add', Position = 0)] [string] $Name,
    [Parameter(Mandatory, ParameterSetName = 'List')] [switch] $List,
    [Parameter(Mandatory, ParameterSetName = 'Remove')] [string] $Remove
)

$ErrorActionPreference = 'Stop'

$file = Join-Path $env:APPDATA 'Microsoft\UserSecrets\hearth-services-api\secrets.json'
$secrets = [ordered]@{}
if (Test-Path $file) {
    (Get-Content $file -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $secrets[$_.Name] = $_.Value }
}

# The calendars already saved, by their number.
$saved = @{}
foreach ($key in @($secrets.Keys)) {
    if ($key -match '^Calendar:Calendars:(\d+):Name$') { $saved[[int]$Matches[1]] = [string]$secrets[$key] }
}

function Save-Secrets {
    New-Item -ItemType Directory -Force (Split-Path $file) | Out-Null
    [IO.File]::WriteAllText($file, ($secrets | ConvertTo-Json))
}

if ($List) {
    if ($saved.Count -eq 0) { Write-Host 'No calendars saved; the panel shows demo events.'; return }
    $saved.Keys | Sort-Object | ForEach-Object { Write-Host "$($_ + 1). $($saved[$_])" }
    return
}

if ($Remove) {
    $number = @($saved.Keys | Where-Object { $saved[$_] -eq $Remove.Trim() })
    if ($number.Count -eq 0) { throw "No calendar called '$Remove' is saved. -List shows them." }
    foreach ($n in $number) {
        $secrets.Remove("Calendar:Calendars:${n}:Name")
        $secrets.Remove("Calendar:Calendars:${n}:Url")
    }
    Save-Secrets
    Write-Host "Removed $Remove. Also delete its Calendar__Calendars__$($number[0])__ lines from /opt/hearth/.env on the Pi."
    return
}

$Name = $Name.Trim()
if (-not $Name) { throw 'Give the calendar a name, such as Family.' }
if ($saved.Values -contains $Name) { throw "A calendar called '$Name' is already saved. -Remove it first to replace it." }

$secure = Read-Host "Paste the private iCal address for $Name (it will not be shown), then press Enter" -AsSecureString
$pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
try {
    $address = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer).Trim()
}
finally {
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
}
if (-not $address) { throw 'Nothing was pasted; nothing was saved.' }

$uri = $null
if (-not [Uri]::TryCreate($address, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -notin @('https', 'webcal')) {
    throw 'That is not an https or webcal address; nothing was saved.'
}

$next = if ($saved.Count -eq 0) { 0 } else { ($saved.Keys | Measure-Object -Maximum).Maximum + 1 }
$secrets["Calendar:Calendars:${next}:Name"] = $Name
$secrets["Calendar:Calendars:${next}:Url"] = $address
Save-Secrets
Write-Host "Saved $Name as calendar $($next + 1) ($($uri.Host)). Run deploy/push-env.ps1, then deploy/deploy.ps1, to show it on the panel."
