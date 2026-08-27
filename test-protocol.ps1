[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$toolRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$serverPath = Join-Path $toolRoot 'bin\CanMcp.exe'

if (-not (Test-Path -LiteralPath $serverPath)) {
    & (Join-Path $toolRoot 'build.ps1') | Out-Null
}

@(
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"self-test","version":"1"}}}',
    '{"jsonrpc":"2.0","method":"notifications/initialized"}',
    '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}',
    '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"can_info","arguments":{}}}'
) | & $serverPath
