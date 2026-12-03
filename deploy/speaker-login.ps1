<#
.SYNOPSIS
  Signs the panel's own Spotify speaker ("Hearth panel") in to your Spotify account, once.

.DESCRIPTION
  The panel plays Spotify through Bluetooth speakers with go-librespot, which deploy/pi/provision.sh
  installs on the Pi. Before it shows up under Play on, it needs a one-time Spotify sign-in.

  This restarts it on the Pi, finds the sign-in link it logs, and opens that link in your browser
  here. After you approve, Spotify sends the browser to http://127.0.0.1:36842/login, which this
  script forwards to the Pi over SSH, so the sign-in completes there. The Pi keeps it in
  /var/lib/hearth-speaker/state.json, readable only by the speaker's own account; nothing is
  stored on this PC. Until the sign-in completes, the Pi also listens for it on port 36842 on your
  network.

  Needs provision.sh to have been run on the Pi, and the Pi's login user to be able to read the
  system journal (the default user on Raspberry Pi OS can).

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
$port = 36842

if ($Again) {
    Write-Host 'Forgetting the current sign-in (asks for your password on the Pi)...'
    ssh -t $PiHost 'sudo rm -f /var/lib/hearth-speaker/state.json'
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove the sign-in on the Pi.' }
}

$since = ssh $PiHost "date '+%Y-%m-%d %H:%M:%S'"
if ($LASTEXITCODE -ne 0) { throw "Can't reach $PiHost over SSH." }
ssh $PiHost 'sudo -n systemctl restart hearth-speaker'
if ($LASTEXITCODE -ne 0) { throw 'Could not restart hearth-speaker on the Pi. Has deploy/pi/provision.sh been run there?' }

Write-Host 'Waiting for the speaker to ask for a sign-in...'
$link = $null
$log = @()
for ($i = 0; $i -lt 20 -and -not $link; $i++) {
    Start-Sleep -Seconds 1
    $log = @(ssh $PiHost "journalctl -u hearth-speaker --since '$since' --no-pager -o cat")
    $link = ($log | Select-String -Pattern 'https://accounts\.spotify\.com/[^\s"]+' -AllMatches).Matches |
        Select-Object -Last 1 -ExpandProperty Value
}

if (-not $link) {
    Write-Host ($log | Select-Object -Last 15 | Out-String)
    throw 'The speaker did not log a sign-in link (above: its last log lines). If it is already signed in, there is nothing to do; to switch accounts, run this again with -Again.'
}

Write-Host 'Opening the Spotify sign-in in your browser. Approve it there.'
$tunnel = Start-Process ssh -ArgumentList '-N', '-o', 'ExitOnForwardFailure=yes', '-L', "${port}:127.0.0.1:${port}", $PiHost -PassThru -NoNewWindow
try {
    Start-Sleep -Seconds 2
    if ($tunnel.HasExited) { throw "Could not forward port $port to the Pi (is something on this PC already using it?)." }
    Start-Process $link
    Read-Host 'Press Enter once the browser says the sign-in is done'
}
finally {
    if (-not $tunnel.HasExited) { Stop-Process -Id $tunnel.Id }
}

Write-Host 'Done. On the panel: Music, connect a speaker under Bluetooth, then choose "Hearth panel" under Play on.'
