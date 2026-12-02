<#
.SYNOPSIS
  Pairs Hearth with a Philips Hue bridge and stores the app key without showing it.

.DESCRIPTION
  Reads the bridge's certificate fingerprint (trust on first use), then asks the bridge for an
  application key, retrying until someone presses the round link button on top of the bridge (or
  the time runs out). Every key request goes over a connection whose certificate must match that
  fingerprint, and the adapter pins the same fingerprint afterwards.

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
        # Nothing is sent on this connection; the key requests below are pinned to what it presents.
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

# An HttpClient that only completes a connection to the bridge whose certificate was read above: its
# validation callback accepts a certificate whose SHA-256 equals that fingerprint and nothing else.
# Compiled C# rather than a script block, because HttpClient may run the callback on a thread that has
# no PowerShell runspace.
$references = @{}
if ($PSVersionTable.PSEdition -ne 'Core') {
    # Windows PowerShell (.NET Framework) does not load or reference System.Net.Http by default.
    Add-Type -AssemblyName System.Net.Http
    $references = @{ ReferencedAssemblies = 'System.Net.Http' }
}
Add-Type @references -TypeDefinition @"
using System;
using System.Net.Http;
using System.Security.Cryptography;

public static class HearthHuePinnedClient
{
    public static HttpClient Create(string sha256Hex, TimeSpan timeout)
    {
        string pinned = sha256Hex.Replace(":", "").Trim().ToUpperInvariant();
        HttpClientHandler handler = new HttpClientHandler();
        handler.ServerCertificateCustomValidationCallback = (request, certificate, chain, errors) =>
        {
            if (certificate == null) { return false; }
            using (SHA256 sha = SHA256.Create())
            {
                string presented = BitConverter.ToString(sha.ComputeHash(certificate.GetRawCertData())).Replace("-", "");
                return string.Equals(presented, pinned, StringComparison.Ordinal);
            }
        };
        HttpClient client = new HttpClient(handler, true);
        client.Timeout = timeout;
        return client;
    }
}
"@

$fingerprint = Get-CertificateSha256 $Bridge
Write-Host "Bridge certificate SHA-256: $fingerprint"
Write-Host "Press the link button on the bridge now. Waiting up to $TimeoutSeconds seconds..."

# The bridge speaks TLS 1.2, which Windows PowerShell does not always offer by default.
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
# Trust on first use: the fingerprint comes from the first connection above, and the key is asked for
# and received only over connections that present that same certificate. Anything else at the address
# fails the TLS handshake before the request is sent.
# No "generatekey": that only adds the entertainment-streaming client key, which Hearth doesn't use, and
# this bridge firmware (1.78) rejects it with "parameter, generatekey, not available".
$body = '{"devicetype":"hearth#panel"}'
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$key = $null
$client = [HearthHuePinnedClient]::Create($fingerprint, [TimeSpan]::FromSeconds(5))
try {
    while (-not $key) {
        try {
            $content = [Net.Http.StringContent]::new($body, [Text.Encoding]::UTF8, 'application/json')
            $reply = $client.PostAsync("https://$Bridge/api", $content).GetAwaiter().GetResult()
            $response = $reply.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        }
        catch {
            throw "The bridge at $Bridge did not answer over a connection presenting certificate $fingerprint ($($_.Exception.GetBaseException().Message))."
        }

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
}
finally {
    $client.Dispose()
}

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
