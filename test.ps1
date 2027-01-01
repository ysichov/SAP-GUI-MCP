param([string]$Executable = (Join-Path $PSScriptRoot "sap-gui-mcp.exe"))
$ErrorActionPreference = "Stop"
# Windows PowerShell sends a BOM to the server when the console input is UTF-8.
[Console]::InputEncoding = New-Object Text.UTF8Encoding $false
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
  '{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"smd_history","arguments":{"run_id":"ffffffff-ffff"}}}'
  '{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"sap_run_report","arguments":{"program":"Z X"}}}'
  '{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"smd_profile","arguments":{"connection":0,"session":1}}}'
  '{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"sap_run_report","arguments":{"program":"ZX","profile":"x"}}}'
  '{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"smd_path","arguments":{"connection":0,"session":1,"revision":1,"action":"search","path":"smd-path/1"}}}'
)
$r = @($requests | & "$Executable" | ForEach-Object { $_ | ConvertFrom-Json })
$names = @($r[1].result.tools | ForEach-Object { $_.name }) -join ","
if ($r.Count -ne 13 -or $names -ne "sap_run_report,smd_history,smd_source,sap_sessions,sap_screen,sap_grid,sap_open_row,sap_tree,sap_open_node,sap_fill,sap_press,sap_transaction,smd_discover,smd_state,flow,smd_step,smd_start,smd_profile,smd_path" -or $r[0].result.serverInfo.name -ne "sap-gui" -or !$r[2].result.isError -or $r[3].id -ne 4 -or $r[4].error.code -ne -32602 -or $r[5].error.code -ne -32602 -or $r[6].error.code -ne -32602 -or $r[7].error.code -ne -32602 -or !$r[8].result.isError -or !$r[9].result.isError -or $r[10].error.code -ne -32602 -or $r[11].result.content[0].text -notlike "profile must be*" -or $r[12].error.code -ne -32602) { throw "Smoke test failed" }
"Smoke test passed"
