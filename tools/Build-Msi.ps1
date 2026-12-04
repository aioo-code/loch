[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$ReleaseDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) '.runtime\releases')
)

$ErrorActionPreference = 'Stop'
$release = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$name = "Loch-v$Version-win-x64"
$archive = Join-Path $release "$name.zip"
$checksum = Join-Path $release "Loch-v$Version-SHA256SUMS.txt"
$installer = Join-Path $release "$name.msi"
$installerChecksum = Join-Path $release "Loch-v$Version-msi-SHA256SUMS.txt"
if ((Test-Path -LiteralPath $installer) -or (Test-Path -LiteralPath $installerChecksum)) {
    throw 'Choose a release directory without an MSI or MSI checksum for this version.'
}
$expected = ((Get-Content -Raw -LiteralPath $checksum).Trim() -split '\s+', 2)
if ($expected.Count -ne 2 -or $expected[0] -notmatch '^[0-9a-fA-F]{64}$' -or
    $expected[1] -ne "$name.zip" -or (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expected[0]) {
    throw 'The portable release archive does not match its SHA-256 file.'
}

$root = Split-Path -Parent $PSScriptRoot
$stage = Join-Path $root ('.runtime\msi-stage\' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($archive, $stage)
$payload = Join-Path $stage $name
$versionInfo = (Get-Item -LiteralPath (Join-Path $payload 'LanDeviceBridge.Desktop.dll')).VersionInfo.ProductVersion
if (($versionInfo -split '\+', 2)[0] -ne $Version) { throw 'The portable application version does not match the MSI version.' }
$launcher = Join-Path $payload 'Start-Loch.ps1'
Move-Item -LiteralPath $launcher -Destination (Join-Path $payload 'Start-LochPortable.ps1')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'installer/Start-LochInstalled.ps1') -Destination $launcher

$package = Join-Path $stage "$name.msi"
& py -3 (Join-Path $PSScriptRoot 'installer/BuildInstaller.py') $payload $package $Version
if ($LASTEXITCODE -ne 0) { throw 'The Windows Installer build failed.' }

$sha256 = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash.ToLowerInvariant()
Move-Item -LiteralPath $package -Destination $installer
Set-Content -LiteralPath $installerChecksum -Value "$sha256  $name.msi" -Encoding ascii
Write-Output $installer, $installerChecksum
