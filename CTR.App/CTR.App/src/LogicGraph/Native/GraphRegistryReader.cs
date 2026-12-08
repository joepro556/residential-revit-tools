// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — registry → view models
// =============================================================================
// Builds GraphEditorVm from the raw Logic Graph JSON blob, following the web
// editor's loadFromRegistry() step for step (option_graph_editor.js):
//
//   1. GraphLayout present (nodes/groups/connections saved by the editor) →
//      restore it verbatim; NoContainer, Role and each value's DisplayName
//      re-read from Options/SubOptions (registry copy wins, so a Schema
//      Viewer edit isn't lost) and stamped back onto the node objects.
//   2. No GraphLayout → default two-column layout from Options / SubOptions,
//      sorted by category, plus dependent connections rebuilt from each
//      value's ParentValue(s).
//   3. collapseToNodeLevelConnections: a parent value wired to EVERY value of
//      a child collapses to one value→node connection.
//   4. Status pass: per node / per value incoming-connection flags
//      (dependent / AND / OR), disabledValues, port tones and the inherited
//      Location (resolveEffectiveLocation).
//
// Works on JsonObject rather than the typed POCOs because GraphLayout is an
// opaque JsonArray in LogicGraphData and the web editor stores its node
// objects there raw. Every node / group / connection keeps its JsonObject
// (`Source`) so GraphRegistryWriter can round-trip it unchanged — the JSON
// is the model, the VMs are the view (see GraphModels.cs).
// =============================================================================

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using CTR.Core.Schema;

namespace CTR.App.LogicGraph.Native;

internal static class GraphRegistryReader
{
    // Web editor constants (loadFromRegistry / normalizeValues).
    private static readonly string[] CategoryOrder = { "STR", "CAB", "PLB", "ELC", "WIN", "EXT", "Other" };
    private static readonly string[] ValidPrefixes = { "STR", "CAB", "PLB", "ELC", "WIN", "EXT" };
    internal static readonly string[] LocationCodes = { "F", "R", "G", "I" };
    private static readonly Dictionary<string, string> DefaultLocationNames = new()
    {
        ["F"] = "Front", ["R"] = "Rear", ["G"] = "Garage", ["I"] = "Interior",
    };

    // -------------------------------------------------------------------------
    // Intermediate records (the web editor's plain objects)
    // -------------------------------------------------------------------------

    internal sealed class RawValue
    {
        public string Name = string.Empty;
        public int OutputPorts = 1;
        public int InputPorts = 1;
        public bool IsBase;
        /// <summary>Buyer-facing name (node value "displayName" / registry "DisplayName"); null = none.</summary>
        public string? DisplayName;
    }

    private sealed class RawNode
    {
        public JsonObject Json = new();
        public string Id = string.Empty;
        public string Type = "option";
        public string Code = string.Empty;
        public string Description = string.Empty;
        public string Category = "STR";
        public string Location = "F";
        public double X, Y;
        public bool Required, Universal, NoContainer;
        /// <summary>Node role key: "choice" / "drawing" / "fixed" (see <see cref="NodeRole"/>).</summary>
        public string Role = RoleChoice;
        public List<RawValue> Values = new();
    }

    private sealed class RawGroup
    {
        public JsonObject Json = new();
        public string Id = string.Empty;
        public string Code = string.Empty;
        public string Value = string.Empty;
        public string Description = string.Empty;
        public double X = 100, Y = 100, W = 400, H = 300;
    }

    internal sealed class RawEnd
    {
        public string NodeId = string.Empty;
        public int ValueIndex = -1;   // -1 == 'node' (or absent)
        public int PortIndex;
    }

    internal sealed class RawConn
    {
        public JsonObject Json = new();
        public string Id = string.Empty;
        public string Type = "default";
        public bool Required;
        public RawEnd From = new();
        public RawEnd To = new();
        public HashSet<string> DisabledValues = new(StringComparer.Ordinal);
    }

    private sealed class RawGraph
    {
        public List<RawNode> Nodes = new();
        public List<RawGroup> Groups = new();
        public List<RawConn> Connections = new();
        public List<string> Warnings = new();
        public int NodeIdCounter = 1, GroupIdCounter = 1, ConnectionIdCounter = 1;
    }

    // -------------------------------------------------------------------------
    // Entry point
    // -------------------------------------------------------------------------

    public static GraphEditorVm Build(JsonObject? registry)
    {
        var vm = new GraphEditorVm { Registry = registry };
        if (registry == null)
        {
            vm.Summary = "No Logic Graph data in this model.";
            return vm;
        }

        var locations = ReadLocations(registry);
        var raw = new RawGraph();

        if (registry["GraphLayout"] is JsonObject layout
            && layout["nodes"] is JsonArray layoutNodes
            && layoutNodes.Count > 0)
        {
            LoadFromLayout(registry, layout, raw);
        }
        else
        {
            LoadDefaultLayout(registry, raw);
        }

        raw.Connections = CollapseToNodeLevel(raw);
        Materialise(raw, locations, vm);
        return vm;
    }

    // -------------------------------------------------------------------------
    // Step 1 — saved layout
    // -------------------------------------------------------------------------

    private static void LoadFromLayout(JsonObject registry, JsonObject layout, RawGraph raw)
    {
        var options = registry["Options"] as JsonObject;
        var subOptions = registry["SubOptions"] as JsonObject;

        foreach (var n in (layout["nodes"] as JsonArray) ?? new JsonArray())
        {
            if (n is not JsonObject src) continue;
            var o = (JsonObject)src.DeepClone();          // web: {...n}
            var node = new RawNode
            {
                Json = o,
                Id = Str(o, "id"),
                Type = Str(o, "type", "option"),
                Code = Str(o, "code"),
                Description = Str(o, "description"),
                Category = Str(o, "category", "STR"),
                Location = Str(o, "location", "F"),
                X = Dbl(o, "x"),
                Y = Dbl(o, "y"),
                Required = Bool(o, "required"),
                Universal = Bool(o, "universal"),
                NoContainer = Bool(o, "noContainer"),
                Role = NodeRole(Str(o, "role")),
                Values = NormalizeValues(o["values"]),
            };

            // Registry copy of NoContainer wins (Schema Viewer edits it there).
            // The web writes the boolean onto the node object, so do we.
            // Role and the values' DisplayName follow the same rule (absent
            // role = choice, so that key is removed rather than written).
            var reg = node.Type == "option" ? options?[node.Code] as JsonObject
                    : node.Type == "suboption" ? subOptions?[node.Code] as JsonObject
                    : null;
            if (reg != null)
            {
                node.NoContainer = Bool(reg, "NoContainer");
                o["noContainer"] = node.NoContainer;
                node.Role = NodeRole(Str(reg, "Role"));
                StampRole(o, node.Role);
                StampDisplayNames(o, node.Values, reg["OptionValues"] as JsonObject);
            }

            if (string.IsNullOrEmpty(node.Id))
            {
                raw.Warnings.Add($"Layout node '{node.Code}' has no id — skipped.");
                continue;
            }
            raw.Nodes.Add(node);
        }

        foreach (var g in (layout["groups"] as JsonArray) ?? new JsonArray())
        {
            if (g is not JsonObject src) continue;
            var o = (JsonObject)src.DeepClone();
            raw.Groups.Add(new RawGroup
            {
                Json = o,
                Id = Str(o, "id"),
                Code = Str(o, "code"),
                Value = Str(o, "value"),
                Description = Str(o, "description"),
                X = Dbl(o, "x", 100),
                Y = Dbl(o, "y", 100),
                W = Dbl(o, "width", 400),
                H = Dbl(o, "height", 300),
            });
        }

        foreach (var c in (layout["connections"] as JsonArray) ?? new JsonArray())
        {
            if (c is not JsonObject src) continue;
            raw.Connections.Add(ReadConn((JsonObject)src.DeepClone()));
        }

        raw.NodeIdCounter = Int(layout, "nodeIdCounter", 0) is var nc && nc != 0 ? nc : raw.Nodes.Count + 1;
        raw.GroupIdCounter = Int(layout, "groupIdCounter", 0) is var gc && gc != 0 ? gc : raw.Groups.Count + 1;
        raw.ConnectionIdCounter = Int(layout, "connectionIdCounter", 0) is var cc && cc != 0 ? cc : raw.Connections.Count + 1;
    }

    internal static RawConn ReadConn(JsonObject o)
    {
        var conn = new RawConn
        {
            Json = o,
            Id = Str(o, "id"),
            Type = Str(o, "type", "default"),
            Required = Bool(o, "required"),
            From = ReadEnd(o["from"]),
            To = ReadEnd(o["to"]),
        };
        if (o["disabledValues"] is JsonArray dv)
            foreach (var d in dv)
                if (d is JsonValue v && v.TryGetValue(out string? s) && s != null)
                    conn.DisabledValues.Add(s);
        return conn;
    }

    private static RawEnd ReadEnd(JsonNode? node)
    {
        var end = new RawEnd();
        if (node is not JsonObject o) return end;
        end.NodeId = Str(o, "nodeId");
        end.PortIndex = Int(o, "portIndex", 0);
        end.ValueIndex = -1;                                 // 'node' | absent
        if (o["valueIndex"] is JsonValue v)
        {
            if (v.TryGetValue(out int i)) end.ValueIndex = i;
            else if (v.TryGetValue(out double d)) end.ValueIndex = (int)d;
            else if (v.TryGetValue(out string? s) && int.TryParse(s, out int parsed)) end.ValueIndex = parsed;
        }
        return end;
    }

    // -------------------------------------------------------------------------
    // Step 2 — default layout from the registry
    // -------------------------------------------------------------------------

    private static void LoadDefaultLayout(JsonObject registry, RawGraph raw)
    {
        var tempOptions = new List<RawNode>();
        var tempSubOptions = new List<RawNode>();

        if (registry["Options"] is JsonObject options)
        {
            foreach (var (code, node) in options)
            {
                if (node is not JsonObject opt) continue;
                var values = ValuesFromOptionValues(opt["OptionValues"]);
                tempOptions.Add(new RawNode
                {
                    Id = "option-" + code,
                    Type = "option",
                    Code = code,
                    Description = Str(opt, "Description"),
                    Category = Str(opt, "Category", "STR"),
                    Required = Bool(opt, "Required"),
                    NoContainer = Bool(opt, "NoContainer"),
                    Role = NodeRole(Str(opt, "Role")),
                    Location = Str(opt, "Location", "F"),
                    Values = values,
                    Json = new JsonObject
                    {
                        ["id"] = "option-" + code,
                        ["type"] = "option",
                        ["x"] = 0,
                        ["y"] = 0,
                        ["code"] = code,
                        ["description"] = Str(opt, "Description"),
                        ["category"] = Str(opt, "Category", "STR"),
                        ["required"] = Bool(opt, "Required"),
                        ["dependent"] = Bool(opt, "Dependent"),
                        ["noContainer"] = Bool(opt, "NoContainer"),
                        ["values"] = ValuesJson(values),
                    },
                });
                StampRole(tempOptions[^1].Json, tempOptions[^1].Role);
            }
        }

        if (registry["SubOptions"] is JsonObject subOptions)
        {
            foreach (var (code, node) in subOptions)
            {
                if (node is not JsonObject sub) continue;
                List<RawValue> values;
                if (Bool(sub, "Universal") && sub["OptionValues"] is JsonObject)
                {
                    values = ValuesFromOptionValues(sub["OptionValues"]);
                }
                else if (sub["ParentValues"] is JsonObject parentValues)
                {
                    var map = new Dictionary<string, RawValue>(StringComparer.Ordinal);
                    var order = new List<string>();
                    foreach (var (_, pv) in parentValues)
                        if (pv is JsonObject pvo)
                            foreach (var v in ValuesFromOptionValues(pvo["OptionValues"]))
                            {
                                if (!map.ContainsKey(v.Name)) order.Add(v.Name);
                                map[v.Name] = v;
                            }
                    values = order.Select(k => map[k]).ToList();
                }
                else
                {
                    values = ValuesFromOptionValues(sub["OptionValues"]);
                }

                tempSubOptions.Add(new RawNode
                {
                    Id = "suboption-" + code,
                    Type = "suboption",
                    Code = code,
                    Description = Str(sub, "Description"),
                    Category = Str(sub, "Category", "STR"),
                    Universal = Bool(sub, "Universal"),
                    Required = Bool(sub, "Required"),
                    NoContainer = Bool(sub, "NoContainer"),
                    Role = NodeRole(Str(sub, "Role")),
                    Location = Str(sub, "Location", "F"),
                    Values = values,
                    Json = new JsonObject
                    {
                        ["id"] = "suboption-" + code,
                        ["type"] = "suboption",
                        ["x"] = 0,
                        ["y"] = 0,
                        ["code"] = code,
                        ["description"] = Str(sub, "Description"),
                        ["category"] = Str(sub, "Category", "STR"),
                        ["universal"] = Bool(sub, "Universal"),
                        ["required"] = Bool(sub, "Required"),
                        ["dependent"] = Bool(sub, "Dependent"),
                        ["noContainer"] = Bool(sub, "NoContainer"),
                        ["values"] = ValuesJson(values),
                    },
                });
                StampRole(tempSubOptions[^1].Json, tempSubOptions[^1].Role);
            }
        }

        int groupCounter = 1;
        if (registry["Groups"] is JsonObject groups)
        {
            foreach (var (code, node) in groups)
            {
                if (node is not JsonObject grp) continue;
                string id = "group-" + groupCounter++;
                var g = new RawGroup
                {
                    Id = id,
                    Code = code,
                    Value = Str(grp, "Value"),
                    Description = Str(grp, "Description"),
                    X = Dbl(grp, "x", 100),
                    Y = Dbl(grp, "y", 100),
                    W = Dbl(grp, "width", 400),
                    H = Dbl(grp, "height", 300),
                };
                g.Json = new JsonObject
                {
                    ["id"] = id,
                    ["type"] = "group",
                    ["x"] = g.X,
                    ["y"] = g.Y,
                    ["width"] = g.W,
                    ["height"] = g.H,
                    ["code"] = code,
                    ["description"] = g.Description,
                    ["category"] = Str(grp, "Category", "STR"),
                    ["value"] = g.Value,
                    ["nodeIds"] = grp["ContainedOptions"]?.DeepClone() ?? new JsonArray(),
                    ["childGroupIds"] = grp["ContainedGroups"]?.DeepClone() ?? new JsonArray(),
                };
                raw.Groups.Add(g);
            }
        }

        tempOptions.Sort(CompareByCategory);
        tempSubOptions.Sort(CompareByCategory);

        double y = 50;
        foreach (var n in tempOptions)
        {
            n.X = 50; n.Y = y;
            n.Json["x"] = n.X; n.Json["y"] = n.Y;
            y += EstimateHeight(n) + 20;
            raw.Nodes.Add(n);
        }
        y = 50;
        foreach (var n in tempSubOptions)
        {
            n.X = 370; n.Y = y;
            n.Json["x"] = n.X; n.Json["y"] = n.Y;
            y += EstimateHeight(n) + 20;
            raw.Nodes.Add(n);
        }
        raw.NodeIdCounter = raw.Nodes.Count + 1;
        raw.GroupIdCounter = groupCounter;

        // Dependent connections from ParentValue(s): parent value → child node.
        var byCode = new Dictionary<string, RawNode>(StringComparer.Ordinal);
        foreach (var n in raw.Nodes) byCode[n.Code] = n;

        int connCounter = 1;
        foreach (string section in new[] { "Options", "SubOptions" })
        {
            if (registry[section] is not JsonObject opts) continue;
            foreach (var (code, node) in opts)
            {
                if (node is not JsonObject opt) continue;
                if (!byCode.TryGetValue(code, out var child)) continue;

                var parentSet = new List<string>();
                if (opt["OptionValues"] is JsonObject vals)
                {
                    foreach (var (_, vNode) in vals)
                    {
                        if (vNode is not JsonObject v) continue;
                        if (v["ParentValues"] is JsonArray pvs)
                        {
                            foreach (var pv in pvs)
                                if (pv is JsonValue pvv && pvv.TryGetValue(out string? s) && s != null && !parentSet.Contains(s))
                                    parentSet.Add(s);
                        }
                        else
                        {
                            string pv = Str(v, "ParentValue");
                            if (!string.IsNullOrEmpty(pv) && !parentSet.Contains(pv)) parentSet.Add(pv);
                        }
                    }
                }

                foreach (string pv in parentSet)
                {
                    int colon = pv.IndexOf(':');
                    if (colon < 0) continue;
                    string parentCode = pv[..colon];
                    string parentValueName = pv[(colon + 1)..];
                    if (!byCode.TryGetValue(parentCode, out var parent)) continue;
                    int idx = parent.Values.FindIndex(v => v.Name == parentValueName);
                    if (idx < 0) continue;
                    string id = "conn-" + connCounter++;
                    raw.Connections.Add(new RawConn
                    {
                        Id = id,
                        Type = "dependent",
                        From = new RawEnd { NodeId = parent.Id, ValueIndex = idx, PortIndex = 0 },
                        To = new RawEnd { NodeId = child.Id, ValueIndex = -1, PortIndex = 0 },
                        Json = new JsonObject
                        {
                            ["id"] = id,
                            ["type"] = "dependent",
                            ["required"] = false,
                            ["from"] = new JsonObject { ["nodeId"] = parent.Id, ["valueIndex"] = idx, ["portIndex"] = 0 },
                            ["to"] = new JsonObject { ["nodeId"] = child.Id, ["valueIndex"] = "node", ["portIndex"] = 0 },
                        },
                    });
                }
            }
        }
        raw.ConnectionIdCounter = connCounter;
    }

    private static JsonArray ValuesJson(List<RawValue> values)
    {
        var arr = new JsonArray();
        foreach (var v in values)
        {
            var o = new JsonObject { ["name"] = v.Name, ["outputPorts"] = v.OutputPorts, ["isBase"] = v.IsBase };
            if (v.DisplayName != null) o["displayName"] = v.DisplayName;
            arr.Add(o);
        }
        return arr;
    }

    private static List<RawValue> ValuesFromOptionValues(JsonNode? optionValues)
    {
        var list = new List<RawValue>();
        if (optionValues is not JsonObject vals) return list;
        foreach (var (name, data) in vals)
        {
            var o = data as JsonObject;
            list.Add(new RawValue
            {
                Name = name,
                OutputPorts = Math.Max(1, o == null ? 1 : Int(o, "OutputPorts", 1)),
                IsBase = o != null && Bool(o, "IsBase"),
                DisplayName = o == null ? null : CleanDisplayName(Str(o, "DisplayName")),
            });
        }
        return list;
    }

    private static string CategoryOf(RawNode node)
    {
        string? prefix = null;
        if (!string.IsNullOrEmpty(node.Code))
        {
            int dash = node.Code.IndexOf('-');
            prefix = (dash >= 0 ? node.Code[..dash] : node.Code).ToUpperInvariant();
        }
        if (prefix != null && ValidPrefixes.Contains(prefix)) return prefix;
        return string.IsNullOrEmpty(node.Category) ? "Other" : node.Category;
    }

    private static int CompareByCategory(RawNode a, RawNode b)
    {
        int ia = Array.IndexOf(CategoryOrder, CategoryOf(a));
        int ib = Array.IndexOf(CategoryOrder, CategoryOf(b));
        if (ia != ib) return ia.CompareTo(ib);
        return string.Compare(a.Code, b.Code, StringComparison.OrdinalIgnoreCase);
    }

    private static double EstimateHeight(RawNode n)
    {
        double h = 80;
        foreach (var v in n.Values)
            h += v.OutputPorts > 1 ? v.OutputPorts * 24 + 16 : 35;
        return h;
    }

    // -------------------------------------------------------------------------
    // Step 3 — collapse value→value dependents to value→node
    // -------------------------------------------------------------------------

    private static List<RawConn> CollapseToNodeLevel(RawGraph raw)
    {
        var result = new List<RawConn>();
        var groups = new Dictionary<string, List<RawConn>>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var c in raw.Connections)
        {
            if (c.Type != "dependent" || c.From.ValueIndex < 0 || c.To.ValueIndex < 0)
            {
                result.Add(c);
                continue;
            }
            string key = $"{c.From.NodeId}:{c.From.ValueIndex}->{c.To.NodeId}";
            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<RawConn>();
                groups[key] = list;
                order.Add(key);
            }
            list.Add(c);
        }

        var nodesById = new Dictionary<string, RawNode>(StringComparer.Ordinal);
        foreach (var n in raw.Nodes) nodesById.TryAdd(n.Id, n);

        foreach (string key in order)
        {
            var list = groups[key];
            var sample = list[0];
            int toValueCount = nodesById.TryGetValue(sample.To.NodeId, out var toNode) ? toNode.Values.Count : 0;
            if (toValueCount > 0 && list.Count >= toValueCount)
            {
                // Web: a NEW object {id, type, required, requiredValue, from, to}
                // (disabledValues is not carried — same as the web).
                var json = new JsonObject
                {
                    ["id"] = sample.Id,
                    ["type"] = "dependent",
                    ["required"] = sample.Required,
                };
                if (sample.Json.ContainsKey("requiredValue"))
                    json["requiredValue"] = sample.Json["requiredValue"]?.DeepClone();
                json["from"] = new JsonObject
                {
                    ["nodeId"] = sample.From.NodeId,
                    ["valueIndex"] = sample.From.ValueIndex,
                    ["portIndex"] = sample.From.PortIndex,
                };
                json["to"] = new JsonObject
                {
                    ["nodeId"] = sample.To.NodeId,
                    ["valueIndex"] = "node",
                    ["portIndex"] = 0,
                };
                result.Add(new RawConn
                {
                    Json = json,
                    Id = sample.Id,
                    Type = "dependent",
                    Required = sample.Required,
                    From = new RawEnd { NodeId = sample.From.NodeId, ValueIndex = sample.From.ValueIndex, PortIndex = sample.From.PortIndex },
                    To = new RawEnd { NodeId = sample.To.NodeId, ValueIndex = -1, PortIndex = 0 },
                });
            }
            else
            {
                result.AddRange(list);
            }
        }
        return result;
    }

    // -------------------------------------------------------------------------
    // Step 4 — view models + status pass
    // -------------------------------------------------------------------------

    private static void Materialise(RawGraph raw, Dictionary<string, string> locationNames, GraphEditorVm vm)
    {
        vm.Warnings.AddRange(raw.Warnings);
        vm.NodeIdCounter = raw.NodeIdCounter;
        vm.GroupIdCounter = raw.GroupIdCounter;
        vm.ConnectionIdCounter = raw.ConnectionIdCounter;
        foreach (var c in raw.Connections) vm.LayoutConnections.Add(c.Json);

        // Groups first (z-order).
        foreach (var g in raw.Groups)
        {
            var gv = new GraphGroupVm
            {
                Source = g.Json,
                Id = g.Id,
                Code = g.Code,
                Value = g.Value,
                Description = g.Description,
                Location = new Point(g.X, g.Y),
                GroupSize = new Size(Math.Max(60, g.W), Math.Max(40, g.H)),
            };
            vm.Groups.Add(gv);
            vm.Items.Add(gv);
        }

        var nodes = new Dictionary<string, GraphNodeVm>(StringComparer.Ordinal);
        var ordered = new List<GraphNodeVm>();
        foreach (var n in raw.Nodes)
        {
            if (nodes.ContainsKey(n.Id))
            {
                vm.Warnings.Add($"Duplicate node id '{n.Id}' ({n.Code}) — second copy skipped.");
                continue;
            }
            var nv = new GraphNodeVm
            {
                Source = n.Json,
                Id = n.Id,
                Code = n.Code,
                Description = n.Description,
                Category = n.Category,
                IsSubOption = n.Type == "suboption",
                Universal = n.Universal,
                Required = n.Required,
                NoContainer = n.NoContainer,
                Role = n.Role,
                LocationCode = LocationCodes.Contains(n.Location) ? n.Location : "F",
                Location = new Point(n.X, n.Y),
            };
            for (int i = 0; i < n.Values.Count; i++)
            {
                var rv = n.Values[i];
                var vv = new GraphValueVm(nv, i, rv.Name) { IsBase = rv.IsBase, DisplayName = rv.DisplayName };
                for (int p = 0; p < Math.Max(1, rv.InputPorts); p++)
                    vv.Inputs.Add(new GraphPortVm(nv, true, i, p));
                for (int p = 0; p < Math.Max(1, rv.OutputPorts); p++)
                    vv.Outputs.Add(new GraphPortVm(nv, false, i, p));
                nv.Values.Add(vv);
            }
            nodes[n.Id] = nv;
            ordered.Add(nv);
        }

        // Incoming-connection status (web: getNodeConnectionStatus / getValueConnectionStatus / getDisabledValuesForNode).
        foreach (var c in raw.Connections)
        {
            if (!nodes.TryGetValue(c.To.NodeId, out var target)) continue;
            bool dep = c.Type == "dependent", and = c.Type == "and", or = c.Type == "or";
            target.IsDependent |= dep;
            target.HasAnd |= and;
            target.HasOr |= or;
            foreach (var v in target.Values)
            {
                bool hits = c.To.ValueIndex < 0 || c.To.ValueIndex == v.Index;
                if (!hits) continue;
                v.IsDependent |= dep;
                v.HasAnd |= and;
                v.HasOr |= or;
            }
            if (dep && c.DisabledValues.Count > 0)
                foreach (var v in target.Values)
                    if (c.DisabledValues.Contains(v.Name)) v.IsDisabled = true;
        }

        // Port tones (web: portColorClass / nodePortColor).
        foreach (var nv in ordered)
        {
            PortTone typeTone = nv.IsSubOption ? PortTone.SubOption : PortTone.Option;
            PortTone nodeTone = nv.Required ? PortTone.Required
                              : nv.HasAnd || nv.HasOr ? PortTone.Logic
                              : nv.IsDependent ? PortTone.Dependent : typeTone;
            nv.NodeInput.Tone = nodeTone;
            nv.NodeOutput.Tone = nodeTone;
            foreach (var v in nv.Values)
            {
                PortTone tone = nv.Required ? PortTone.Required
                              : v.HasAnd || v.HasOr ? PortTone.Logic
                              : v.IsDependent ? PortTone.Dependent : typeTone;
                foreach (var p in v.Inputs) p.Tone = tone;
                foreach (var p in v.Outputs) p.Tone = tone;
            }
        }

        // Effective (inherited) location.
        var depParents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var c in raw.Connections)
        {
            if (c.Type != "dependent") continue;
            if (!depParents.TryGetValue(c.To.NodeId, out var list)) depParents[c.To.NodeId] = list = new List<string>();
            list.Add(c.From.NodeId);
        }
        foreach (var nv in ordered)
        {
            var info = GraphLocation.Resolve(nv.Id,
                id => nodes.TryGetValue(id, out var x) ? (x.LocationCode, x.Code) : null,
                id => depParents.TryGetValue(id, out var p) ? p : Array.Empty<string>(),
                new HashSet<string>(StringComparer.Ordinal));
            nv.EffectiveLocation = info.Location;
            string name = locationNames.TryGetValue(info.Location, out var ln) ? ln : info.Location;
            nv.LocationName = name;
            nv.LocationLetter = string.IsNullOrEmpty(name) ? info.Location : name[..1].ToUpperInvariant();
            nv.LocationInherited = info.Inherited;
            nv.LocationConflict = info.Conflict;
            nv.LocationTooltip = info.Inherited ? $"Location: {name} — inherited from {info.SourceCode}"
                               : info.Conflict ? $"Location: {name} — parents disagree, set explicitly"
                               : $"Location: {name} ({info.Location})";
        }

        // Connections → port VMs.
        foreach (var c in raw.Connections)
        {
            if (!nodes.TryGetValue(c.From.NodeId, out var from))
            {
                vm.Warnings.Add($"Connection {c.Id}: unknown source node '{c.From.NodeId}' — not drawn.");
                continue;
            }
            if (!nodes.TryGetValue(c.To.NodeId, out var to))
            {
                vm.Warnings.Add($"Connection {c.Id}: unknown target node '{c.To.NodeId}' — not drawn.");
                continue;
            }
            var src = ResolvePort(from, c.From, isInput: false);
            var dst = ResolvePort(to, c.To, isInput: true);
            if (src == null || dst == null)
            {
                vm.Warnings.Add($"Connection {c.Id}: {from.Code} → {to.Code} references a value that no longer exists — not drawn.");
                continue;
            }
            var kind = c.Type switch
            {
                "and" => ConnectionKind.And,
                "or" => ConnectionKind.Or,
                "dependent" => ConnectionKind.Dependent,
                _ => ConnectionKind.Default,
            };
            vm.Connections.Add(new GraphConnectionVm(c.Json, c.Id, src, dst, kind, c.Required));
        }

        foreach (var nv in ordered)
        {
            vm.Nodes.Add(nv);
            vm.Items.Add(nv);
        }

        vm.Summary = $"{vm.Nodes.Count} node(s) · {vm.Connections.Count} connection(s) · {vm.Groups.Count} group(s)";
    }

    /// <summary>Web: the port lookup falls back to port 0 of the value when the
    /// stored portIndex no longer exists; a missing value is a skipped connection.</summary>
    private static GraphPortVm? ResolvePort(GraphNodeVm node, RawEnd end, bool isInput)
    {
        if (end.ValueIndex < 0) return isInput ? node.NodeInput : node.NodeOutput;
        if (end.ValueIndex >= node.Values.Count) return null;
        var ports = isInput ? node.Values[end.ValueIndex].Inputs : node.Values[end.ValueIndex].Outputs;
        if (ports.Count == 0) return null;
        return end.PortIndex >= 0 && end.PortIndex < ports.Count ? ports[end.PortIndex] : ports[0];
    }

    // -------------------------------------------------------------------------
    // Helpers (shared with the writer)
    // -------------------------------------------------------------------------

    internal static Dictionary<string, string> ReadLocations(JsonObject registry)
    {
        var names = new Dictionary<string, string>(DefaultLocationNames, StringComparer.Ordinal);
        if (registry["Locations"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject o) continue;
                string code = Str(o, "Code");
                string name = Str(o, "DisplayName");
                if (!string.IsNullOrEmpty(code) && !string.IsNullOrWhiteSpace(name))
                    names[code] = name;
            }
        }
        return names;
    }

    /// <summary>Web normalizeValues: a value is either a bare string or
    /// {name, outputPorts, inputPorts, isBase}.</summary>
    internal static List<RawValue> NormalizeValues(JsonNode? values)
    {
        var list = new List<RawValue>();
        if (values is not JsonArray arr) return list;
        foreach (var v in arr)
        {
            if (v is JsonValue jv && jv.TryGetValue(out string? s))
            {
                list.Add(new RawValue { Name = s ?? string.Empty });
            }
            else if (v is JsonObject o)
            {
                list.Add(new RawValue
                {
                    Name = Str(o, "name"),
                    OutputPorts = Math.Max(1, Int(o, "outputPorts", 1)),
                    InputPorts = Math.Max(1, Int(o, "inputPorts", 1)),
                    IsBase = Bool(o, "isBase"),
                    DisplayName = CleanDisplayName(Str(o, "displayName")),
                });
            }
        }
        return list;
    }

    // -------------------------------------------------------------------------
    // Option role + display names (introduced with the option-SVG format v3)
    // -------------------------------------------------------------------------

    /// <summary>Node-object role keys (GraphLayout.nodes[i].role; absent = choice).
    /// The registry stores OptionRoles' capitalised names ("Drawing" / "Fixed",
    /// nothing for Choice) — see <see cref="RegistryRole"/>.</summary>
    internal const string RoleChoice = "choice", RoleDrawing = "drawing", RoleFixed = "fixed";

    /// <summary>Any stored spelling (node "drawing", registry "Drawing", blank,
    /// unknown) → the node key, through Core's OptionRoles so every tool agrees.</summary>
    internal static string NodeRole(string? stored) => OptionRoles.Normalize(stored) switch
    {
        OptionRoles.Drawing => RoleDrawing,
        OptionRoles.Fixed => RoleFixed,
        _ => RoleChoice,
    };

    /// <summary>Node key → the registry's Role value; null for Choice (key omitted).</summary>
    internal static string? RegistryRole(string? nodeRole) => NodeRole(nodeRole) switch
    {
        RoleDrawing => OptionRoles.Drawing,
        RoleFixed => OptionRoles.Fixed,
        _ => null,
    };

    /// <summary>Writes the role onto a node object: "drawing" / "fixed", or no key for choice.</summary>
    internal static void StampRole(JsonObject node, string? role)
    {
        role = NodeRole(role);
        if (role == RoleChoice) node.Remove("role");
        else node["role"] = role;
    }

    /// <summary>Blank / whitespace → null, else trimmed.</summary>
    internal static string? CleanDisplayName(string? name)
        => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    /// <summary>Registry wins for display names: every layout value that has an
    /// entry in the registry option's OptionValues takes that entry's
    /// DisplayName (or loses its own when the registry has none). A bare-string
    /// value that gains a name is promoted to the object form.</summary>
    private static void StampDisplayNames(JsonObject node, List<RawValue> values, JsonObject? registryValues)
    {
        if (registryValues == null || node["values"] is not JsonArray arr) return;
        // vi walks `values` the way NormalizeValues built it (strings and objects only).
        for (int i = 0, vi = 0; i < arr.Count && vi < values.Count; i++)
        {
            bool isString = arr[i] is JsonValue jv && jv.TryGetValue(out string? _);
            if (!isString && arr[i] is not JsonObject) continue;
            var value = values[vi++];
            if (registryValues[value.Name] is not JsonObject rv) continue;
            string? name = CleanDisplayName(Str(rv, "DisplayName"));
            value.DisplayName = name;
            if (arr[i] is JsonObject vo)
            {
                if (name == null) vo.Remove("displayName");
                else vo["displayName"] = name;
            }
            else if (name != null)
            {
                arr[i] = new JsonObject { ["name"] = value.Name, ["outputPorts"] = 1, ["displayName"] = name };
            }
        }
    }

    internal static string Str(JsonObject o, string key, string fallback = "")
    {
        if (o[key] is JsonValue v)
        {
            if (v.TryGetValue(out string? s)) return s ?? fallback;
            if (v.TryGetValue(out JsonElement el))
                return el.ValueKind == JsonValueKind.String ? el.GetString() ?? fallback : el.ToString();
            return v.ToString();
        }
        return fallback;
    }

    internal static bool Bool(JsonObject o, string key)
    {
        if (o[key] is JsonValue v)
        {
            if (v.TryGetValue(out bool b)) return b;
            if (v.TryGetValue(out string? s)) return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
            if (v.TryGetValue(out JsonElement el)) return el.ValueKind == JsonValueKind.True;
        }
        return false;
    }

    internal static double Dbl(JsonObject o, string key, double fallback = 0)
    {
        if (o[key] is JsonValue v)
        {
            if (v.TryGetValue(out double d) && double.IsFinite(d)) return d;
            if (v.TryGetValue(out string? s) && double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double p)) return p;
        }
        return fallback;
    }

    internal static int Int(JsonObject o, string key, int fallback)
    {
        if (o[key] is JsonValue v)
        {
            if (v.TryGetValue(out int i)) return i;
            if (v.TryGetValue(out double d) && double.IsFinite(d)) return (int)d;
            if (v.TryGetValue(out string? s) && int.TryParse(s, out int p)) return p;
        }
        return fallback;
    }
}

/// <summary>Web resolveEffectiveLocation, parameterised over the node lookup
/// so the reader (collapsed connections) and the writer (expanded
/// connections) share one implementation.</summary>
internal static class GraphLocation
{
    internal readonly record struct Info(string Location, bool Inherited, bool Conflict, string? SourceCode);

    /// <param name="node">id → (own location code, node code), null when unknown.</param>
    /// <param name="dependentParents">id → source node ids of its dependent connections (in connection order).</param>
    public static Info Resolve(string nodeId,
                               Func<string, (string LocationCode, string Code)?> node,
                               Func<string, IReadOnlyList<string>> dependentParents,
                               HashSet<string> visited)
    {
        var self = node(nodeId);
        if (self == null) return new Info("F", false, false, null);

        string ownCode = GraphRegistryReader.LocationCodes.Contains(self.Value.LocationCode) ? self.Value.LocationCode : "F";
        var own = new Info(ownCode, false, false, null);
        if (!visited.Add(nodeId)) return own;                       // cycle → own value

        var parents = dependentParents(nodeId);
        if (parents.Count == 0) return own;

        var parentLocs = new List<(string Loc, string Code)>();
        foreach (string pid in parents)
        {
            var parent = node(pid);
            if (parent == null) continue;
            var info = Resolve(pid, node, dependentParents, visited);
            parentLocs.Add((info.Location, parent.Value.Code));
        }
        if (parentLocs.Count == 0) return own;

        var unique = parentLocs.Select(p => p.Loc).Distinct().ToList();
        if (unique.Count == 1)
            return new Info(parentLocs[0].Loc, true, false, parentLocs[0].Code);

        return new Info(ownCode, false, true, null);
    }
}
