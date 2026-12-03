[CmdletBinding()]
param(
    [System.Net.IPAddress]$Address,
    [ValidateRange(1, 65535)][int]$LanPort = 17360,
    [ValidateRange(1, 65535)][int]$LocalPort = 17361,
    [string]$StateDirectory = (Join-Path $env:LOCALAPPDATA 'Loch'),
    [switch]$PrepareOnly,
    [switch]$StartService,
    [switch]$RenewCertificate
)

$ErrorActionPreference = 'Stop'
$desktop = Join-Path $PSScriptRoot 'LanDeviceBridge.Desktop.exe'
$hostProgram = Join-Path $PSScriptRoot 'LanDeviceBridge.Host.exe'
if (!(Test-Path -LiteralPath $desktop) -or !(Test-Path -LiteralPath $hostProgram)) {
    throw 'Run Start-Loch.ps1 from the extracted Windows release.'
}
if ($LanPort -eq $LocalPort) { throw 'LanPort and LocalPort must be different.' }

function Test-LochAddress([System.Net.IPAddress]$Ip) {
    if ($Ip.AddressFamily -ne [System.Net.Sockets.AddressFamily]::InterNetwork) { return $false }
    $octets = $Ip.GetAddressBytes()
    return ($octets[0] -in 10,127 -or ($octets[0] -eq 192 -and $octets[1] -eq 168) -or
        ($octets[0] -eq 172 -and $octets[1] -ge 16 -and $octets[1] -le 31))
}

if (!$Address) {
    $candidates = @(Get-NetIPConfiguration | Where-Object IPv4DefaultGateway |
        ForEach-Object { $_.IPv4Address.IPAddress } | Where-Object { $_ -and (Test-LochAddress $_) } |
        Sort-Object -Unique)
    if ($candidates.Count -ne 1) {
        throw 'Pass -Address with the private IPv4 address the phone can reach.'
    }
    $Address = $candidates[0]
}
if (!(Test-LochAddress $Address)) { throw 'Choose a private IPv4 address.' }

Add-Type -AssemblyName System.Security
function Read-LochSecret([string]$Path) {
    $scope = [System.Security.Cryptography.DataProtectionScope]::CurrentUser
    if (!(Test-Path -LiteralPath $Path)) {
        $bytes = [byte[]]::new(32)
        $generator = [System.Security.Cryptography.RandomNumberGenerator]::Create()
        try { $generator.GetBytes($bytes) }
        finally { $generator.Dispose() }
        $envelope = [System.Security.Cryptography.ProtectedData]::Protect($bytes, $null, $scope)
        $handle = [IO.File]::Open($Path, [IO.FileMode]::CreateNew)
        try { $handle.Write($envelope, 0, $envelope.Length) }
        finally { $handle.Dispose() }
    }
    $secret = [System.Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($Path), $null, $scope)
    return [BitConverter]::ToString($secret).Replace('-', '')
}

$StateDirectory = [IO.Path]::GetFullPath($StateDirectory)
$profile = Join-Path $StateDirectory "Portable\$Address"
[IO.Directory]::CreateDirectory($profile) | Out-Null
$password = Read-LochSecret (Join-Path $profile 'certificate-password.dpapi')
$localToken = Read-LochSecret (Join-Path $profile 'local-token.dpapi')
$environment = @{
    BRIDGE_ADDRESS = $Address.IPAddressToString
    BRIDGE_LAN_PORT = [string]$LanPort
    BRIDGE_LOCAL_PORT = [string]$LocalPort
    BRIDGE_CERTIFICATE_PASSWORD = $password
    BRIDGE_LOCAL_TOKEN = $localToken
    BRIDGE_PAIRING_STORE = (Join-Path $StateDirectory 'pairings.json')
}

function New-LochProcess([string]$Program) {
    $start = [Diagnostics.ProcessStartInfo]::new($Program)
    $start.WorkingDirectory = $PSScriptRoot
    $start.UseShellExecute = $false
    foreach ($entry in $environment.GetEnumerator()) { $start.EnvironmentVariables[$entry.Key] = $entry.Value }
    return $start
}

$certificate = Get-ChildItem -LiteralPath $profile -Directory |
    Where-Object { (Test-Path -LiteralPath (Join-Path $_.FullName 'bridge.pfx')) -and
        (Test-Path -LiteralPath (Join-Path $_.FullName 'bridge-root.cer')) } |
    Sort-Object Name -Descending | Select-Object -First 1
if (!$certificate -or $RenewCertificate) {
    $name = [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfffffff')
    $certificateDirectory = Join-Path $profile $name
    $issuer = New-LochProcess $hostProgram
    $issuer.Arguments = 'certificate "' + $certificateDirectory + '"'
    $issuer.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($issuer)
    try {
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw 'Loch could not create its local HTTPS certificate.' }
    } finally { $process.Dispose() }
} else {
    $certificateDirectory = $certificate.FullName
}

$environment.BRIDGE_CERTIFICATE = Join-Path $certificateDirectory 'bridge.pfx'
if ($StartService) { $environment.BRIDGE_START_LOCAL = '1' }
$leaf = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
    $environment.BRIDGE_CERTIFICATE, $password, [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
try {
    if ($leaf.NotAfter -le [DateTime]::Now) {
        if ($PrepareOnly) {
            throw 'The local certificate has expired. Run with -RenewCertificate and trust the new root on the phone.'
        }
        Write-Warning 'This device can join another Loch service. To start a local service, renew its certificate with -RenewCertificate.'
    }
} finally { $leaf.Dispose() }

Write-Host "Local service URL after enabling it in Loch: https://${Address}:$LanPort"
Write-Host "Public certificate for the phone: $(Join-Path $certificateDirectory 'bridge-root.cer')"
if (!$PrepareOnly) {
    $process = [Diagnostics.Process]::Start((New-LochProcess $desktop))
    $process.Dispose()
}
