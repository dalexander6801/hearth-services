<#
.SYNOPSIS
  Ships the committed state of hearth-services and hearth-ui to the Pi and restarts the panel.

.DESCRIPTION
  Sends `git archive HEAD` of each repo over SSH, builds the containers on the Pi (pulling fresh
  base images each time) and reloads
  the kiosk browser. Uncommitted changes are not deployed. Needs key-based SSH to the Pi (the
  "hearth-pi" alias in ~/.ssh/config by default) and pi/provision.sh to have been run there once.

.EXAMPLE
  .\deploy\deploy.ps1

.EXAMPLE
  .\deploy\deploy.ps1 -PiHost 192.168.1.20 -User pi
#>
param(
    # An ~/.ssh/config alias, or a host name or address.
    [string] $PiHost = 'hearth-pi',
    # Leave empty when the alias already names the user.
    [string] $User = '',
    [string] $UiRepo = (Join-Path $PSScriptRoot '..\..\hearth-ui')
)

$ErrorActionPreference = 'Stop'
$servicesRepo = Resolve-Path (Join-Path $PSScriptRoot '..')
$uiRepo = Resolve-Path $UiRepo
$target = if ($User) { "$User@$PiHost" } else { $PiHost }
# scp and ssh wait forever on a connection that has gone dead, and a copy over the Pi's Wi-Fi can
# stall that way (with its cable plugged in too, the Pi answers over the cable). These end a dead
# connection within a minute, so the deploy fails instead of hanging. A long, quiet build is fine:
# the Pi still answers the keepalives.
$sshOptions = @('-o', 'ConnectTimeout=10', '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=4')

function Send-Repo([string] $repo, [string] $name) {
    Write-Host "Sending $name..."
    $archive = Join-Path ([IO.Path]::GetTempPath()) "$name.tar"
    git -C $repo archive --format=tar -o $archive HEAD
    if ($LASTEXITCODE -ne 0) { throw "git archive failed for $name" }
    scp -q @sshOptions $archive "${target}:/tmp/$name.tar"
    if ($LASTEXITCODE -ne 0) { throw "scp failed for $name" }
    ssh @sshOptions $target "rm -rf /opt/hearth/$name && mkdir -p /opt/hearth/$name && tar -xf /tmp/$name.tar -C /opt/hearth/$name && rm /tmp/$name.tar"
    if ($LASTEXITCODE -ne 0) { throw "unpack failed for $name" }
    Remove-Item $archive
}

Send-Repo $servicesRepo 'hearth-services'
Send-Repo $uiRepo 'hearth-ui'

Write-Host 'Building and restarting on the Pi (the first build takes several minutes)...'
# --pull fetches the current base images (dotnet/sdk, dotnet/aspnet, node, nginx) on every build, so
# their security fixes reach the Pi; without it Docker keeps reusing the copies it cached first.
# Each build leaves the previous images behind untagged; prune them so the SD card doesn't fill.
ssh @sshOptions $target 'cd /opt/hearth/hearth-services/deploy && docker compose build --pull && docker compose up -d && docker image prune -f >/dev/null && sudo systemctl restart hearth-kiosk'
if ($LASTEXITCODE -ne 0) { throw 'remote build or restart failed' }

Write-Host 'Deployed.'
