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
$previousWebViewFolder = $env:WEBVIEW2_USER_DATA_FOLDER
try {
    if (!$Address) {
        $candidates = Get-NetIPConfiguration | Where-Object IPv4DefaultGateway |
            Sort-Object { $_.IPv4Interface.InterfaceMetric } |
            ForEach-Object { $_.IPv4Address.IPAddress } |
            Where-Object { $_ -match '^(10\.|192\.168\.|172\.(1[6-9]|2[0-9]|3[01])\.)' }
        $Address = $candidates | Select-Object -First 1
        if (!$Address) { $Address = [System.Net.IPAddress]::Loopback }
    }

    if (!$previousWebViewFolder) {
        $env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $StateDirectory 'InstalledWebView2'
    }
    $launch = @{
        Address = $Address
        LanPort = $LanPort
        LocalPort = $LocalPort
        StateDirectory = $StateDirectory
        PrepareOnly = $PrepareOnly
        StartService = $StartService
        RenewCertificate = $RenewCertificate
    }
    & (Join-Path $PSScriptRoot 'Start-LochPortable.ps1') @launch
} catch {
    if ($PrepareOnly) { throw }
    Add-Type -AssemblyName PresentationFramework
    [void][System.Windows.MessageBox]::Show($_.Exception.Message, 'Loch', 'OK', 'Error')
    exit 1
} finally {
    $env:WEBVIEW2_USER_DATA_FOLDER = $previousWebViewFolder
}
