using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using Map = System.Collections.Generic.Dictionary<string, object>;

partial class Server
{
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    static readonly string[] Columns = { "STEP", "STACKLEVEL", "LINE", "EVENTTYPE", "EVENTNAME", "PROGRAM", "INCLUDE" };

    static int Index(Map args, string name, int fallback)
    {
        object value;
        if (!args.TryGetValue(name, out value)) return fallback;
        if (!(value is int) || (int)value < 0) throw new ArgumentException("Invalid " + name);
        return (int)value;
    }

    static object Com(object target, string member, params object[] args)
    {
        // Late binding also works when SAP's type library is unavailable.
        return target.GetType().InvokeMember(member,
            System.Reflection.BindingFlags.GetProperty | System.Reflection.BindingFlags.InvokeMethod,
            null, target, args);
    }

    // The name the script is saved under in the SAP database.
    static readonly string ScriptName = ReadScriptName();

    static string ReadScriptName()
    {
        string name = (Environment.GetEnvironmentVariable("SMD_MCP_SCRIPT") ?? "").Trim().ToUpperInvariant();
        return name == "" ? "Z_SMART_DEBUGGER_MCP" : name;
    }

    static object Named(object parent, string name, string type)
    {
        return Com(parent,"FindByName",name,type);
    }

    static object ScriptTab(object session)
    {
        if ((string)Com(Com(session,"ActiveWindow"),"Type") != "GuiMainWindow")
            throw new Exception("Resolve the SAP dialog before starting the script.");
        object tab = Named(Com(session,"FindById","wnd[0]/usr"),"MAIN_TAB_SCRIPT","GuiTab");
        if (!((string)Com(tab,"Id")).Contains(":SAPLSTPDA_CARRIER:"))
            throw new Exception("Expected the SAP ABAP Debugger.");
        return tab;
    }

    static string Loaded(object session)
    {
        return ((string)Com(Named(ScriptTab(session),"DYNP_VARS-SCRIPT_ATTR-SCRIPTNAME","GuiTextField"),"Text")).Trim();
    }

    static void StartScript(object session)
    {
        // Reacquire all controls after every round trip. Never dismiss a save prompt.
        Com(ScriptTab(session),"Select");
        string current = Loaded(session);
        if (current != "RSTPDA_SCRIPT_TEMPLATE" && current != ScriptName && current != "")
            throw new Exception("Another script is open. Preserve it and close it first.");
        if ((string)Com(Named(ScriptTab(session),"BUT_START","GuiButton"),"IconName") != "B_EXEC")
            throw new Exception("Script start is unavailable.");
        // Load the database copy, even when the editor has a same-named buffer.
        Com(Named(ScriptTab(session),"BUT_SCRIPT_LOAD","GuiButton"),"Press");
        object dialog = Com(session,"ActiveWindow");
        if ((string)Com(dialog,"Type") != "GuiModalWindow" || !((string)Com(dialog,"Id")).EndsWith("/wnd[1]"))
            throw new Exception("Expected the script loader.");
        if (!(bool)Com(Named(dialog,"RADIO_DB","GuiRadioButton"),"Selected"))
            throw new Exception("Select Database in the script loader.");
        object field = Named(dialog,"TPDA_SCRIPT_KEY-SCRIPTNAME","GuiCTextField");
        field.GetType().InvokeMember("Text",System.Reflection.BindingFlags.SetProperty,null,field,new object[]{ScriptName});
        Com(Com(session,"FindById","wnd[1]/tbar[0]/btn[0]"),"Press");
        // SAP says in a dialog of its own that the script does not exist.
        if ((string)Com(Com(session,"ActiveWindow"),"Type") == "GuiModalWindow" || Loaded(session) != ScriptName) throw new Exception(NotLoaded(session));
        object direct = Named(ScriptTab(session),"RADIO_DIRECT","GuiRadioButton");
        if (!(bool)Com(direct,"Selected")) Com(direct,"Select");
        object start = Named(ScriptTab(session),"BUT_START","GuiButton");
        if (Loaded(session) != ScriptName || !(bool)Com(Named(ScriptTab(session),"RADIO_DIRECT","GuiRadioButton"),"Selected")
            || (string)Com(start,"IconName") != "B_EXEC") throw new Exception("Script not ready.");
        Com(start,"Press");
    }

    static string NotLoaded(object session)
    {
        string said = "";
        foreach (Field field in Fields(session))
            if (field.Name.StartsWith("MESSTXT", StringComparison.Ordinal)) said = (said + " " + field.Value).Trim();
        return "SAP did not load the debugger script " + ScriptName + (said == "" ? "." : ": " + said + ".")
            + " Recording and debugging need it. If it is not in this SAP system yet, save it there: https://github.com/ysichov/Smart-Debugger#set-up."
            + " If it is saved under another name, set that name in the environment variable SMD_MCP_SCRIPT of this server, or in VERTEX in the setting vertex.chat.sapGuiMcpScript."
            + " The program is still stopped in the debugger: close the dialogs and finish it in SAP GUI.";
    }

    static object Attach(object session, string id, Map args)
    {
        object shell = Com(session,"FindById","wnd[0]/shellcont",false);
        if (shell == null) StartScript(session);
        // Start is asynchronous. Only retry reads, never repeat the button press.
        for (int attempt=0; attempt<50; attempt++)
        {
            if (!(bool)Com(session,"Busy"))
            {
                object item = Com(session,"FindById","wnd[0]/shellcont",false);
                if (item != null)
                {
                    bool full = false;
                    var panel = new Panel();
                    Visit(item,new List<Map>(),ref full,panel);
                    if (panel.Bar != null && panel.Edits.Count == 2)
                        return panel.Execute(session,id,args,null);
                    if (full || shell != null) throw new Exception("Another panel is open.");
                }
            }
            System.Threading.Thread.Sleep(100);
        }
        throw new Exception("No MCP snapshot yet. Check SAP and read smd_state before retrying.");
    }

    static string ReadText(object item, string property)
    {
        try { return Convert.ToString(Com(item, property)); }
        catch (Exception) { return ""; }
    }

    static object Discover()
    {
        object app = Com(Marshal.BindToMoniker("SAPGUI"), "GetScriptingEngine");
        var debuggers = new List<object>();
        var skipped = new List<string>();
        object connections = Com(app, "Connections");
        int connectionCount = Convert.ToInt32(Com(connections, "Count"));
        for (int c = 0; c < connectionCount; c++)
        {
            object sessions;
            int count;
            try
            {
                sessions = Com(Com(connections, "Item", c), "Sessions");
                count = Convert.ToInt32(Com(sessions, "Count"));
            }
            catch (Exception) { skipped.Add("Connection " + c + " unavailable"); continue; }

            for (int s = 0; s < count; s++)
            {
                string id = String.Format("/app/con[{0}]/ses[{1}]", c, s);
                try
                {
                    object session = Com(sessions, "Item", s);
                    if ((bool)Com(session, "Busy")) { skipped.Add(id + " busy"); continue; }
                    object window = Com(session, "FindById", "wnd[0]");
                    if (Com(session, "FindById", "wnd[0]/usr", false) == null) continue;
                    try { ScriptTab(session); }
                    catch (Exception) { continue; }
                    // Collection positions may differ from the IDs after a session closes.
                    id = ReadText(session, "Id");
                    var match = System.Text.RegularExpressions.Regex.Match(id, @"/con\[(\d+)\]/ses\[(\d+)\]$");
                    if (!match.Success) { skipped.Add("Unrecognized debugger session ID"); continue; }
                    object info = Com(session, "Info");
                    debuggers.Add(new {
                        connection = Int32.Parse(match.Groups[1].Value), session = Int32.Parse(match.Groups[2].Value),
                        id, system = ReadText(info, "SystemName"), client = ReadText(info, "Client"),
                        title = ReadText(window, "Text")
                    });
                }
                catch (Exception) { skipped.Add(id + " unavailable"); }
            }
        }
        return new { debuggers, skipped };
    }

    static object Snapshot(Map args, string action, bool start)
    {
        string id = String.Format("/app/con[{0}]/ses[{1}]", Index(args,"connection",0), Index(args,"session",1));
        object root = Marshal.BindToMoniker("SAPGUI");
        object app = Com(root,"GetScriptingEngine");
        // Enumerating all sessions can block on the suspended application.
        object session = Com(app,"FindById",id);
        if ((bool)Com(session,"Busy")) throw new Exception("Session busy: " + id);
        if (start) return Attach(session,id,args);
        var frames = new List<Map>();
        bool toolbar = false;
        var panel = new Panel();
        Visit(Com(session,"FindById","wnd[0]/shellcont"), frames, ref toolbar, panel);
        if (panel.Bar != null) return panel.Execute(session, id, args, action);
        if (action != null) throw new Exception("Requires " + ScriptName);
        if (!toolbar || frames.Count == 0) throw new Exception("No Smart Debugger stack in " + id);
        return new { session = id, stack = frames };
    }

    static void Visit(object item, List<Map> frames, ref bool toolbar, Panel panel)
    {
        if ((string)Com(item,"Type") == "GuiShell")
        {
            if ((string)Com(item,"SubType") == "Toolbar")
            {
                var buttons = new HashSet<string>();
                for (int i=0; i<Convert.ToInt32(Com(item,"ButtonCount")); i++) buttons.Add((string)Com(item,"GetButtonId",i));
                if (buttons.Contains("SMD_MCP_V1"))
                {
                    if (panel.Bar != null) throw new Exception("Multiple MCP panels");
                    panel.Bar = item;
                    panel.Profile = buttons.Contains("PROFILE");
                    panel.Path = buttons.Contains("PATH_RECORD");
                }
                toolbar |= buttons.Contains("CPYCTX") && buttons.Contains("EXPCTX");
            }
            if ((string)Com(item,"SubType") == "TextEdit") panel.Edits.Add(item);
            if ((string)Com(item,"SubType") == "GridView")
            {
                var names = new HashSet<string>();
                foreach (string name in (System.Collections.IEnumerable)Com(item,"ColumnOrder")) names.Add(name);
                if (!names.IsSupersetOf(Columns)) return;
                int count = Convert.ToInt32(Com(item,"RowCount"));
                for (int i=0; i<count; i++)
                {
                    var frame = new Map();
                    foreach (string name in Columns) frame[name] = Com(item,"GetCellValue",i,name);
                    frames.Add(frame);
                }
            }
        }
        if ((bool)Com(item,"ContainerType"))
            foreach (object child in (System.Collections.IEnumerable)Com(item,"Children")) Visit(child, frames, ref toolbar, panel);
    }

    class Panel
    {
        public object Bar;
        public bool Profile;
        public bool Path;
        public List<object> Edits = new List<object>();

        // MCP_PAGE rotates the immutable UTF-8 buffer without advancing ABAP.
        // The first page seen after a reconnect can be any page in the cycle.
        public static Map Assemble(string raw, Func<string> next, string protocol = "smd-mcp/1")
        {
            var state = Json.DeserializeObject(raw.Trim()) as Map;
            if (state == null) throw new Exception("Missing MCP snapshot");
            if ((string)state["PROTOCOL"] == "smd-page/1")
            {
                int total = (int)state["TOTAL"], revision = (int)state["REVISION"];
                int offset = (int)state["OFFSET"], received = 0;
                if (total <= 0 || offset < 0 || offset >= total) throw new Exception("Bad page bounds");
                var bytes = new byte[total];
                while (true)
                {
                    if (state == null || (string)state["PROTOCOL"] != "smd-page/1" ||
                        (int)state["REVISION"] != revision || (int)state["TOTAL"] != total ||
                        (int)state["OFFSET"] != offset) throw new Exception("Page sequence changed");
                    byte[] chunk = Convert.FromBase64String((string)state["PAYLOAD"]);
                    if (chunk.Length == 0 || chunk.Length > total-offset || chunk.Length > total-received)
                        throw new Exception("Invalid page length");
                    Buffer.BlockCopy(chunk,0,bytes,offset,chunk.Length);
                    received += chunk.Length;
                    if (received == total) break;
                    offset = (offset + chunk.Length) % total;
                    state = Json.DeserializeObject(next().Trim()) as Map;
                }
                state = Json.DeserializeObject(new UTF8Encoding(false,true).GetString(bytes)) as Map;
                if (state == null || (int)state["REVISION"] != revision) throw new Exception("Snapshot revision mismatch");
            }
            if ((string)state["PROTOCOL"] != protocol) throw new Exception("Invalid MCP snapshot");
            return state;
        }

        Map Read(object session, string outputId, string barId)
        {
            Func<string> read = () => (string)Com(Com(session,"FindById",outputId),"Text");
            return Assemble(read(), () => {
                Com(Com(session,"FindById",barId),"PressButton","MCP_PAGE");
                return read();
            });
        }

        static string SaveBlock(string id, Map state, Guid recordingId)
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SAP-GUI-MCP","recordings");
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, recordingId.ToString("D") + ".jsonl");
            byte[] data = Encoding.UTF8.GetBytes(Json.Serialize(new { session = id, state }) + "\n");
            using (var file = new System.IO.FileStream(path, System.IO.FileMode.Append, System.IO.FileAccess.Write, System.IO.FileShare.Read))
            {
                file.Write(data,0,data.Length);
                file.Flush(true);
            }
            return path;
        }

        // The path of a value with the right run's values. One file for a debugger session, kept until its next record.
        static string PathFile(Map args)
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SAP-GUI-MCP","paths");
            System.IO.Directory.CreateDirectory(dir);
            return System.IO.Path.Combine(dir, "path-" + Index(args,"connection",0) + "-" + Index(args,"session",1) + ".txt");
        }

        // The request field takes the lines as one JSON array: a text of its own lines would come back with other line ends.
        static string PathRequest(Map args, string action)
        {
            string text = action == "PATH_RECORD" ? (string)args["path"] : ReadPath((string)args["path_file"]);
            return PlainJson(text.Replace("\r\n","\n").Split(new[]{'\n'}, StringSplitOptions.RemoveEmptyEntries));
        }

        static string ReadPath(string file)
        {
            string full = System.IO.Path.GetFullPath(file), dir = System.IO.Path.GetDirectoryName(PathFile(new Map()));
            if (!String.Equals(System.IO.Path.GetDirectoryName(full), dir, StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(full))
                throw new Exception("path_file is the one of a record answer.");
            return System.IO.File.ReadAllText(full, new UTF8Encoding(false));
        }

        static bool DebuggerClosed(object session, string previousTitle)
        {
            try
            {
                if ((bool)Com(session,"Busy") || String.IsNullOrWhiteSpace(previousTitle)) return false;
                object window = Com(session,"ActiveWindow");
                if (ReadText(window,"Type") != "GuiMainWindow") return false;
                string title = ReadText(window,"Text");
                if (String.IsNullOrWhiteSpace(title) || title == previousTitle) return false;
                try { ScriptTab(session); return false; }
                catch (Exception) { return true; }
            }
            catch (Exception) { return false; }
        }

        // .NET writes < > & ' as \u escapes, which older /UI2/CL_JSON releases do not read back.
        internal static string PlainJson(object value)
        {
            return System.Text.RegularExpressions.Regex.Replace(Json.Serialize(value), @"(?<!\\)((?:\\\\)*)\\u00(3c|3e|26|27)",
                m => m.Groups[1].Value + (char)Convert.ToInt32(m.Groups[2].Value,16));
        }

        void WriteRequest(object session, string inputId, string payload)
        {
            Edits[0] = Com(session,"FindById",inputId);
            Edits[0].GetType().InvokeMember("Text",System.Reflection.BindingFlags.SetProperty,null,Edits[0],new object[]{payload});
            if (((string)Com(Edits[0],"Text")).Trim() != payload) throw new Exception("Request write failed");
        }

        public object Execute(object session, string id, Map args, string action)
        {
            if (Edits.Count != 2) throw new Exception("Expected request and snapshot TextEdit controls");
            // The splitter children are ordered by row. Validate the output before any write.
            string outputId = (string)Com(Edits[1],"Id");
            string barId = (string)Com(Bar,"Id");
            string inputId = (string)Com(Edits[0],"Id");
            var state = Read(session,outputId,barId);
            if (action == null) return new { session = id, state };
            // A profile moves nothing, so it goes to whatever state the panel is in now.
            int revision = action == "PROFILE" ? (int)state["REVISION"] : Index(args,"revision",-1);
            if (revision < 1 || (int)state["REVISION"] != revision)
                throw new Exception("Stale snapshot. Read smd_state again.");
            if ((string)state["STATUS"] != "stopped" && action != "SMD_MCP_V1")
                throw new Exception("Debugger is not stopped");
            bool hasTarget = args.ContainsKey("program") || args.ContainsKey("include") || args.ContainsKey("line");
            if (action == "FLOW" && !state.ContainsKey("FLOW_SUPPORTED"))
                throw new Exception("Update the Smart Debugger script in SAP before recording flow.");
            if (action == "SET_BREAKPOINT" && !state.ContainsKey("BREAKPOINT_SUPPORTED"))
                throw new Exception("Update the Smart Debugger script in SAP before setting a breakpoint.");
            if (action == "PROFILE")
            {
                if (!Profile) throw new Exception("Update the Smart Debugger script in SAP before using a recording profile.");
                WriteRequest(session,inputId,args["profile"] == null ? "OFF" : PlainJson(args["profile"]));
            }
            bool path = action.StartsWith("PATH_", StringComparison.Ordinal);
            if (path && !Path) throw new Exception("Update the Smart Debugger script in SAP before searching along a path.");
            if (path && action != "PATH_NEXT") WriteRequest(session,inputId,PathRequest(args,action));
            if (action == "RUN_TO" || action == "F8_STEPS" || action == "SET_BREAKPOINT")
            {
                string payload = "";
                bool stopOnZExit = args.ContainsKey("stop_on_z_exit") && (bool)args["stop_on_z_exit"];
                bool includeSources = action == "F8_STEPS" && (!args.ContainsKey("include_sources") || (bool)args["include_sources"]);
                if (stopOnZExit && !state.ContainsKey("Z_EXIT_SUPPORTED"))
                    throw new Exception("Update the Smart Debugger script in SAP before tracing to the exit from Z code.");
                if (action == "F8_STEPS" && hasTarget && !state.ContainsKey("TRACE_TARGET_SUPPORTED"))
                    throw new Exception("Update the Smart Debugger script in SAP before using a trace target.");
                if (action == "RUN_TO" || action == "SET_BREAKPOINT" || hasTarget)
                {
                    if (!args.ContainsKey("program") || !args.ContainsKey("include") || !args.ContainsKey("line"))
                        throw new ArgumentException("Expected program, include and line together");
                    string program = (string)args["program"], include = (string)args["include"];
                    int line = Index(args,"line",0);
                    if (line < 1 || String.IsNullOrWhiteSpace(program) || String.IsNullOrWhiteSpace(include)
                        || program.Length > 40 || include.Length > 40) throw new Exception("Invalid target");
                    payload = Json.Serialize(new { PROGNAME = program, INCLNAME = include, LINE = line, STOP_ON_Z_EXIT = stopOnZExit, INCLUDE_SOURCES = includeSources });
                }
                else if (action == "F8_STEPS") payload = Json.Serialize(new { STOP_ON_Z_EXIT = stopOnZExit, INCLUDE_SOURCES = includeSources });
                WriteRequest(session,inputId,payload);
            }
            var initialState = state;
            string title = ReadText(Com(session,"ActiveWindow"),"Text");
            // The lists StepLeavingLists left while the step ran, read when it has ended: the press itself returns earlier.
            Func<object[]> lists = () => {
                if (!args.ContainsKey("lists")) return new object[0];
                var left = (List<object>)args["lists"];
                lock (left) return left.ToArray();
            };
            try
            {
                // sap_run_report leaves the lists of its own run itself.
                Com(Com(session,"FindById",barId),"PressButton",action);
                for (int i=0; i<50; i++)
                {
                    // SAP may recreate the controls during the round trip.
                    state = Read(session,outputId,barId);
                    int observed = (int)state["REVISION"];
                    if (observed == revision+1)
                    {
                        string pathFile = null;
                        if (action == "PATH_RECORD" && Convert.ToString(state["REASON"]) == "path_recorded")
                        {
                            // The values go to the file; the answer names it instead of repeating them.
                            var walk = (Map)state["PATH"];
                            pathFile = PathFile(args);
                            System.IO.File.WriteAllLines(pathFile, Array.ConvertAll((object[])walk["TEXT"], Convert.ToString), new UTF8Encoding(false));
                            walk.Remove("TEXT");
                        }
                        if (action == "F8" || action == "F8_STEPS" || action == "FLOW" || path)
                        {
                            Guid recordingId = Guid.Empty;
                            bool persistent = state.ContainsKey("RECORDING_ID") && Guid.TryParse(Convert.ToString(state["RECORDING_ID"]), out recordingId);
                            if (!persistent) recordingId = Guid.NewGuid();
                            var info = Com(session, "Info");
                            if (action == "FLOW") state["FLOW_BASE"] = initialState["STACK"];
                            return new { session = id, state, path_file = pathFile, program_output = lists(), recording = SaveBlock(id,state,recordingId),
                                recording_id = persistent ? recordingId.ToString("D") : null,
                                program = state.ContainsKey("RECORDING_PROGRAM") ? state["RECORDING_PROGRAM"] : null,
                                system = ReadText(info,"SystemName"), client = ReadText(info,"Client"),
                                initial_stack = initialState["STACK"], initial_state = new { STACK = initialState["STACK"],
                                    SOURCE = initialState["SOURCE"], SOURCE_START = initialState["SOURCE_START"] } };
                        }
                        return new { session = id, state, program_output = lists() };
                    }
                    if (observed != revision) throw new Exception("Unexpected revision. Read smd_state.");
                    System.Threading.Thread.Sleep(100);
                }
            }
            catch (Exception)
            {
                if (!DebuggerClosed(session,title)) throw;
                return new { session = id, status = "debugger_closed", final_snapshot_available = false,
                    last_observed_state = state, program_output = lists() };
            }
            throw new Exception("No new revision. Check smd_state before retrying.");
        }
    }

    static readonly string[] PathActions = { "record","search","next" };
    static readonly string[] Actions = { "F5","F6","F7","F8","F8_STEPS","FAST","RUN_TO","SET_BREAKPOINT","SMD_MCP_V1" };

    static object Dispatch(string method, Map p)
    {
        switch (method)
        {
            case "initialize":
                string version = p.ContainsKey("protocolVersion") ? p["protocolVersion"] as string : "";
                if (version != "2024-11-05" && version != "2025-03-26" && version != "2025-06-18")
                    version = "2025-11-25";
                return new { protocolVersion = version, capabilities = new { tools = new {} },
                    serverInfo = new { name = "sap-gui", version = "0.1.0" } };
            case "ping": return new {};
            case "tools/list":
                return new { tools = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Concat(ScreenTools, new object[] { new {
                    name = "smd_discover", description = "Find open ABAP Debugger sessions without starting a script or stepping. Use the returned connection and session for smd_start, smd_state and smd_step.",
                    inputSchema = new { type = "object", additionalProperties = false, properties = new {} }
                }, new {
                    name = "smd_state", description = "Read Smart Debugger stack in SAP GUI for Windows. Zero-based connection and session.",
                    inputSchema = new { type = "object", additionalProperties = false, properties = new {
                        connection = new { type = "integer", minimum = 0, @default = 0 },
                        session = new { type = "integer", minimum = 0, @default = 1 }
                    }}
                }, new {
                    name = "flow", description = "Record one block of call stack changes in a paused ABAP debugger. Records calls and returns without variable values or line-by-line stops. Use this to build a call graph. Stops at a breakpoint, after 10,000 executed steps, or at program end. Read the returned revision and status before continuing.",
                    inputSchema = new { type = "object", additionalProperties = false,
                        required = new[]{"connection","session","revision"}, properties = new {
                        connection = new { type="integer", minimum=0 }, session = new { type="integer", minimum=0 },
                        revision = new { type="integer", minimum=1 }
                    }}
                }, new {
                    name = "smd_step", description = "Advance " + ScriptName + ". F8_STEPS records positions and stack depth without reading values; use it for the initial analytical pass. Supply program, include and line together to stop and save on that line before executing it; repeat the target across blocks. Set stop_on_z_exit to true to save at the first return to SAP standard code with no application frame left. F8 records a block with values. Both save the block and stop at limit or breakpoint; F8 can also stop at the value volume limit. FAST continues. RUN_TO resumes to a target. SET_BREAKPOINT sets a source breakpoint without resuming. Both require program, include and line. SMD_MCP_V1 refreshes. Check returned STATUS and actual STACK.",
                    inputSchema = new { type = "object", additionalProperties = false,
                        required = new[]{"connection","session","revision","action"}, properties = new {
                        connection = new { type="integer", minimum=0 }, session = new { type="integer", minimum=0 },
                        revision = new { type="integer", minimum=1 }, action = new { type="string", @enum=Actions },
                        program = new { type="string" }, include = new { type="string" }, line = new { type="integer", minimum=1 },
                        stop_on_z_exit = new { type="boolean", description="F8_STEPS only. Stop after leaving the last application frame." },
                        include_sources = new { type="boolean", description="F8_STEPS only. Include source from SAP Debugger when ADT is unavailable." }
                    }}
                }, new {
                    name = "smd_start", description = "Load and start the installed " + ScriptName + " in a paused SAP ABAP Debugger, or read its existing panel. Does not issue a step or continue.",
                    inputSchema = new { type="object", additionalProperties=false, required=new[]{"connection","session"}, properties=new {
                        connection=new { type="integer", minimum=0 }, session=new { type="integer", minimum=0 }
                    }}
                }, new {
                    name = "smd_profile", description = "Set the recording profile of " + ScriptName + " for the rest of the session, or switch it off with profile null. The profile says what later steps record: record and skip (masks of programs, classes and routines), skip_events, depth, skip_rfc, table_rows, variables and form_globals (globals are read in FORM routines too). Attach with smd_start first. Moves nothing; the answer has a new revision and the active profile in PROFILE.",
                    inputSchema = new { type="object", additionalProperties=false, required=new[]{"connection","session","profile"}, properties=new {
                        connection=new { type="integer", minimum=0 }, session=new { type="integer", minimum=0 },
                        profile=new { type=new[]{"object","null"}, additionalProperties=true }
                    }}
                }, new {
                    name = "smd_path", description = "Find the cause of a wrong value along its path. Needs a program run with the right result and one with the wrong one, each stopped in the block that calculates the value and attached with smd_start. record: in the right run, give path, the text (smd-path/1) that VERTEX Smart Debugger copies with Copy path for Smart Debugger; the program runs to the last statement of the path in this block and the answer has path_file, kept until the next record in that session. search: in the wrong run, give that path_file; Smart Debugger compares every call of the path, goes into the one whose result differs and stops behind the statement that makes the difference. next: the difference it stopped at is as it should be (for example another order number); it goes on to the next one. Every stop is recorded with its values. search and next change variables back and run calls a second time, so what a call writes to the database or sends happens twice: use them only after the user agreed to that. PATH.REASONING of the answer explains, step by step, what was compared and what follows; REASON is path_found (at a difference; decide with the user whether it is the cause or expected), path_parted (the runs took different ways), path_nothing, path_recorded, path_limit or path_error.",
                    inputSchema = new { type="object", additionalProperties=false, required=new[]{"connection","session","revision","action"}, properties=new {
                        connection=new { type="integer", minimum=0 }, session=new { type="integer", minimum=0 },
                        revision=new { type="integer", minimum=1 }, action=new { type="string", @enum=PathActions },
                        path=new { type="string", description="record only: the smd-path/1 text." },
                        path_file=new { type="string", description="search only: path_file of the record answer." }
                    }}
                }})) };
            case "tools/call":
                if (ScreenArguments.ContainsKey((string)p["name"]))
                    return ScreenCall((string)p["name"], p.ContainsKey("arguments") ? (Map)p["arguments"] : new Map(), p.ContainsKey("_meta") ? p["_meta"] as Map : null);
                if ((string)p["name"] == "smd_discover")
                {
                    object supplied;
                    if (p.TryGetValue("arguments", out supplied) && (!(supplied is Map) || ((Map)supplied).Count != 0))
                        throw new ArgumentException("Discovery takes no arguments");
                    try { return Content(Json.Serialize(Discover()), false); }
                    catch (Exception e) { return Content("Could not discover SAP GUI debuggers. " + e.GetBaseException().Message, true); }
                }
                bool flow = (string)p["name"] == "flow";
                bool step = (string)p["name"] == "smd_step";
                bool start = (string)p["name"] == "smd_start";
                bool profile = (string)p["name"] == "smd_profile";
                bool path = (string)p["name"] == "smd_path";
                if (!start && !step && !flow && !profile && !path && (string)p["name"] != "smd_state") throw new ArgumentException("Unknown tool");
                Map args = p.ContainsKey("arguments") ? (Map)p["arguments"] : new Map();
                if (args == null) throw new ArgumentException("Expected arguments object");
                if ((start || profile) && (!args.ContainsKey("session") || !args.ContainsKey("connection"))) throw new ArgumentException("Expected connection and session");
                if (flow && (!args.ContainsKey("session") || !args.ContainsKey("connection") || !args.ContainsKey("revision")))
                    throw new ArgumentException("Expected connection, session and revision");
                if (profile && (!args.ContainsKey("profile") || args["profile"] != null && !(args["profile"] is Map)))
                    throw new ArgumentException("Expected profile, an object or null");
                string asked = path && args.ContainsKey("action") ? args["action"] as string : null;
                if (path && (!args.ContainsKey("session") || !args.ContainsKey("connection") || !args.ContainsKey("revision") || Array.IndexOf(PathActions,asked)<0
                    || (asked == "record") != (args.ContainsKey("path") && args["path"] is string) || (asked == "search") != (args.ContainsKey("path_file") && args["path_file"] is string)))
                    throw new ArgumentException("Expected connection, session, revision and action, path with record and path_file with search");
                string action = path ? "PATH_" + asked.ToUpperInvariant() : flow ? "FLOW" : profile ? "PROFILE" : step ? (string)args["action"] : null;
                if (step && (!args.ContainsKey("session") || !args.ContainsKey("connection") || Array.IndexOf(Actions,action)<0))
                    throw new ArgumentException("Invalid step");
                foreach (string key in args.Keys)
                    if (key != "connection" && key != "session" && !(flow && key=="revision") && !(profile && key=="profile") && !(path && (key=="revision" || key=="action" || key=="path" || key=="path_file")) && !(step && (key=="action" || key=="revision" || (action=="F8_STEPS" && (key=="stop_on_z_exit" || key=="include_sources")) || ((action=="RUN_TO" || action=="F8_STEPS" || action=="SET_BREAKPOINT") && (key=="program" || key=="include" || key=="line"))))) throw new ArgumentException("Unknown argument");
                // Only a step lets the program run on, and so show a list.
                bool moves = step && action != "SMD_MCP_V1" && action != "SET_BREAKPOINT" || flow || path;
                try { return Content(Json.Serialize(moves ? StepLeavingLists(args,action) : Snapshot(args,action,start)), false); }
                catch (Exception e) { return Content("Check SAP GUI, scripting and session index. " + e.GetBaseException().Message, true); }
            default: return null;
        }
    }

    static object Content(string text, bool failed)
    {
        return new { isError = failed, content = new[] { new { type = "text", text } } };
    }

    static void Error(object id, int code, string message)
    {
        Console.WriteLine(Json.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }));
    }

    [STAThread]
    static void Main()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        string line;
        while ((line = Console.ReadLine()) != null)
        {
            object id = null;
            Map request;
            try { request = Json.DeserializeObject(line) as Map; }
            catch { Error(null,-32700,"Parse error"); continue; }
            if (request == null || !request.ContainsKey("method") || !request.ContainsKey("jsonrpc") ||
                request["jsonrpc"] as string != "2.0" || !(request["method"] is string))
            { Error(null,-32600,"Invalid request"); continue; }
            if (!request.TryGetValue("id",out id)) continue;
            try
            {
                object result = Dispatch((string)request["method"], request.ContainsKey("params") ? (Map)request["params"] : new Map());
                if (result == null) Error(id,-32601,"Method not found");
                else Console.WriteLine(Json.Serialize(new { jsonrpc = "2.0", id, result }));
            }
            catch (Exception) { Error(id,-32602,"Invalid parameters"); }
        }
        CloseOwnWindows();
    }
}
