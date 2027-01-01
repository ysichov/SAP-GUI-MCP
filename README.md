# SAP-GUI-MCP

Windows stdio MCP server for SAP GUI: it runs ABAP reports, records them with Smart Debugger and operates SAP screens. Use it from the [VERTEX](https://github.com/ysichov/VERTEX) chat in VS Code, or from any MCP client such as Claude Code or Codex.

Download the ready [`sap-gui-mcp.exe`](https://github.com/ysichov/SAP-GUI-MCP/releases/latest/download/sap-gui-mcp.exe) from the latest release. It needs 64-bit Windows with .NET Framework 4.8. After changing the sources, rebuild it with ./build.ps1 and run ./test.ps1 offline.

Enable SAP GUI Scripting. SAP GUI and the server must run in the same desktop session. Recording and debugging need the Z_SMART_DEBUGGER_MCP script of the [Smart-Debugger](https://github.com/ysichov/Smart-Debugger) repository in the SAP system; its README describes [how to get it there](https://github.com/ysichov/Smart-Debugger#set-up). Use a trusted client. State may include ABAP code and variable values. Stepping executes application code, including any side effects.

## Quick start: an AI agent in VERTEX

[VERTEX](https://marketplace.visualstudio.com/items?itemName=YuriiSychov.vertex-abap) for VS Code starts the server itself; no MCP configuration is needed.

Once:

1. Download [`sap-gui-mcp.exe`](https://github.com/ysichov/SAP-GUI-MCP/releases/latest/download/sap-gui-mcp.exe), or clone this repository and build it with `./build.ps1`.
2. Save the debugger script in the SAP system: stop any program in the ABAP debugger, open the `Script` tab, paste [`z_smd_mcp_standalone.prog.abap`](https://github.com/ysichov/Smart-Debugger/blob/master/src/z_smd_mcp_standalone.prog.abap) and press **Save script**, in the database, under the name `Z_SMART_DEBUGGER_MCP`. Only recording and debugging need it.
3. Allow SAP GUI Scripting on both sides: the profile parameter `sapgui/user_scripting` = `TRUE` in the SAP system, and **Enable scripting** under **Options → Accessibility & Scripting → Scripting** in SAP GUI. Ask your SAP Basis team about the profile parameter before setting up the client. Log on in SAP GUI.
4. Install VERTEX in VS Code and choose a provider and model in **LLM Providers**. In the VS Code settings, set `vertex.chat.sapGuiMcpPath` to the full path of `sap-gui-mcp.exe`.

Each time:

1. In the VERTEX chat, choose **MCP GUI** in the list of MCP servers. Leave one SAP GUI window of the system free.
2. Ask about a report of yours, for example: "Run all scenarios of ZMY_REPORT and find out why the totals differ".
3. Read the answer and click a step it cites: the recorded run opens there in VERTEX Smart Debugger.

The report really runs, including its database changes.

VERTEX adds to the server's tools:

- Recorded runs open for replay in **SAP & Transpiler Logs**, and a step cited in an answer opens there.
- When the SAP system is also configured in VERTEX, the code of a run is read through ADT.

If the script has another name in your SAP system, set it in `vertex.chat.sapGuiMcpScript`.

## Quick start: Claude Code

VERTEX is needed only to open the recorded runs. Claude Code runs the reports, records them and reads the recordings without it.

Do steps 1-3 of "Once" above, then register the server for all your projects:

```powershell
claude mcp add --scope user sap-gui -- C:\soft\GitHub\SAP-GUI-MCP\sap-gui-mcp.exe
```

If the script has another name in your SAP system:

```powershell
claude mcp add --scope user sap-gui --env SMD_MCP_SCRIPT=Z_MY_SCRIPT -- C:\soft\GitHub\SAP-GUI-MCP\sap-gui-mcp.exe
```

Check it with `claude mcp get sap-gui`, then start a new Claude Code session: an open one does not get the tools.

Log on in SAP GUI, leave one window free and ask, for example: "Run the CLEAN and MULTI scenarios of ZVERTEX_DEBUG_LAB in SAP GUI and explain why the totals differ".

The report really runs, including its database changes. Do not auto-approve `sap_run_report`, `sap_press`, `sap_fill`, `sap_transaction` and `smd_step`.

## Quick start: Codex

Complete steps 1–3 of “Once” above, then register the executable for all Codex projects (replace the path with your own):

```powershell
codex mcp add sap-gui -- 'C:\soft\GitHub\SAP-GUI-MCP\sap-gui-mcp.exe'
```

If the debugger script has another name, add the environment variable when registering:

```powershell
codex mcp add sap-gui --env SMD_MCP_SCRIPT=Z_MY_SCRIPT -- 'C:\soft\GitHub\SAP-GUI-MCP\sap-gui-mcp.exe'
```

Check the registration with `codex mcp get sap-gui` and start a new Codex session to load the tools. Log on in SAP GUI and leave one window free. To check the server without SAP, run `./test.ps1` from this repository.

Reports and screen actions run in the connected SAP system and can change data. Review tool requests before allowing them.

## Use it in another MCP client

```json
{"mcpServers":{"sap-gui":{"command":"C:\\soft\\GitHub\\SAP-GUI-MCP\\sap-gui-mcp.exe"}}}
```

If the script has another name in your SAP system, pass it in the environment variable `SMD_MCP_SCRIPT`:

```json
{"mcpServers":{"sap-gui":{"command":"C:\\soft\\GitHub\\SAP-GUI-MCP\\sap-gui-mcp.exe","env":{"SMD_MCP_SCRIPT":"Z_MY_SCRIPT"}}}}
```

## Control the debugger

Call smd_state with zero-based connection and session (defaults 0 and 1). The original full window supports stack reads only. The compact panel uses toolbar marker SMD_MCP_V1 and JSON protocol smd-mcp/1. Its first TextEdit accepts a target, the second publishes a snapshot. Use state.REVISION from the latest read.

Example smd_step arguments (replace indices, revision and target with current values):

```json
{"connection":0,"session":2,"revision":1,"action":"RUN_TO","program":"ZVERTEX_DEBUG_LAB","include":"ZVERTEX_DEBUG_LAB","line":17}
```

- F5, F6, F7 and F8 collect up to 1000 positions per command in MCP_TRACE. F8 compares source breakpoint locations while stepping. This does not evaluate conditional breakpoints. After a complete step the estimated history size can trigger REASON=volume. Large responses are reassembled automatically from 192 KiB UTF-8 pages without stepping. Update both the ABAP script and server together.
- Each F8 response, including blocks collected by `sap_run_report`, is saved as a separate JSON file under %LOCALAPPDATA%\SAP-GUI-MCP\recordings. These files can contain sensitive values and source code. Remove them when no longer needed. Check recording, STATUS, REASON and HISTORY_TRUNCATED before requesting another F8. A dump or exit can lose the current unsent block.
- The current MCP debugger script explicitly records the same essential system fields as the full debugger, using names such as `SYST-SUBRC` and `SYST-DBCNT`. Update the saved SAP debugger script to receive this change; rebuilding the executable alone does not update the script in SAP.
- Replay INITIAL_VALUES and CHANGES by step. For TABLES track each activation and variable name separately within a block. A full ROWS_JSON replaces the table. For IS_DELTA=X delete DELTA_DEL rows starting at one-based DELTA_FROM and insert ROWS_JSON there.
- `smd_profile` sets what later steps record, for the rest of the session: `{"connection":0,"session":2,"profile":{"record":["ZCL_ORDER"],"depth":2}}`; `"profile":null` records everything again. It moves nothing and gives a new REVISION; PROFILE of the state names the active profile. The script in SAP needs its **Profile** button.
- `smd_path` finds the cause of a wrong value along its path, for a program stopped in the block that calculates the value. In a run with the right result `{"connection":0,"session":2,"revision":1,"action":"record","path":"smd-path/1 ..."}` with the text VERTEX copies (**Copy path for Smart Debugger**) answers with `path_file`; in the wrong run `search` with that file stops behind the statement that makes the difference, and `next` goes on when the difference is as it should be. `PATH.REASONING` explains each decision with its step. The search runs calls a second time, so what they write to the database is written twice. It needs the current script in SAP. The values of the right run are kept under %LOCALAPPDATA%\SAP-GUI-MCP\paths.
- While a step runs, a classic list the program shows is left with Back, once per window, and returned in `program_output`. A screen with input fields or a dialog waits for you.
- FAST uses native Continue without tracing. RUN_TO creates a temporary debugger breakpoint and removes it after Continue returns. If a breakpoint exists at that location, check REASON and use FAST for an active breakpoint. Other breakpoints may stop first. Inspect STACK before continuing. If no breakpoint is hit execution may finish.
- SMD_MCP_V1 refreshes without stepping. Inspect STATUS and MESSAGE for errors. Never retry a timed-out action without checking SAP. COM may block until the next stop.

## Run a report

Clients that request MCP progress receive updates while waiting for the debugger or the next trace block. Each block update includes the number of steps recorded so far.

`sap_run_report` opens the report from SE38 in a window of its own, fills the selection screen, runs it and records it to the end. Call it with `screen_only` first to read the field names, then once per case:

```json
{"program":"ZVERTEX_DEBUG_LAB","selection":{"P_MULTI":"X"}}
```

- Fields left out keep the report's defaults. Choose a radio button or tick a box with `"X"`. A range is `S_DATE-LOW` and `S_DATE-HIGH`. An unknown field is an error and the report does not run.
- `breakpoints` are lines of the report. They are set in SE38 and removed afterwards; recording starts at the first one reached. Without them it starts at the first statement.
- `sources` also records every include the run went through, for systems that cannot be read through ADT. Read it with `smd_source`.
- `profile` limits or widens what is recorded, with the fields of `smd_profile`: `{"program":"ZREPORT","profile":{"form_globals":true,"table_rows":50}}`. `form_globals` reads the global variables inside `FORM` routines too, so a change is attributed to the line of the `FORM` that made it. The run ends with an error if the script in SAP does not take the profile. The answer names the active one in `profile`.
- `status` is `finished`, `selection_error`, `needs_input` (a popup or another screen waits; answer it in SAP GUI), `running` (no progress for 130 seconds) or `window_closed`. Each debugger block renews the wait. There is no overall recording deadline. If progress stalls, check SAP GUI before retrying. Set your MCP client timeout to cover the expected run. Check `complete` before interpreting missing steps.
- The window stays open on the first screen of SE38 and serves the next runs; the server closes it when its client ends the session. If the client kills the server instead, close it yourself. If you open something else in it, the next run takes a new window.
- A report without a selection screen starts at once from SE38 and is not recorded.

`smd_history` reads the run by `run_id`: each stop with the values that differ there and the line that changed them. Filter by `variable`, `object` and `line`. Runs are files under %LOCALAPPDATA%\SAP-GUI-MCP\runs with the same sensitivity as the recordings described above.

## Work with any screen

`sap_sessions` lists the open windows. `sap_transaction`, `sap_screen`, `sap_fill` and `sap_press` operate one of them:

- `sap_screen` returns the fields, buttons, tabs, ALV grids, message and list text. `menus` adds the menu entries. `list_items` are the texts and icons of a classic list that are on screen; `sap_press` double-clicks one, such as the Execute Method icon of a class test in SE24.
- `sap_fill` takes fields by name. In a table, where every row has the same names, it takes the id `sap_screen` shows. Choose a radio button or tick a box with `"X"`; a list takes the key of one of its options.
- `sap_press` takes Enter, Back, Execute or Cancel as `key`, or the id of a button, tab, menu entry or list item as `button`. It can press Save. When the program stops in the ABAP Debugger, it answers at once with `status` `stopped_in_debugger` and `debugger_session`, the session for `smd_start`.
- `sap_grid` reads the rows of an ALV grid, all columns or the named ones. `sap_open_row` double-clicks a row.
- `sap_tree` reads the nodes of a tree, such as the object list of SE80. Given a `node`, it expands the folder and returns the nodes below it. `sap_open_node` double-clicks a node.
- The object name above the tree of SE80 is a field of type `Inputfield`: fill it by its id, then give the same id to `sap_press` as `button`. The object type next to it is read-only; choose it in SAP GUI.

Tables show the rows on screen; they cannot be scrolled.

## Start the debugger script

Pause the program in the SAP GUI ABAP Debugger. Call `smd_start` with explicit zero-based indices, for example `{"connection":0,"session":1}`. It loads the script from the SAP database, Z_SMART_DEBUGGER_MCP unless `SMD_MCP_SCRIPT` names another, in direct mode or returns the existing MCP snapshot. It leaves other scripts and unexpected dialogs for the user. Verify the program and line before stepping.

Starting the script does not set a breakpoint. For a bounded trace set a source breakpoint first. Without one, F8 Trace may reach program end or a volume or step limit. FAST may run to completion.

## Publish a release

Executables are not stored in the repository. Push a version tag, and GitHub Actions builds `sap-gui-mcp.exe` from the sources, runs the offline tests and publishes the file with its SHA-256 in [Releases](https://github.com/ysichov/SAP-GUI-MCP/releases):

```powershell
git tag v0.1.1
git push origin v0.1.1
```

Push the commits first, then the tag separately. The executable is not signed, so corporate endpoint protection may block it; get it approved by your security team before you run it.
