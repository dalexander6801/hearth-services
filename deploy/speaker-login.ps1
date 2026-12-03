<#
.SYNOPSIS
  Signs the panel's own Spotify speaker ("Hearth panel") in to your Spotify account, once.

.DESCRIPTION
  The panel plays Spotify through Bluetooth speakers with go-librespot, which deploy/pi/provision.sh
  installs on the Pi. Before it shows up under Play on, it needs a one-time Spotify sign-in.

  This restarts it on the Pi and shows the sign-in link it logs (https://spotify.com/pair?code=...),
  opening it in your browser here too. Open the link on any device where you're signed in to
  Spotify (a phone works) and approve. The Pi keeps the sign-in in
  /var/lib/hearth-speaker/state.json, readable only by the speaker's own account; nothing is stored
  on this PC and no port is opened. An unused link expires after a while; run this again for a
  fresh one.

  Needs provision.sh to have been run on the Pi, and the Pi's login user to be able to read the
  system journal (the default user on Raspberry Pi OS is in the adm group, which can).

.EXAMPLE
  .\deploy\speaker-login.ps1

.EXAMPLE
  .\deploy\speaker-login.ps1 -Again    # sign in again, e.g. with another account
#>
param(
    # An ~/.ssh/config alias, host name or address (optionally user@); never an ssh option.
    [ValidatePattern('^[\w.@:][\w.@:-]*$')] [string] $PiHost = 'hearth-pi',
    # Forget the current sign-in first.
    [switch] $Again
)

$ErrorActionPreference = 'Stop'

if ($Again) {
    Write-Host 'Forgetting the current sign-in (asks for your password on the Pi)...'
    ssh -t $PiHost 'sudo rm -f /var/lib/hearth-speaker/state.json'
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove the sign-in on the Pi.' }
}

$since = ssh $PiHost "date '+%Y-%m-%d %H:%M:%S'"
if ($LASTEXITCODE -ne 0) { throw "Can't reach $PiHost over SSH." }
ssh $PiHost 'sudo -n systemctl restart hearth-speaker'
if ($LASTEXITCODE -ne 0) { throw 'Could not restart hearth-speaker on the Pi. Has deploy/pi/provision.sh been run there?' }

function Read-SpeakerLog {
    @(ssh $PiHost "journalctl -u hearth-speaker --since '$since' --no-pager -o cat")
}

Write-Host 'Waiting for the speaker to ask for a sign-in...'
$link = $null
$log = @()
for ($i = 0; $i -lt 20 -and -not $link; $i++) {
    Start-Sleep -Seconds 1
    $log = Read-SpeakerLog
    if ($log | Select-String -Pattern 'authenticated' -Quiet) { break }
    $link = ($log | Select-String -Pattern 'https://spotify\.com/pair\S*' -AllMatches).Matches |
        Select-Object -Last 1 -ExpandProperty Value
}

if (-not $link) {
    if ($log | Select-String -Pattern 'authenticated' -Quiet) {
        Write-Host 'Already signed in; nothing to do. To switch accounts, run this again with -Again.'
        return
    }
    Write-Host ($log | Select-Object -Last 15 | Out-String)
    throw 'The speaker did not log a sign-in link (above: its last log lines).'
}

Write-Host ''
Write-Host "Open this link where you're signed in to Spotify, and approve:"
Write-Host "  $link"
Write-Host ''
Start-Process $link

Write-Host 'Waiting for the approval (up to 10 minutes)...'
for ($i = 0; $i -lt 120; $i++) {
    Start-Sleep -Seconds 5
    if (Read-SpeakerLog | Select-String -Pattern 'authenticated' -Quiet) {
        Write-Host 'Signed in. On the panel: Music, connect a speaker under Bluetooth, then choose "Hearth panel" under Play on.'
        return
    }
}
throw 'No approval arrived in 10 minutes. Run this again for a fresh link.'
