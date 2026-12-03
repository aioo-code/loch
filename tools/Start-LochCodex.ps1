[CmdletBinding()]
param(
    [switch]$Install,
    [switch]$ServiceOnly,
    [IPAddress]$Address,
    [ValidateRange(1024, 65535)][int]$AppServerPort = 45379,
    [string]$StateDirectory = (Join-Path $env:LOCALAPPDATA 'Loch'),
    [string]$SkillDirectory = (Join-Path $(if ($env:CODEX_HOME) {$env:CODEX_HOME} else {Join-Path $env:USERPROFILE '.codex'}) 'skills/loch-channel'),
    [string]$DesktopExecutable,
    [string]$CodexExecutable,
    [switch]$NoShortcut
)

$ErrorActionPreference = 'Stop'
$StateDirectory = [IO.Path]::GetFullPath($StateDirectory)
$setupPath = Join-Path $StateDirectory 'codex-setup.json'
$settings = if (Test-Path -LiteralPath $setupPath) { Get-Content -LiteralPath $setupPath -Raw | ConvertFrom-Json }

if ($Install) {
    if (!$Address) {
        $choices = @(Get-NetIPConfiguration | Where-Object IPv4DefaultGateway |
            ForEach-Object { $_.IPv4Address.IPAddress } | Where-Object { $_ } | Sort-Object -Unique)
        if ($choices.Count -ne 1) { throw 'Specify -Address with the Loch host LAN IPv4 address.' }
        $Address = [IPAddress]$choices[0]
    }
    if (!$DesktopExecutable) {
        $package = Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1
        if (!$package) { throw 'Locate the Windows Codex desktop executable with -DesktopExecutable.' }
        $DesktopExecutable = Join-Path $package.InstallLocation 'app/ChatGPT.exe'
    }
    if (!$CodexExecutable) {
        $CodexExecutable = Get-Command codex -CommandType Application | Select-Object -First 1 -ExpandProperty Source
    }
    $DesktopExecutable = (Resolve-Path -LiteralPath $DesktopExecutable).ProviderPath
    $CodexExecutable = (Resolve-Path -LiteralPath $CodexExecutable).ProviderPath
    $SkillDirectory = [IO.Path]::GetFullPath($SkillDirectory)
    if ((Test-Path -LiteralPath (Join-Path $SkillDirectory 'SKILL.md')) -and $settings.skillDirectory -ne $SkillDirectory) {
        throw "An existing skill is already installed at $SkillDirectory."
    }
    $source = Join-Path $PSScriptRoot 'skills/loch-channel'
    if (!(Test-Path -LiteralPath $source)) { $source = Join-Path (Split-Path $PSScriptRoot -Parent) 'skills/loch-channel' }
    if (!(Test-Path -LiteralPath (Join-Path $source 'SKILL.md'))) { throw 'Loch channel skill files are missing.' }
    & (Join-Path $PSScriptRoot 'Start-Loch.ps1') -Address $Address -StateDirectory $StateDirectory -PrepareOnly
    New-Item -Path $SkillDirectory -ItemType Directory -Force | Out-Null
    Copy-Item -Path (Join-Path $source '*') -Destination $SkillDirectory -Recurse -Force
    $settings = [pscustomobject]@{
        address = $Address.IPAddressToString
        appServerPort = $AppServerPort
        desktopExecutable = $DesktopExecutable
        codexExecutable = $CodexExecutable
        launcher = $PSCommandPath
        skillDirectory = $SkillDirectory
    }
    [IO.Directory]::CreateDirectory($StateDirectory) | Out-Null
    $settings | ConvertTo-Json | Set-Content -LiteralPath $setupPath -Encoding UTF8
    if (!$NoShortcut) {
        $shortcutPath = Join-Path ([Environment]::GetFolderPath('Programs')) 'Loch - Codex.lnk'
        $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcutPath)
        $shortcut.TargetPath = Join-Path $PSHOME 'powershell.exe'
        if (!(Test-Path -LiteralPath $shortcut.TargetPath)) { $shortcut.TargetPath = (Get-Command pwsh).Source }
        $shortcut.Arguments = '-NoProfile -File "' + $PSCommandPath + '" -StateDirectory "' + $StateDirectory + '"'
        $shortcut.WorkingDirectory = $PSScriptRoot
        $shortcut.Save()
    }
    Write-Host "Loch Codex setup saved to $setupPath. Run the Loch - Codex shortcut or this script with no switches."
    return
}

if (!$settings) { throw 'Run Start-LochCodex.ps1 -Install once before launching.' }
$AppServerPort = [int]$settings.appServerPort
$url = "ws://127.0.0.1:$AppServerPort"
$pidPath = Join-Path $StateDirectory 'codex-app-server.pid'
$guiPath = Join-Path $StateDirectory 'codex-desktop.pid'
$lock = [Threading.Mutex]::new($false, "Local\LochCodexLaunch-$AppServerPort")
$held = $false

function Test-LochPort([int]$Port) {
    $listener = [Net.Sockets.TcpClient]::new()
    try { $listener.Connect([Net.IPAddress]::Loopback,$Port); return $true }
    catch [Net.Sockets.SocketException] { return $false }
    finally { $listener.Dispose() }
}

try {
    $held = $lock.WaitOne([TimeSpan]::FromSeconds(12))
    if (!$held) { throw 'Another Loch Codex launch is still underway.' }
    $backend = Get-NetTCPConnection -LocalAddress 127.0.0.1 -LocalPort $AppServerPort -State Listen -ErrorAction SilentlyContinue
    if ($backend) {
        $known = if (Test-Path -LiteralPath $pidPath) { [int](Get-Content -LiteralPath $pidPath) } else { 0 }
        $process = Get-CimInstance Win32_Process -Filter "ProcessId=$known"
        if ($backend.OwningProcess -ne $known -or !$process -or $process.ExecutablePath -ne $settings.codexExecutable -or
            $process.CommandLine -notlike "*app-server*--listen*$url*") {
            throw "Port $AppServerPort is already in use by another process."
        }
    } else {
        $process = Start-Process -FilePath $settings.codexExecutable -ArgumentList @('app-server','--listen',$url) `
            -WorkingDirectory $StateDirectory -WindowStyle Hidden -PassThru `
            -RedirectStandardOutput (Join-Path $StateDirectory 'codex-app-server.out') `
            -RedirectStandardError (Join-Path $StateDirectory 'codex-app-server.err')
        $process.Id | Set-Content -LiteralPath $pidPath
    }
    for ($i=0; $i -lt 24 -and !(Test-LochPort $AppServerPort); $i++) { Start-Sleep -Milliseconds 250 }
    if (!(Test-LochPort $AppServerPort)) { throw 'The shared Codex App Server did not start.' }

    $previous = $env:BRIDGE_CODEX_SERVER
    try {
        $env:BRIDGE_CODEX_SERVER = $url
        if (!(Test-LochPort 17361)) {
            & (Join-Path $PSScriptRoot 'Start-Loch.ps1') -Address $settings.address -StateDirectory $StateDirectory -StartService
            for ($i=0; $i -lt 40 -and !(Test-LochPort 17361); $i++) { Start-Sleep -Milliseconds 250 }
            if (!(Test-LochPort 17361)) { throw 'The local Loch service did not start.' }
        }
    } finally { $env:BRIDGE_CODEX_SERVER = $previous }

    try {
        & (Join-Path $settings.skillDirectory 'scripts/Loch-Channel.ps1') -Action List -StateDirectory $StateDirectory | Out-Null
    } catch {
        throw 'The local Loch service on port 17361 does not match this Codex setup. Stop it in Loch, then launch Loch - Codex again.'
    }

    if (!$ServiceOnly) {
        $previous = $env:CODEX_APP_SERVER_WS_URL
        try {
            $env:CODEX_APP_SERVER_WS_URL = $url
            $profile = Join-Path $StateDirectory 'CodexDesktop'
            New-Item -Path $profile -ItemType Directory -Force | Out-Null
            $desktop = Start-Process -FilePath $settings.desktopExecutable -ArgumentList ('--user-data-dir="' + $profile + '"') -PassThru
            $desktop.Id | Set-Content -LiteralPath $guiPath
        } finally { $env:CODEX_APP_SERVER_WS_URL = $previous }
    }
} finally {
    if ($held) { $lock.ReleaseMutex() }
    $lock.Dispose()
}
