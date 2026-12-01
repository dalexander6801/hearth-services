<#
.SYNOPSIS
  Asks for one secret without showing it and saves it to Hearth's .NET user secrets.

.DESCRIPTION
  For development on a PC: the value goes into the user-secrets store for src/Hearth.Api
  (id hearth-services-api), which lives in your profile, outside the repo, and is read when the
  API runs in Development. On the Pi, secrets go in /opt/hearth/.env instead.

.EXAMPLE
  .\deploy\set-secret.ps1 TomTom:ApiKey
#>
param([Parameter(Mandatory)] [string] $Name)

$ErrorActionPreference = 'Stop'

$secure = Read-Host "Paste the value for $Name (it will not be shown), then press Enter" -AsSecureString
$pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
try {
    $value = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer).Trim()
}
finally {
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
}
if (-not $value) { throw 'Nothing was pasted; nothing was saved.' }

$file = Join-Path $env:APPDATA 'Microsoft\UserSecrets\hearth-services-api\secrets.json'
$secrets = [ordered]@{}
if (Test-Path $file) {
    (Get-Content $file -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $secrets[$_.Name] = $_.Value }
}
$secrets[$Name] = $value
New-Item -ItemType Directory -Force (Split-Path $file) | Out-Null
[IO.File]::WriteAllText($file, ($secrets | ConvertTo-Json))
Write-Host "Saved $Name ($($value.Length) characters) to Hearth's user secrets on $env:COMPUTERNAME."
