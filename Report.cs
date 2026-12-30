using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

/* SAP GUI screens and report runs. A report is started from SE38 in a window this server opens for itself,
   filled, run under Z_SMART_DEBUGGER_MCP and recorded to its end. Sources are not read here. */
partial class Server
{
    const int NoProgressSeconds = 130, RoundTripSeconds = 30;
    static readonly Dictionary<int, Tuple<string, object>> OwnWindows = new Dictionary<int, Tuple<string, object>>();

    static object App() { return Com(Marshal.BindToMoniker("SAPGUI"), "GetScriptingEngine"); }
    static object Find(object parent, string id) { return Com(parent, "FindById", id, false); }
    static void Put(object target, string member, object value)
    {
        target.GetType().InvokeMember(member, System.Reflection.BindingFlags.SetProperty, null, target, new[] { value });
    }
    static int Int(object value) { return Convert.ToInt32(value, CultureInfo.InvariantCulture); }
    static bool Busy(object session) { return (bool)Com(session, "Busy"); }
    static string WindowId(int connection, int session) { return String.Format("/app/con[{0}]/ses[{1}]", connection, session); }
    static string Str(Map map, string key)
    {
        object value;
        return map != null && map.TryGetValue(key, out value) && value != null ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
    }
    static bool Flag(Map map, string key)
    {
        string value = Str(map, key);
        return value == "X" || value == "True";
    }

    // A press that runs ABAP returns only after SAP stops for the user, so it needs its own COM apartment.
    class Background
    {
        readonly Thread thread;
        Exception error;
        object result;
        public Background(Func<object> work)
        {
            thread = new Thread(() => { try { result = work(); } catch (Exception e) { error = e.GetBaseException(); } });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
        }
        public bool Wait(int milliseconds) { return thread.Join(milliseconds); }
        public bool Done { get { return !thread.IsAlive; } }
        public object Result
        {
            get
            {
                thread.Join();
                if (error != null) throw new Exception(error.Message);
                return result;
            }
        }
    }

    static Background Act(string window, Action<object> action)
    {
        return new Background(() => { action(Com(App(), "FindById", window)); return null; });
    }

    static void RoundTrip(string window, Action<object> action, string what)
    {
        var act = Act(window, action);
        if (!act.Wait(RoundTripSeconds * 1000))
            throw new Exception(what + " did not finish in " + RoundTripSeconds + " seconds. The program is still running or has stopped in a debugger. Check SAP GUI.");
        object ignored = act.Result;
    }

    static object Window(Map args, out string id)
    {
        if (!args.ContainsKey("connection") || !args.ContainsKey("session")) throw new Exception("Give connection and session from sap_sessions.");
        id = WindowId(Index(args, "connection", 0), Index(args, "session", 0));
        object session = Find(App(), id);
        if (session == null) throw new Exception("No SAP GUI window " + id + ". Call sap_sessions.");
        if (Busy(session)) throw new Exception("The window " + id + " is busy: its program is running or has stopped in a debugger.");
        return session;
    }

    static object Sessions()
    {
        object app = App(), connections = Com(app, "Connections");
        var found = new List<object>();
        for (int c = 0; c < Int(Com(connections, "Count")); c++)
        {
            object sessions = Com(Com(connections, "Item", c), "Sessions");
            for (int s = 0; s < Int(Com(sessions, "Count")); s++)
            {
                object session = Com(sessions, "Item", s);
                // A suspended window answers Busy only. Reading its other properties waits for the debugger.
                if (Busy(session)) { found.Add(new { connection = c, busy = true }); continue; }
                var match = Regex.Match(ReadText(session, "Id"), @"/con\[(\d+)\]/ses\[(\d+)\]$");
                if (!match.Success) continue;
                object info = Com(session, "Info");
                bool debugger = true;
                try { ScriptTab(session); } catch (Exception) { debugger = false; }
                found.Add(new
                {
                    connection = Int(match.Groups[1].Value), session = Int(match.Groups[2].Value), busy = false, debugger,
                    system = ReadText(info, "SystemName"), client = ReadText(info, "Client"), user = ReadText(info, "User"),
                    transaction = ReadText(info, "Transaction"), title = ReadText(Com(session, "ActiveWindow"), "Text")
                });
            }
        }
        return new { sessions = found };
    }

    static IEnumerable<object> Walk(object parent)
    {
        object children;
        try { children = Com(parent, "Children"); } catch (Exception) { yield break; }
        int count = Int(Com(children, "Count"));
        for (int i = 0; i < count; i++)
        {
            object child = Com(children, "Item", i);
            yield return child;
            if (ReadText(child, "ContainerType") == "True") foreach (object inner in Walk(child)) yield return inner;
        }
    }

    class Field { public string Id, Name, Type, Label; public bool Changeable, Required; public object Value; public List<object> Options; public Dictionary<string, string> Keys; }

    static List<Field> Fields(object session)
    {
        var fields = new List<Field>();
        var labels = new Map();
        var captions = new Dictionary<Field, string>();
        var listLabels = new Dictionary<string, string>();
        string caption = "";
        object area = Find(Com(session, "ActiveWindow"), "usr");
        if (area == null) return fields;
        foreach (object item in Walk(area))
        {
            string type = ReadText(item, "Type"), name = ReadText(item, "Name");
            if (type == "GuiLabel")
            {
                caption = ReadText(item, "Text").Trim();
                if (name != "") labels[name] = caption;
                else if (caption != "")
                {
                    var position = Regex.Match(ReadText(item, "Id"), @"^(.*)/lbl\[\d+,(\d+)\]$");
                    if (position.Success) listLabels[position.Groups[1].Value + "/" + position.Groups[2].Value] = caption;
                }
                continue;
            }
            if (type != "GuiTextField" && type != "GuiCTextField" && type != "GuiComboBox" && type != "GuiCheckBox" && type != "GuiRadioButton") continue;
            bool changeable = ReadText(item, "Changeable") == "True";
            if (name == "" && !changeable) continue;
            // Texts of a screen come as read-only fields too. On a selection screen their names start with %_.
            if (type == "GuiTextField" && !changeable) { caption = ReadText(item, "Text").Trim(); labels[name] = caption; }
            if (name.StartsWith("%_", StringComparison.Ordinal)) continue;
            string id = ReadText(item, "Id");
            var field = new Field { Id = id, Name = name == "" ? Local(id) : name, Type = type.Substring(3), Label = "",
                Changeable = changeable, Required = ReadText(item, "Required") == "True" };
            if (type == "GuiCheckBox" || type == "GuiRadioButton")
            {
                field.Label = ReadText(item, "Text");
                field.Value = ReadText(item, "Selected") == "True";
            }
            else if (type == "GuiComboBox")
            {
                field.Value = ReadText(item, "Key").Trim();
                field.Options = new List<object>();
                field.Keys = new Dictionary<string, string>();
                object entries = Com(item, "Entries");
                for (int i = 0; i < Int(Com(entries, "Count")); i++)
                {
                    object entry = Com(entries, "ElementAt", i);
                    string key = ReadText(entry, "Key");
                    // SAP takes a key only with the blanks it has in the list.
                    field.Keys[key.Trim()] = key;
                    field.Options.Add(new { key = key.Trim(), text = ReadText(entry, "Value").Trim() });
                }
            }
            else field.Value = ReadText(item, "Text").TrimEnd();
            fields.Add(field);
            string listLabel;
            var positionInList = name == "" ? Regex.Match(id, @"^(.*)/\w+\[\d+,(\d+)\]$") : Match.Empty;
            captions[field] = positionInList.Success && listLabels.TryGetValue(positionInList.Groups[1].Value + "/" + positionInList.Groups[2].Value, out listLabel)
                ? listLabel : caption;
            caption = "";
        }
        foreach (var field in fields.Where(f => f.Label == ""))
        {
            // A selection screen names the text of P_X and S_X-LOW %_P_X_%_APP_%-TEXT.
            string stem = Regex.Replace(field.Name, "-(LOW|HIGH)$", "");
            foreach (string key in new[] { field.Name, "%_" + stem + "_%_APP_%-TEXT" })
                if (field.Label == "" && labels.ContainsKey(key)) field.Label = (string)labels[key];
            // Otherwise the text right before the field.
            if (field.Label == "") field.Label = captions[field];
        }
        return fields;
    }

    // The id within the window set, as FindById of a session takes it.
    static string Local(string id) { return id.Substring(id.IndexOf("/wnd[", StringComparison.Ordinal) + 1); }

    // A field of a table control has the same name in every row, so there its id is the name to fill it by.
    static List<object> Described(IEnumerable<Field> fields)
    {
        var all = fields.ToList();
        var repeated = new HashSet<string>(all.GroupBy(f => f.Name).Where(g => g.Count() > 1).Select(g => g.Key));
        return all.Select(f => Describe(f, repeated.Contains(f.Name))).ToList();
    }

    static object Describe(Field field, bool repeated)
    {
        var shown = new Map { { "name", repeated ? Local(field.Id) : field.Name }, { "type", field.Type }, { "label", field.Label }, { "value", field.Value } };
        if (field.Required) shown["required"] = true;
        if (!field.Changeable) shown["read_only"] = true;
        if (field.Options != null) shown["options"] = field.Options;
        return shown;
    }

    // Input fields and lists that are controls of their own, such as the object name above the tree of SE80. They have no screen name.
    static Field ControlField(object item, string kind)
    {
        string id = ReadText(item, "Id");
        return new Field { Id = id, Name = Local(id), Type = kind, Label = kind == "Inputfield" ? ReadText(item, "PromptText") : "", Value = ReadText(item, "Text").TrimEnd(),
            // SAP pairs the keys of such a list with the wrong texts, so an option cannot be chosen safely.
            Changeable = kind == "Inputfield" && ReadText(item, "Changeable") == "True" };
    }

    static List<object> InputFields(object session)
    {
        return Described(Fields(session).Where(f => f.Changeable));
    }

    static void Fill(object session, Map values)
    {
        var fields = Fields(session);
        if (values.Keys.Any(k => k.StartsWith("wnd[", StringComparison.Ordinal)))
            fields.AddRange(Walk(Com(session, "ActiveWindow")).Where(i => ReadText(i, "Type") == "GuiShell" && ReadText(i, "SubType") == "Inputfield").Select(i => ControlField(i, "Inputfield")));
        var chosen = new List<KeyValuePair<Field, object>>();
        // Everything is checked before anything is written: an ignored name would run another case than the requested one.
        foreach (var pair in values)
        {
            string name = pair.Key.ToUpperInvariant();
            bool byId = pair.Key.StartsWith("wnd[", StringComparison.Ordinal);
            if (!byId && fields.Count(f => f.Name.ToUpperInvariant() == name) > 1) throw new Exception(pair.Key + " is on this screen more than once, as in the rows of a table. Use the id sap_screen shows.");
            var field = byId ? fields.FirstOrDefault(f => Local(f.Id) == pair.Key) : fields.FirstOrDefault(f => f.Name.ToUpperInvariant() == name) ?? fields.FirstOrDefault(f => f.Name.ToUpperInvariant() == name + "-LOW");
            if (field == null) throw new Exception(pair.Key + " is not on this screen. Fields: " + String.Join(", ", fields.Where(f => f.Changeable).Select(f => f.Name)) + ".");
            if (!field.Changeable) throw new Exception(field.Name + " is read-only on this screen.");
            if (pair.Value is IDictionary || pair.Value is object[]) throw new Exception(field.Name + " takes one value. Use " + name + "-LOW and " + name + "-HIGH for a range.");
            if (field.Type == "RadioButton" && !Truthy(pair.Value)) throw new Exception(field.Name + " is a radio button. Name the button to choose instead.");
            if (field.Type == "ComboBox" && !field.Keys.ContainsKey(Plain(pair.Value).Trim())) throw new Exception(field.Name + " has no option \"" + Plain(pair.Value) + "\". Keys: " + String.Join(", ", field.Keys.Keys.Select(k => "\"" + k + "\"")) + ".");
            chosen.Add(new KeyValuePair<Field, object>(field, pair.Value));
        }
        foreach (var pair in chosen)
        {
            object item = Com(session, "FindById", pair.Key.Id);
            string text = Plain(pair.Value);
            if (pair.Key.Type == "RadioButton") Com(item, "Select");
            else if (pair.Key.Type == "CheckBox") Put(item, "Selected", Truthy(pair.Value));
            else if (pair.Key.Type == "ComboBox") Put(item, "Key", pair.Key.Keys[text.Trim()]);
            else if (pair.Key.Type == "Inputfield") Put(item, "Text", text);
            else
            {
                int limit = Int(Com(item, "MaxLength"));
                if (limit > 0 && text.Length > limit) throw new Exception(pair.Key.Name + " takes at most " + limit + " characters.");
                Put(item, "Text", text);
            }
        }
    }

    static string Plain(object value) { return Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""; }

    static bool Truthy(object value)
    {
        string text = Plain(value).Trim().ToUpperInvariant();
        return text == "X" || text == "TRUE" || text == "1";
    }

    static Map Message(object session)
    {
        object bar = Find(session, "wnd[0]/sbar");
        return new Map { { "type", ReadText(bar, "MessageType") }, { "text", ReadText(bar, "Text") } };
    }

    /* The text of a classic list or the rows of an ALV grid. What is cut is said in the last line. */
    static string OutputText(object session)
    {
        var text = new StringBuilder();
        const int MaxLines = 400, MaxRows = 200;
        string window = ReadText(Com(session, "ActiveWindow"), "Id");
        object area = Find(session, window + "/usr");
        var lines = new SortedDictionary<int, SortedDictionary<int, string>>();
        if (area != null)
        {
            object bar = Com(area, "VerticalScrollbar");
            int maximum = Int(Com(bar, "Maximum")), page = Math.Max(1, Int(Com(bar, "PageSize"))), position = 0, start = Int(Com(bar, "Position"));
            if (maximum > 0) Put(bar, "Position", 0);
            while (true)
            {
                area = Com(session, "FindById", window + "/usr");
                int first = maximum > 0 ? Int(Com(Com(area, "VerticalScrollbar"), "Position")) : 0;
                foreach (object item in Walk(area))
                {
                    var at = Regex.Match(ReadText(item, "Id"), @"/(lbl|txt|ctxt|chk)\w*\[(\d+),(\d+)\]$");
                    if (!at.Success) continue;
                    int row = first + Int(at.Groups[3].Value), column = Int(at.Groups[2].Value);
                    if (!lines.ContainsKey(row)) lines[row] = new SortedDictionary<int, string>();
                    lines[row][column] = at.Groups[1].Value == "chk" ? (ReadText(item, "Selected") == "True" ? "[X]" : "[ ]") : ReadText(item, "Text");
                }
                position = first + page;
                if (maximum == 0 || first >= maximum || lines.Count >= MaxLines) break;
                Put(Com(area, "VerticalScrollbar"), "Position", Math.Min(position, maximum));
            }
            // Back to the page the user or sap_press had scrolled to: list_items are the items of that page.
            if (maximum > 0) Put(Com(Com(session, "FindById", window + "/usr"), "VerticalScrollbar"), "Position", start);
            foreach (var row in lines.Take(MaxLines))
            {
                var line = new StringBuilder();
                foreach (var cell in row.Value)
                {
                    if (cell.Key > line.Length) line.Append(' ', cell.Key - line.Length);
                    line.Append(cell.Value);
                }
                text.AppendLine(line.ToString().TrimEnd());
            }
            if (lines.Count > MaxLines || maximum > 0 && position < maximum) text.AppendLine("(the list goes on; " + MaxLines + " lines shown)");
        }
        foreach (object item in Walk(Com(session, "FindById", window)))
        {
            if (ReadText(item, "Type") != "GuiShell" || ReadText(item, "SubType") != "GridView") continue;
            var columns = new List<string>();
            foreach (object name in (IEnumerable)Com(item, "ColumnOrder")) columns.Add(Convert.ToString(name));
            int rows = Int(Com(item, "RowCount")), visible = Math.Max(1, Int(Com(item, "VisibleRowCount")));
            text.AppendLine(String.Join(" | ", columns));
            for (int r = 0; r < Math.Min(rows, MaxRows); r++)
            {
                if (r % visible == 0 && rows > visible) Put(item, "FirstVisibleRow", r);
                text.AppendLine(String.Join(" | ", columns.Select(c => Convert.ToString(Com(item, "GetCellValue", r, c)).Trim())));
            }
            if (rows > MaxRows) text.AppendLine("(" + rows + " rows; " + MaxRows + " shown)");
        }
        return text.ToString();
    }

    static Map Screen(object session, bool menus)
    {
        object info = Com(session, "Info"), window = Com(session, "ActiveWindow");
        var buttons = new List<object>();
        var tabs = new List<object>();
        var grids = new List<object>();
        var trees = new List<object>();
        var fields = Fields(session);
        foreach (object item in Walk(window))
        {
            string type = ReadText(item, "Type"), id = Local(ReadText(item, "Id"));
            if (type == "GuiTab") tabs.Add(new { id, text = ReadText(item, "Text").Trim() });
            if (type == "GuiShell" && ReadText(item, "SubType") == "GridView") grids.Add(new { id, rows = Int(Com(item, "RowCount")), columns = ((IEnumerable)Com(item, "ColumnOrder")).Cast<object>().Select(Convert.ToString).ToList() });
            if (type == "GuiShell" && ReadText(item, "SubType") == "Tree") trees.Add(new { id, nodes = NodeKeys(item).Count });
            if (type == "GuiShell" && (ReadText(item, "SubType") == "Inputfield" || ReadText(item, "SubType") == "ComboBox")) fields.Add(ControlField(item, ReadText(item, "SubType")));
            if (type != "GuiButton" || ReadText(item, "Changeable") != "True") continue;
            buttons.Add(new { id, text = ReadText(item, "Text").Trim(), tooltip = ReadText(item, "Tooltip").Trim() });
        }
        var screen = new Map {
            { "system", ReadText(info, "SystemName") }, { "client", ReadText(info, "Client") }, { "transaction", ReadText(info, "Transaction") },
            { "program", ReadText(info, "Program") }, { "screen", ReadText(info, "ScreenNumber") }, { "title", ReadText(window, "Text") },
            { "dialog", ReadText(window, "Type") == "GuiModalWindow" }, { "message", Message(session) },
            { "fields", Described(fields) }, { "buttons", buttons }, { "text", OutputText(session) }
        };
        if (tabs.Count > 0) screen["tabs"] = tabs;
        if (grids.Count > 0) screen["grids"] = grids;
        if (trees.Count > 0) screen["trees"] = trees;
        var listItems = ListItems(session);
        if (listItems.Count > 0) screen["list_items"] = listItems;
        if (menus)
        {
            var entries = new List<object>();
            object bar = Find(session, "wnd[0]/mbar");
            if (bar != null) Menus(bar, "", entries);
            screen["menus"] = entries;
        }
        return screen;
    }

    // A label of a classic list has a position instead of a name.
    static bool IsListItem(object item) { return ReadText(item, "Type") == "GuiLabel" && Regex.IsMatch(ReadText(item, "Id"), @"/lbl\[\d+,\d+\]$"); }

    // The texts and icons of a classic list that are on screen now. An icon is named by its tooltip.
    static List<object> ListItems(object session)
    {
        var items = new List<object>();
        object area = Find(Com(session, "ActiveWindow"), "usr");
        if (area == null) return items;
        foreach (object item in Walk(area))
        {
            if (!IsListItem(item)) continue;
            string text = ReadText(item, "Text").Trim(), icon = ReadText(item, "IconName"), tooltip = ReadText(item, "Tooltip").Trim();
            if (text == "" && icon == "") continue;
            var shown = new Map { { "id", Local(ReadText(item, "Id")) }, { "text", text } };
            if (icon != "") shown["icon"] = icon;
            if (tooltip != "") shown["tooltip"] = tooltip;
            if (ReadText(item, "IsHotspot") == "True") shown["hotspot"] = true;
            items.Add(shown);
        }
        return items;
    }

    static void Menus(object parent, string path, List<object> entries)
    {
        object children = Com(parent, "Children");
        for (int i = 0; i < Int(Com(children, "Count")); i++)
        {
            object item = Com(children, "Item", i);
            string text = path + ReadText(item, "Text").Trim();
            if (Int(Com(Com(item, "Children"), "Count")) > 0) Menus(item, text + " > ", entries);
            else if (ReadText(item, "Changeable") == "True") entries.Add(new { id = Local(ReadText(item, "Id")), text });
        }
    }

    static object GridRows(object session, Map args)
    {
        object grid = Grid(session, args), given;
        var all = ((IEnumerable)Com(grid, "ColumnOrder")).Cast<object>().Select(Convert.ToString).ToList();
        var columns = args.TryGetValue("columns", out given) ? ((IEnumerable)given).Cast<object>().Select(Convert.ToString).ToList() : all;
        foreach (string column in columns) if (!all.Contains(column)) throw new Exception("The grid has no column " + column + ". Columns: " + String.Join(", ", all) + ".");
        int count = Int(Com(grid, "RowCount")), from = Index(args, "from_row", 1), limit = Index(args, "limit", 100), visible = Math.Max(1, Int(Com(grid, "VisibleRowCount")));
        if (from < 1 || limit < 1 || limit > 500) throw new Exception("from_row starts at 1 and limit is 1 to 500.");
        var rows = new List<object>();
        for (int r = from - 1; r < Math.Min(count, from - 1 + limit); r++)
        {
            if ((r - from + 1) % visible == 0 && count > visible) Put(grid, "FirstVisibleRow", r);
            rows.Add(columns.Select(c => Convert.ToString(Com(grid, "GetCellValue", r, c)).Trim()).ToList());
        }
        return new { row_count = count, from_row = from, columns, rows };
    }

    static object Grid(object session, Map args)
    {
        object grid = Find(session, Str(args, "grid"));
        if (grid == null || ReadText(grid, "SubType") != "GridView") throw new Exception("grid is the id of a grid from sap_screen.");
        return grid;
    }

    static object Tree(object session, Map args)
    {
        object tree = Find(session, Str(args, "tree"));
        if (tree == null || ReadText(tree, "SubType") != "Tree") throw new Exception("tree is the id of a tree from sap_screen.");
        return tree;
    }

    // The loaded nodes in the order SAP GUI shows them.
    static List<string> NodeKeys(object tree) { return ((IEnumerable)Com(tree, "GetAllNodeKeys")).Cast<object>().Select(Convert.ToString).ToList(); }

    // SAP pads the keys with blanks and takes them only so. The tools show them without.
    static string NodeKey(object tree, string node)
    {
        string key = NodeKeys(tree).FirstOrDefault(k => k.Trim() == node.Trim());
        if (key == null) throw new Exception("The tree has no loaded node " + node + ". Take a key from sap_tree.");
        return key;
    }

    static string NodeItem(object tree, string key, string item)
    {
        try { return Convert.ToString(Com(tree, "GetItemText", key, item)).Trim(); }
        catch (Exception) { return ""; }
    }

    // A folder loads its nodes from SAP when it is expanded for the first time.
    static object TreeNodes(string window, object session, Map args)
    {
        object tree = Tree(session, args);
        string node = Str(args, "node"), key = node == "" ? null : NodeKey(tree, node);
        int from = Index(args, "from_row", 1), limit = Index(args, "limit", 100);
        if (from < 1 || limit < 1 || limit > 500) throw new Exception("from_row starts at 1 and limit is 1 to 500.");
        if (key != null && (bool)Com(tree, "IsFolderExpandable", key) && !(bool)Com(tree, "IsFolderExpanded", key))
        {
            RoundTrip(window, s => Com(Tree(s, args), "ExpandNode", key), "Expanding the node");
            tree = Tree(Com(App(), "FindById", window), args);
        }
        var keys = NodeKeys(tree);
        if (key != null)
        {
            int level = Int(Com(tree, "GetHierarchyLevel", key));
            keys = keys.SkipWhile(k => k != key).Skip(1).TakeWhile(k => Int(Com(tree, "GetHierarchyLevel", k)) > level).ToList();
        }
        // 0 is a simple tree, 1 a list tree whose items are numbered, 2 a tree with named columns.
        int type = Int(Com(tree, "GetTreeType"));
        var columns = type == 2 ? ((IEnumerable)Com(tree, "GetColumnNames")).Cast<object>().Select(Convert.ToString).ToList() : new List<string>();
        var nodes = new List<object>();
        foreach (string k in keys.Skip(from - 1).Take(limit))
        {
            var items = type == 1 ? Enumerable.Range(1, Int(Com(tree, "GetListTreeNodeItemCount", k))).Select(i => NodeItem(tree, k, i.ToString(CultureInfo.InvariantCulture))) : columns.Skip(1).Select(c => NodeItem(tree, k, c));
            var shown = new Map { { "key", k.Trim() }, { "level", Int(Com(tree, "GetHierarchyLevel", k)) },
                { "text", String.Join(" | ", new[] { type == 1 ? "" : Convert.ToString(Com(tree, "GetNodeTextByKey", k)).Trim() }.Concat(items).Where(t => t != "")) } };
            if ((bool)Com(tree, "IsFolderExpandable", k)) shown["expanded"] = (bool)Com(tree, "IsFolderExpanded", k);
            nodes.Add(shown);
        }
        return new { node_count = keys.Count, from_row = from, nodes };
    }

    static object ScreenTool(string name, Map args)
    {
        string id;
        object session = Window(args, out id);
        int connection = Index(args, "connection", 0);
        var before = OpenNumbers(App(), connection, Number(id));
        if (name == "sap_fill")
        {
            object values;
            if (!args.TryGetValue("values", out values) || !(values is Map)) throw new Exception("values must map field names to values.");
            Fill(session, (Map)values);
        }
        if (name == "sap_grid") return GridRows(session, args);
        if (name == "sap_tree") return TreeNodes(id, session, args);
        if (name == "sap_open_node")
        {
            string key = NodeKey(Tree(session, args), Str(args, "node"));
            RoundTrip(id, s => {
                object tree = Tree(s, args);
                Com(tree, "SelectNode", key);
                Com(tree, "DoubleClickNode", key);
            }, "Opening the node");
        }
        if (name == "sap_open_row")
        {
            object grid = Grid(session, args);
            int row = Index(args, "row", 0), count = Int(Com(grid, "RowCount"));
            string column = Str(args, "column");
            var columns = ((IEnumerable)Com(grid, "ColumnOrder")).Cast<object>().Select(Convert.ToString).ToList();
            if (row < 1 || row > count) throw new Exception("The grid has rows 1 to " + count + ".");
            if (column == "") column = columns[0];
            if (!columns.Contains(column)) throw new Exception("The grid has no column " + column + ". Columns: " + String.Join(", ", columns) + ".");
            RoundTrip(id, s => {
                object target = Grid(s, args);
                Com(target, "SetCurrentCell", row - 1, column);
                Put(target, "SelectedRows", (row - 1).ToString(CultureInfo.InvariantCulture));
                Com(target, "DoubleClickCurrentCell");
            }, "Opening the row");
        }
        if (name == "sap_press")
        {
            string button = Str(args, "button");
            if ((button == "") == !args.ContainsKey("key")) throw new Exception("Give either key or button.");
            if (button != "" && !Regex.IsMatch(button, @"^wnd\[\d\]/")) throw new Exception("button is an id from sap_screen, such as wnd[0]/tbar[1]/btn[8].");
            int key = Index(args, "key", 0);
            if (button == "" && !new[] { 0, 3, 8, 12 }.Contains(key)) throw new Exception("key is 0 Enter, 3 Back, 8 Execute or 12 Cancel.");
            RoundTrip(id, s => {
                if (button == "") Com(Com(s, "ActiveWindow"), "SendVKey", key);
                else
                {
                    object target = Com(s, "FindById", button);
                    string type = ReadText(target, "Type");
                    if (type == "GuiShell" && ReadText(target, "SubType") == "Inputfield") { Com(target, "Submit"); return; }
                    // F2 on the focused item is the double-click of a list, and the click of a hotspot.
                    if (IsListItem(target)) { Com(target, "SetFocus"); Com(Com(s, "ActiveWindow"), "SendVKey", 2); return; }
                    if (type != "GuiButton" && type != "GuiTab" && type != "GuiMenu") throw new Exception(button + " is not a button, a tab, a menu entry or a list item.");
                    Com(target, type == "GuiButton" ? "Press" : "Select");
                }
            }, "The press");
        }
        if (name == "sap_transaction")
        {
            string code = Str(args, "code").Trim().ToUpperInvariant();
            if (!Regex.IsMatch(code, @"^[A-Z0-9_/]{2,30}$")) throw new Exception("Invalid transaction code.");
            RoundTrip(id, s => Com(s, "StartTransaction", code), "The transaction");
        }
        object stopped = StoppedInDebugger(id, connection, before);
        if (stopped != null) return stopped;
        object menus;
        return Screen(Com(App(), "FindById", id), args.TryGetValue("menus", out menus) && (bool)menus);
    }

    // SAP GUI returns from a press when the debugger opens, and the pressed window stays suspended: it answers
    // Busy only, and reading its screen would wait until the debugger lets the program go.
    static object StoppedInDebugger(string id, int connection, HashSet<int> before)
    {
        object app = App();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (Busy(Com(app, "FindById", id)))
        {
            foreach (int n in OpenNumbers(app, connection, Number(id)).Except(before))
            {
                object opened = Find(app, WindowId(connection, n));
                if (opened == null || Busy(opened)) continue;
                try { ScriptTab(opened); } catch (Exception) { continue; }
                return new { status = "stopped_in_debugger", connection, session = Number(id), debugger_session = n,
                    next = "The program has stopped in the ABAP Debugger. Do not repeat the press. Attach with smd_start, session " + n + "." };
            }
            if (watch.Elapsed.TotalSeconds > RoundTripSeconds)
                throw new Exception("The window " + id + " is still busy after " + RoundTripSeconds + " seconds. The program is still running or has stopped in a debugger. Check SAP GUI.");
            Thread.Sleep(100);
        }
        return null;
    }

    /* ---------- a report run ---------- */

    static HashSet<int> OpenNumbers(object app, int connection, int except)
    {
        var numbers = new HashSet<int>();
        for (int n = 0; n < 16; n++) if (n != except && Find(app, WindowId(connection, n)) != null) numbers.Add(n);
        return numbers;
    }

    static int Number(string window) { return Int(Regex.Match(window, @"/ses\[(\d+)\]$").Groups[1].Value); }

    const string EditorProgram = "wnd[0]/usr/ctxtRS38M-PROGRAMM";

    // Runs happen in one window of their own, so nothing the user has open is left or overwritten.
    // It stays open between runs: SAP GUI can hang when one window opens while another is still closing.
    static string OwnWindow(int connection)
    {
        object app = App();
        string id;
        Tuple<string, object> kept;
        if (OwnWindows.TryGetValue(connection, out kept))
        {
            id = kept.Item1;
            object own = Find(app, id);
            // After a new logon the same number can belong to a window of the user.
            if (own != null && ReferenceEquals(own, kept.Item2))
            {
                if (Busy(own)) throw new Exception("The previous report in " + id + " is still running or has stopped in a debugger. Finish it in SAP GUI first.");
                // Anywhere else the user has taken the window over or still has to answer the last report.
                if (Find(own, EditorProgram) != null) return id;
            }
            OwnWindows.Remove(connection);
        }
        if (Find(app, "/app/con[" + connection + "]") == null) throw new Exception("No SAP GUI connection " + connection + ". Log on in SAP Logon, then call sap_sessions.");
        var before = OpenNumbers(app, connection, -1);
        string from = null;
        foreach (int n in before)
        {
            object session = Find(app, WindowId(connection, n));
            if (Busy(session)) continue;
            try { ScriptTab(session); continue; } catch (Exception) { }
            from = WindowId(connection, n);
            break;
        }
        if (from == null) throw new Exception("Every SAP GUI window of this connection is busy or is a debugger. Leave one window free.");
        RoundTrip(from, s => Com(s, "CreateSession"), "Opening a window");
        for (int i = 0; i < 100; i++)
        {
            var added = OpenNumbers(app, connection, -1).Except(before).ToList();
            if (added.Count > 0)
            {
                id = WindowId(connection, added[0]);
                object opened = Find(app, id);
                if (!Busy(opened)) { OwnWindows[connection] = Tuple.Create(id, opened); return id; }
            }
            Thread.Sleep(100);
        }
        throw new Exception("SAP GUI opened no new window. " + Str(Message(Find(app, from)), "text"));
    }

    const string Editor = "wnd[0]/usr/cntlEDITOR/shellcont/shell";

    static void OpenEditorScreen(string window, string program)
    {
        RoundTrip(window, s => Com(s, "StartTransaction", "SE38"), "SE38");
        object session = Com(App(), "FindById", window), field = Find(session, EditorProgram);
        if (field == null) throw new Exception("SE38 did not open. " + Str(Message(session), "text"));
        Put(field, "Text", program);
    }

    /* The breakpoint button is a toggle: message ED 056 says it was set, ED 208 that it was deleted. */
    static bool SetBreakpoint(object session, int line, bool wanted)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Com(Com(session, "FindById", Editor), "SetSelectionPosInLine", line, 0);
            Com(Com(session, "FindById", "wnd[0]/tbar[1]/btn[48]"), "Press");
            object bar = Com(session, "FindById", "wnd[0]/sbar");
            string number = ReadText(bar, "MessageId").Trim() + ReadText(bar, "MessageNumber");
            if (number != "ED056" && number != "ED208") throw new Exception("No breakpoint on line " + line + ": " + ReadText(bar, "Text"));
            if ((number == "ED056") == wanted) return attempt == 0;
        }
        throw new Exception("The breakpoint on line " + line + " could not be " + (wanted ? "set" : "deleted") + ".");
    }

    // Returns the lines whose breakpoints were not there before, which are the ones to delete afterwards.
    static List<int> Breakpoints(string window, string program, IEnumerable<int> lines, bool wanted)
    {
        var changed = new List<int>();
        OpenEditorScreen(window, program);
        RoundTrip(window, s => Com(Com(s, "FindById", "wnd[0]"), "SendVKey", 7), "Opening the report in SE38");
        object session = Com(App(), "FindById", window);
        if (Find(session, Editor) == null) throw new Exception("SE38 did not show the source of " + program + ". " + Str(Message(session), "text"));
        int count = Int(Com(Com(session, "FindById", Editor), "GetLineCount"));
        foreach (int line in lines)
        {
            if (line < 1 || line > count) throw new Exception(program + " has " + count + " lines, not line " + line + ".");
            if (SetBreakpoint(session, line, wanted)) changed.Add(line);
        }
        return changed;
    }

    static bool AtSelection(object session, string program)
    {
        return ReadText(Com(session, "Info"), "Program") == program && ReadText(Com(session, "ActiveWindow"), "Type") == "GuiMainWindow"
            && Find(session, "wnd[0]/tbar[1]/btn[8]") != null;
    }

    static void OpenSelection(string window, string program)
    {
        OpenEditorScreen(window, program);
        RoundTrip(window, s => Com(Com(s, "FindById", "wnd[0]"), "SendVKey", 8), "Opening the selection screen of " + program);
        object session = Com(App(), "FindById", window);
        if (AtSelection(session, program)) return;
        var message = Message(session);
        if (ReadText(Com(session, "Info"), "Program") == "SAPLWBABAP") throw new Exception("SE38 did not start " + program + ". " + Str(message, "text"));
        throw new Exception(program + " showed no selection screen. SE38 started it at once, unrecorded. The screen now: "
            + ReadText(Com(session, "ActiveWindow"), "Text") + "\n" + OutputText(session));
    }

    static Map PanelState(int connection, int number, string action, int revision)
    {
        var args = new Map { { "connection", connection }, { "session", number }, { "in_run", true } };
        if (action != null && action != "START") { args["action"] = action; args["revision"] = revision; }
        dynamic answer = Snapshot(args, action == "START" ? null : action, action == "START");
        return (Map)answer.state;
    }

    // The script refuses a bad profile in MESSAGE and leaves out the fields it does not know without a word. A run must not
    // go on with less than was asked for.
    static Map SetProfile(int connection, int number, Map profile)
    {
        // On a thread of its own, as every step: this one must hold no object of the debugger window (see StepLeavingLists).
        var set = new Background(() => {
            dynamic answer = Snapshot(new Map { { "connection", connection }, { "session", number }, { "in_run", true }, { "profile", profile } }, "PROFILE", false);
            return (Map)answer.state;
        });
        if (!set.Wait(RoundTripSeconds * 1000)) throw new Exception("Setting the profile took longer than " + RoundTripSeconds + " seconds.");
        var state = (Map)set.Result;
        string problem = ProfileProblem(profile, Str(state, "PROFILE"), Str(state, "MESSAGE"));
        if (problem != null) throw new Exception(problem + " Nothing was recorded. The report waits in the debugger: end it in SAP GUI.");
        return state;
    }

    static string ProfileProblem(Map profile, string active, string message)
    {
        if (!active.StartsWith("profile:", StringComparison.Ordinal))
            return "Smart Debugger did not take the profile" + (message == "" ? "." : ": " + message + ".");
        object wanted;
        if (profile.TryGetValue("form_globals", out wanted) && wanted is bool && (bool)wanted && !active.Contains("globals read in FORM"))
            return "The installed " + ScriptName + " does not know form_globals. Update it in SAP.";
        return null;
    }

    static object RunReport(Map args, Map meta)
    {
        string program = Str(args, "program").Trim().ToUpperInvariant();
        if (!Regex.IsMatch(program, @"^[A-Z0-9_/]{1,40}$")) throw new Exception("program must be the exact name of a report.");
        object given;
        Map selection = args.TryGetValue("selection", out given) ? given as Map : new Map();
        if (selection == null) throw new Exception("selection must map field names to values.");
        var lines = args.TryGetValue("breakpoints", out given) ? ((IEnumerable)given).Cast<object>().Select(Int).Distinct().ToList() : new List<int>();
        bool sources = args.TryGetValue("sources", out given) && (bool)given;
        if (args.TryGetValue("profile", out given) && !(given is Map)) throw new Exception("profile must be an object, as in smd_profile.");
        var profile = given as Map;
        int connection = Index(args, "connection", 0);
        object app = App();
        if (!args.ContainsKey("connection") && Int(Com(Com(app, "Connections"), "Count")) > 1)
            throw new Exception("Several SAP systems are open. Call sap_sessions and give connection.");
        string window = OwnWindow(connection);
        object answer;
        try { answer = InWindow(app, window, connection, program, args, selection, lines, sources, profile, meta); }
        catch (Exception)
        {
            object failed = Find(app, window);
            if (failed != null && !Busy(failed)) LeaveReport(app, window);
            throw;
        }
        var run = answer as Map;
        // A report that still runs or waits for an answer keeps its window for the user.
        if (run == null || Str(run, "status") == "finished" || Str(run, "status") == "selection_error") LeaveReport(app, window);
        return answer;
    }

    // Back to the first screen of SE38, where OwnWindow expects the window for the next run.
    static void LeaveReport(object app, string window)
    {
        if (Find(app, window) == null) return;
        // The answer of the run matters more. A window that stays elsewhere is not used again.
        try { RoundTrip(window, s => Com(s, "StartTransaction", "SE38"), "SE38"); } catch (Exception) { }
    }

    // The client has gone. Windows the user works in or a report still runs in stay open.
    static void CloseOwnWindows()
    {
        foreach (var own in OwnWindows)
        {
            try
            {
                object app = App(), session = Find(app, own.Value.Item1);
                if (session == null || !ReferenceEquals(session, own.Value.Item2) || Busy(session) || Find(session, EditorProgram) == null) continue;
                string connection = "/app/con[" + own.Key + "]", window = own.Value.Item1;
                RoundTrip(connection, c => Com(c, "CloseSession", window), "Closing the window");
            }
            // Nobody is left to tell, and SAP GUI may have been closed before.
            catch (Exception) { }
        }
    }

    static object InWindow(object app, string window, int connection, string program, Map args, Map selection, List<int> lines, bool sources, Map profile, Map meta)
    {
        object given;
        if (args.TryGetValue("screen_only", out given) && (bool)given)
        {
            OpenSelection(window, program);
            object screen = Com(app, "FindById", window);
            return new { status = "selection_screen", program, title = ReadText(Com(screen, "ActiveWindow"), "Text"), fields = InputFields(screen) };
        }

        var own = lines.Count > 0 ? Breakpoints(window, program, lines, true) : new List<int>();
        try { return Recorded(app, window, connection, program, selection, lines, sources, profile, meta); }
        finally
        {
            object session = Find(app, window);
            if (own.Count > 0 && session != null && !Busy(session)) Breakpoints(window, program, own, false);
        }
    }

    static object Recorded(object app, string window, int connection, string program, Map selection, List<int> lines, bool sources, Map profile, Map meta)
    {
        bool waitingForSelection = lines.Count > 0 && selection.Count == 0;
        if (!waitingForSelection) OpenSelection(window, program);
        object session = Com(app, "FindById", window), info = Com(session, "Info");
        if (!waitingForSelection) Fill(session, selection);
        var run = new Map {
            { "format", "sap-gui-run/1" }, { "run_id", Guid.NewGuid().ToString() }, { "created", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
            { "system", ReadText(info, "SystemName") }, { "client", ReadText(info, "Client") }, { "program", program },
            { "selection", waitingForSelection ? new Dictionary<string, object>() :
                Fields(session).Where(f => f.Changeable).ToDictionary(f => f.Name, f => f.Value) }
        };
        if (lines.Count == 0)
            RoundTrip(window, s => {
                Put(Com(s, "FindById", "wnd[0]/tbar[0]/okcd"), "Text", "/h");
                Com(Com(s, "FindById", "wnd[0]"), "SendVKey", 0);
            }, "Switching on debugging");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var progress = System.Diagnostics.Stopwatch.StartNew();
        int ownNumber = Number(window), debugger = -1, revision = 0;
        var before = OpenNumbers(app, connection, ownNumber);
        var recorder = new Recording();
        var output = new StringBuilder();
        string status = null, reason = "", shownText = "";
        bool complete = true, leaving = false;
        Background step = null, press = Act(window, s => Com(Com(s, "FindById", "wnd[0]"), "SendVKey", 8));
        int idle = 0, blocks = 0, notification = 0;
        object token = null;
        bool reportProgress = meta != null && meta.TryGetValue("progressToken", out token) &&
            (token is string || token is int || token is long || token is decimal || token is double);
        var lastNotification = System.Diagnostics.Stopwatch.StartNew();
        Action<string> notify = message =>
        {
            if (!reportProgress) return;
            Console.WriteLine(Json.Serialize(new {
                jsonrpc = "2.0", method = "notifications/progress",
                @params = new { progressToken = token, progress = ++notification, message }
            }));
            lastNotification.Restart();
        };
        notify("Report started. Waiting for the ABAP debugger.");

        while (status == null)
        {
            Thread.Sleep(100);
            if (reportProgress && lastNotification.Elapsed.TotalSeconds >= 10)
                notify(debugger < 0 ? "Waiting for the ABAP debugger." :
                    blocks == 0 ? "Waiting for the first trace block." :
                    "Waiting for the next trace block. Last block received " + (int)progress.Elapsed.TotalSeconds + " seconds ago.");
            if (progress.Elapsed.TotalSeconds > NoProgressSeconds && (step == null || !step.Done))
            {
                status = "running"; complete = false;
                reason = "No debugger progress for " + NoProgressSeconds + " seconds. Check SAP GUI before continuing.";
                break;
            }
            if (debugger < 0)
            {
                foreach (int n in OpenNumbers(app, connection, ownNumber).Except(before))
                {
                    object opened = Find(app, WindowId(connection, n));
                    if (opened == null || Busy(opened)) continue;
                    try { ScriptTab(opened); } catch (Exception) { continue; }
                    debugger = n;
                }
                if (debugger >= 0)
                {
                    var start = PanelState(connection, debugger, "START", 0);
                    if (profile != null)
                    {
                        start = SetProfile(connection, debugger, profile);
                        run["profile"] = Str(start, "PROFILE");
                    }
                    recorder.Start(start);
                    notify("ABAP debugger attached. Waiting for the first trace block.");
                    progress.Restart();
                    revision = Int(start["REVISION"]);
                    step = Step(connection, debugger, "F8", revision);
                    idle = 0;
                    continue;
                }
            }
            if (step != null && step.Done)
            {
                var state = (Map)step.Result;
                revision = Int(state["REVISION"]);
                reason = Str(state, "REASON");
                recorder.Add(state);
                notify("Trace block " + (++blocks) + " received. Recorded steps: " + recorder.Steps.Count + ".");
                idle = 0;
                if (Str(state, "STATUS") == "ended")
                {
                    step = null;
                    if (sources) run["sources"] = ReadSources(connection, debugger, revision, recorder.Steps);
                    CloseDebugger(app, connection, debugger);
                    status = "finished";
                    reason = "";
                    break;
                }
                if (Str(state, "STATUS") != "stopped") throw new Exception("Smart Debugger stopped with an error: " + Str(state, "MESSAGE"));
                // Each completed block renews the wait budget, regardless of total run time.
                progress.Restart();
                step = Step(connection, debugger, "F8", revision);
                continue;
            }
            // While ABAP runs or waits in the debugger the window is busy. Two free looks in a row mean SAP waits for the user.
            session = Find(app, window);
            if (session == null) { status = "window_closed"; complete = false; break; }
            if (Busy(session)) { idle = 0; leaving = false; continue; }
            if (++idle < 3 || debugger < 0 && idle < 15) continue;
            if (leaving && !press.Done) continue;
            idle = 0;
            leaving = false;

            bool dialog = ReadText(Com(session, "ActiveWindow"), "Type") == "GuiModalWindow";
            string shown = ReadText(Com(session, "Info"), "Program");
            bool selecting = !dialog && AtSelection(session, program);
            if (waitingForSelection && debugger < 0 && step == null)
            {
                // The first F8 either opens the selection screen or starts the report directly.
                if (!press.Done) continue;
                object ignored = press.Result;
                waitingForSelection = false;
                if (selecting)
                {
                    run["selection"] = Fields(session).Where(f => f.Changeable).ToDictionary(f => f.Name, f => f.Value);
                    press = Act(window, s => Com(Com(s, "FindById", "wnd[0]"), "SendVKey", 8));
                    progress.Restart();
                    continue;
                }
            }
            // SE38 again: the program ended without returning to its selection screen.
            if (selecting || !dialog && shown == "SAPLWBABAP")
            {
                var message = Message(session);
                bool refused = selecting && output.Length == 0 && (Str(message, "type") == "E" || Str(message, "type") == "A");
                if (refused) { status = "selection_error"; reason = Str(message, "text"); }
                if (step == null) { if (!refused) status = "finished"; break; }
                // The recording is still open on the selection screen. Leaving the report ends it.
                // The debugger can go on into SE38 itself, which then waits on its first screen: leaving that ends it.
                press = Act(window, s => Com(s, "StartTransaction", "SE38"));
                var ending = System.Diagnostics.Stopwatch.StartNew();
                for (int free = 0; !step.Wait(100); )
                {
                    if (ending.Elapsed.TotalSeconds > RoundTripSeconds) throw new Exception("The debugger did not end with the report.");
                    session = Find(app, window);
                    free = press.Done && session != null && !Busy(session) ? free + 1 : 0;
                    if (free < 10) continue;
                    free = 0;
                    press = Act(window, s => Com(s, "StartTransaction", "SE38"));
                }
                var last = (Map)step.Result;
                recorder.AddLeaving(last);
                if (Str(last, "STATUS") == "ended")
                {
                    if (sources) run["sources"] = ReadSources(connection, debugger, Int(last["REVISION"]), recorder.Steps);
                    CloseDebugger(app, connection, debugger);
                }
                step = null;
                if (!refused) { status = "finished"; reason = ""; }
                break;
            }
            string text = dialog ? "" : OutputText(session);
            // The same list after Back means the program keeps it, so going back again would not end.
            if (!dialog && InputFields(session).Count == 0 && text != "" && text != shownText)
            {
                output.Append(text);
                shownText = text;
                progress.Restart();
                if (step == null) { status = "finished"; break; }
                press = Act(window, s => Com(Com(s, "FindById", "wnd[0]"), "SendVKey", 3));
                leaving = true;
                continue;
            }
            status = step == null && !dialog ? "finished" : "needs_input";
            output.Append(ReadText(Com(session, "ActiveWindow"), "Text")).AppendLine().Append(OutputText(session));
            if (status == "needs_input")
            {
                complete = false;
                reason = "The report waits for an answer on this screen. Answer it in SAP GUI; what follows is not recorded.";
            }
        }

        if (status == "finished" && output.Length == 0)
        {
            session = Find(app, window);
            // A short dump ends the run on a screen of its own.
            if (session != null && !Busy(session) && !AtSelection(session, program) && ReadText(Com(session, "Info"), "Program") != "SAPLWBABAP")
                output.Append(ReadText(Com(session, "ActiveWindow"), "Text")).AppendLine().Append(OutputText(session));
        }
        if (debugger < 0 && lines.Count == 0 && status == "finished")
            // SAP never stopped, and /h would stop whatever runs next in this window.
            RoundTrip(window, s => {
                Put(Com(s, "FindById", "wnd[0]/tbar[0]/okcd"), "Text", "/hx");
                Com(Com(s, "FindById", "wnd[0]"), "SendVKey", 0);
            }, "Switching off debugging");
        run["status"] = status;
        if (reason != "") run["reason"] = reason;
        run["output"] = output.ToString();
        run["duration_ms"] = watch.ElapsedMilliseconds;
        if (recorder.Steps.Count == 0)
        {
            run["recorded_steps"] = 0;
            run["note"] = lines.Count > 0 ? "Nothing was recorded: the program reached none of the breakpoints."
                : "Nothing was recorded: SAP did not open the debugger for this program.";
            return run;
        }
        run["complete"] = complete;
        run["values_truncated"] = recorder.Truncated;
        run["steps"] = recorder.Steps;
        run["file"] = SaveRun(run);
        run.Remove("steps");
        run.Remove("sources");
        run["recorded_steps"] = recorder.Steps.Count;
        return run;
    }

    /* Runs one step of the debugger and waits for it. A program that writes a classic list waits on it,
       and the debugger with it, until Back is pressed in the program's window: of the windows on the debugger's connection
       that ran ABAP when the step began, one list each is left that way and returned. A screen with input fields or a dialog
       waits for the user. As on macOS (gui.js releaseList).
       The whole step runs on a thread of its own, and this one must hold no object of the debugger window: .NET would
       send the calls of the step to the thread that holds it, and the windows could not be read meanwhile. */
    static object StepLeavingLists(Map args, string action)
    {
        int connection = Index(args, "connection", 0), debugger = Index(args, "session", 1);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        object app = App();
        // The id is built, not read: a suspended window answers Busy only.
        var running = OpenNumbers(app, connection, debugger).Select(n => WindowId(connection, n)).Where(id => Busy(Find(app, id))).ToList();
        var free = running.ToDictionary(id => id, id => 0);
        var released = new List<object>();
        args["lists"] = released;
        var step = new Background(() => Snapshot(args, action, false));
        for (int waited = 0; !step.Wait(200); waited++)
        {
            if (waited < 10) continue;
            foreach (string id in running.ToArray())
            {
                try
                {
                    object session = Find(app, id);
                    if (session == null) { running.Remove(id); continue; }
                    free[id] = Busy(session) ? 0 : free[id] + 1;
                    // Three free looks in a row: SAP waits for the user.
                    if (free[id] < 3) continue;
                    free[id] = 0;
                    if (ReadText(Com(session, "ActiveWindow"), "Type") != "GuiMainWindow" || InputFields(session).Count > 0) continue;
                    string text = OutputText(session);
                    if (text == "") continue;
                    running.Remove(id);
                    lock (released) released.Add(new { window = id, text });
                    // Not waited for: Back returns only when the program stops again.
                    Act(id, s => Com(Com(s, "FindById", "wnd[0]"), "SendVKey", 3));
                }
                catch (Exception) { free[id] = 0; } // The window changed while it was read: it is looked at again.
            }
        }
        return step.Result;
    }

    static Background Step(int connection, int number, string action, int revision)
    {
        return new Background(() => PanelState(connection, number, action, revision));
    }

    static Panel OpenPanel(int connection, int number)
    {
        var panel = new Panel();
        bool full = false;
        Visit(Com(Com(App(), "FindById", WindowId(connection, number)), "FindById", "wnd[0]/shellcont"), new List<Map>(), ref full, panel);
        if (panel.Bar == null || panel.Edits.Count != 2) throw new Exception("The Smart Debugger panel is not open.");
        return panel;
    }

    // For a system without ADT: the script reads the includes the run went through. The debuggee is over by then.
    static Map ReadSources(int connection, int number, int revision, List<Map> steps)
    {
        var includes = steps.Select(s => Str(s, "include")).Distinct().ToList();
        var read = new Background(() => {
            var panel = OpenPanel(connection, number);
            Put(panel.Edits[0], "Text", Json.Serialize(includes));
            Com(panel.Bar, "PressButton", "MCP_SOURCE");
            for (int i = 0; i < 50; i++)
            {
                panel = OpenPanel(connection, number);
                string raw = (string)Com(panel.Edits[1], "Text");
                var head = Json.DeserializeObject(raw.Trim()) as Map;
                if (head != null && Int(head["REVISION"]) == revision + 1)
                    return Panel.Assemble(raw, () => {
                        Com(OpenPanel(connection, number).Bar, "PressButton", "MCP_PAGE");
                        return (string)Com(OpenPanel(connection, number).Edits[1], "Text");
                    }, "smd-source/1");
                Thread.Sleep(100);
            }
            throw new Exception("Smart Debugger returned no sources. Install the current " + ScriptName + ".");
        });
        if (!read.Wait(RoundTripSeconds * 1000)) throw new Exception("Reading the sources took longer than " + RoundTripSeconds + " seconds.");
        var found = new Map();
        foreach (Map source in (object[])((Map)read.Result)["SOURCES"]) found[Str(source, "INCLUDE")] = source["LINES"];
        return found;
    }

    static void CloseDebugger(object app, int connection, int number)
    {
        string id = WindowId(connection, number);
        var close = new Background(() => {
            Com(OpenPanel(connection, number).Bar, "PressButton", "MCP_CLOSE");
            return null;
        });
        for (int i = 0; i < 100; i++)
        {
            if (Find(app, id) == null) return;
            Thread.Sleep(100);
        }
        throw new Exception("The debugger window " + id + " did not close. Close it in SAP GUI.");
    }

    /* ---------- the recording ---------- */

    /* Joins the F8 blocks of one run into numbered steps. Every block renumbers its calls and repeats the values it first
       meets, so a call is followed by its stack level and a value is kept only where it differs from the last one.
       The first stop of a block carries no call number: 0 until the next stop in the same call tells it. */
    class Recording
    {
        class Frame { public int Level, Block, Activation, Call; public string Where; public Map Values = new Map(); public Dictionary<string, List<string>> Tables = new Dictionary<string, List<string>>(); }
        readonly List<Frame> stack = new List<Frame>();
        public readonly List<Map> Steps = new List<Map>();
        public bool Truncated;
        Map position;
        int calls, block;

        public void Start(Map state)
        {
            position = Top(state);
            if (position == null) throw new Exception("The debugger shows no ABAP stack.");
        }

        static Map Top(Map state)
        {
            var frames = state["STACK"] as object[];
            return frames == null || frames.Length == 0 ? null : (Map)frames[0];
        }

        static Dictionary<int, List<Map>> ByStep(Map state, string key)
        {
            var result = new Dictionary<int, List<Map>>();
            object[] items = state.ContainsKey(key) ? state[key] as object[] : null;
            foreach (Map item in items ?? new object[0])
            {
                int step = Int(item["STEP"]);
                if (!result.ContainsKey(step)) result[step] = new List<Map>();
                result[step].Add(item);
            }
            return result;
        }

        public void Add(Map state)
        {
            if (!state.ContainsKey("INITIAL_VALUES")) throw new Exception(ScriptName + " in this system is older than this server. Install the current version.");
            block++;
            if (Flag(state, "HISTORY_TRUNCATED")) Truncated = true;
            var initial = ByStep(state, "INITIAL_VALUES");
            var changes = ByStep(state, "CHANGES");
            var tables = ByStep(state, "TABLES");
            var trace = (object[])state["MCP_TRACE"];
            for (int i = 0; i <= trace.Length; i++)
            {
                Map stop = i == 0 ? position : (Map)trace[i - 1];
                // The first stop of a later block is the last one of the block before.
                bool repeated = i == 0 && Steps.Count > 0;
                var frame = Enter(stop, i == 0 ? 0 : Int(stop["ACTIVATION"]));
                Map step = repeated ? Steps[Steps.Count - 1] : new Map {
                    { "step", Steps.Count + 1 }, { "call", frame.Call }, { "level", Int(stop["STACKLEVEL"]) }, { "program", Str(stop, "PROGRAM") },
                    { "include", Str(stop, "INCLUDE") }, { "line", Int(stop["LINE"]) }, { "event", Str(stop, "EVENTNAME") }, { "event_type", Str(stop, "EVENTTYPE") },
                    { "changes", new List<Map>() } };
                if (!repeated) Steps.Add(step);
                var list = (List<Map>)step["changes"];
                List<Map> items;
                if (initial.TryGetValue(i, out items)) foreach (Map item in items) Scalar(frame, list, Str(item, "NAME"), Str(item, "VALUE"), null);
                if (changes.TryGetValue(i, out items)) foreach (Map item in items) Scalar(frame, list, Str(item, "NAME"), Str(item, "NEW_VALUE"), item["LOCATION"] as Map);
                if (tables.TryGetValue(i, out items)) foreach (Map item in items) Table(frame, list, item);
            }
            if (trace.Length > 0) position = (Map)trace[trace.Length - 1];
        }

        // The block during which this server left the report for SE38 goes on into the editor. Those stops are not the report's.
        // The editor is known by its program; stops of anything else stay, since the block can hold code of the report too.
        public void AddLeaving(Map state)
        {
            int kept = Steps.Count, cut = -1;
            bool truncated = Truncated;
            Add(state);
            for (int i = Steps.Count - 1; i >= kept; i--)
            {
                if (Int(Steps[i]["level"]) != 1) continue;
                if (Str(Steps[i], "program") != "RSABAPPROGRAM") break;
                cut = i;
            }
            if (cut < 0) return;
            while (cut > kept && Str(Steps[cut - 1], "program").StartsWith("CL_DYNPRO=", StringComparison.Ordinal)) cut--;
            Steps.RemoveRange(cut, Steps.Count - cut);
            // Values the block could not hold are the editor's only when nothing else is left of it.
            if (cut == kept) Truncated = truncated;
        }

        Frame Enter(Map stop, int activation)
        {
            int level = Int(stop["STACKLEVEL"]);
            string where = Str(stop, "PROGRAM") + "|" + Str(stop, "EVENTTYPE") + "|" + Str(stop, "EVENTNAME");
            while (stack.Count > 0 && stack[stack.Count - 1].Level > level) stack.RemoveAt(stack.Count - 1);
            Frame top = stack.Count > 0 ? stack[stack.Count - 1] : null;
            if (top != null && top.Level == level && top.Where == where
                && (top.Block < block || top.Activation == 0 || top.Activation == activation))
            {
                top.Block = block;
                top.Activation = activation;
                return top;
            }
            if (top != null && top.Level == level) stack.RemoveAt(stack.Count - 1);
            var frame = new Frame { Level = level, Block = block, Activation = activation, Call = ++calls, Where = where };
            stack.Add(frame);
            return frame;
        }

        static void Scalar(Frame frame, List<Map> list, string name, string value, Map by)
        {
            bool known = frame.Values.ContainsKey(name);
            string old = known ? (string)frame.Values[name] : "";
            frame.Values[name] = value;
            if (known ? old == value : value == "") return;
            var change = new Map { { "name", name }, { "value", value } };
            if (known) change["old"] = old;
            if (by != null) { change["by_include"] = Str(by, "INCLUDE"); change["by_line"] = Int(by["LINE"]); }
            list.Add(change);
        }

        static void Table(Frame frame, List<Map> list, Map item)
        {
            string name = Str(item, "NAME");
            var added = ((item["ROWS_JSON"] as object[]) ?? new object[0]).Select(Convert.ToString).ToList();
            List<string> rows;
            bool known = frame.Tables.TryGetValue(name, out rows);
            int from = 1, deleted = known ? rows.Count : 0;
            if (Flag(item, "IS_DELTA"))
            {
                if (!known) throw new Exception("The recording changes rows of " + name + " that it never showed.");
                from = Int(item["DELTA_FROM"]);
                deleted = Int(item["DELTA_DEL"]);
            }
            var updated = Flag(item, "IS_DELTA") ? rows.Take(from - 1).Concat(added).Concat(rows.Skip(from - 1 + deleted)).ToList() : added;
            frame.Tables[name] = updated;
            if (known ? rows.SequenceEqual(updated) : updated.Count == 0) return;
            list.Add(new Map { { "name", name }, { "from", from }, { "deleted", deleted }, { "rows", added.Select(Row).ToList() }, { "count", updated.Count } });
        }

        // A row arrives as {"FIELD": value} with names relative to it, an elementary line as its value alone. A field that is a
        // table holds the array of its rows; what could not be read is {"#ISSUE": why}. Rows as cells with names and types come
        // from an older Smart Debugger script and are refused.
        static object Row(string json)
        {
            object row = Json.DeserializeObject(json);
            if (row is object[]) throw new Exception("The table rows come in the format of an older " + ScriptName + ". Install the current version.");
            return Cell(row);
        }

        static object Cell(object value)
        {
            var items = value as object[];
            if (items != null) return items.Select(Cell).ToList();
            var fields = value as Map;
            if (fields == null) return value;
            if (fields.ContainsKey("#ISSUE")) return "<" + Str(fields, "#ISSUE") + ">";
            return fields.ToDictionary(f => f.Key, f => Cell(f.Value));
        }
    }

    static string RunFolder()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SAP-GUI-MCP", "runs");
    }

    static string SaveRun(Map run)
    {
        Directory.CreateDirectory(RunFolder());
        string path = Path.Combine(RunFolder(), run["run_id"] + ".json");
        File.WriteAllText(path + ".partial", Json.Serialize(run), new UTF8Encoding(false));
        File.Move(path + ".partial", path);
        return path;
    }

    static string Short(object value)
    {
        string text = value as string ?? Json.Serialize(value);
        return text.Length <= 300 ? text : text.Substring(0, 300) + "...(" + text.Length + " characters)";
    }

    static Map LoadRun(Map args)
    {
        string id = Str(args, "run_id").ToLowerInvariant();
        if (!Regex.IsMatch(id, "^[0-9a-f-]{8,36}$")) throw new Exception("run_id is the one sap_run_report returned, or its first 8 characters.");
        var files = Directory.Exists(RunFolder()) ? Directory.GetFiles(RunFolder(), id + "*.json") : new string[0];
        if (files.Length != 1) throw new Exception(files.Length == 0 ? "No run " + id + "." : "Several runs start with " + id + ".");
        return (Map)Json.DeserializeObject(File.ReadAllText(files[0], Encoding.UTF8));
    }

    static object Source(Map args)
    {
        var run = LoadRun(args);
        object value;
        Map sources = run.TryGetValue("sources", out value) ? value as Map : null;
        if (sources == null) throw new Exception("This run was recorded without sources. Read them through ADT, or run again with sources.");
        string include = Str(args, "include").Trim().ToUpperInvariant();
        if (!sources.TryGetValue(include, out value)) throw new Exception("The run did not go through " + include + ". Includes: " + String.Join(", ", sources.Keys) + ".");
        var lines = (object[])value;
        if (lines.Length == 0) throw new Exception("SAP did not let the debugger read " + include + ".");
        int from = Index(args, "from_line", 1), to = Math.Min(lines.Length, Index(args, "to_line", lines.Length));
        var text = new StringBuilder();
        for (int i = Math.Max(1, from); i <= to; i++) text.Append(i).Append(": ").AppendLine((string)lines[i - 1]);
        return text.ToString();
    }

    static object History(Map args)
    {
        var run = LoadRun(args);
        var steps = (object[])run["steps"];
        int from = Index(args, "from_step", 1), limit = Index(args, "limit", 200), line = Index(args, "line", 0);
        if (from < 1 || limit < 1 || limit > 1000) throw new Exception("from_step starts at 1 and limit is 1 to 1000.");
        string variable = Str(args, "variable").Trim().ToUpperInvariant(), where = Str(args, "object").Trim().ToUpperInvariant();
        var text = new StringBuilder();
        text.AppendLine(String.Format("run {0} {1} {2}/{3} {4}, {5} steps{6}", run["run_id"], run["program"], run["system"], run["client"],
            Json.Serialize(run["selection"]), steps.Length, (bool)run["complete"] ? "" : ", INCOMPLETE: " + Str(run, "reason")));
        text.AppendLine("#step c<call> l<stack level> program event include:line, then the values that differ at that stop. A stop stands before its line runs; 'by' is the line that made the change.");
        int shown = 0, next = 0;
        for (int i = from - 1; i < steps.Length; i++)
        {
            var step = (Map)steps[i];
            var changes = ((object[])step["changes"]).Cast<Map>().Where(c => variable == "" || Str(c, "name") == variable || Str(c, "name").StartsWith(variable + "-", StringComparison.Ordinal)).ToList();
            if (variable != "" && changes.Count == 0) continue;
            if (line > 0 && Int(step["line"]) != line) continue;
            if (where != "" && !Str(step, "program").StartsWith(where, StringComparison.Ordinal) && !Str(step, "include").StartsWith(where, StringComparison.Ordinal) && Str(step, "event") != where) continue;
            if (shown++ == limit) { next = i + 1; break; }
            text.AppendLine(String.Format("#{0} c{1} l{2} {3} {4} {5}:{6}", step["step"], step["call"], step["level"], Str(step, "program").TrimEnd('=', 'C', 'P').TrimEnd('='), step["event"], step["include"], step["line"]));
            foreach (Map change in changes)
            {
                if (change.ContainsKey("rows"))
                {
                    var rows = (object[])change["rows"];
                    text.AppendLine(String.Format("  {0}: {1} rows; from row {2} deleted {3}, inserted {4}", change["name"], change["count"], change["from"], change["deleted"], rows.Length));
                    foreach (object row in rows.Take(20)) text.AppendLine("    " + Short(row));
                    if (rows.Length > 20) text.AppendLine("    (" + (rows.Length - 20) + " more inserted rows are not shown)");
                    continue;
                }
                text.AppendLine("  " + change["name"] + ": " + (change.ContainsKey("old") ? "'" + Short(change["old"]) + "' -> " : "") + "'" + Short(change["value"]) + "'"
                    + (change.ContainsKey("by_line") ? "  by " + change["by_include"] + ":" + change["by_line"] : ""));
            }
        }
        if (next > 0) text.AppendLine("next from_step: " + next);
        return text.ToString();
    }

    /* ---------- the tools ---------- */

    static object Schema(Map properties, params string[] required) { return new { type = "object", additionalProperties = false, required, properties }; }
    static object Prop(string type, string description) { return new { type, description }; }
    static readonly object ConnectionProp = new { type = "integer", minimum = 0, description = "SAP GUI connection from sap_sessions." };
    static readonly object SessionProp = new { type = "integer", minimum = 0, description = "Window number from sap_sessions." };

    static readonly object[] ScreenTools = {
        new { name = "sap_run_report", description = "Run an ABAP report in SAP GUI and record its whole execution with Smart Debugger, like a transpiler run but in SAP. Opens the report from SE38 in a window of its own. Call with screen_only first to see the selection fields, then once per scenario with selection. Every call starts from the report's default selection. Returns run_id, the output list and the number of recorded steps; read them with smd_history. The report really runs, with all its side effects.",
            inputSchema = Schema(new Map {
                { "program", Prop("string", "Exact name of the report.") }, { "connection", ConnectionProp },
                { "screen_only", Prop("boolean", "Return the selection screen fields without running the report.") },
                { "selection", new { type = "object", additionalProperties = true, description = "Field name to value, as screen_only names them. Choose a radio button or tick a box with \"X\". A range is NAME-LOW and NAME-HIGH. Fields left out keep their defaults." } },
                { "breakpoints", new { type = "array", items = new { type = "integer", minimum = 1 }, description = "Lines of the report's own source where recording may start. They are set in SE38 and removed after the run. Without them recording starts at the first statement." } },
                { "sources", Prop("boolean", "true also records the source of every include the run went through. Use it only when the system cannot be read through ADT. Read it with smd_source.") },
                { "profile", new { type = "object", additionalProperties = true, description = "What the run records, as in smd_profile: record, skip, skip_events, depth, skip_rfc, table_rows, variables and form_globals. form_globals true also reads the global variables inside FORM routines, so a change is attributed to the line of the FORM that made it; the recording gets larger. Without a profile everything is recorded, globals only in event blocks." } }
            }, "program") },
        new { name = "smd_history", description = "Read the recorded steps of a sap_run_report run: the path through the code and every changed value with the line that changed it. Filter by variable to follow one value, or by object and line to see each time a line was reached.",
            inputSchema = Schema(new Map {
                { "run_id", Prop("string", "run_id of sap_run_report or its first 8 characters.") },
                { "from_step", new { type = "integer", minimum = 1 } }, { "limit", new { type = "integer", minimum = 1, maximum = 1000, description = "Steps to return, 200 by default." } },
                { "variable", Prop("string", "Only steps where this variable or its fields changed, such as LS_RESULT-AMOUNT.") },
                { "object", Prop("string", "Only steps in this program, class, include or routine.") }, { "line", new { type = "integer", minimum = 1 } }
            }, "run_id") },
        new { name = "smd_source", description = "Read the source of an include recorded by sap_run_report with sources. For a system that can be read through ADT, read the source there.",
            inputSchema = Schema(new Map { { "run_id", Prop("string", "run_id of sap_run_report or its first 8 characters.") },
                { "include", Prop("string", "Include name as smd_history shows it.") },
                { "from_line", new { type = "integer", minimum = 1 } }, { "to_line", new { type = "integer", minimum = 1 } } }, "run_id", "include") },
        new { name = "sap_sessions", description = "List the open SAP GUI windows with system, client, user and transaction.", inputSchema = Schema(new Map()) },
        new { name = "sap_screen", description = "Read the current screen of a SAP GUI window: fields, buttons, tabs, trees, message, list or grid text. list_items are the texts and icons of a classic list on screen, for sap_press.",
            inputSchema = Schema(new Map { { "connection", ConnectionProp }, { "session", SessionProp },
                { "menus", Prop("boolean", "true also lists the menu entries.") } }, "connection", "session") },
        new { name = "sap_grid", description = "Read rows of an ALV grid on the current screen, all columns or the named ones.",
            inputSchema = Schema(new Map { { "connection", ConnectionProp }, { "session", SessionProp }, { "grid", Prop("string", "Grid id from sap_screen.") },
                { "columns", new { type = "array", items = new { type = "string" }, description = "Technical column names from sap_screen." } },
                { "from_row", new { type = "integer", minimum = 1 } }, { "limit", new { type = "integer", minimum = 1, maximum = 500, description = "Rows to return, 100 by default." } } }, "connection", "session", "grid") },
        new { name = "sap_open_row", description = "Double-click a row of an ALV grid and return the next screen.",
            inputSchema = Schema(new Map { { "connection", ConnectionProp }, { "session", SessionProp }, { "grid", Prop("string", "Grid id from sap_screen.") },
                { "row", new { type = "integer", minimum = 1 } }, { "column", Prop("string", "Column to double-click; the first one by default.") } }, "connection", "session", "grid", "row") },
        new { name = "sap_tree", description = "Read the nodes of a tree on the current screen in the order shown. Without node: the nodes loaded so far. With node: the nodes below it; a collapsed folder is expanded first.",
            inputSchema = Schema(new Map { { "connection", ConnectionProp }, { "session", SessionProp }, { "tree", Prop("string", "Tree id from sap_screen.") },
                { "node", Prop("string", "Key of a node from sap_tree.") },
                { "from_row", new { type = "integer", minimum = 1 } }, { "limit", new { type = "integer", minimum = 1, maximum = 500, description = "Nodes to return, 100 by default." } } }, "connection", "session", "tree") },
        new { name = "sap_open_node", description = "Double-click a node of a tree and return the next screen.",
            inputSchema = Schema(new Map { { "connection", ConnectionProp }, { "session", SessionProp }, { "tree", Prop("string", "Tree id from sap_screen.") },
                { "node", Prop("string", "Key of a node from sap_tree.") } }, "connection", "session", "tree", "node") },
        new { name = "sap_fill", description = "Fill fields of the current screen by name and return the screen. Saves nothing.",
            inputSchema = Schema(new Map { { "connection", ConnectionProp }, { "session", SessionProp },
                { "values", new { type = "object", additionalProperties = true, description = "Field name to value, or field id to value where sap_screen shows an id. Choose a radio button or tick a box with \"X\"; a list takes the key of an option." } } }, "connection", "session", "values") },
        new { name = "sap_press", description = "Press a key or a button of the current screen, open a tab, choose a menu entry or double-click an item of a classic list, and return the next screen.",
            inputSchema = Schema(new Map { { "connection", ConnectionProp }, { "session", SessionProp },
                { "key", new { type = "integer", @enum = new[] { 0, 3, 8, 12 }, description = "0 Enter, 3 Back, 8 Execute, 12 Cancel." } },
                { "button", Prop("string", "Id of a button, tab, menu entry or list item from sap_screen. The id of an Inputfield submits what sap_fill entered there.") } }, "connection", "session") },
        new { name = "sap_transaction", description = "Start a transaction in a SAP GUI window, leaving what is open there. Unsaved input in that window is lost.",
            inputSchema = Schema(new Map { { "connection", ConnectionProp }, { "session", SessionProp }, { "code", Prop("string", "Transaction code.") } }, "connection", "session", "code") }
    };

    static readonly Dictionary<string, string[]> ScreenArguments = new Dictionary<string, string[]> {
        { "sap_run_report", new[] { "program", "connection", "screen_only", "selection", "breakpoints", "sources", "profile" } },
        { "smd_history", new[] { "run_id", "from_step", "limit", "variable", "object", "line" } },
        { "smd_source", new[] { "run_id", "include", "from_line", "to_line" } },
        { "sap_sessions", new string[0] }, { "sap_screen", new[] { "connection", "session", "menus" } },
        { "sap_grid", new[] { "connection", "session", "grid", "columns", "from_row", "limit" } }, { "sap_open_row", new[] { "connection", "session", "grid", "row", "column" } },
        { "sap_tree", new[] { "connection", "session", "tree", "node", "from_row", "limit" } }, { "sap_open_node", new[] { "connection", "session", "tree", "node" } },
        { "sap_fill", new[] { "connection", "session", "values" } }, { "sap_press", new[] { "connection", "session", "key", "button" } },
        { "sap_transaction", new[] { "connection", "session", "code" } }
    };

    static object ScreenCall(string name, Map args, Map meta)
    {
        foreach (string key in args.Keys) if (!ScreenArguments[name].Contains(key)) throw new ArgumentException("Unknown argument");
        try
        {
            object answer = name == "sap_run_report" ? RunReport(args, meta) : name == "smd_history" ? History(args) : name == "smd_source" ? Source(args)
                : name == "sap_sessions" ? Sessions() : ScreenTool(name, args);
            return Content(answer as string ?? Json.Serialize(answer), false);
        }
        catch (Exception e) { return Content(e.GetBaseException().Message, true); }
    }
}
