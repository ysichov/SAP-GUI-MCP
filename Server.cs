using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using Map = System.Collections.Generic.Dictionary<string, object>;

class Server
{
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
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

    static object Snapshot(Map args, string action)
    {
        string id = String.Format("/app/con[{0}]/ses[{1}]", Index(args,"connection",0), Index(args,"session",1));
        object root = Marshal.BindToMoniker("SAPGUI");
        object app = Com(root,"GetScriptingEngine");
        // Enumerating all sessions can block on the suspended application.
        object session = Com(app,"FindById",id);
        if ((bool)Com(session,"Busy")) throw new Exception("Session busy: " + id);
        var frames = new List<Map>();
        bool toolbar = false;
        var panel = new Panel();
        Visit(Com(session,"FindById","wnd[0]/shellcont"), frames, ref toolbar, panel);
        if (panel.Bar != null) return panel.Execute(session, id, args, action);
        if (action != null) throw new Exception("Requires Z_SMART_DEBUGGER_MCP");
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
        public List<object> Edits = new List<object>();

        static Map Read(object editor)
        {
            var state = Json.DeserializeObject(((string)Com(editor,"Text")).Trim()) as Map;
            if (state == null || !state.ContainsKey("PROTOCOL") || state["PROTOCOL"] as string != "smd-mcp/1")
                throw new Exception("Invalid MCP snapshot");
            return state;
        }

        public object Execute(object session, string id, Map args, string action)
        {
            if (Edits.Count != 2) throw new Exception("Expected request and snapshot TextEdit controls");
            // The splitter children are ordered by row. Validate the output before any write.
            var state = Read(Edits[1]);
            if (action == null) return new { session = id, state };
            int revision = Index(args,"revision",-1);
            if (revision < 1 || (int)state["REVISION"] != revision)
                throw new Exception("Stale snapshot. Read smd_state again.");
            if ((string)state["STATUS"] != "stopped" && action != "SMD_MCP_V1")
                throw new Exception("Debugger is not stopped");
            if (action == "RUN_TO")
            {
                string program = (string)args["program"], include = (string)args["include"];
                int line = Index(args,"line",0);
                if (line < 1 || String.IsNullOrWhiteSpace(program) || String.IsNullOrWhiteSpace(include)
                    || program.Length > 40 || include.Length > 40) throw new Exception("Invalid target");
                string payload = Json.Serialize(new { PROGNAME = program, INCLNAME = include, LINE = line });
                Edits[0].GetType().InvokeMember("Text",System.Reflection.BindingFlags.SetProperty,null,Edits[0],new object[]{payload});
                if (((string)Com(Edits[0],"Text")).Trim() != payload) throw new Exception("Target write failed");
            }
            string outputId = (string)Com(Edits[1],"Id");
            Com(Bar,"PressButton",action);
            for (int i=0; i<50; i++)
            {
                // SAP may recreate the controls during the round trip.
                state = Read(Com(session,"FindById",outputId));
                if ((int)state["REVISION"] > revision) return new { session = id, state };
                System.Threading.Thread.Sleep(100);
            }
            throw new Exception("No new revision. Check smd_state before retrying.");
        }
    }

    static readonly string[] Actions = { "F5","F6","F7","F8","FAST","RUN_TO","SMD_MCP_V1" };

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
                return new { tools = new object[] { new {
                    name = "smd_state", description = "Read Smart Debugger stack in SAP GUI for Windows. Zero-based connection and session.",
                    inputSchema = new { type = "object", additionalProperties = false, properties = new {
                        connection = new { type = "integer", minimum = 0, @default = 0 },
                        session = new { type = "integer", minimum = 0, @default = 1 }
                    }}
                }, new {
                    name = "smd_step", description = "Advance Z_SMART_DEBUGGER_MCP. F8 traces, FAST continues, RUN_TO requires program, include and line. SMD_MCP_V1 refreshes. Check returned STATUS and actual STACK.",
                    inputSchema = new { type = "object", additionalProperties = false,
                        required = new[]{"connection","session","revision","action"}, properties = new {
                        connection = new { type="integer", minimum=0 }, session = new { type="integer", minimum=0 },
                        revision = new { type="integer", minimum=1 }, action = new { type="string", @enum=Actions },
                        program = new { type="string" }, include = new { type="string" }, line = new { type="integer", minimum=1 }
                    }}
                }}};
            case "tools/call":
                bool step = (string)p["name"] == "smd_step";
                if (!step && (string)p["name"] != "smd_state") throw new ArgumentException("Unknown tool");
                Map args = p.ContainsKey("arguments") ? (Map)p["arguments"] : new Map();
                if (args == null) throw new ArgumentException("Expected arguments object");
                string action = step ? (string)args["action"] : null;
                if (step && (!args.ContainsKey("session") || !args.ContainsKey("connection") || Array.IndexOf(Actions,action)<0))
                    throw new ArgumentException("Invalid step");
                foreach (string key in args.Keys)
                    if (key != "connection" && key != "session" && !(step && (key=="action" || key=="revision" || (action=="RUN_TO" && (key=="program" || key=="include" || key=="line"))))) throw new ArgumentException("Unknown argument");
                try { return Content(Json.Serialize(Snapshot(args,action)), false); }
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
    }
}


