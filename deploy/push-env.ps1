<#
.SYNOPSIS
  Copies Hearth's settings from this PC's .NET user secrets to /opt/hearth/.env on the Pi.

.DESCRIPTION
  Reads the user-secrets store for src/Hearth.Api (id hearth-services-api), turns each
  "Section:Key" into the "Section__Key" form .NET reads from the environment, and replaces
  /opt/hearth/.env on the Pi with the result (mode 600, owned by the login user). Lines already in
  the Pi's file for settings this PC doesn't have are kept. Values are never printed; only the
  setting names are listed.

  Run it from your own PowerShell, not from a sandbox: the sandbox sees a different secrets store.
  The backend on the Pi reads the file when its container starts, so deploy (or restart) afterwards.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\deploy\push-env.ps1
#>
param([string] $PiHost = 'hearth-pi')

$ErrorActionPreference = 'Stop'
$file = Join-Path $env:APPDATA 'Microsoft\UserSecrets\hearth-services-api\secrets.json'
if (-not (Test-Path $file)) { throw "No user secrets at $file." }

$settings = [ordered]@{}
(Get-Content $file -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object {
    $settings[$_.Name.Replace(':', '__')] = [string]$_.Value
}

# Keep the Pi's lines for anything this PC doesn't set.
$current = & ssh.exe $PiHost 'cat /opt/hearth/.env 2>/dev/null'
if ($LASTEXITCODE -ne 0) { throw "Could not reach $PiHost." }
$kept = @($current | Where-Object { $_ -match '^\s*#' -or ($_ -match '^([^=]+)=' -and -not $settings.Contains($Matches[1])) })

$lines = @('# Written by deploy/push-env.ps1 from the PC''s user secrets. Do not commit.') +
    ($kept | Where-Object { $_ -notmatch '^# Written by deploy/push-env.ps1' }) +
    ($settings.Keys | ForEach-Object { "$_=$($settings[$_])" })

# Through a temporary file with Unix line endings, removed straight after.
$temp = New-TemporaryFile
try {
    [IO.File]::WriteAllText($temp, (($lines -join "`n") + "`n"))
    & scp.exe -q $temp "${PiHost}:/opt/hearth/.env.new"
    if ($LASTEXITCODE -ne 0) { throw 'Copying to the Pi failed.' }
    & ssh.exe $PiHost 'chmod 600 /opt/hearth/.env.new && mv /opt/hearth/.env.new /opt/hearth/.env'
    if ($LASTEXITCODE -ne 0) { throw 'Installing the file on the Pi failed.' }
}
finally {
    Remove-Item $temp -ErrorAction SilentlyContinue
}

Write-Host "Wrote /opt/hearth/.env on $PiHost with: $($settings.Keys -join ', ')"
