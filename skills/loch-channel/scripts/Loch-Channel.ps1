[CmdletBinding()]
param(
    [ValidateSet('Open','Create','InviteNI','InviteAI','List')][string]$Action = 'Open',
    [ValidatePattern('^[0-9]{1,12}$')][string]$Channel,
    [string]$Invitation,
    [ValidateLength(0,48)][string]$Name,
    [switch]$SwitchChannel,
    [string]$StateDirectory = (Join-Path $env:LOCALAPPDATA 'Loch')
)

$ErrorActionPreference = 'Stop'
$setupPath = Join-Path $StateDirectory 'codex-setup.json'
if (!(Test-Path -LiteralPath $setupPath)) { throw 'Run the Loch Codex setup once on this Windows host.' }
$setup = Get-Content -LiteralPath $setupPath -Raw | ConvertFrom-Json
$thread = [Guid]::Empty
if ($Action -eq 'Open' -and (![Guid]::TryParse($env:CODEX_THREAD_ID, [ref]$thread) -or $thread -eq [Guid]::Empty)) {
    throw 'Open or join Loch from the intended Codex chat.'
}
if ($Invitation -and ($Action -ne 'Open' -or $Channel)) { throw 'Use one AI invite or one explicit channel number.' }
if ($Invitation) {
    $link = [Uri]$Invitation
    if (!$link.IsAbsoluteUri -or $link.Scheme -ne 'https' -or $link.Host -ne $setup.address -or
        $link.Port -ne 17360 -or $link.AbsolutePath -ne '/codex' -or $link.Fragment -notmatch '^#invite=([a-f0-9]{48})$') {
        throw 'Use a Loch invite issued by the configured LAN host.'
    }
    $invite = $Matches[1]
} else { $invite = $null }

Add-Type -AssemblyName System.Security
$tokenPath = Join-Path $StateDirectory "Portable/$($setup.address)/local-token.dpapi"
$data = [IO.File]::ReadAllBytes($tokenPath)
$key = [Security.Cryptography.ProtectedData]::Unprotect($data, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
$headers = @{ Authorization = 'Bearer ' + [BitConverter]::ToString($key).Replace('-', '') }
[Array]::Clear($key,0,$key.Length)
$base = 'http://127.0.0.1:17361/local/v1/chat'

function Send-LochRequest([string]$Method,[string]$Path,$Body) {
    $call = @{ Method=$Method; Uri=$base+$Path; Headers=$headers; TimeoutSec=12 }
    if ($null -ne $Body) {
        $call.ContentType = 'application/json; charset=utf-8'
        $call.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Compress))
    }
    try { Invoke-RestMethod @call }
    catch {
        $payload = $_.ErrorDetails.Message
        if (!$payload -and $_.Exception.Response -is [Net.HttpWebResponse]) {
            $reader = [IO.StreamReader]::new($_.Exception.Response.GetResponseStream())
            try { $payload = $reader.ReadToEnd() } finally { $reader.Dispose() }
        }
        $problem = $null
        if ($payload) {
            try { $problem = ($payload | ConvertFrom-Json).error } catch { }
        }
        if ($problem) { throw $problem }
        throw
    }
}

function Test-LochListener {
    $socket = [Net.Sockets.TcpClient]::new()
    try { $socket.Connect([Net.IPAddress]::Loopback,17361); return $true }
    catch [Net.Sockets.SocketException] { return $false }
    finally { $socket.Dispose() }
}

if (!(Test-LochListener)) {
    if ($Action -notin @('Open','Create')) { throw 'Open the Loch service first.' }
    & $setup.launcher -StateDirectory $StateDirectory -ServiceOnly
    for($i=0; $i -lt 45 -and !(Test-LochListener); $i++) { Start-Sleep -Milliseconds 250 }
}

$number = $null
if ($Channel) { $number = $Channel }
$result = switch ($Action) {
    Open { Send-LochRequest 'POST' '/sessions' @{ thread=$thread.ToString(); number=$number; invite=$invite; name=$Name; 'switch'=[bool]$SwitchChannel } }
    Create { Send-LochRequest 'POST' '/channels' $null }
    List { Send-LochRequest 'GET' '/channels' $null }
    default {
        if (!$Channel) { throw 'Specify -Channel to generate an invitation.' }
        $role = if ($Action -eq 'InviteAI') {'ai'}else{'ni'}
        Send-LochRequest 'POST' ("/channels/$Channel/invites") @{role=$role}
    }
}
if ($Action -eq 'List') { ConvertTo-Json -InputObject @($result | Where-Object { $_ }) -Depth 8 }
else { $result | ConvertTo-Json -Depth 8 }
