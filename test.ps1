param([string]$Executable = (Join-Path $PSScriptRoot "sap-gui-mcp.exe"))
$ErrorActionPreference = "Stop"
$requests = @(
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}'
  '{"jsonrpc":"2.0","method":"notifications/initialized"}'
  '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
  '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"smd_state","arguments":{"session":-1}}}'
  '{"jsonrpc":"2.0","id":4,"method":"ping"}'
  '{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"smd_step","arguments":{"action":"F8"}}}'
  '{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"smd_step","arguments":{"connection":0,"session":2,"action":"UNKNOWN"}}}'
  '{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"smd_start","arguments":{"session":1}}}'
  '{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"smd_start","arguments":{"connection":0,"session":1,"script":"OTHER"}}}'
)
$r = @($requests | & "$Executable" | ForEach-Object { $_ | ConvertFrom-Json })
if ($r.Count -ne 8 -or $r[1].result.tools[3].name -ne "smd_start" -or $r[6].error.code -ne -32602 -or $r[7].error.code -ne -32602 -or $r[1].result.tools[2].name -ne "smd_step" -or $r[4].error.code -ne -32602 -or $r[5].error.code -ne -32602 -or $r[0].result.serverInfo.name -ne "sap-gui" -or $r[1].result.tools[0].name -ne "smd_discover" -or $r[1].result.tools[1].name -ne "smd_state" -or !$r[2].result.isError -or $r[3].id -ne 4) { throw "Smoke test failed" }
"Smoke test passed"
