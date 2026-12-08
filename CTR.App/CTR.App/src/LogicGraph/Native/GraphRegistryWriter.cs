// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — view models → registry JSON
// =============================================================================
// The web editor's exportToRegistry(), ported line for line so a save from the
// native tab produces the SAME Options / SubOptions / Groups / GraphLayout the
// Solver, Generate Containers and Assign Option already consume:
//
//   GraphLayout   = the working node / group / connection objects verbatim
//                   (each VM's Source JsonObject, positions synced first).
//   Options       = per option node: Description, Required, NoContainer?,
//                   Role? ("Drawing" / "Fixed"; absent = Choice), Category,
//                   Location (effective), LocationInherited?, OptionValues,
//                   RequiredByParent?
//   OptionValues  = per value: {...loaded value (DB Manager fields ride
//                   along), Dependent, ParentValue, ParentValues?,
//                   AncestorChain, Depth, HasAnd, HasOr, OutputPorts, IsBase?,
//                   DisplayName?, Conditions? (Drawing nodes only)}
//   SubOptions    = as Options + ParentOption, Universal
//   Groups        = per group: Description, Category, Value, ContainedOptions,
//                   ContainedGroups, x, y, width, height
//
// All dependency computations run over the EXPANDED connection list
// (expandNodeLevelConnections: node-level connections fanned out to value
// pairs) exactly as the web does — the collapsed list is only what GraphLayout
// stores. "?" keys are omitted when falsy (JSON.stringify drops undefined).
//
// Verified against the web's own functions run in Node
// (tools/NativeGraphHarness roundtrip mode) — keep it that way: any change
// here needs the same change in option_graph_editor.js or vice versa while
// both editors exist.
// =============================================================================

using System.Text.Json.Nodes;
using static CTR.App.LogicGraph.Native.GraphRegistryReader;

namespace CTR.App.LogicGraph.Native;

internal static class GraphRegistryWriter
{
    // -------------------------------------------------------------------------
    // Expanded-connection records (web: plain objects)
    // -------------------------------------------------------------------------

    private sealed class Conn
    {
        public string Id = string.Empty;
        public string Type = "default";
        public bool Required;
        public JsonNode? RequiredValue;      // present-or-not matters (undefined vs null)
        public bool HasRequiredValue;
        public string FromNode = string.Empty, ToNode = string.Empty;
        public int FromVi = -1, ToVi = -1;   // -1 == 'node'
        public int FromPi, ToPi;
        public bool FromNodeLevel;           // expanded from a node-level output (node→node / node→value)
    }

    private sealed class NodeInfo
    {
        public GraphNodeVm Vm = null!;
        public List<RawValue> Values = new();
        public string Type => Vm.IsSubOption ? "suboption" : "option";
    }

    // -------------------------------------------------------------------------
    // Entry points
    // -------------------------------------------------------------------------

    /// <summary>The web's exportToRegistry(): {Options, SubOptions, Groups, GraphLayout}.
    /// Syncs canvas positions into the Source objects first.</summary>
    public static JsonObject Export(GraphEditorVm vm)
    {
        SyncPositions(vm);

        var registry = new JsonObject
        {
            ["Options"] = new JsonObject(),
            ["SubOptions"] = new JsonObject(),
            ["Groups"] = new JsonObject(),
            ["GraphLayout"] = BuildGraphLayout(vm),
        };

        var nodes = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);
        foreach (var n in vm.Nodes)
            nodes.TryAdd(n.Id, new NodeInfo { Vm = n, Values = NormalizeValues(n.Source["values"]) });

        var loaded = LoadedOptionValues(vm.Registry);
        var collapsed = vm.LayoutConnections.Select(ToConn).ToList();
        var connections = Expand(collapsed, nodes);

        // --- Options ---------------------------------------------------------
        var options = (JsonObject)registry["Options"]!;
        foreach (var n in vm.Nodes.Where(n => !n.IsSubOption))
        {
            var info = nodes[n.Id];
            var optionValues = BuildOptionValues(info, nodes, connections, loaded);
            var reqByParent = BuildRequiredByParent(n.Id, nodes, connections);
            var loc = ResolveLocation(n.Id, nodes, connections);

            var o = new JsonObject
            {
                ["Description"] = Str(n.Source, "description"),
                ["Required"] = Bool(n.Source, "required"),
            };
            if (Bool(n.Source, "noContainer")) o["NoContainer"] = true;
            if (RegistryRole(Str(n.Source, "role")) is string role) o["Role"] = role;
            o["Category"] = Str(n.Source, "category");
            o["Location"] = loc.Location;
            if (loc.Inherited) o["LocationInherited"] = true;
            o["OptionValues"] = optionValues;
            if (reqByParent.Count > 0) o["RequiredByParent"] = reqByParent;
            options[n.Code] = o;
        }

        // --- SubOptions ------------------------------------------------------
        var subOptions = (JsonObject)registry["SubOptions"]!;
        foreach (var n in vm.Nodes.Where(n => n.IsSubOption))
        {
            var info = nodes[n.Id];
            var optionValues = BuildOptionValues(info, nodes, connections, loaded);

            // Direct parent option = first (expanded) incoming connection from an option node.
            string? parentOption = null;
            foreach (var c in connections)
            {
                if (c.ToNode != n.Id) continue;
                if (nodes.TryGetValue(c.FromNode, out var src) && src.Type == "option")
                {
                    parentOption = src.Vm.Code;
                    break;
                }
            }

            var reqByParent = BuildRequiredByParent(n.Id, nodes, connections);
            var loc = ResolveLocation(n.Id, nodes, connections);

            var o = new JsonObject
            {
                ["Description"] = Str(n.Source, "description"),
                ["Category"] = Str(n.Source, "category"),
                ["ParentOption"] = parentOption,
                // web: node.universal !== false  (absent → true)
                ["Universal"] = !(n.Source["universal"] is JsonValue uv && uv.TryGetValue(out bool u) && u == false),
                ["Required"] = Bool(n.Source, "required"),
            };
            if (Bool(n.Source, "noContainer")) o["NoContainer"] = true;
            if (RegistryRole(Str(n.Source, "role")) is string role) o["Role"] = role;
            o["Location"] = loc.Location;
            if (loc.Inherited) o["LocationInherited"] = true;
            o["OptionValues"] = optionValues;
            if (reqByParent.Count > 0) o["RequiredByParent"] = reqByParent;
            subOptions[n.Code] = o;
        }

        // --- Groups ----------------------------------------------------------
        var groups = (JsonObject)registry["Groups"]!;
        foreach (var g in vm.Groups)
        {
            var o = new JsonObject
            {
                ["Description"] = Str(g.Source, "description"),
                ["Category"] = Str(g.Source, "category"),
                ["Value"] = Str(g.Source, "value"),
                ["ContainedOptions"] = g.Source["nodeIds"]?.DeepClone() ?? new JsonArray(),
                ["ContainedGroups"] = g.Source["childGroupIds"]?.DeepClone() ?? new JsonArray(),
            };
            foreach (string k in new[] { "x", "y", "width", "height" })
                if (g.Source[k] != null) o[k] = g.Source[k]!.DeepClone();
            groups[g.Code] = o;
        }

        return registry;
    }

    /// <summary>Merges an <see cref="Export"/> result into the model's stored
    /// blob: Options / SubOptions / Groups / GraphLayout are replaced, every
    /// other section (Containers, Actions, Settings, WallTypeMappings,
    /// BaseHouse, Categories, Locations, …) is kept as stored. Returns the
    /// document to save.</summary>
    public static JsonObject MergeIntoStored(JsonObject? stored, JsonObject export, JsonObject? catalogues = null)
    {
        var root = stored != null ? (JsonObject)stored.DeepClone() : new JsonObject();
        foreach (string section in new[] { "Options", "SubOptions", "Groups", "GraphLayout" })
            root[section] = export[section]?.DeepClone();
        // Project catalogues edited natively live on the session's registry
        // (web: localStorage → registry.Categories / Locations on save). Present
        // → written; absent (= defaults) → removed from the stored blob too.
        // TreeRoots (the Logic Tree's explicitly placed roots; web: localStorage
        // 'ctr_tree_roots', never persisted) rides the same way.
        if (catalogues != null)
        {
            foreach (string key in new[] { "Categories", "Locations", "TreeRoots" })
            {
                if (catalogues[key] is JsonNode n) root[key] = n.DeepClone();
                else root.Remove(key);
            }
        }
        return root;
    }

    // -------------------------------------------------------------------------
    // GraphLayout
    // -------------------------------------------------------------------------

    internal static void SyncPositions(GraphEditorVm vm)
    {
        foreach (var n in vm.Nodes)
        {
            n.Source["x"] = Num(n.Location.X);
            n.Source["y"] = Num(n.Location.Y);
        }
        foreach (var g in vm.Groups)
        {
            g.Source["x"] = Num(g.Location.X);
            g.Source["y"] = Num(g.Location.Y);
            g.Source["width"] = Num(g.GroupSize.Width);
            g.Source["height"] = Num(g.GroupSize.Height);
        }
    }

    /// <summary>Whole numbers stay integral (the web stores ints) — keeps a
    /// reload-after-save diff clean and the JSON short.</summary>
    private static JsonNode Num(double v)
        => Math.Abs(v - Math.Round(v)) < 1e-9 ? JsonValue.Create((long)Math.Round(v)) : JsonValue.Create(v);

    private static JsonObject BuildGraphLayout(GraphEditorVm vm)
    {
        var nodes = new JsonArray();
        foreach (var n in vm.Nodes) nodes.Add(n.Source.DeepClone());
        var groups = new JsonArray();
        foreach (var g in vm.Groups) groups.Add(g.Source.DeepClone());
        var conns = new JsonArray();
        foreach (var c in vm.LayoutConnections) conns.Add(c.DeepClone());
        return new JsonObject
        {
            ["nodes"] = nodes,
            ["groups"] = groups,
            ["connections"] = conns,
            ["nodeIdCounter"] = vm.NodeIdCounter,
            ["groupIdCounter"] = vm.GroupIdCounter,
            ["connectionIdCounter"] = vm.ConnectionIdCounter,
        };
    }

    // -------------------------------------------------------------------------
    // Connections: JSON → records → expandNodeLevelConnections
    // -------------------------------------------------------------------------

    private static Conn ToConn(JsonObject o)
    {
        var rc = ReadConn(o);
        return new Conn
        {
            Id = rc.Id,
            Type = rc.Type,
            Required = rc.Required,
            HasRequiredValue = o.ContainsKey("requiredValue"),
            RequiredValue = o["requiredValue"],
            FromNode = rc.From.NodeId, FromVi = rc.From.ValueIndex, FromPi = rc.From.PortIndex,
            ToNode = rc.To.NodeId, ToVi = rc.To.ValueIndex, ToPi = rc.To.PortIndex,
        };
    }

    private static Conn Derived(Conn c, string suffix, int fromVi, int fromPi, int toVi, int toPi) => new()
    {
        Id = c.Id + "-expanded-" + suffix,
        Type = c.Type,
        Required = c.Required,
        HasRequiredValue = c.HasRequiredValue,
        RequiredValue = c.RequiredValue,
        FromNode = c.FromNode, FromVi = fromVi, FromPi = fromPi,
        ToNode = c.ToNode, ToVi = toVi, ToPi = toPi,
        FromNodeLevel = c.FromVi < 0,
    };

    /// <summary>Web expandNodeLevelConnections(): value→value connections kept;
    /// node-level ends fanned out (node→node pairs values 1:1 unless manual
    /// value connections exist between the two nodes; value→node fans to every
    /// child value; node→value fans from every parent value).</summary>
    private static List<Conn> Expand(List<Conn> connections, Dictionary<string, NodeInfo> nodes)
    {
        var expanded = new List<Conn>();
        var manualKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var c in connections)
        {
            if (c.FromVi >= 0 && c.ToVi >= 0)
            {
                manualKeys.Add($"{c.FromNode}:{c.FromVi}:{c.FromPi}->{c.ToNode}:{c.ToVi}:{c.ToPi}");
                expanded.Add(c);
            }
        }

        foreach (var c in connections)
        {
            bool fromIsNode = c.FromVi < 0, toIsNode = c.ToVi < 0;
            if (!fromIsNode && !toIsNode) continue;
            if (!nodes.TryGetValue(c.FromNode, out var fromNode) || !nodes.TryGetValue(c.ToNode, out var toNode)) continue;
            int toCount = toNode.Values.Count;

            if (fromIsNode && toIsNode)
            {
                bool hasManualBetween = connections.Any(mc =>
                    mc.FromNode == c.FromNode && mc.ToNode == c.ToNode &&
                    mc.FromVi >= 0 && mc.ToVi >= 0 && mc.Type == c.Type);
                if (!hasManualBetween)
                {
                    int count = Math.Min(fromNode.Values.Count, toCount);
                    for (int i = 0; i < count; i++)
                    {
                        string key = $"{c.FromNode}:{i}:0->{c.ToNode}:{i}:0";
                        if (!manualKeys.Contains(key))
                            expanded.Add(Derived(c, i.ToString(), i, 0, i, 0));
                    }
                }
            }
            else if (!fromIsNode)
            {
                for (int i = 0; i < toCount; i++)
                {
                    string key = $"{c.FromNode}:{c.FromVi}:{c.FromPi}->{c.ToNode}:{i}:0";
                    if (!manualKeys.Contains(key))
                        expanded.Add(Derived(c, i.ToString(), c.FromVi, c.FromPi, i, 0));
                }
            }
            else
            {
                for (int i = 0; i < fromNode.Values.Count; i++)
                {
                    string key = $"{c.FromNode}:{i}:0->{c.ToNode}:{c.ToVi}:{c.ToPi}";
                    if (!manualKeys.Contains(key))
                        expanded.Add(Derived(c, i.ToString(), i, 0, c.ToVi, c.ToPi));
                }
            }
        }
        return expanded;
    }

    // -------------------------------------------------------------------------
    // Per-value computations (web: getValueConnectionStatus, findParentValueForInput,
    // findAllParentValuesForInput, buildAncestorChain, buildRequiredByParent)
    // -------------------------------------------------------------------------

    private static JsonObject BuildOptionValues(NodeInfo info, Dictionary<string, NodeInfo> nodes,
                                                List<Conn> connections,
                                                Dictionary<string, JsonObject> loaded)
    {
        var result = new JsonObject();
        string code = info.Vm.Code;
        // Read from the node object (a freshly appended node's VM is a stub).
        bool drawing = NodeRole(Str(info.Vm.Source, "role")) == RoleDrawing;
        for (int idx = 0; idx < info.Values.Count; idx++)
        {
            var val = info.Values[idx];
            bool dependent = false, hasAnd = false, hasOr = false;
            foreach (var c in connections)
            {
                if (c.ToNode != info.Vm.Id) continue;
                if (!(c.ToVi == idx || c.ToVi < 0)) continue;
                if (c.Type == "dependent") dependent = true;
                if (c.Type == "and") hasAnd = true;
                if (c.Type == "or") hasOr = true;
            }

            string? parentValue = dependent ? FindParentValueForInput(info.Vm.Id, idx, nodes, connections) : null;
            var allParents = dependent ? FindAllParentValuesForInput(info.Vm.Id, idx, nodes, connections) : new List<string>();
            var (chain, depth) = dependent ? BuildAncestorChain(info.Vm.Id, idx, nodes, connections) : (new List<string>(), 0);

            // {...existing, computed…}: existing keys keep their place, computed ones overwrite/append.
            var o = loaded.TryGetValue(code + ":" + val.Name, out var existing)
                ? (JsonObject)existing.DeepClone()
                : new JsonObject();
            o["Dependent"] = dependent;
            o["ParentValue"] = parentValue;
            if (allParents.Count > 0) o["ParentValues"] = new JsonArray(allParents.Select(s => (JsonNode)s).ToArray());
            else o.Remove("ParentValues");
            o["AncestorChain"] = new JsonArray(chain.Select(s => (JsonNode)s).ToArray());
            o["Depth"] = depth;
            o["HasAnd"] = hasAnd;
            o["HasOr"] = hasOr;
            o["OutputPorts"] = val.OutputPorts;
            if (val.IsBase) o["IsBase"] = true; else o.Remove("IsBase");
            // Loaded values ride along, so a cleared name / a role change must
            // remove the key rather than leave the stale copy in place.
            if (val.DisplayName != null) o["DisplayName"] = val.DisplayName; else o.Remove("DisplayName");
            if (drawing) o["Conditions"] = new JsonArray(BuildConditions(info, idx, nodes, connections).Select(s => (JsonNode)s).ToArray());
            else o.Remove("Conditions");

            // A duplicated value name overwrites the earlier entry (web: object key).
            result[val.Name] = o;
        }
        return result;
    }

    /// <summary>Drawing values (format v3): the "CODE:Value" of the SOURCE value
    /// of every expanded connection into this value — any type (default / AND /
    /// OR / dependent) — that starts at a VALUE: a value→value wire, or a
    /// value→node wire, which reaches every value. Wires that start at a whole
    /// node (node→node / node→value) are hierarchy in the Logic Tree, not a
    /// condition, and are ignored. Distinct, in connection order; a source index
    /// that no longer exists is skipped (never "CODE:undefined"). The Solver and
    /// the SVG export place the drawing when ALL are selected.
    ///
    /// PORT PASS-THROUGH (user, 2026-10-15): when the source is a CHOICE value
    /// and the wire leaves its output port N, whatever is wired into that
    /// value's INPUT port N becomes a condition too, and so on up the chain
    /// (see <see cref="PassThrough"/>). So Elevation F → Garage Layout 3-car
    /// (input port 1) → output port 1 → the elevation-F standard garage
    /// drawing reads "3-car AND Elevation F".</summary>
    private static List<string> BuildConditions(NodeInfo info, int idx, Dictionary<string, NodeInfo> nodes, List<Conn> connections)
    {
        var list = new List<string>();
        foreach (var c in connections)
        {
            if (c.ToNode != info.Vm.Id || !(c.ToVi == idx || c.ToVi < 0)) continue;
            if (c.FromVi < 0 || c.FromNodeLevel) continue;
            if (!nodes.TryGetValue(c.FromNode, out var src)) continue;
            string? name = ValueNameAt(src, c.FromVi);
            if (string.IsNullOrEmpty(name)) continue;
            string key = src.Vm.Code + ":" + name;
            if (!list.Contains(key)) list.Add(key);
            PassThrough(src, c.FromVi, c.FromPi, nodes, connections, list, new HashSet<string>(StringComparer.Ordinal));
        }
        return list;
    }

    /// <summary>
    /// A Choice value passes its input port N through to its output port N:
    /// every value wired into input port <paramref name="port"/> of value
    /// <paramref name="vi"/> of <paramref name="node"/> is added to
    /// <paramref name="list"/>, then followed the same way from the output
    /// port that wire left. Only a Choice value passes anything on (a Drawing
    /// source is flattened from its own Conditions by OptionRoleRules; a Fixed
    /// value is always selected); only value-level wires into exactly that
    /// input port count, so a value with nothing wired into the matching input
    /// port adds nothing — graphs that never number ports on both sides keep
    /// their conditions. <paramref name="seen"/> stops loops.
    /// </summary>
    private static void PassThrough(NodeInfo node, int vi, int port, Dictionary<string, NodeInfo> nodes, List<Conn> connections,
                                    List<string> list, HashSet<string> seen)
    {
        if (NodeRole(Str(node.Vm.Source, "role")) != RoleChoice) return;
        if (!seen.Add(node.Vm.Id + ":" + vi + ":" + port)) return;
        foreach (var c in connections)
        {
            if (c.ToNode != node.Vm.Id || c.ToVi != vi || c.ToPi != port) continue;
            if (c.FromVi < 0 || c.FromNodeLevel) continue;
            if (!nodes.TryGetValue(c.FromNode, out var src)) continue;
            string? name = ValueNameAt(src, c.FromVi);
            if (string.IsNullOrEmpty(name)) continue;
            string key = src.Vm.Code + ":" + name;
            if (!list.Contains(key)) list.Add(key);
            PassThrough(src, c.FromVi, c.FromPi, nodes, connections, list, seen);
        }
    }

    private static string? ValueNameAt(NodeInfo node, int idx)
        => idx >= 0 && idx < node.Values.Count ? node.Values[idx].Name : null;

    private static string? FindParentValueForInput(string nodeId, int idx, Dictionary<string, NodeInfo> nodes, List<Conn> connections)
    {
        var dep = connections.FirstOrDefault(c => c.ToNode == nodeId && c.ToVi == idx && c.Type == "dependent");
        if (dep == null) return null;
        if (!nodes.TryGetValue(dep.FromNode, out var src)) return null;
        // web: values[idx]?.name concatenated — a stale index yields "CODE:undefined".
        return src.Vm.Code + ":" + (ValueNameAt(src, dep.FromVi) ?? "undefined");
    }

    private static List<string> FindAllParentValuesForInput(string nodeId, int idx, Dictionary<string, NodeInfo> nodes, List<Conn> connections)
    {
        var list = new List<string>();
        foreach (var c in connections)
        {
            if (c.ToNode != nodeId || c.ToVi != idx || c.Type != "dependent") continue;
            if (!nodes.TryGetValue(c.FromNode, out var src)) continue;
            string? name = ValueNameAt(src, c.FromVi);
            if (!string.IsNullOrEmpty(name)) list.Add(src.Vm.Code + ":" + name);
        }
        return list;
    }

    private static (List<string> Chain, int Depth) BuildAncestorChain(string nodeId, int idx, Dictionary<string, NodeInfo> nodes, List<Conn> connections)
    {
        var chain = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string curNode = nodeId;
        int curIdx = idx;
        while (true)
        {
            string key = curNode + ":" + curIdx;
            if (!visited.Add(key)) return (new List<string>(), 0);      // cycle → root
            if (chain.Count >= 50) return (new List<string>(), 0);      // safety limit

            var dep = connections.FirstOrDefault(c => c.ToNode == curNode && c.ToVi == curIdx && c.Type == "dependent");
            if (dep == null) break;
            if (!nodes.TryGetValue(dep.FromNode, out var src)) break;
            string? name = ValueNameAt(src, dep.FromVi);
            if (string.IsNullOrEmpty(name)) break;

            chain.Add(src.Vm.Code + ":" + name);
            curNode = dep.FromNode;
            curIdx = dep.FromVi;
        }
        return (chain, chain.Count);
    }

    private static JsonArray BuildRequiredByParent(string nodeId, Dictionary<string, NodeInfo> nodes, List<Conn> connections)
    {
        var result = new JsonArray();
        foreach (var c in connections)
        {
            if (c.ToNode != nodeId || c.Type != "dependent" || !c.Required) continue;
            if (!nodes.TryGetValue(c.FromNode, out var src)) continue;
            string? name = ValueNameAt(src, c.FromVi);
            if (string.IsNullOrEmpty(name)) continue;
            // web: requiredValue: c.requiredValue || null
            JsonNode? rv = c.HasRequiredValue && c.RequiredValue is JsonValue v
                           && !(v.TryGetValue(out string? s) && string.IsNullOrEmpty(s))
                ? c.RequiredValue.DeepClone() : null;
            result.Add(new JsonObject { ["parent"] = src.Vm.Code + ":" + name, ["requiredValue"] = rv });
        }
        return result;
    }

    private static GraphLocation.Info ResolveLocation(string nodeId, Dictionary<string, NodeInfo> nodes, List<Conn> connections)
    {
        return GraphLocation.Resolve(nodeId,
            id => nodes.TryGetValue(id, out var n) ? (Str(n.Vm.Source, "location", "F"), n.Vm.Code) : null,
            id => connections.Where(c => c.ToNode == id && c.Type == "dependent").Select(c => c.FromNode).ToList(),
            new HashSet<string>(StringComparer.Ordinal));
    }

    /// <summary>Web `_loadedOptionValues`: "CODE:Value" → the value object as
    /// loaded from Options then SubOptions (DB Manager fields ride along).</summary>
    private static Dictionary<string, JsonObject> LoadedOptionValues(JsonObject? registry)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (registry == null) return map;
        foreach (string section in new[] { "Options", "SubOptions" })
        {
            if (registry[section] is not JsonObject opts) continue;
            foreach (var (code, node) in opts)
            {
                if (node is not JsonObject opt || opt["OptionValues"] is not JsonObject vals) continue;
                foreach (var (name, v) in vals)
                    if (v is JsonObject vo) map[code + ":" + name] = vo;
            }
        }
        return map;
    }
}
