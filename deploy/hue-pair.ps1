<#
.SYNOPSIS
  Pairs Hearth with a Philips Hue bridge and stores the app key without showing it.

.DESCRIPTION
  Asks the bridge for an application key, retrying until someone presses the round link button
  on top of the bridge (or the time runs out). Also reads the bridge's certificate fingerprint so
  the adapter can pin it.

  By default the three settings (Hue:BridgeAddress, Hue:AppKey, Hue:CertificateSha256) go into
  .NET user secrets for src/Hearth.Api, which live in your profile, outside the repo, and are read
  when the API runs in Development. With -EnvFile they are written as Hue__* lines into that file
  instead (for /opt/hearth/.env on the Pi). The key is never printed.

.EXAMPLE
  .\deploy\hue-pair.ps1 -Bridge 192.168.1.10
#>
param(
    [Parameter(Mandatory)] [string] $Bridge,
    [int] $TimeoutSeconds = 180,
    [string] $EnvFile
)

$ErrorActionPreference = 'Stop'

function Get-CertificateSha256([string] $address) {
    $tcp = [Net.Sockets.TcpClient]::new($address, 443)
    try {
        # The bridge's certificate is signed by Signify's private root, so accept it here only to read it.
        $ssl = [Net.Security.SslStream]::new($tcp.GetStream(), $false, { $true })
        $ssl.AuthenticateAsClient($address)
        $raw = $ssl.RemoteCertificate.GetRawCertData()
        $sha = [Security.Cryptography.SHA256]::Create()
        return ([BitConverter]::ToString($sha.ComputeHash($raw)) -replace '-', '')
    }
    finally {
        $tcp.Dispose()
    }
}

$fingerprint = Get-CertificateSha256 $Bridge
Write-Host "Bridge certificate SHA-256: $fingerprint"
Write-Host "Press the link button on the bridge now. Waiting up to $TimeoutSeconds seconds..."

# Windows PowerShell mangles quotes and encoding when passing JSON to a native program, so send it from a file.
$body = New-TemporaryFile
# No "generatekey": that only adds the entertainment-streaming client key, which Hearth doesn't use, and
# this bridge firmware (1.78) rejects it with "parameter, generatekey, not available".
[IO.File]::WriteAllText($body, '{"devicetype":"hearth#panel"}')
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$key = $null
while (-not $key) {
    # curl.exe ships with Windows; -k because the certificate is checked by fingerprint above.
    $response = curl.exe -sk --max-time 5 -X POST "https://$Bridge/api" -H 'Content-Type: application/json' --data-binary "@$body"
    if ($LASTEXITCODE -ne 0) { throw "The bridge at $Bridge did not answer (curl exit $LASTEXITCODE)." }

    $result = @($response | ConvertFrom-Json)[0]
    if ($result.success) {
        $key = $result.success.username
    }
    elseif ($result.error.type -ne 101) {
        throw "The bridge refused pairing: $($result.error.description)"
    }
    elseif ((Get-Date) -gt $deadline) {
        throw 'Timed out waiting for the link button.'
    }
    else {
        Start-Sleep -Seconds 2
    }
}
Remove-Item $body

if ($EnvFile) {
    $kept = if (Test-Path $EnvFile) { Get-Content $EnvFile | Where-Object { $_ -notmatch '^Hue__(BridgeAddress|AppKey|CertificateSha256)=' } } else { @() }
    $lines = @($kept) + @("Hue__BridgeAddress=$Bridge", "Hue__AppKey=$key", "Hue__CertificateSha256=$fingerprint")
    Set-Content -Path $EnvFile -Value $lines -Encoding ascii
    Write-Host "Paired. Settings written to $EnvFile."
}
else {
    # The file `dotnet user-secrets` manages for <UserSecretsId>hearth-services-api</UserSecretsId>. Written
    # directly: Windows PowerShell mangles JSON piped to a native program, and an argument would show the key.
    $file = Join-Path $env:APPDATA 'Microsoft\UserSecrets\hearth-services-api\secrets.json'
    $secrets = [ordered]@{}
    if (Test-Path $file) {
        (Get-Content $file -Raw | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $secrets[$_.Name] = $_.Value }
    }
    $secrets['Hue:BridgeAddress'] = $Bridge
    $secrets['Hue:AppKey'] = $key
    $secrets['Hue:CertificateSha256'] = $fingerprint
    New-Item -ItemType Directory -Force (Split-Path $file) | Out-Null
    [IO.File]::WriteAllText($file, ($secrets | ConvertTo-Json))
    Write-Host 'Paired. Settings stored in user secrets for Hearth.Api (dotnet user-secrets list --project src/Hearth.Api).'
}
