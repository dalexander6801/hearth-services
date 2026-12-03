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
  The backend on the Pi reads the file only when its container is created, so deploy afterwards
  (a plain `docker compose restart` keeps the old values; `docker compose up -d` picks them up).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\deploy\push-env.ps1
#>
param(
    # An ~/.ssh/config alias, host name or address (optionally user@); never an ssh option.
    [ValidatePattern('^[\w.@:][\w.@:-]*$')] [string] $PiHost = 'hearth-pi'
)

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

# The content goes over ssh's standard input, never on a command line or into a file on this PC.
# On the Pi, umask 077 makes .env.new mode 600 from the moment it exists (a stale one is removed
# first, since writing into an existing file keeps its old mode), so no other user can ever read it.
# The bytes are written to the ssh process directly: a PowerShell pipeline to a native program would
# re-encode them and add Windows line endings.
$payload = [Text.UTF8Encoding]::new($false).GetBytes(($lines -join "`n") + "`n")
$remote = 'umask 077 && rm -f /opt/hearth/.env.new && cat > /opt/hearth/.env.new && chmod 600 /opt/hearth/.env.new && mv -f /opt/hearth/.env.new /opt/hearth/.env'
$start = [Diagnostics.ProcessStartInfo]::new('ssh.exe')
$start.Arguments = "-T $PiHost ""$remote"""
$start.UseShellExecute = $false
$start.RedirectStandardInput = $true
# Process.Start wraps the redirected input in a writer using the console's input encoding, and when that
# is UTF-8 with a byte-order mark it sends the mark first, which would corrupt the first line. So start
# ssh while the console's input encoding is UTF-8 without one.
$consoleEncoding = [Console]::InputEncoding
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
try {
    $ssh = [Diagnostics.Process]::Start($start)
}
finally {
    [Console]::InputEncoding = $consoleEncoding
}
try {
    $ssh.StandardInput.BaseStream.Write($payload, 0, $payload.Length)
    $ssh.StandardInput.Close()
    $ssh.WaitForExit()
    if ($ssh.ExitCode -ne 0) { throw 'Writing the file on the Pi failed.' }
}
finally {
    $ssh.Dispose()
}

Write-Host "Wrote /opt/hearth/.env on $PiHost with: $($settings.Keys -join ', ')"
