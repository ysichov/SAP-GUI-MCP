# SAP GUI MCP roadmap

## P0 — Record once and analyze offline

The user chooses the start and end of the investigation. Capture the intervening steps before asking the agent to diagnose the defect. A breakpoint chosen after a bad value appears may miss the statement that caused it.

- [x] Record over Smart Debugger F8 Trace: `sap_run_report`. Reuse the shared ABAP history recorder. Record the start, stop reason, ordered steps, call IDs, initial values, changes and source locations.
- [x] Preserve source text for every visited include, deduplicated within each recording. Distinguish missing or truncated values from empty values.
- [ ] Store recordings locally in C# under stable run IDs. Preserve earlier runs across commands, MCP restarts and SAP GUI disconnects. Support listing and deleting recordings.
- [ ] Surface step, variable, table and payload limits. Mark incomplete traces explicitly. Never silently continue past the requested stop.
- [x] Serve bounded, paginated results so the agent can investigate without loading the whole recording into its context.

## P1 — Read-only analysis by run ID

- [ ] `smd_calls` — show the call tree with step ranges and distinct IDs for repeated and recursive calls.
- [ ] `smd_changes` — show old and new values, the responsible statement and the step where the change was observed.
- [ ] `smd_origin` — trace a value back through assignments and calls. Flag gaps in the evidence.
- [ ] `smd_search` — find values or conditions in variables, structure fields and table cells.
- [x] `smd_source` — return the recorded source of an include.
- [ ] `smd_compare` — align calls and statements across two runs, locate the first relevant divergence and show its effect on the result.

## P2 — Interactive follow-up

- [ ] Keep stepping, temporary breakpoints and RUN_TO available when the recording lacks evidence. State what is missing before requesting another run. Offline queries must never advance SAP execution.

## Found in use (2026-12-12)

- [ ] No F4: `sap_press` accepts only Enter, Back, Execute and Cancel, so search help cannot be opened. In PA30 the workaround was to enter `=N.*` in the personnel number field.
- [ ] One call failed with "The object invoked has disconnected from its clients"; the next call worked. Possible cause, not confirmed: it overlapped a `sap_sessions` call from a second server process on the same SAP GUI.
- [ ] `sap_press` on something that closes its own window reports a failure although the press worked. "System > Close GUI Window" returned "The control could not be found by id". "Continue (F8)" in the debugger's "Query After Command 'Continue'" dialog got no answer from the server at all, two times out of two. Cause not investigated.
- [ ] `sap_sessions` gives a busy window the position of its connection in the list instead of the connection number: a window of connection 1 was shown as `"connection": 0, "busy": true`.
- [ ] `test.ps1` fails in a console with code page 65001: the first request is answered with "Parse error", probably because of a BOM before it. It passes with code page 866. Builds before the tree tools behave the same.

## Acceptance test — ZVERTEX_DEBUG_LAB

- [ ] Record CLEAN and PIPELINE once each from line 11 to the breakpoint at line 17, without intermediate breakpoints. Close SAP GUI and restart MCP.
- [ ] Using only the saved recordings, show that PIPELINE applies 19% tax before the 7% discount and never recomputes tax. Compare with CLEAN and explain the excess of approximately EUR 135.8242 using unrounded amounts.
