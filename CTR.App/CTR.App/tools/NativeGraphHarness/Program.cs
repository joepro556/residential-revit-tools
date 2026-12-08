// Offline harness for the Native Graph (Nodify) panel. No Revit needed.
//
//   NativeGraphHarness.exe render    <registry.json> <out.png> [dark] [census] [edit=CODE] [focus=CODE]
//       Hosts GraphPanel in an off-screen WPF window, feeds it the JSON through
//       the panel's private Populate(...) (reflection) and renders a PNG.
//
//   NativeGraphHarness.exe typed <registry.json> [OPT:Value,...] [expected placed OPT:Value,...]
//       Reads the registry back through Core (LogicGraphStorage.Json →
//       LogicGraphData, OptionRoleRules): roles, flattened drawing conditions,
//       display names, and the drawings a selection (+ Fixed values) places.
//
//   NativeGraphHarness.exe renderhelp <out.png> [dark] [scroll=<px>]
//       The floating help window (HelpWindow), rendered tall enough for every section.
//
//   NativeGraphHarness.exe roundtrip <registry.json> <out.json>
//       GraphRegistryReader.Build → GraphRegistryWriter.Export, written as
//       indented JSON. Compare against the web editor's own export (verify/
//       extract_webexport.py → webexport.js run in Node) to prove the native
//       save produces the same Options / SubOptions / Groups / GraphLayout.
//
//   NativeGraphHarness.exe edit <registry.json> <script.txt> <out.json>
//       Drives GraphEditSession with a line script, then exports:
//         connect <CODE>:<value#|node>[:port] <CODE>:<value#|node>[:port]
//         kind <conn-id> <default|and|or|dependent>
//         delete <conn-id>
//         disconnect <CODE>:<value#|node>[:port] <in|out>
//         disconnect-node <CODE> [<CODE>...]
//         undo | redo
//         expect-connections <n>        (assert, exit 3 on mismatch)
//       Format v3 (option roles, display names, drawing conditions):
//         role <CODE> <choice|drawing|fixed>            (flyout Role row + Save)
//         edit <CODE> role=… dn=<value#>:<name> rename=<value#>:<name>
//         raw-connect <CODE>:<value#|node> <CODE>:<value#|node> [type]
//                                       (appends the JSON as-is: stale indexes)
//         import-csv <file.csv> [<expectSet> <expectUnmatched>]
//         expect-export <Section/CODE/…/Key> <json>     (session.Export(); absent = null)
//         expect-export-text <Section/CODE/…/Key> <raw string value>
//         print-export <Section/CODE/…>
//         expect-v3 <registry.json>     (Role per option, Conditions + DisplayName
//                                        per value equal that file's)
//       Paths in a script are relative to the script's folder; "_" = space in
//       export paths and key=value values.
//       Prints every status message the session raises.
//
// CTR.App exposes its internals to this assembly (InternalsVisibleTo).
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CTR.App.LogicGraph.Native;
using CTR.Core.Storage;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        string bin = Path.GetDirectoryName(typeof(GraphPanel).Assembly.Location)!;
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
        {
            string name = new AssemblyName(e.Name).Name + ".dll";
            string p = Path.Combine(bin, name);
            if (File.Exists(p)) return Assembly.LoadFrom(p);
            string revit = Path.Combine(@"C:\Program Files\Autodesk\Revit 2025", name);
            return File.Exists(revit) ? Assembly.LoadFrom(revit) : null;
        };

        if (args.Length >= 2 && args[0] == "decode-csv")
        {
            // decode-csv <file>: the text the CSV import reads (DisplayNameCsv.Decode), char codes for non-ASCII
            string text = DisplayNameCsv.Decode(File.ReadAllBytes(args[1]), out string? note);
            Console.WriteLine($"note: {note ?? "(utf-8 / bom)"}");
            foreach (char ch in text) if (ch > 127) Console.WriteLine($"U+{(int)ch:X4} '{ch}'");
            foreach (var (cond, choice) in DisplayNameCsv.Read(text, out _)) Console.WriteLine($"{cond} = {choice}");
            return 0;
        }
        if (args.Length >= 3 && args[0] == "roundtrip")
            return RoundTrip(args[1], args[2]);
        if (args.Length >= 4 && args[0] == "edit")
            return Edit(args[1], args[2], args[3]);

        if (args.Length >= 3 && args[0] == "rendertree") return RenderTree(args[1], args[2], args.Skip(3).Contains("dark"), args.Skip(3).Contains("census"));
        if (args.Length >= 2 && args[0] == "typed")
            return Typed(args[1], args.Length > 2 ? args[2] : null, args.Length > 3 ? args[3] : null);
        if (args.Length >= 2 && args[0] == "renderhelp")
            return RenderHelp(args[1], args.Skip(2).Contains("dark"),
                              double.TryParse(args.Skip(2).FirstOrDefault(a => a.StartsWith("scroll="))?[7..], out double sc) ? sc : 0);
        if (args.Length >= 1 && args[0] == "render") args = args[1..];
        if (args.Length < 2)
        {
            Console.WriteLine("usage: render <registry.json> <out.png> [dark] | roundtrip <registry.json> <out.json> | edit <registry.json> <script.txt> <out.json>");
            return 64;
        }
        bool dark = args.Skip(2).Contains("dark");
        bool census = args.Skip(2).Contains("census");
        string? editCode = args.Skip(2).FirstOrDefault(a => a.StartsWith("edit="))?[5..];
        string? focusCode = args.Skip(2).FirstOrDefault(a => a.StartsWith("focus="))?[6..];
        return Render(args[0], args[1], dark, editCode, census, focusCode);
    }

    // ------------------------------------------------------------------------
    // roundtrip
    // ------------------------------------------------------------------------

    static int RoundTrip(string jsonPath, string outPath)
    {
        try
        {
            var registry = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
            var vm = GraphRegistryReader.Build(registry);
            foreach (var w in vm.Warnings) Console.WriteLine("Warning: " + w);
            File.WriteAllText(outPath, GraphRegistryWriter.Export(vm).ToIndentedJson());
            Console.WriteLine("Wrote " + outPath);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL: " + (ex.InnerException ?? ex));
            return 1;
        }
    }

    // ------------------------------------------------------------------------
    // edit
    // ------------------------------------------------------------------------

    static int Edit(string jsonPath, string scriptPath, string outPath)
    {
        try
        {
            var registry = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
            var session = new GraphEditSession(registry);
            string scriptDir = Path.GetDirectoryName(Path.GetFullPath(scriptPath))!;
            string Resolve(string path) => Path.IsPathRooted(path) ? path : Path.Combine(scriptDir, path);
            session.Status += (m, err) => Console.WriteLine((err ? "  x " : "  + ") + m);
            session.VmReplaced += _ => Console.WriteLine($"  (rebuilt: {session.Vm.Summary}; dirty={session.IsDirty} undo={session.CanUndo} redo={session.CanRedo})");

            foreach (string raw in File.ReadAllLines(scriptPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                Console.WriteLine("> " + line);
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                switch (parts[0])
                {
                    case "connect":
                        session.Connect(Port(session.Vm, parts[1], input: false), Port(session.Vm, parts[2], input: true));
                        break;
                    case "kind":
                        session.SetConnectionKind(Conn(session.Vm, parts[1]), parts[2]);
                        break;
                    case "delete":
                        session.RemoveConnection(Conn(session.Vm, parts[1]));
                        break;
                    case "disconnect":
                        session.RemoveConnectionsAtPort(Port(session.Vm, parts[1], input: parts[2] == "in"));
                        break;
                    case "disconnect-node": // disconnect-node <CODE> [<CODE>...]   (node menu Disconnect All)
                        session.DisconnectNodes(parts.Skip(1).Select(c => Node(session.Vm, c)).ToList());
                        break;
                    case "copy":           // copy <CODE,CODE,...>
                        session.CopyNodes(parts[1].Split(',').Select(c => Node(session.Vm, c)).ToList()); break;
                    case "paste":
                        session.Paste(); break;
                    case "undo": session.Undo(); break;
                    case "redo": session.Redo(); break;
                    // ---- pass 3b: nodes / groups / catalogues ----
                    case "add":            // add option|suboption <x> <y>
                        session.AddNode(parts[1] == "suboption", new System.Windows.Point(double.Parse(parts[2]), double.Parse(parts[3])));
                        break;
                    case "dup":            // dup <CODE> [<CODE>...]   (context-menu duplicate)
                        session.DuplicateNodes(parts.Skip(1).Select(c => Node(session.Vm, c)).ToList());
                        break;
                    case "dupbelow":       // dupbelow <CODE>          (flyout Duplicate)
                        session.DuplicateBelow(Node(session.Vm, parts[1]));
                        break;
                    case "delete-node":    // delete-node <CODE> [<CODE>...]
                        session.DeleteNodes(parts.Skip(1).Select(c => Node(session.Vm, c)).ToList());
                        break;
                    case "required":       // required <CODE>
                        session.ToggleRequired(new[] { Node(session.Vm, parts[1]) });
                        break;
                    case "loc":            // loc <CODE> +1|-1
                        session.BumpLocation(Node(session.Vm, parts[1]), int.Parse(parts[2]));
                        break;
                    case "port":           // port <CODE> <value#> in|out +|-
                    {
                        var node = Node(session.Vm, parts[1]);
                        int vi = int.Parse(parts[2]);
                        bool input = parts[3] == "in";
                        if (parts[4] == "+") session.AddPort(node, vi, input); else session.RemovePort(node, vi, input);
                        break;
                    }
                    case "edit":           // edit <CODE> key=value ...  (code, desc, cat, req, isbase, base, nocontainer, loc, values=A:ports,B,...)
                    {
                        var node = Node(session.Vm, parts[1]);
                        var form = new NodeEditVm(node, session.Categories, session.LocationName);
                        ApplyKeyValues(form, parts.Skip(2));
                        session.ApplyNodeEdit(node, form);
                        break;
                    }
                    case "group":          // group <CODE,CODE,...>
                        session.GroupNodes(parts[1].Split(',').Select(c => Node(session.Vm, c)).ToList());
                        break;
                    case "addgroup":       // addgroup <x> <y>
                        session.AddGroup(new System.Windows.Point(double.Parse(parts[1]), double.Parse(parts[2])));
                        break;
                    case "delete-group":   // delete-group <CODE>
                        session.DeleteGroups(new[] { session.Vm.Groups.First(g => g.Code == parts[1]) });
                        break;
                    case "groupedit":      // groupedit <CODE> key=value ... (code, desc, cat, value)
                    {
                        var group = session.Vm.Groups.First(g => g.Code == parts[1]);
                        var form = new NodeEditVm(group, session.Categories, session.LocationName);
                        ApplyKeyValues(form, parts.Skip(2));
                        session.ApplyGroupEdit(group, form);
                        break;
                    }
                    case "categories":     // categories CODE:Name,CODE:Name,...
                        Console.WriteLine("  -> " + (session.SetCategories(parts[1].Split(',').Select(t => new CTR.Core.Schema.CategoryDef { Code = t.Split(':')[0], DisplayName = t.Split(':')[1] })) ?? "ok"));
                        break;
                    case "locations":      // locations F=Name,R=Name,G=Name,I=Name
                        Console.WriteLine("  -> " + (session.SetLocations(parts[1].Split(',').Select(t => new CTR.Core.Schema.LocationDef { Code = t.Split('=')[0], DisplayName = t.Split('=')[1] })) ?? "ok"));
                        break;
                    case "expect-nodes":
                        if (session.Vm.Nodes.Count != int.Parse(parts[1])) { Console.WriteLine($"ASSERT FAILED: {session.Vm.Nodes.Count} nodes, expected {parts[1]}"); return 3; }
                        Console.WriteLine($"  ok: {session.Vm.Nodes.Count} nodes");
                        break;
                    case "expect-groups":
                        if (session.Vm.Groups.Count != int.Parse(parts[1])) { Console.WriteLine($"ASSERT FAILED: {session.Vm.Groups.Count} groups, expected {parts[1]}"); return 3; }
                        Console.WriteLine($"  ok: {session.Vm.Groups.Count} groups");
                        break;
                    case "expect":         // expect <CODE> <json-key> <value>   (node Source field as JSON text)
                    {
                        var node = Node(session.Vm, parts[1]);
                        string actual = node.Source[parts[2]]?.ToJsonString() ?? "null";
                        string expected = string.Join(' ', parts.Skip(3));
                        if (actual != expected) { Console.WriteLine($"ASSERT FAILED: {parts[1]}.{parts[2]} = {actual}, expected {expected}"); return 3; }
                        Console.WriteLine($"  ok: {parts[1]}.{parts[2]} = {actual}");
                        break;
                    }
                    case "print":          // print <CODE>
                        Console.WriteLine("  " + Node(session.Vm, parts[1]).Source.ToJsonString());
                        break;
                    // ---- Logic Tree ops (pass 4) ----
                    case "tree-root":       // tree-root <CODE>
                        session.TreeAddRoot(Node(session.Vm, parts[1])); break;
                    case "tree-child":      // tree-child <CHILD> <PARENT> <value#> [move]
                        session.TreeAddChild(Node(session.Vm, parts[1]), Node(session.Vm, parts[2]), int.Parse(parts[3]), parts.Length > 4 && parts[4] == "move"); break;
                    case "tree-unparent":   // tree-unparent <CHILD> <PARENT> <value#>
                        session.TreeRemoveFromParent(Node(session.Vm, parts[1]), Node(session.Vm, parts[2]).Id, int.Parse(parts[3])); break;
                    case "tree-required":   // tree-required <CHILD> <PARENT> <value#> [<VALUE>]   (no value + several values → "needs picker")
                        {
                            bool done = session.TreeSetRequired(Node(session.Vm, parts[1]), Node(session.Vm, parts[2]).Id, int.Parse(parts[3]),
                                                                parts.Length > 4 ? parts[4].Replace('_', ' ') : null, on: true);
                            Console.WriteLine(done ? "  applied" : "  needs picker (several values, none given)");
                            break;
                        }
                    case "tree-optional":   // tree-optional <CHILD> <PARENT> <value#>
                        session.TreeSetRequired(Node(session.Vm, parts[1]), Node(session.Vm, parts[2]).Id, int.Parse(parts[3]), null, on: false); break;
                    case "tree-na":         // tree-na <CHILD> <VALUE> <PARENT> <value#>
                        session.TreeToggleValueDisabled(Node(session.Vm, parts[1]), parts[2].Replace('_', ' '), Node(session.Vm, parts[3]).Id, int.Parse(parts[4])); break;
                    case "tree-remove":     // tree-remove <CODE>
                        session.TreeRemove(Node(session.Vm, parts[1])); break;
                    case "expect-roots":    // expect-roots <n>   (explicit TreeRoots entries)
                        {
                            int rootCount = session.TreeRoots().Count;
                            if (rootCount != int.Parse(parts[1])) { Console.WriteLine($"ASSERT FAILED: {rootCount} explicit roots, expected {parts[1]}"); return 3; }
                            Console.WriteLine($"  ok: {rootCount} explicit roots");
                            break;
                        }
                    case "expect-tree":     // expect-tree <text>   (a line of print-tree output must contain <text>, _ = space)
                        {
                            string want = string.Join(' ', parts.Skip(1)).Replace('_', ' ');
                            string dump = DumpTree(session);
                            if (!dump.Contains(want)) { Console.WriteLine($"ASSERT FAILED: tree does not contain '{want}':\n{dump}"); return 3; }
                            Console.WriteLine($"  ok: tree contains '{want}'");
                            break;
                        }
                    case "print-tree":
                        Console.Write(DumpTree(session)); break;
                    // ---- format v3: roles / display names / conditions ----
                    case "role":           // role <CODE> <choice|drawing|fixed>
                    {
                        var node = Node(session.Vm, parts[1]);
                        var form = new NodeEditVm(node, session.Categories, session.LocationName) { Role = parts[2] };
                        session.ApplyNodeEdit(node, form);
                        break;
                    }
                    case "raw-connect":    // raw-connect <CODE>:<value#|node> <CODE>:<value#|node> [type]
                    {
                        JsonObject End(string spec)
                        {
                            var t = spec.Split(':');
                            var node = Node(session.Vm, t[0]);
                            return new JsonObject
                            {
                                ["nodeId"] = node.Id,
                                ["valueIndex"] = t[1] == "node" ? "node" : int.Parse(t[1]),
                                ["portIndex"] = t.Length > 2 ? int.Parse(t[2]) : 0,
                            };
                        }
                        session.Vm.LayoutConnections.Add(new JsonObject
                        {
                            ["id"] = "conn-" + session.Vm.ConnectionIdCounter++,
                            ["type"] = parts.Length > 3 ? parts[3] : "default",
                            ["from"] = End(parts[1]),
                            ["to"] = End(parts[2]),
                        });
                        session.CommitMoves();
                        Console.WriteLine($"  appended conn-{session.Vm.ConnectionIdCounter - 1} (raw)");
                        break;
                    }
                    case "import-csv":     // import-csv <file.csv> [<expectSet> <expectUnmatched>]
                    {
                        var rows = DisplayNameCsv.Read(DisplayNameCsv.Decode(File.ReadAllBytes(Resolve(parts[1])), out _), out string? csvError);
                        if (csvError != null) { Console.WriteLine("  x " + csvError); if (parts.Length > 2) return 3; break; }
                        var r = session.ImportDisplayNames(rows);
                        Console.WriteLine($"  {rows.Count} row(s): {r.NamesSet} name(s) set, {r.Changed} changed, {r.Unmatched} matched no value, {r.Blank} blank");
                        if (parts.Length > 3 && (r.NamesSet != int.Parse(parts[2]) || r.Unmatched != int.Parse(parts[3])))
                        {
                            Console.WriteLine($"ASSERT FAILED: {r.NamesSet} set / {r.Unmatched} unmatched, expected {parts[2]} / {parts[3]}");
                            return 3;
                        }
                        break;
                    }
                    case "expect-csv-error": // expect-csv-error <file.csv>   (the header check must refuse it)
                    {
                        DisplayNameCsv.Read(DisplayNameCsv.Decode(File.ReadAllBytes(Resolve(parts[1])), out _), out string? csvError);
                        if (csvError == null) { Console.WriteLine("ASSERT FAILED: the CSV was accepted"); return 3; }
                        Console.WriteLine("  ok: refused — " + csvError);
                        break;
                    }
                    case "expect-export":  // expect-export <Section/CODE/…/Key> <json>
                    {
                        string actual = ExportAt(session.Export(), parts[1])?.ToJsonString() ?? "null";
                        string expected = string.Join(' ', parts.Skip(2));
                        if (actual != expected) { Console.WriteLine($"ASSERT FAILED: {parts[1]} = {actual}, expected {expected}"); return 3; }
                        Console.WriteLine($"  ok: {parts[1]} = {actual}");
                        break;
                    }
                    case "expect-export-text": // expect-export-text <Section/CODE/…/Key> <raw string value>
                    {
                        string? actual = ExportAt(session.Export(), parts[1]) is JsonValue v && v.TryGetValue(out string? text) ? text : null;
                        string expected = string.Join(' ', parts.Skip(2));
                        if (actual != expected) { Console.WriteLine($"ASSERT FAILED: {parts[1]} = {actual ?? "(none)"}, expected {expected}"); return 3; }
                        Console.WriteLine($"  ok: {parts[1]} = {actual}");
                        break;
                    }
                    case "print-export":   // print-export <Section/CODE/…>
                        Console.WriteLine("  " + (ExportAt(session.Export(), parts[1])?.ToJsonString() ?? "null"));
                        break;
                    case "expect-v3":      // expect-v3 <registry.json>
                    {
                        var want = JsonNode.Parse(File.ReadAllText(Resolve(parts[1]))) as JsonObject;
                        int failures = CompareV3(session.Export(), want);
                        if (failures > 0) { Console.WriteLine($"ASSERT FAILED: {failures} difference(s) from {parts[1]}"); return 3; }
                        break;
                    }
                    case "expect-unstored":   // expect-unstored <N> — drawing values whose stored Conditions differ from the wires at load
                        if (session.UnstoredConditions != int.Parse(parts[1]))
                        {
                            Console.WriteLine($"ASSERT FAILED: {session.UnstoredConditions} unstored condition list(s), expected {parts[1]}");
                            return 3;
                        }
                        Console.WriteLine($"  ok: {session.UnstoredConditions} unstored condition list(s)");
                        break;
                    case "expect-connections":
                        int n = session.Vm.LayoutConnections.Count;
                        if (n != int.Parse(parts[1]))
                        {
                            Console.WriteLine($"ASSERT FAILED: {n} connections, expected {parts[1]}");
                            return 3;
                        }
                        Console.WriteLine($"  ok: {n} connections");
                        break;
                    default:
                        Console.WriteLine("  ? unknown command");
                        break;
                }
            }

            File.WriteAllText(outPath, session.Export().ToIndentedJson());
            Console.WriteLine($"Wrote {outPath} (dirty={session.IsDirty})");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL: " + (ex.InnerException ?? ex));
            return 1;
        }
    }

    /// <summary>CODE:value#|node[:port] → port VM (output side unless input).</summary>
    static GraphPortVm Port(GraphEditorVm vm, string spec, bool input)
    {
        var p = spec.Split(':');
        var node = vm.Nodes.First(n => n.Code == p[0]);
        int port = p.Length > 2 ? int.Parse(p[2]) : 0;
        if (p[1] == "node") return input ? node.NodeInput : node.NodeOutput;
        var value = node.Values[int.Parse(p[1])];
        return input ? value.Inputs[port] : value.Outputs[port];
    }

    static GraphConnectionVm Conn(GraphEditorVm vm, string id) => vm.Connections.First(c => c.Id == id);

    static GraphNodeVm Node(GraphEditorVm vm, string code) => vm.Nodes.First(n => n.Code == code);

    /// <summary>"Options/CODE/OptionValues/value/Key" into an export ("_" = space); null when absent.</summary>
    static JsonNode? ExportAt(JsonObject root, string path)
    {
        JsonNode? cur = root;
        foreach (string seg in path.Split('/'))
            cur = cur is JsonObject o ? o[seg.Replace('_', ' ')] : null;
        return cur;
    }

    /// <summary>Format v3 fields of <paramref name="got"/> vs <paramref name="want"/>:
    /// Role per option / sub-option (absent = Choice), and per value Conditions
    /// (absent = null, compared as JSON) and DisplayName. Prints every drawing
    /// value and every difference; returns the difference count.</summary>
    static int CompareV3(JsonObject got, JsonObject? want)
    {
        int failures = 0, options = 0, values = 0, named = 0;
        static string Role(JsonNode? opt) => CTR.Core.Schema.OptionRoles.Normalize((opt as JsonObject)?["Role"]?.GetValue<string>());
        foreach (string section in new[] { "Options", "SubOptions" })
        {
            var g = got[section] as JsonObject ?? new JsonObject();
            var w = want?[section] as JsonObject ?? new JsonObject();
            foreach (string code in g.Select(kv => kv.Key).Union(w.Select(kv => kv.Key)))
            {
                options++;
                string gr = Role(g[code]), wr = Role(w[code]);
                if (gr != wr) { failures++; Console.WriteLine($"  DIFF {section}/{code} Role: {gr}, expected {wr}"); }
                var gv = g[code]?["OptionValues"] as JsonObject ?? new JsonObject();
                var wv = w[code]?["OptionValues"] as JsonObject ?? new JsonObject();
                foreach (string name in gv.Select(kv => kv.Key).Union(wv.Select(kv => kv.Key)))
                {
                    values++;
                    string gc = gv[name]?["Conditions"]?.ToJsonString() ?? "null";
                    string wc = wv[name]?["Conditions"]?.ToJsonString() ?? "null";
                    string gd = gv[name]?["DisplayName"]?.ToJsonString() ?? "null";
                    string wd = wv[name]?["DisplayName"]?.ToJsonString() ?? "null";
                    if (gd != "null") named++;
                    if (gc != "null") Console.WriteLine($"  {gr,-7} {code}:{name} Conditions {gc}");
                    if (gc != wc) { failures++; Console.WriteLine($"  DIFF {code}:{name} Conditions {gc}, expected {wc}"); }
                    if (gd != wd) { failures++; Console.WriteLine($"  DIFF {code}:{name} DisplayName {gd}, expected {wd}"); }
                }
            }
        }
        if (failures == 0) Console.WriteLine($"  ok: {options} option(s), {values} value(s) — roles, conditions and {named} display name(s) equal the file");
        return failures;
    }

    /// <summary>Indented text of the tree exactly as TreePanel would build it.</summary>
    static string DumpTree(GraphEditSession session)
    {
        var r = TreeVmBuilder.Build(session, new HashSet<string>(), null, "");
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"  tree: {r.Roots.Count} root(s), {r.PlacedCount} placed, {r.Appearances} appearance(s); explicit roots = [{string.Join(", ", session.TreeRoots())}]");
        void Node(TreeNodeVm n, int depth)
        {
            string pad = new string(' ', 4 + depth * 4);
            string flags = (n.IsSharedSub ? $" shared×{n.ParentCount}" : "") + (n.ConnRequired ? $" REQ→{n.ConnRequiredValue}" : "");
            sb.AppendLine($"{pad}{n.Code} [{n.TypeBadge}]{flags}");
            foreach (var v in n.Values)
            {
                string vf = (v.IsRequiredValue ? " REQ" : "") + (v.IsDisabled ? " N/A" : "");
                sb.AppendLine($"{pad}  · {v.Name}{vf}" + (v.HasChildren ? $"  ({v.ChildCountText})" : ""));
                foreach (var c in v.Children) Node(c, depth + 1);
            }
        }
        foreach (var root in r.Roots) Node(root, 0);
        sb.AppendLine($"  available: {string.Join(", ", r.Options.Concat(r.SubOptions).Select(a => a.Code + (a.IsPlaced ? "*" : "")))}");
        return sb.ToString();
    }

    // ------------------------------------------------------------------------
    // rendertree — TreePanel attached to an offscreen GraphPanel
    // ------------------------------------------------------------------------

    static int RenderTree(string jsonPath, string outPath, bool dark, bool fakeCensus)
    {
        int rc = 0;
        var thread = new Thread(() =>
        {
            try
            {
                var graph = new GraphPanel();
                var tree = new TreePanel();
                tree.AttachTo(graph);
                var host = new Grid();
                host.Children.Add(graph);           // hidden: the tree needs the graph panel alive for its session
                graph.Visibility = Visibility.Collapsed;
                host.Children.Add(tree);
                var win = new Window
                {
                    Width = 1400, Height = 900, Content = host,
                    WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                    Left = -5000, Top = -5000,
                };
                win.Show();
                if (dark) { graph.ApplyTheme("dark"); tree.ApplyTheme("dark"); }

                var registry = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
                if (fakeCensus)
                    typeof(GraphPanel).GetField("_census", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(graph, FakeCensus(registry));
                var populate = typeof(GraphPanel).GetMethod("Populate", BindingFlags.Instance | BindingFlags.NonPublic)!;
                populate.Invoke(graph, new object?[] { registry, "Harness" });

                var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(600) };
                timer.Tick += (s, e) =>
                {
                    timer.Stop();
                    try
                    {
                        var bmp = new RenderTargetBitmap((int)tree.ActualWidth, (int)tree.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                        bmp.Render(tree);
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(bmp));
                        using var fs = File.Create(outPath);
                        enc.Save(fs);
                        Console.WriteLine("Wrote " + outPath);
                    }
                    catch (Exception ex) { Console.WriteLine("FAIL: " + ex); rc = 1; }
                    win.Close();
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                };
                timer.Start();
                Dispatcher.Run();
            }
            catch (Exception ex) { Console.WriteLine("FAIL: " + (ex.InnerException ?? ex)); rc = 1; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return rc;
    }

    /// <summary>key=value pairs onto a NodeEditVm (spaces in values not supported; use _ for space).</summary>
    static void ApplyKeyValues(NodeEditVm form, IEnumerable<string> pairs)
    {
        foreach (string kv in pairs)
        {
            int eq = kv.IndexOf('=');
            string key = kv[..eq], val = kv[(eq + 1)..].Replace('_', ' ');
            switch (key)
            {
                case "code": form.Code = val; break;
                case "desc": form.Description = val; break;
                case "cat": form.Category = val; break;
                case "req": form.Required = val == "true"; break;
                case "isbase": form.IsBase = val == "true"; break;
                case "base": form.BaseIndex = int.Parse(val); break;
                case "nocontainer": form.NoContainer = val == "true"; break;
                case "role": form.Role = val; break;
                case "dn":             // dn=<value#>:<display name>   (empty name clears it)
                {
                    int colon = val.IndexOf(':');
                    form.Values[int.Parse(val[..colon])].DisplayName = val[(colon + 1)..];
                    break;
                }
                case "rename":         // rename=<value#>:<new value name>
                {
                    int colon = val.IndexOf(':');
                    form.Values[int.Parse(val[..colon])].Name = val[(colon + 1)..];
                    break;
                }
                case "remove":         // remove=<value#> — the row's × button (the other rows keep their original index)
                    form.RemoveValue(form.Values[int.Parse(val)]);
                    break;
                case "loc": for (int i = 0; i < 4 && form.Location != val; i++) form.BumpLocation(1); break;
                case "value": form.GroupValue = val; break;
                case "values":
                    form.Values.Clear();
                    foreach (string spec in val.Split(','))
                    {
                        var t = spec.Split(':');
                        form.AddValue();
                        var row = form.Values[^1];
                        row.Name = t[0];
                        row.OutputPorts = t.Length > 1 ? int.Parse(t[1]) : 1;
                    }
                    break;
            }
        }
    }

    // ------------------------------------------------------------------------
    // typed — the export read back through Core's typed model + OptionRoleRules
    // ------------------------------------------------------------------------

    /// <summary>Deserialises a registry with LogicGraphStorage.Json (what the Solver
    /// and the SVG export read), prints each non-Choice option and every drawing
    /// value's flattened conditions, then the drawings placed by
    /// <paramref name="selection"/> (comma-separated OPT:Value, plus the Fixed
    /// selection). <paramref name="expectPlaced"/> (comma-separated OPT:Value)
    /// asserts the placed set exactly.</summary>
    static int Typed(string jsonPath, string? selection, string? expectPlaced)
    {
        try
        {
            var data = System.Text.Json.JsonSerializer.Deserialize<CTR.Core.Schema.LogicGraphData>(
                File.ReadAllText(jsonPath), CTR.Core.Storage.LogicGraphStorage.Json)!;
            var all = data.Options;
            foreach (var (code, opt) in all)
            {
                string role = CTR.Core.Solver.OptionRoleRules.RoleOf(opt);
                if (role == CTR.Core.Schema.OptionRoles.Choice) continue;
                Console.WriteLine($"{role,-7} {code}");
                if (role != CTR.Core.Schema.OptionRoles.Drawing) continue;
                foreach (var name in opt.OptionValues.Keys)
                {
                    var r = CTR.Core.Solver.OptionRoleRules.ResolveConditions(all, new CTR.Core.Solver.OptionValueKey(code, name));
                    Console.WriteLine($"          {name}: needs [{string.Join(", ", r.Choices.Select(k => k.OptionCode + ":" + k.ValueName))}]{(r.None ? " (no conditions: never placed)" : "")}");
                    foreach (var n in r.Notes) Console.WriteLine("            note: " + n);
                }
            }
            var named = all.SelectMany(o => o.Value.OptionValues.Where(v => !string.IsNullOrEmpty(v.Value.DisplayName)).Select(v => $"{o.Key}:{v.Key}={v.Value.DisplayName}")).ToList();
            Console.WriteLine($"display names: {named.Count}");
            if (selection == null) return 0;

            var sel = CTR.Core.Solver.OptionRoleRules.FixedSelection(all);
            foreach (var s in selection.Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (CTR.Core.Solver.OptionRoleRules.ParseKey(s) is { } k) sel.Add(k);
            var placed = CTR.Core.Solver.OptionRoleRules.PlacedDrawings(all, sel)
                .Select(k => k.OptionCode + ":" + k.ValueName).OrderBy(x => x, StringComparer.Ordinal).ToList();
            Console.WriteLine($"selection + fixed ({sel.Count}) places: {string.Join(", ", placed)}");
            if (expectPlaced != null)
            {
                var want = expectPlaced.Split(',', StringSplitOptions.RemoveEmptyEntries).OrderBy(x => x, StringComparer.Ordinal).ToList();
                if (!want.SequenceEqual(placed)) { Console.WriteLine($"ASSERT FAILED: expected {string.Join(", ", want)}"); return 3; }
                Console.WriteLine("  ok: placed drawings as expected");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("FAIL: " + (ex.InnerException ?? ex));
            return 1;
        }
    }

    // ------------------------------------------------------------------------
    // renderhelp — the floating help window (code-built), whole scroll height
    // ------------------------------------------------------------------------

    static int RenderHelp(string outPath, bool dark, double scroll)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int code = 0;
        app.Startup += (_, _) =>
        {
            try
            {
                var win = new CTR.App.LogicGraph.UI.HelpWindow { Left = -5000, Top = -5000, Height = 2600, WindowStartupLocation = WindowStartupLocation.Manual };
                if (dark) win.ApplyTheme("dark");
                win.Show();
                if (scroll > 0)
                {
                    win.UpdateLayout();
                    static ScrollViewer? FindScroll(DependencyObject d)
                    {
                        if (d is ScrollViewer sv) return sv;
                        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
                            if (FindScroll(VisualTreeHelper.GetChild(d, i)) is ScrollViewer found) return found;
                        return null;
                    }
                    FindScroll(win)?.ScrollToVerticalOffset(scroll);
                }
                var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(400) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    try
                    {
                        var content = (FrameworkElement)win.Content;
                        var rtb = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                        rtb.Render(content);
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(rtb));
                        using var fs = File.Create(outPath);
                        enc.Save(fs);
                        Console.WriteLine("Wrote " + outPath);
                    }
                    catch (Exception ex) { Console.WriteLine("RENDER FAIL: " + ex); code = 2; }
                    win.Close();
                    app.Shutdown();
                };
                timer.Start();
            }
            catch (Exception ex) { Console.WriteLine("FAIL: " + (ex.InnerException ?? ex)); code = 1; app.Shutdown(); }
        };
        app.Run();
        return code;
    }

    // ------------------------------------------------------------------------
    // render
    // ------------------------------------------------------------------------

    /// <summary>Synthetic model census (pass 3c badges) for the registry's first
    /// few values: groups / empty / no container / actions / stacked banner.</summary>
    static GraphModelCensus FakeCensus(JsonObject? registry)
    {
        var census = new GraphModelCensus { StackedAtCore = true, StackedMode = "BaseHouse" };
        int i = 0;
        foreach (var (code, opt) in (registry?["Options"] as JsonObject ?? new JsonObject()).Concat(registry?["SubOptions"] as JsonObject ?? new JsonObject()))
        {
            foreach (var (name, _) in opt?["OptionValues"] as JsonObject ?? new JsonObject())
            {
                int kind = i++ % 4;
                if (kind == 3) continue;                       // no entry at all -> badge hidden
                var st = new ValueModelStatus
                {
                    OptionCode = code, ValueName = name, ValueCode = code.ToLowerInvariant() + "__" + name.ToLowerInvariant(),
                    HasContainer = kind != 2, GroupCount = kind == 0 ? 3 : 0, ElementCount = kind == 0 ? 47 : 0,
                    ActionCount = kind == 0 ? 2 : 0, OptViewId = kind == 0 ? 1 : null, OptViewName = kind == 0 ? "OPT_x" : null,
                };
                census.ByKey[GraphModelCensus.Key(code, name)] = st;
            }
        }
        return census;
    }

    /// <param name="focusCode">focus=CODE: zoom 100 % with that node near the top-left (card details legible).</param>
    static int Render(string jsonPath, string outPath, bool dark, string? editCode = null, bool fakeCensus = false, string? focusCode = null)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int code = 0;
        app.Startup += (_, _) =>
        {
            try
            {
                var panel = new GraphPanel();
                var win = new Window
                {
                    Width = 1400, Height = 900, Content = panel,
                    WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                    Left = -5000, Top = -5000, // off-screen
                };
                win.Show();
                if (dark) panel.ApplyTheme("dark");

                var registry = JsonNode.Parse(File.ReadAllText(jsonPath)) as JsonObject;
                if (fakeCensus)
                    typeof(GraphPanel).GetField("_census", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(panel, FakeCensus(registry));
                var populate = typeof(GraphPanel).GetMethod("Populate", BindingFlags.Instance | BindingFlags.NonPublic)!;
                populate.Invoke(panel, new object?[] { registry, "Harness" });

                // Optional: open the edit flyout on a node (render the form too).
                if (editCode != null && panel.DataContext is GraphEditorVm evm)
                {
                    var node = evm.Nodes.FirstOrDefault(n => n.Code == editCode);
                    var open = typeof(GraphPanel).GetMethod("OpenEdit", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    if (node != null) open.Invoke(panel, new object?[] { node });
                }

                // Let layout + FitToScreen (ContextIdle) run, then render.
                var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMilliseconds(600) };
                bool focused = focusCode == null;
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    if (!focused)
                    {
                        // After FitToScreen ran: jump to the node at 100 %, then render on the next tick.
                        focused = true;
                        var fed = panel.GetType().GetField("Editor", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(panel) as Nodify.NodifyEditor;
                        var target = (panel.DataContext as GraphEditorVm)?.Nodes.FirstOrDefault(n => n.Code == focusCode);
                        if (fed != null && target != null)
                        {
                            fed.ViewportZoom = 1.0;
                            fed.ViewportLocation = new Point(target.Location.X - 40, target.Location.Y - 40);
                        }
                        timer.Start();
                        return;
                    }
                    try
                    {
                        if (panel.DataContext is GraphEditorVm vm)
                        {
                            Console.WriteLine("Summary: " + vm.Summary);
                            foreach (var n in vm.Nodes.Take(3))
                                Console.WriteLine($"  {n.Code} at {n.Location} -> header-out anchor {n.NodeOutput.Anchor}");
                            foreach (var w in vm.Warnings) Console.WriteLine("Warning: " + w);
                        }
                        var ed = panel.GetType().GetField("Editor", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(panel) as Nodify.NodifyEditor;
                        Console.WriteLine(ed == null ? "Editor ?" : $"Editor zoom {ed.ViewportZoom:0.00} viewport {ed.ViewportLocation} size {ed.ViewportSize}");

                        var rtb = new RenderTargetBitmap((int)win.ActualWidth, (int)win.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                        rtb.Render(panel);
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(rtb));
                        using var fs = File.Create(outPath);
                        enc.Save(fs);
                        Console.WriteLine("Wrote " + outPath);
                    }
                    catch (Exception ex) { Console.WriteLine("RENDER FAIL: " + ex); code = 2; }
                    app.Shutdown();
                };
                timer.Start();
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL: " + (ex.InnerException ?? ex));
                code = 1;
                app.Shutdown();
            }
        };
        app.Run();
        return code;
    }
}
