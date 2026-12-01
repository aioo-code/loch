[CmdletBinding()]
param(
    [string] $Path,
    [ValidateRange(1, 5000)] [int] $Last = 20
)

$ErrorActionPreference = 'Stop'
if (-not $Path) {
    $directory = $env:BRIDGE_VIDEO_LOG_DIR
    if (-not $directory) {
        $directory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Loch/Logs'
    }
    $latest = Get-ChildItem -LiteralPath $directory -Filter 'video-*.jsonl' -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $latest) { throw "未找到视频日志。请先共享摄像头数秒。日志目录为 $directory" }
    $Path = $latest.FullName
}

function Show-Number($Value, $Divisor = 1) {
    if ($null -eq $Value) { return '—' }
    '{0:0.0}' -f ($Value / $Divisor)
}

function Get-Hint($Row) {
    if ($null -ne $Row.sender.encodedFps -and $Row.sender.encodedFps -ge 8 -and
        $Row.receiver.fps -lt $Row.sender.encodedFps * 0.65) { return '发送到收流之间掉帧' }
    if ($null -ne $Row.preview.fps -and $Row.receiver.fps -ge 8 -and
        $Row.preview.fps -lt $Row.receiver.fps * 0.65) { return 'Windows 预览掉帧' }
    if ($Row.sender.limitation -eq 'bandwidth' -and $null -ne $Row.sender.encodedFps -and
        ($Row.sender.encodedFps -lt 8 -or ($Row.sender.captureFps -ge 8 -and
            $Row.sender.encodedFps -lt $Row.sender.captureFps * 0.65))) { return '浏览器报告上行带宽受限' }
    if ($Row.sender.limitation -eq 'cpu' -and $null -ne $Row.sender.encodedFps -and
        $Row.sender.encodedFps -lt 8) { return '浏览器报告编码 CPU 受限' }
    if ($null -ne $Row.sender.captureFps -and $Row.sender.captureFps -lt 5) { return '手机采集帧率偏低' }
    if ($Row.receiver.fps -lt 5 -and $null -eq $Row.sender.encodedFps) { return '收流偏低，缺少手机端样本' }
    return ''
}

$samples = @(Get-Content -Encoding utf8 -LiteralPath $Path | ForEach-Object {
    try {
        $line = ConvertFrom-Json -InputObject $_ -ErrorAction Stop
        if ($line.type -eq 'sample') { $line }
    } catch {
        # The running process may be appending the last line.
    }
})
if ($samples.Count -eq 0) { throw '日志中还没有视频采样。' }
"日志 $((Resolve-Path -LiteralPath $Path).Path)"

foreach ($group in ($samples | Group-Object stream)) {
    $rows = @($group.Group | Sort-Object seconds)
    $confirmed = @()
    $prior = ''
    foreach ($row in $rows) {
        $hint = Get-Hint $row
        if ($hint -and $hint -eq $prior -and $hint -notin $confirmed) { $confirmed += $hint }
        $prior = $hint
    }

    ""
    "会话 $($group.Name) · $($rows.Count) 个样本"
    $feedback = $rows[-1].feedback
    if ($feedback) {
        "反馈协商 transport-cc=$($feedback.transportCc) REMB=$($feedback.remb) CCFB=$($feedback.ccfb)"
    }
    if ($confirmed.Count) { "连续样本提示 $($confirmed -join '、')" }
    else { '连续样本未形成明确提示。' }
    $rows | Select-Object -Last $Last | ForEach-Object {
        [pscustomobject][ordered]@{
            '秒' = $_.seconds
            '采集 fps' = Show-Number $_.sender.captureFps
            '编码 fps' = Show-Number $_.sender.encodedFps
            '收流 fps' = Show-Number $_.receiver.fps
            '预览 fps' = Show-Number $_.preview.fps
            '发送 kbps' = Show-Number $_.sender.bitrate 1000
            '收流 kbps' = Show-Number $_.receiver.bitrate 1000
            '可用 kbps' = Show-Number $_.sender.availableBitrate 1000
            '丢包 %' = Show-Number $_.sender.lossFraction 0.01
            'RTT ms' = Show-Number $_.sender.rttMs
            '限制' = $_.sender.limitation
            '清队列' = $_.queueFlushes
            '解码错' = $_.decodeErrors
            '提示' = Get-Hint $_
        }
    } | Format-Table '秒','采集 fps','编码 fps','收流 fps','预览 fps','发送 kbps','收流 kbps',
        '可用 kbps','丢包 %','RTT ms','限制','清队列','解码错','提示' -AutoSize | Out-String -Width 200
}
