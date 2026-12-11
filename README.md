# SAP-GUI-MCP

Windows stdio MCP prototype. Build with ./build.ps1 on 64-bit Windows with .NET Framework 4.8. Run ./test.ps1 offline.

```json
{"mcpServers":{"sap-gui":{"command":"C:\\soft\\GitHub\\SAP-GUI-MCP\\sap-gui-mcp.exe"}}}
```

Enable SAP GUI Scripting. Start the Smart-Debugger repository's Z_SMART_DEBUGGER_MCP script with the installed ZCL_SMD_* classes in the same desktop session. Use a trusted client. State may include ABAP code and variable values. Stepping executes application code, including any side effects.

Call smd_state with zero-based connection and session (defaults 0 and 1). The original full window supports stack reads only. The compact panel uses toolbar marker SMD_MCP_V1 and JSON protocol smd-mcp/1. Its first TextEdit accepts a target, the second publishes a snapshot. Use state.REVISION from the latest read.

Example smd_step arguments (replace indices, revision and target with current values):

```json
{"connection":0,"session":2,"revision":1,"action":"RUN_TO","program":"ZVERTEX_DEBUG_LAB","include":"ZVERTEX_DEBUG_LAB","line":17}
```

- F5, F6, F7 and F8 collect up to 1000 positions per command in MCP_TRACE. F8 compares source breakpoint locations while stepping. This does not evaluate conditional breakpoints. Only the final snapshot contains variable previews (up to 64) and nearby source.
- FAST uses native Continue without tracing. RUN_TO creates a temporary debugger breakpoint and removes it after Continue returns. If a breakpoint exists at that location, check REASON and use FAST for an active breakpoint. Other breakpoints may stop first. Inspect STACK before continuing. If no breakpoint is hit execution may finish.
- SMD_MCP_V1 refreshes without stepping. Inspect STATUS and MESSAGE for errors. Never retry a timed-out action without checking SAP. COM may block until the next stop.
