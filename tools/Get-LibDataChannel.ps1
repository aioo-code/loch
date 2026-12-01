$ErrorActionPreference = 'Stop'
$version = 'v0.25.0'
$name = "libdatachannel-$version-windows-x64"
$runtime = Join-Path (Split-Path -Parent $PSScriptRoot) '.runtime'
New-Item -ItemType Directory -Path $runtime -Force | Out-Null

$archive = Join-Path $runtime "$name.zip"
$expected = '9B7B0BC1446AF329290ADCCDE2BC17034991B09EC23321E64115AC8FD9330E52'
if (-not (Test-Path -LiteralPath $archive)) {
    $url = "https://github.com/paullouisageneau/libdatachannel/releases/download/$version/$name.zip"
    curl.exe --fail --silent --show-error --location --max-time 60 --output "$archive.download" $url
    if ($LASTEXITCODE -ne 0) { throw 'Could not download the libdatachannel release.' }
    if ((Get-FileHash -LiteralPath "$archive.download" -Algorithm SHA256).Hash -ne $expected) {
        throw 'The libdatachannel release hash differs from the pinned SHA-256.'
    }
    Move-Item -LiteralPath "$archive.download" -Destination $archive
}

if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expected) {
    throw 'The cached libdatachannel release hash differs from the pinned SHA-256.'
}

Expand-Archive -LiteralPath $archive -DestinationPath $runtime -Force
Get-Item -LiteralPath (Join-Path $runtime "$name/bin/datachannel.dll") | Select-Object -ExpandProperty FullName
