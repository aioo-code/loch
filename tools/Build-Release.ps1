[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) '.runtime\releases')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory)
$name = "Loch-v$Version-win-x64"
$archive = Join-Path $output "$name.zip"
$checksums = Join-Path $output "Loch-v$Version-SHA256SUMS.txt"
if ((Test-Path -LiteralPath $archive) -or (Test-Path -LiteralPath $checksums)) {
    throw 'Choose an output directory without an existing archive or checksum for this version.'
}
$stage = Join-Path $root ('.runtime\release-stage\' + [Guid]::NewGuid().ToString('N'))
$payload = Join-Path $stage $name

function Copy-LicenseFiles([string]$Source, [string]$Destination) {
    $files = @(Get-ChildItem -LiteralPath $Source -File |
        Where-Object Name -Match '^((license|licence|copying|notice)([._ -]|$)|third[-_. ]?party)')
    if ($files.Count -gt 0) {
        [IO.Directory]::CreateDirectory($Destination) | Out-Null
        Copy-Item -LiteralPath $files.FullName -Destination $Destination
    }
}

Push-Location $root
try {
    & (Join-Path $PSScriptRoot 'Get-LibDataChannel.ps1')
    npm.cmd --prefix web ci
    if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
    npm.cmd --prefix web run check
    if ($LASTEXITCODE -ne 0) { throw 'The PWA build or type check failed.' }
    dotnet publish src/LanDeviceBridge.Desktop/LanDeviceBridge.Desktop.csproj -c Release -r win-x64 `
        --self-contained true -p:Platform=x64 "-p:Version=$Version" -p:DebugType=None -p:DebugSymbols=false `
        -o $payload -v minimal
    if ($LASTEXITCODE -ne 0) { throw 'The Windows Release publish failed.' }

    Copy-Item -LiteralPath 'LICENSE','README.md','README.en.md','README.zh-CN.md','tools/Start-Loch.ps1','tools/Start-LochCodex.ps1' -Destination $payload
    Copy-Item -LiteralPath 'docs','skills' -Destination $payload -Recurse
    $notices = Join-Path $payload 'LICENSES'
    $native = Join-Path $notices 'Native'
    [IO.Directory]::CreateDirectory($native) | Out-Null
    Copy-Item -Path '.runtime/libdatachannel-v0.25.0-windows-x64/share/licenses/*' -Destination $native
    Copy-Item -LiteralPath (Join-Path $payload 'libdatachannel.LICENSE') -Destination $native

    $deps = Get-Content -LiteralPath (Join-Path $payload 'LanDeviceBridge.Desktop.deps.json') -Raw | ConvertFrom-Json
    $assets = Get-Content -LiteralPath 'src/LanDeviceBridge.Desktop/obj/project.assets.json' -Raw | ConvertFrom-Json
    $packageIds = @($deps.libraries.PSObject.Properties |
        Where-Object { $_.Value.type -eq 'package' } | Select-Object -ExpandProperty Name)
    foreach ($framework in $assets.project.frameworks.PSObject.Properties.Value) {
        foreach ($dependency in $framework.downloadDependencies) {
            $versionNumber = ($dependency.version.Trim('[]') -split ',')[0].Trim()
            $packageIds += "$($dependency.name)/$versionNumber"
        }
    }
    foreach ($id in ($packageIds | Sort-Object -Unique)) {
        foreach ($folder in $assets.packageFolders.PSObject.Properties.Name) {
            $source = Join-Path $folder $id.ToLowerInvariant()
            if (Test-Path -LiteralPath $source -PathType Container) {
                Copy-LicenseFiles $source (Join-Path $notices "NuGet/$id")
                break
            }
        }
    }

    $runtimePackages = node -p 'Object.entries(require("./web/package-lock.json").packages).filter(([name, meta]) => name && !meta.dev).map(([name]) => name).join(String.fromCharCode(10))'
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the npm runtime dependencies.' }
    foreach ($package in $runtimePackages) {
        $relative = $package.Substring('node_modules/'.Length)
        Copy-LicenseFiles (Join-Path 'web' $package) (Join-Path $notices "Web/$relative")
    }
    Copy-LicenseFiles 'web/node_modules/@astryxdesign/core/src/theme/syntax' (Join-Path $notices 'Web/@astryxdesign/core')

    # These published dependency archives lack the root license file. Use the corresponding source revisions.
    $upstreamLicenses = @{
        'NuGet/NAudio/LICENSE' = 'https://raw.githubusercontent.com/naudio/NAudio/4f8889e2bd34c3978a25652c6c172fa1502ccba3/LICENSE'
        'NuGet/QRCoder/1.7.0/LICENSE.txt' = 'https://raw.githubusercontent.com/Shane32/QRCoder/2dc55ee03cb9abf66ffed7d683cbcce0a141b124/LICENSE.txt'
        'Web/@astryxdesign/core/LICENSE' = 'https://raw.githubusercontent.com/meta/astryx/5051ea96a35307183e9f3fab7fadcc7b0d649e45/LICENSE'
        'Web/@stylexjs/stylex/LICENSE' = 'https://raw.githubusercontent.com/meta/stylex/5f51b24444abced04b213726977b9d67339bb26d/LICENSE'
    }
    foreach ($relative in $upstreamLicenses.Keys) {
        $license = Join-Path $notices $relative
        [IO.Directory]::CreateDirectory((Split-Path -Parent $license)) | Out-Null
        curl.exe --fail --silent --show-error --location --max-time 60 --output $license $upstreamLicenses[$relative]
        if ($LASTEXITCODE -ne 0) { throw "Could not retrieve the license for $relative." }
    }

    [IO.Directory]::CreateDirectory($output) | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $stagedArchive = Join-Path $stage "$name.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $stagedArchive, [IO.Compression.CompressionLevel]::Optimal, $true)
    $sha256 = (Get-FileHash -LiteralPath $stagedArchive -Algorithm SHA256).Hash.ToLowerInvariant()
    Move-Item -LiteralPath $stagedArchive -Destination $archive
    Set-Content -LiteralPath $checksums -Value "$sha256  $name.zip" -Encoding ascii
    Write-Output $archive, $checksums
} finally {
    Pop-Location
}
