[CmdletBinding()]
param(
    [ValidateRange(50, 10000)]
    [int]$DurationMs = 3000
)

$ErrorActionPreference = 'Stop'
$toolRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$serverPath = Join-Path $toolRoot 'bin\CanMcp.exe'
if (-not (Test-Path -LiteralPath $serverPath)) { throw "MCP server not found: $serverPath" }

$startInfo = New-Object System.Diagnostics.ProcessStartInfo
$startInfo.FileName = $serverPath
$startInfo.UseShellExecute = $false
$startInfo.RedirectStandardInput = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$startInfo.CreateNoWindow = $true
$process = New-Object System.Diagnostics.Process
$process.StartInfo = $startInfo
if (-not $process.Start()) { throw 'Failed to start can-mcp.' }

$nextId = 100
function Send-Request {
    param([string]$Method, [hashtable]$Params)
    $script:nextId++
    $request = [ordered]@{ jsonrpc='2.0'; id=$script:nextId; method=$Method; params=$Params } | ConvertTo-Json -Compress -Depth 12
    $process.StandardInput.WriteLine($request)
    $process.StandardInput.Flush()
    $line = $process.StandardOutput.ReadLine()
    if ($null -eq $line) { $err = $process.StandardError.ReadToEnd(); throw "can-mcp closed unexpectedly. $err" }
    return ($line | ConvertFrom-Json)
}

try {
    Send-Request -Method 'initialize' -Params @{ protocolVersion='2025-06-18'; capabilities=@{}; clientInfo=@{name='can-probe';version='1'} } | Out-Null

    $info = Send-Request -Method 'tools/call' -Params @{ name='can_info'; arguments=@{} }
    Write-Output ("CAN_INFO " + ($info.result | ConvertTo-Json -Compress -Depth 8))

    $open = Send-Request -Method 'tools/call' -Params @{ name='can_open'; arguments=@{ channel='PCAN_USBBUS1'; baudrate='500k' } }
    if ($open.result.isError) { throw "can_open failed: $($open.result.content[0].text)" }
    Write-Output ("CAN_OPEN " + ($open.result | ConvertTo-Json -Compress -Depth 8))

    $mon = Send-Request -Method 'tools/call' -Params @{ name='can_monitor'; arguments=@{ channel='PCAN_USBBUS1'; duration_ms=$DurationMs } }
    Write-Output ("CAN_MONITOR " + ($mon.result | ConvertTo-Json -Compress -Depth 20))

    $close = Send-Request -Method 'tools/call' -Params @{ name='can_close'; arguments=@{ channel='PCAN_USBBUS1' } }
    Write-Output ("CAN_CLOSE " + ($close.result | ConvertTo-Json -Compress -Depth 8))
}
finally {
    try { $process.StandardInput.Close() } catch {}
    if (-not $process.WaitForExit(3000)) { $process.Kill() }
    $process.Dispose()
}
