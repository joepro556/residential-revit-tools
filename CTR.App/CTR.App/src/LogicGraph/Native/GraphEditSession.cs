// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — edit session (undo / redo / ops)
// =============================================================================
// Owns the live GraphEditorVm and its history. EVERY edit is a mutation of the
// working JSON (the VMs' Source objects / LayoutConnections) followed by
// Commit(): the whole registry is re-exported through GraphRegistryWriter,
// snapshotted as the new state and the VM is REBUILT from it through
// GraphRegistryReader. So:
//   - status flags, port tones, inherited locations… always recompute the
//     same way they do on load (no incremental-update bugs);
//   - undo / redo are plain snapshot swaps (Ctrl+Z / Ctrl+Y);
//   - what Save writes is exactly the current snapshot, and the snapshot is
//     produced by the writer that is verified against the web export.
// Node/group MOVES (and group resizes) commit without a rebuild.
//
// Ops mirror option_graph_editor.js function for function:
//   3a  Connect / RemoveConnection / RemoveConnectionsAtPort / SetConnectionKind
//   3b  AddNode / DuplicateNodes / DuplicateBelow / DeleteNodes / ToggleRequired /
//       BumpLocation / AddPort / RemovePort / ApplyNodeEdit / AddGroup /
//       GroupNodes / DeleteGroups / ApplyGroupEdit / SetCategories / SetLocations
//   v3  ImportDisplayNames (no web counterpart: buyer-facing value names from a
//       Chorus CSV; the role + display-name fields ride ApplyNodeEdit)
// =============================================================================

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.App.LogicGraph.Native;

internal sealed class GraphEditSession
{
    private readonly Stack<string> _undo = new();
    private readonly Stack<string> _redo = new();
    private string _current;
    private string _saved;

    public GraphEditorVm Vm { get; private set; }

    /// <summary>The VM was rebuilt (after an edit, undo or redo) — rebind the DataContext.</summary>
    public event Action<GraphEditorVm>? VmReplaced;

    /// <summary>User feedback (message, isError) — the web editor's toasts.</summary>
    public event Action<string, bool>? Status;

    /// <summary>Dirty / undo / redo availability changed.</summary>
    public event Action? StateChanged;

    public GraphEditSession(JsonObject? registry)
    {
        Vm = GraphRegistryReader.Build(registry);
        Wire(Vm);
        _current = Serialize(Vm);
        _saved = _current;
        UnstoredConditions = CountConditionDrift(registry, Export());
    }

    /// <summary>
    /// Drawing values whose Conditions — recomputed from the wires on every
    /// save — differ from the copy stored in the model when it was loaded
    /// (e.g. a Role set in the Schema Viewer, which cannot compute them). The
    /// Solver and the SVG export read the stored copy, so the panel offers a
    /// Save when this is non-zero.
    /// </summary>
    public int UnstoredConditions { get; }

    private static int CountConditionDrift(JsonObject? stored, JsonObject export)
    {
        if (stored == null) return 0;
        int drift = 0;
        foreach (var section in new[] { "Options", "SubOptions" })
        {
            if (export[section] is not JsonObject options) continue;
            foreach (var (code, optNode) in options)
            {
                if (optNode?["OptionValues"] is not JsonObject values) continue;
                foreach (var (name, valNode) in values)
                {
                    string now = valNode?["Conditions"]?.ToCompactJson() ?? "null";
                    string was = stored[section]?[code]?["OptionValues"]?[name]?["Conditions"]?.ToCompactJson() ?? "null";
                    if (!string.Equals(now, was, StringComparison.Ordinal)) drift++;
                }
            }
        }
        return drift;
    }

    public bool IsDirty => !string.Equals(_current, _saved, StringComparison.Ordinal);
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>The registry to write: the current snapshot's four sections.</summary>
    public JsonObject Export() => GraphRegistryWriter.Export(Vm);

    /// <summary>The whole current registry (loaded blob + the four graph
    /// sections + native catalogue edits) — what Export JSON writes to disk.</summary>
    public JsonObject ExportFull()
        => GraphRegistryWriter.MergeIntoStored(Vm.Registry, GraphRegistryWriter.Export(Vm), Vm.Registry);

    /// <summary>Web checkForDuplicates: node codes used more than once.</summary>
    public List<(string Code, int Count)> DuplicateCodes()
        => Vm.Nodes.GroupBy(n => n.Code, StringComparer.Ordinal)
                   .Where(g => g.Count() > 1)
                   .Select(g => (g.Key, g.Count()))
                   .ToList();

    /// <summary>A graph that came from a file / a cleared canvas differs from
    /// the model even before any edit — make Save available.</summary>
    public void ForceDirty()
    {
        _saved = string.Empty;
        StateChanged?.Invoke();
    }

    /// <summary>After a successful save: what's stored now is the baseline.</summary>
    public void MarkSaved(JsonObject storedNow)
    {
        Vm.Registry = storedNow;
        _current = Serialize(Vm);
        _saved = _current;
        StateChanged?.Invoke();
    }

    // -------------------------------------------------------------------------
    // History
    // -------------------------------------------------------------------------

    /// <summary>Node / group drags and group resizes: the VM already reflects
    /// the change, only the snapshot moves (no rebuild, selection and anchors
    /// stay put).</summary>
    public void CommitMoves()
    {
        string next = Serialize(Vm);
        if (string.Equals(next, _current, StringComparison.Ordinal)) return;
        _undo.Push(_current);
        _redo.Clear();
        _current = next;
        StateChanged?.Invoke();
    }

    private void Commit(IEnumerable<string>? selectNodes = null, IEnumerable<string>? selectGroups = null)
    {
        string next = Serialize(Vm);
        _undo.Push(_current);
        _redo.Clear();
        Rebuild(next, selectNodes, selectGroups);
    }

    public void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Push(_current);
        Rebuild(_undo.Pop());
        Status?.Invoke("Undo", false);
    }

    public void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(_current);
        Rebuild(_redo.Pop());
        Status?.Invoke("Redo", false);
    }

    private void Rebuild(string state, IEnumerable<string>? selectNodes = null, IEnumerable<string>? selectGroups = null)
    {
        _current = state;

        var selectedNodes = selectNodes != null
            ? new HashSet<string>(selectNodes, StringComparer.Ordinal)
            : Vm.Nodes.Where(n => n.IsSelected).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var selectedGroups = selectGroups != null
            ? new HashSet<string>(selectGroups, StringComparer.Ordinal)
            : selectNodes != null
                ? new HashSet<string>(StringComparer.Ordinal)
                : Vm.Groups.Where(g => g.IsSelected).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var selectedConns = selectNodes == null && selectGroups == null
            ? Vm.Connections.Where(c => c.IsSelected).Select(c => c.Id).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        bool flow = Vm.FlowAnimation;

        var registry = JsonNode.Parse(state) as JsonObject;
        var vm = GraphRegistryReader.Build(registry);
        vm.FlowAnimation = flow;
        Wire(vm);
        foreach (var n in vm.Nodes) if (selectedNodes.Contains(n.Id)) n.IsSelected = true;
        foreach (var g in vm.Groups) if (selectedGroups.Contains(g.Id)) g.IsSelected = true;
        foreach (var c in vm.Connections) if (selectedConns.Contains(c.Id)) c.IsSelected = true;

        Vm = vm;
        VmReplaced?.Invoke(vm);
        StateChanged?.Invoke();
    }

    private static string Serialize(GraphEditorVm vm)
        => GraphRegistryWriter.MergeIntoStored(vm.Registry, GraphRegistryWriter.Export(vm), vm.Registry).ToCompactJson();

    private void Wire(GraphEditorVm vm)
    {
        vm.PendingConnection = new GraphPendingConnectionVm(Connect);
        vm.DisconnectConnectorCommand = new GraphCommand(p => { if (p is GraphPortVm port) RemoveConnectionsAtPort(port); });
        vm.RemoveConnectionCommand = new GraphCommand(p => { if (p is GraphConnectionVm c) RemoveConnection(c); });
        vm.UndoCommand = new GraphCommand(_ => Undo(), _ => CanUndo);
        vm.RedoCommand = new GraphCommand(_ => Redo(), _ => CanRedo);
        foreach (var c in vm.Connections)
        {
            var conn = c;
            conn.SetKindCommand = new GraphCommand(p => SetConnectionKind(conn, p as string ?? "default"));
            conn.DeleteCommand = new GraphCommand(_ => RemoveConnection(conn));
        }
        foreach (var n in vm.Nodes)
        {
            var node = n;
            node.LocationUpCommand = new GraphCommand(_ => BumpLocation(node, 1), _ => !node.LocationInherited);
            node.LocationDownCommand = new GraphCommand(_ => BumpLocation(node, -1), _ => !node.LocationInherited);
            foreach (var v in node.Values)
            {
                var value = v;
                value.AddInputPortCommand = new GraphCommand(_ => AddPort(node, value.Index, input: true));
                value.RemoveInputPortCommand = new GraphCommand(_ => RemovePort(node, value.Index, input: true), _ => value.Inputs.Count > 1);
                value.AddOutputPortCommand = new GraphCommand(_ => AddPort(node, value.Index, input: false));
                value.RemoveOutputPortCommand = new GraphCommand(_ => RemovePort(node, value.Index, input: false), _ => value.Outputs.Count > 1);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Connection ops (pass 3a)
    // -------------------------------------------------------------------------

    /// <summary>Web onPortMouseUp: output → input on another node; a node-level
    /// output may not feed a value-level input; value → node-level auto-types
    /// as dependent (cycle-checked); an existing connection into the same
    /// input port is replaced.</summary>
    public void Connect(GraphPortVm source, GraphPortVm? target)
    {
        if (target == null) return;                                   // dropped in space
        if (source.IsInput == target.IsInput || source.IsInput)
        {
            if (!source.IsInput || target.IsInput) { Status?.Invoke("Connect an output port (right side) to an input port (left side).", true); return; }
            (source, target) = (target, source);                       // dragged input → output: flip
        }
        if (ReferenceEquals(source.Node, target.Node))
        {
            Status?.Invoke("A node cannot connect to itself.", true);
            return;
        }
        if (source.IsNodeLevel && !target.IsNodeLevel)
        {
            Status?.Invoke("Cannot connect node-level output to value-level input", true);
            return;
        }

        bool isValueToNode = !source.IsNodeLevel && target.IsNodeLevel;
        if (isValueToNode && WouldCreateNodeCycle(source.Node.Id, target.Node.Id))
        {
            Status?.Invoke("Cannot create dependent connection: would create a cycle", true);
            return;
        }

        var conn = new JsonObject
        {
            ["id"] = "conn-" + Vm.ConnectionIdCounter++,
            ["type"] = isValueToNode ? "dependent" : "default",
            ["from"] = End(source),
            ["to"] = End(target),
        };

        int existing = Vm.LayoutConnections.FindIndex(c =>
        {
            var rc = GraphRegistryReader.ReadConn(c);
            return rc.To.NodeId == target.Node.Id && rc.To.ValueIndex == target.ValueIndex && rc.To.PortIndex == target.PortIndex;
        });
        if (existing >= 0) Vm.LayoutConnections.RemoveAt(existing);

        Vm.LayoutConnections.Add(conn);
        Commit();
        Status?.Invoke(isValueToNode ? "Dependent connection created" : "Connection created", false);
    }

    private static JsonObject End(GraphPortVm p) => new()
    {
        ["nodeId"] = p.Node.Id,
        ["valueIndex"] = p.IsNodeLevel ? "node" : p.ValueIndex,
        ["portIndex"] = p.PortIndex,
    };

    public void RemoveConnection(GraphConnectionVm conn)
    {
        if (!Vm.LayoutConnections.Remove(conn.Source)) return;
        Commit();
        Status?.Invoke("Connection deleted", false);
    }

    public void RemoveSelectedConnections()
    {
        var selected = Vm.Connections.Where(c => c.IsSelected).ToList();
        if (selected.Count == 0) return;
        foreach (var c in selected) Vm.LayoutConnections.Remove(c.Source);
        Commit();
        Status?.Invoke(selected.Count == 1 ? "Connection deleted" : $"{selected.Count} connections deleted", false);
    }

    /// <summary>Nodify's connector Disconnect gesture (Alt+click / Delete on a
    /// focused port): every connection touching that port goes.</summary>
    public void RemoveConnectionsAtPort(GraphPortVm port)
    {
        int removed = Vm.LayoutConnections.RemoveAll(c =>
        {
            var rc = GraphRegistryReader.ReadConn(c);
            var end = port.IsInput ? rc.To : rc.From;
            return end.NodeId == port.Node.Id && end.ValueIndex == port.ValueIndex && end.PortIndex == port.PortIndex;
        });
        if (removed == 0) return;
        Commit();
        Status?.Invoke(removed == 1 ? "Connection deleted" : $"{removed} connections deleted", false);
    }

    /// <summary>Node menu "Disconnect All": every connection touching any of
    /// the nodes — value-level or node-level, incoming or outgoing — is removed.</summary>
    public void DisconnectNodes(IEnumerable<GraphNodeVm> nodes)
    {
        var ids = new HashSet<string>(nodes.Select(n => n.Id));
        if (ids.Count == 0) return;
        int removed = Vm.LayoutConnections.RemoveAll(c =>
        {
            var rc = GraphRegistryReader.ReadConn(c);
            return ids.Contains(rc.From.NodeId) || ids.Contains(rc.To.NodeId);
        });
        if (removed == 0) { Status?.Invoke("No connections on the selected node(s)", false); return; }
        Commit();
        Status?.Invoke(removed == 1 ? "Connection deleted" : $"{removed} connections deleted", false);
    }

    /// <summary>Web saveConnectionModal: switching TO dependent runs the
    /// value-level cycle check first.</summary>
    public void SetConnectionKind(GraphConnectionVm conn, string kind)
    {
        if (kind is not ("default" or "and" or "or" or "dependent")) return;
        if (conn.KindName == kind) return;

        var rc = GraphRegistryReader.ReadConn(conn.Source);
        if (kind == "dependent" && WouldCreateValueCycle(rc.From.NodeId, rc.From.ValueIndex, rc.To.NodeId, rc.To.ValueIndex))
        {
            Status?.Invoke("Cannot set as Dependent: would create a circular dependency", true);
            return;
        }

        conn.Source["type"] = kind;
        Commit();
        Status?.Invoke("Connection updated", false);
    }

    // -------------------------------------------------------------------------
    // Node ops (pass 3b)
    // -------------------------------------------------------------------------

    private const double NodeWidth = 280;

    /// <summary>Web addOptionNode / addSubOptionNode: a fresh node with two
    /// placeholder values, dropped at the first free slot near <paramref name="at"/>.</summary>
    public GraphNodeVm? AddNode(bool subOption, Point at)
    {
        var slot = FindFreePlacementSlot(at.X, at.Y);
        string type = subOption ? "suboption" : "option";
        string id = type + "-" + Vm.NodeIdCounter++;
        var node = new JsonObject
        {
            ["id"] = id,
            ["type"] = type,
            ["x"] = slot.X,
            ["y"] = slot.Y,
            ["code"] = subOption ? "NEW-SUBOPTION" : "NEW-OPTION",
            ["description"] = subOption ? "SubOption Description" : "Option Description",
            ["category"] = "STR",
        };
        if (subOption) node["universal"] = true;
        node["required"] = false;
        node["dependent"] = false;
        node["location"] = "F";
        node["values"] = new JsonArray(
            new JsonObject { ["name"] = "Value 1", ["outputPorts"] = 1 },
            new JsonObject { ["name"] = "Value 2", ["outputPorts"] = 1 });

        AppendNodeJson(node);
        Commit(selectNodes: new[] { id });
        Status?.Invoke(subOption ? "SubOption node added" : "Option node added", false);
        return Vm.Nodes.FirstOrDefault(n => n.Id == id);
    }

    /// <summary>The working node list lives in the VMs; a new node needs a VM
    /// placeholder so the next export sees it. The rebuild replaces it.</summary>
    private void AppendNodeJson(JsonObject node)
    {
        var stub = new GraphNodeVm
        {
            Source = node,
            Id = GraphRegistryReader.Str(node, "id"),
            Code = GraphRegistryReader.Str(node, "code"),
            IsSubOption = GraphRegistryReader.Str(node, "type") == "suboption",
            Location = new Point(GraphRegistryReader.Dbl(node, "x"), GraphRegistryReader.Dbl(node, "y")),
        };
        Vm.Nodes.Add(stub);
    }

    /// <summary>Web findFreePlacementSlot: snap to 10, step diagonally by 30
    /// until nothing sits within 40 px.</summary>
    private Point FindFreePlacementSlot(double baseX, double baseY)
    {
        const double snapTo = 10, step = 30, radius = 40;
        static double Snap(double v) => Math.Round(v / snapTo) * snapTo;
        for (int i = 0; i < 30; i++)
        {
            double x = Snap(baseX + i * step), y = Snap(baseY + i * step);
            bool hit = Vm.Nodes.Any(n => Math.Abs(n.Location.X - x) < radius && Math.Abs(n.Location.Y - y) < radius)
                    || Vm.Groups.Any(g => Math.Abs(g.Location.X - x) < radius && Math.Abs(g.Location.Y - y) < radius);
            if (!hit) return new Point(x, y);
        }
        return new Point(Snap(baseX), Snap(baseY));
    }

    /// <summary>Web duplicateSelectedNode (context menu): clone +30/+30 with
    /// "-COPY" appended, connections not copied.</summary>
    public void DuplicateNodes(IReadOnlyList<GraphNodeVm> nodes)
    {
        if (nodes.Count == 0) return;
        GraphRegistryWriter.SyncPositions(Vm);
        var ids = new List<string>();
        foreach (var orig in nodes)
        {
            var clone = (JsonObject)orig.Source.DeepClone();
            string id = (orig.IsSubOption ? "suboption" : "option") + "-" + Vm.NodeIdCounter++;
            clone["id"] = id;
            clone["x"] = GraphRegistryReader.Dbl(clone, "x") + 30;
            clone["y"] = GraphRegistryReader.Dbl(clone, "y") + 30;
            clone["code"] = GraphRegistryReader.Str(clone, "code") + "-COPY";
            AppendNodeJson(clone);
            ids.Add(id);
        }
        Commit(selectNodes: ids);
        Status?.Invoke(ids.Count > 1 ? $"{ids.Count} nodes duplicated" : "Node duplicated", false);
    }

    /// <summary>Web duplicateFromEditor: clone directly below with the next
    /// numbered code, sliding down while something already sits there.</summary>
    public GraphNodeVm? DuplicateBelow(GraphNodeVm orig)
    {
        GraphRegistryWriter.SyncPositions(Vm);
        var clone = (JsonObject)orig.Source.DeepClone();
        string id = (orig.IsSubOption ? "suboption" : "option") + "-" + Vm.NodeIdCounter++;
        clone["id"] = id;
        clone["code"] = NextNumberedCode(orig.Code);
        double x = orig.Location.X;
        double y = orig.Location.Y + EstimateNodeHeight(orig) + 30;
        int guard = 0;
        while (Vm.Nodes.Any(n => !ReferenceEquals(n, orig) && Math.Abs(n.Location.X - x) < NodeWidth && Math.Abs(n.Location.Y - y) < 40) && guard++ < 50)
            y += 40;
        clone["x"] = x;
        clone["y"] = y;
        AppendNodeJson(clone);
        Commit(selectNodes: new[] { id });
        Status?.Invoke("Saved — duplicated as " + GraphRegistryReader.Str(clone, "code"), false);
        return Vm.Nodes.FirstOrDefault(n => n.Id == id);
    }

    /// <summary>Web nextNumberedCode: "STR-ELEV" → "STR-ELEV2", "STR-ELEV2" → "STR-ELEV3" (next free).</summary>
    private string NextNumberedCode(string code)
    {
        var m = Regex.Match(code ?? string.Empty, @"^(.*?)(\d+)$");
        string baseCode = m.Success ? m.Groups[1].Value : (string.IsNullOrEmpty(code) ? "NODE" : code);
        int n = m.Success ? int.Parse(m.Groups[2].Value) + 1 : 2;
        var taken = Vm.Nodes.Select(x => x.Code.ToLowerInvariant()).ToHashSet();
        while (taken.Contains((baseCode + n).ToLowerInvariant())) n++;
        return baseCode + n;
    }

    /// <summary>Web estimateNodeHeight: the live height when rendered, else
    /// 80 + 35 per value (more for multi-port values).</summary>
    private static double EstimateNodeHeight(GraphNodeVm node)
    {
        if (node.Size.Height > 0) return node.Size.Height;
        double h = 80;
        foreach (var v in GraphRegistryReader.NormalizeValues(node.Source["values"]))
            h += v.OutputPorts > 1 ? v.OutputPorts * 24 + 16 : 35;
        return h;
    }

    /// <summary>Web deleteNode ×N: node, its connections, and its membership in groups.</summary>
    public void DeleteNodes(IEnumerable<GraphNodeVm> nodes)
    {
        var list = nodes.ToList();
        if (list.Count == 0) return;
        foreach (var node in list) RemoveNodeJson(node);
        Commit(selectNodes: Array.Empty<string>());
        Status?.Invoke(list.Count > 1 ? $"{list.Count} nodes deleted" : "Node deleted", false);
    }

    private void RemoveNodeJson(GraphNodeVm node)
    {
        Vm.Nodes.Remove(node);
        SetTreeRoots(TreeRoots().Where(r => r != node.Id));
        Vm.LayoutConnections.RemoveAll(c =>
        {
            var rc = GraphRegistryReader.ReadConn(c);
            return rc.From.NodeId == node.Id || rc.To.NodeId == node.Id;
        });
        foreach (var g in Vm.Groups)
        {
            if (g.Source["nodeIds"] is not JsonArray ids) continue;
            for (int i = ids.Count - 1; i >= 0; i--)
                if (ids[i] is JsonValue v && v.TryGetValue(out string? s) && s == node.Id) ids.RemoveAt(i);
        }
    }

    // -------------------------------------------------------------------------
    // Copy / paste (web copySelectedNodes / pasteNodes). The clipboard is
    // in-memory and process-wide (survives a reload, like the web's variable).
    // -------------------------------------------------------------------------

    private static List<JsonObject> _clipboardNodes = new();
    private static List<JsonObject> _clipboardConnections = new();

    public static bool HasClipboard => _clipboardNodes.Count > 0;

    /// <summary>Copies the nodes (deep clones) plus every connection whose
    /// both ends are among them, so pasted logic keeps its AND / OR / dependent
    /// state.</summary>
    public void CopyNodes(IReadOnlyList<GraphNodeVm> nodes)
    {
        if (nodes.Count == 0) { Status?.Invoke("No nodes selected to copy", true); return; }
        GraphRegistryWriter.SyncPositions(Vm);
        var ids = nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        _clipboardNodes = nodes.Select(n => (JsonObject)n.Source.DeepClone()).ToList();
        _clipboardConnections = Vm.LayoutConnections
            .Where(c => { var rc = GraphRegistryReader.ReadConn(c); return ids.Contains(rc.From.NodeId) && ids.Contains(rc.To.NodeId); })
            .Select(c => (JsonObject)c.DeepClone())
            .ToList();
        Status?.Invoke($"Copied {_clipboardNodes.Count} node(s) with {_clipboardConnections.Count} connection(s)", false);
    }

    /// <summary>Pastes the clipboard: new ids, +40 / +40, code + "-Copy",
    /// connections re-pointed at the new ids; the pasted nodes end up selected.
    /// Group membership is not copied (same as the web).</summary>
    public void Paste()
    {
        if (_clipboardNodes.Count == 0) { Status?.Invoke("Clipboard is empty", true); return; }
        var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var newIds = new List<string>();
        foreach (var orig in _clipboardNodes)
        {
            var node = (JsonObject)orig.DeepClone();
            string type = node["type"]?.GetValue<string>() == "suboption" ? "suboption" : "option";
            string oldId = orig["id"]?.GetValue<string>() ?? string.Empty;
            string newId = type + "-" + Vm.NodeIdCounter++;
            idMap[oldId] = newId;
            node["id"] = newId;
            node["x"] = GraphRegistryReader.Dbl(node, "x") + 40;
            node["y"] = GraphRegistryReader.Dbl(node, "y") + 40;
            node["code"] = (node["code"]?.GetValue<string>() ?? string.Empty) + "-Copy";
            AppendNodeJson(node);
            newIds.Add(newId);
        }
        foreach (var origConn in _clipboardConnections)
        {
            var conn = (JsonObject)origConn.DeepClone();
            var rc = GraphRegistryReader.ReadConn(conn);
            if (!idMap.TryGetValue(rc.From.NodeId, out var from) || !idMap.TryGetValue(rc.To.NodeId, out var to)) continue;
            conn["id"] = "conn-" + Vm.ConnectionIdCounter++;
            ((JsonObject)conn["from"]!)["nodeId"] = from;
            ((JsonObject)conn["to"]!)["nodeId"] = to;
            Vm.LayoutConnections.Add(conn);
        }
        // The pasted copies keep +40 offsets in the clipboard too, so a second paste lands further along (web: clipboard unchanged → same spot; we step).
        foreach (var orig in _clipboardNodes)
        {
            orig["x"] = GraphRegistryReader.Dbl(orig, "x") + 40;
            orig["y"] = GraphRegistryReader.Dbl(orig, "y") + 40;
        }
        Commit(selectNodes: newIds);
        Status?.Invoke($"Pasted {newIds.Count} node(s)", false);
    }

    /// <summary>Web deleteSelectedNode: a selected group wins, else the selected nodes.</summary>
    public void DeleteSelected()
    {
        var groups = Vm.Groups.Where(g => g.IsSelected).ToList();
        var nodes = Vm.Nodes.Where(n => n.IsSelected).ToList();
        if (groups.Count == 0 && nodes.Count == 0) return;
        foreach (var g in groups) Vm.Groups.Remove(g);
        foreach (var n in nodes) RemoveNodeJson(n);
        Commit(selectNodes: Array.Empty<string>());
        string what = groups.Count > 0 && nodes.Count == 0 ? (groups.Count > 1 ? $"{groups.Count} groups deleted" : "Group deleted")
                    : nodes.Count > 1 ? $"{nodes.Count} nodes deleted" : "Node deleted";
        Status?.Invoke(what, false);
    }

    /// <summary>Web toggleRequired (per node).</summary>
    public void ToggleRequired(IEnumerable<GraphNodeVm> nodes)
    {
        var list = nodes.ToList();
        if (list.Count == 0) return;
        bool nowRequired = !list[0].Required;
        foreach (var n in list) n.Source["required"] = nowRequired;
        Commit();
        Status?.Invoke(nowRequired ? "Marked as Required" : "Removed Required status", false);
    }

    // -------------------------------------------------------------------------
    // Location + ports (card controls)
    // -------------------------------------------------------------------------

    public static string CycleLocation(string current, int direction)
    {
        var codes = GraphRegistryReader.LocationCodes;
        int idx = Array.IndexOf(codes, current);
        if (idx < 0) idx = 0;
        return codes[((idx + direction) % codes.Length + codes.Length) % codes.Length];
    }

    /// <summary>Web bumpLocation: no-op while the location is inherited.</summary>
    public void BumpLocation(GraphNodeVm node, int direction)
    {
        if (node.LocationInherited) return;
        node.Source["location"] = CycleLocation(node.LocationCode, direction);
        Commit();
    }

    /// <summary>Web addInputPort / addOutputPort.</summary>
    public void AddPort(GraphNodeVm node, int valueIndex, bool input)
    {
        var value = ValueJson(node, valueIndex);
        if (value == null) return;
        string key = input ? "inputPorts" : "outputPorts";
        value[key] = Math.Max(1, GraphRegistryReader.Int(value, key, 1)) + 1;
        Commit();
    }

    /// <summary>Web removeInputPort / removeOutputPort: drops the LAST port and
    /// every connection on it.</summary>
    public void RemovePort(GraphNodeVm node, int valueIndex, bool input)
    {
        var value = ValueJson(node, valueIndex);
        if (value == null) return;
        string key = input ? "inputPorts" : "outputPorts";
        int current = Math.Max(1, GraphRegistryReader.Int(value, key, 1));
        if (current <= 1) return;
        int last = current - 1;
        Vm.LayoutConnections.RemoveAll(c =>
        {
            var rc = GraphRegistryReader.ReadConn(c);
            var end = input ? rc.To : rc.From;
            return end.NodeId == node.Id && end.ValueIndex == valueIndex && end.PortIndex == last;
        });
        value[key] = current - 1;
        Commit();
    }

    /// <summary>The value object at an index, promoting a bare-string value to
    /// the object form first (web: "Ensure value has proper structure").</summary>
    private static JsonObject? ValueJson(GraphNodeVm node, int valueIndex)
    {
        if (node.Source["values"] is not JsonArray values || valueIndex < 0 || valueIndex >= values.Count) return null;
        if (values[valueIndex] is JsonObject o) return o;
        string name = values[valueIndex] is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : "";
        var promoted = new JsonObject { ["name"] = name, ["outputPorts"] = 1, ["inputPorts"] = 1 };
        values[valueIndex] = promoted;
        return promoted;
    }

    // -------------------------------------------------------------------------
    // Edit flyout harvest
    // -------------------------------------------------------------------------

    /// <summary>Web applyNodeEditForm + saveModal. Values are rebuilt from the
    /// rows (blank names dropped); connections on removed values / removed
    /// output ports are dropped (by index, exactly as the web does); at most
    /// one base value. Unlike the web, a row that came from an existing value
    /// keeps that value's inputPorts (the web silently reset them to 1).</summary>
    public bool ApplyNodeEdit(GraphNodeVm node, NodeEditVm form)
    {
        if (!Vm.Nodes.Contains(node)) return false;
        var src = node.Source;

        string code = form.Code.Trim();
        src["code"] = code.Length > 0 ? code : node.Code;
        src["description"] = form.Description.Trim();
        src["category"] = form.Category;
        src["required"] = form.Required;
        src["noContainer"] = form.NoContainer;
        GraphRegistryReader.StampRole(src, form.RoleKey);
        if (!form.LocationLocked && GraphRegistryReader.LocationCodes.Contains(form.Location))
            src["location"] = form.Location;

        var rows = form.Values.Where(r => r.Name.Trim().Length > 0).ToList();

        // Value-level wires follow their value: each surviving row's original
        // index maps to its new one, and the wires of removed rows go. (The web
        // editor only cut wires past the new count, so removing a middle value
        // slid every later value's wires — and a Drawing's conditions — onto
        // its neighbour.)
        var newIndexOf = new Dictionary<int, int>();
        for (int idx = 0; idx < rows.Count; idx++)
            if (rows[idx].OriginalIndex is int original) newIndexOf[original] = idx;

        Vm.LayoutConnections.RemoveAll(c =>
        {
            var rc = GraphRegistryReader.ReadConn(c);
            return (rc.From.NodeId == node.Id && rc.From.ValueIndex >= 0 && !newIndexOf.ContainsKey(rc.From.ValueIndex))
                || (rc.To.NodeId == node.Id && rc.To.ValueIndex >= 0 && !newIndexOf.ContainsKey(rc.To.ValueIndex));
        });
        foreach (var c in Vm.LayoutConnections)
        {
            var rc = GraphRegistryReader.ReadConn(c);
            if (rc.From.NodeId == node.Id && rc.From.ValueIndex >= 0 && newIndexOf[rc.From.ValueIndex] != rc.From.ValueIndex
                && c["from"] is JsonObject from)
                from["valueIndex"] = newIndexOf[rc.From.ValueIndex];
            if (rc.To.NodeId == node.Id && rc.To.ValueIndex >= 0 && newIndexOf[rc.To.ValueIndex] != rc.To.ValueIndex
                && c["to"] is JsonObject to)
                to["valueIndex"] = newIndexOf[rc.To.ValueIndex];
        }
        for (int idx = 0; idx < rows.Count; idx++)
        {
            int ports = Math.Clamp(rows[idx].OutputPorts, 1, 10);
            int i = idx;
            Vm.LayoutConnections.RemoveAll(c =>
            {
                var rc = GraphRegistryReader.ReadConn(c);
                return rc.From.NodeId == node.Id && rc.From.ValueIndex == i && rc.From.PortIndex >= ports;
            });
        }

        int baseIdx = -1;
        if (form.IsBase && rows.Count > 0)
            baseIdx = form.BaseIndex >= 0 && form.BaseIndex < rows.Count ? form.BaseIndex : 0;

        var values = new JsonArray();
        for (int i = 0; i < rows.Count; i++)
        {
            var v = new JsonObject
            {
                ["name"] = rows[i].Name.Trim(),
                ["outputPorts"] = Math.Clamp(rows[i].OutputPorts, 1, 10),
            };
            if (rows[i].InputPorts > 1) v["inputPorts"] = rows[i].InputPorts;
            v["isBase"] = i == baseIdx;
            if (GraphRegistryReader.CleanDisplayName(rows[i].DisplayName) is string displayName) v["displayName"] = displayName;
            values.Add(v);
        }
        src["values"] = values;

        Commit(selectNodes: new[] { node.Id });
        Status?.Invoke("Node updated", false);
        return true;
    }

    // -------------------------------------------------------------------------
    // Display names from a CSV (format v3)
    // -------------------------------------------------------------------------

    /// <summary>Result of <see cref="ImportDisplayNames"/>.</summary>
    internal sealed record DisplayNameImport(int NamesSet, int Changed, int Unmatched, int Blank);

    /// <summary>Sets each graph value's display name from (Condition = "CODE:Value",
    /// Choice = name) rows: every node with that code (ordinal) and a value of that
    /// name takes the name, overwriting. Rows without a name are counted, not
    /// applied (a blank cell never wipes a name). ONE undoable commit — none when
    /// nothing actually changed.</summary>
    public DisplayNameImport ImportDisplayNames(IEnumerable<(string Condition, string Choice)> rows)
    {
        int set = 0, changed = 0, unmatched = 0, blank = 0;
        foreach (var (condition, choice) in rows)
        {
            string cond = (condition ?? string.Empty).Trim();
            if (cond.Length == 0) continue;
            int colon = cond.IndexOf(':');
            string code = colon > 0 ? cond[..colon] : cond;
            string valueName = colon > 0 ? cond[(colon + 1)..] : string.Empty;
            string? name = GraphRegistryReader.CleanDisplayName(choice);

            bool matched = false;
            foreach (var node in Vm.Nodes.Where(n => string.Equals(n.Code, code, StringComparison.Ordinal)).ToList())
            {
                var values = GraphRegistryReader.NormalizeValues(node.Source["values"]);
                for (int i = 0; i < values.Count; i++)
                {
                    if (!string.Equals(values[i].Name, valueName, StringComparison.Ordinal)) continue;
                    matched = true;
                    if (name == null) continue;
                    set++;
                    if (values[i].DisplayName == name) continue;
                    var json = ValueJson(node, i);
                    if (json == null) continue;
                    json["displayName"] = name;
                    changed++;
                }
            }
            if (!matched) unmatched++;
            else if (name == null) blank++;
        }
        if (changed > 0) Commit();
        return new DisplayNameImport(set, changed, unmatched, blank);
    }

    // -------------------------------------------------------------------------
    // Groups
    // -------------------------------------------------------------------------

    /// <summary>Web addGroupNode: an empty 400×300 group container.</summary>
    public GraphGroupVm? AddGroup(Point at)
    {
        var slot = FindFreePlacementSlot(at.X, at.Y);
        string id = "group-" + Vm.GroupIdCounter++;
        AppendGroupJson(new JsonObject
        {
            ["id"] = id,
            ["type"] = "group",
            ["x"] = slot.X,
            ["y"] = slot.Y,
            ["width"] = 400,
            ["height"] = 300,
            ["code"] = "NEW-GROUP",
            ["description"] = "Group Description",
            ["category"] = "STR",
            ["value"] = "Group Value",
            ["nodeIds"] = new JsonArray(),
            ["childGroupIds"] = new JsonArray(),
        });
        Commit(selectNodes: Array.Empty<string>(), selectGroups: new[] { id });
        Status?.Invoke("Group container added", false);
        return Vm.Groups.FirstOrDefault(g => g.Id == id);
    }

    /// <summary>Web groupSelectedNodes: a group sized to the nodes' bounding box (+20 px, +25 for the label).</summary>
    public GraphGroupVm? GroupNodes(IReadOnlyList<GraphNodeVm> nodes)
    {
        if (nodes.Count == 0) { Status?.Invoke("Select nodes to group first", true); return null; }
        GraphRegistryWriter.SyncPositions(Vm);
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var n in nodes)
        {
            double h = 80;
            foreach (var v in GraphRegistryReader.NormalizeValues(n.Source["values"]))
                h += v.OutputPorts > 1 ? v.OutputPorts * 24 + 16 : 35;
            minX = Math.Min(minX, n.Location.X);
            minY = Math.Min(minY, n.Location.Y);
            maxX = Math.Max(maxX, n.Location.X + NodeWidth);
            maxY = Math.Max(maxY, n.Location.Y + h);
        }
        const double padding = 20;
        string id = "group-" + Vm.GroupIdCounter++;
        AppendGroupJson(new JsonObject
        {
            ["id"] = id,
            ["type"] = "group",
            ["x"] = minX - padding,
            ["y"] = minY - padding,
            ["width"] = maxX - minX + padding * 2,
            ["height"] = maxY - minY + padding * 2 + 25,
            ["code"] = "NEW-GROUP",
            ["description"] = "",
            ["category"] = "STR",
            ["value"] = "",
            ["nodeIds"] = new JsonArray(nodes.Select(n => (JsonNode)n.Id).ToArray()),
            ["childGroupIds"] = new JsonArray(),
        });
        Commit(selectNodes: Array.Empty<string>(), selectGroups: new[] { id });
        Status?.Invoke($"Grouped {nodes.Count} node{(nodes.Count > 1 ? "s" : "")}", false);
        return Vm.Groups.FirstOrDefault(g => g.Id == id);
    }

    private void AppendGroupJson(JsonObject group)
    {
        Vm.Groups.Add(new GraphGroupVm
        {
            Source = group,
            Id = GraphRegistryReader.Str(group, "id"),
            Code = GraphRegistryReader.Str(group, "code"),
            Location = new Point(GraphRegistryReader.Dbl(group, "x"), GraphRegistryReader.Dbl(group, "y")),
            GroupSize = new Size(GraphRegistryReader.Dbl(group, "width", 400), GraphRegistryReader.Dbl(group, "height", 300)),
        });
    }

    /// <summary>Web deleteGroup / ungroup: the box goes, the nodes stay.</summary>
    public void DeleteGroups(IEnumerable<GraphGroupVm> groups)
    {
        var list = groups.ToList();
        if (list.Count == 0) return;
        foreach (var g in list) Vm.Groups.Remove(g);
        Commit(selectNodes: Array.Empty<string>());
        Status?.Invoke(list.Count > 1 ? $"{list.Count} groups removed" : "Group removed", false);
    }

    /// <summary>Web saveGroupModal.</summary>
    public bool ApplyGroupEdit(GraphGroupVm group, NodeEditVm form)
    {
        if (!Vm.Groups.Contains(group)) return false;
        string code = form.Code.Trim();
        group.Source["code"] = code.Length > 0 ? code : group.Code;
        group.Source["description"] = form.Description.Trim();
        group.Source["category"] = form.Category;
        group.Source["value"] = form.GroupValue.Trim();
        Commit(selectNodes: Array.Empty<string>(), selectGroups: new[] { group.Id });
        Status?.Invoke("Group updated", false);
        return true;
    }

    // -------------------------------------------------------------------------
    // Catalogues (registry.Categories / registry.Locations)
    // -------------------------------------------------------------------------
    // Logic Tree ops (pass 4) — each mirrors the web logic_tree.js function it
    // names. The tree is the same connection list seen as a hierarchy: a
    // "dependent" connection from a parent VALUE into a child NODE. Explicit
    // roots (nodes placed with no parent; web: localStorage 'ctr_tree_roots',
    // never saved) live in the registry as "TreeRoots" so they persist with the
    // model and ride through undo / redo like everything else.
    // -------------------------------------------------------------------------

    public IReadOnlyList<string> TreeRoots()
    {
        var list = new List<string>();
        if (Vm.Registry?["TreeRoots"] is JsonArray arr)
            foreach (var n in arr)
                if (n is JsonValue v && v.TryGetValue(out string? s) && s != null) list.Add(s);
        return list;
    }

    private void SetTreeRoots(IEnumerable<string> roots)
    {
        Vm.Registry ??= new JsonObject();
        var arr = new JsonArray();
        foreach (var r in roots.Distinct(StringComparer.Ordinal)) arr.Add(r);
        if (arr.Count == 0) Vm.Registry.Remove("TreeRoots");
        else Vm.Registry["TreeRoots"] = arr;
    }

    private GraphNodeVm? NodeById(string id) => Vm.Nodes.FirstOrDefault(n => n.Id == id);

    private IEnumerable<(JsonObject Json, GraphRegistryReader.RawConn Conn)> DependentConns()
    {
        foreach (var c in Vm.LayoutConnections)
        {
            var rc = GraphRegistryReader.ReadConn(c);
            if (rc.Type == "dependent") yield return (c, rc);
        }
    }

    /// <summary>Web getPlacedNodeIds ∪ explicit roots.</summary>
    public bool TreeIsPlaced(string nodeId)
    {
        if (TreeRoots().Contains(nodeId)) return true;
        foreach (var (_, rc) in DependentConns())
            if (rc.From.NodeId == nodeId || rc.To.NodeId == nodeId) return true;
        return false;
    }

    /// <summary>Web findParentConnection: exact value-level match, else the node-level one.</summary>
    public JsonObject? TreeFindParentConnection(string childId, string parentId, int parentVi)
    {
        JsonObject? nodeLevel = null;
        foreach (var (json, rc) in DependentConns())
        {
            if (rc.From.NodeId != parentId || rc.To.NodeId != childId) continue;
            if (rc.From.ValueIndex == parentVi) return json;
            if (rc.From.ValueIndex < 0) nodeLevel ??= json;
        }
        return nodeLevel;
    }

    /// <summary>Web wouldCreateCycle: walk UP from the parent through the FIRST
    /// incoming dependent connection of each node; reaching the child = cycle.</summary>
    private bool TreeWouldCreateCycle(string parentId, string childId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? current = parentId;
        while (current != null)
        {
            if (!visited.Add(current) || current == childId) return true;
            string? next = null;
            foreach (var (_, rc) in DependentConns())
                if (rc.To.NodeId == current) { next = rc.From.NodeId; break; }
            current = next;
        }
        return false;
    }

    /// <summary>Web addAsRoot (+ onAvailableClick's "already in the tree" guard).</summary>
    public bool TreeAddRoot(GraphNodeVm node)
    {
        if (TreeIsPlaced(node.Id)) { Status?.Invoke($"{node.Code} is already in the tree", true); return false; }
        SetTreeRoots(TreeRoots().Append(node.Id));
        Commit(selectNodes: new[] { node.Id });
        Status?.Invoke("Added as root node", false);
        return true;
    }

    /// <summary>Web addAsChild, with onAvailableClick's placement rule: an Option
    /// can be placed once (unless <paramref name="move"/> — a drag inside the
    /// tree re-parents it), a SubOption under any number of parents. Options
    /// lose their previous parent (one parent only); the child leaves the
    /// explicit roots; the new connection is value → node-level, dependent.</summary>
    public bool TreeAddChild(GraphNodeVm child, GraphNodeVm parent, int parentVi, bool move = false)
    {
        if (ReferenceEquals(child, parent)) { Status?.Invoke("A node cannot be its own child", true); return false; }
        if (parentVi < 0 || parentVi >= parent.Values.Count) { Status?.Invoke("Pick a parent value first", true); return false; }
        if (TreeWouldCreateCycle(parent.Id, child.Id)) { Status?.Invoke("Cannot add: would create circular dependency", true); return false; }
        bool already = DependentConns().Any(t => t.Conn.From.NodeId == parent.Id && t.Conn.From.ValueIndex == parentVi && t.Conn.To.NodeId == child.Id);
        if (already) { Status?.Invoke($"{child.Code} is already a child of this value", true); return false; }
        if (!child.IsSubOption && !move && TreeIsPlaced(child.Id))
        {
            Status?.Invoke($"{child.Code} is already placed. Convert to SubOption if you need to reuse it.", true);
            return false;
        }

        if (!child.IsSubOption)
            Vm.LayoutConnections.RemoveAll(c => { var rc = GraphRegistryReader.ReadConn(c); return rc.Type == "dependent" && rc.To.NodeId == child.Id; });
        SetTreeRoots(TreeRoots().Where(r => r != child.Id));
        Vm.LayoutConnections.Add(new JsonObject
        {
            ["id"] = "conn-" + Vm.ConnectionIdCounter++,
            ["type"] = "dependent",
            ["required"] = false,
            ["from"] = new JsonObject { ["nodeId"] = parent.Id, ["valueIndex"] = parentVi, ["portIndex"] = 0 },
            ["to"] = new JsonObject { ["nodeId"] = child.Id, ["valueIndex"] = "node", ["portIndex"] = 0 },
        });
        Commit(selectNodes: new[] { child.Id });
        Status?.Invoke($"Added {child.Code} as child", false);
        return true;
    }

    /// <summary>Web removeFromParent. DEVIATION: when the parent link is a
    /// node-level connection the web's filter matched nothing and silently did
    /// nothing; here that connection is removed (it is the link the user sees).</summary>
    public void TreeRemoveFromParent(GraphNodeVm child, string parentId, int parentVi)
    {
        int removed = Vm.LayoutConnections.RemoveAll(c =>
        {
            var rc = GraphRegistryReader.ReadConn(c);
            return rc.Type == "dependent" && rc.From.NodeId == parentId && rc.From.ValueIndex == parentVi && rc.To.NodeId == child.Id;
        });
        if (removed == 0)
            removed = Vm.LayoutConnections.RemoveAll(c =>
            {
                var rc = GraphRegistryReader.ReadConn(c);
                return rc.Type == "dependent" && rc.From.NodeId == parentId && rc.From.ValueIndex < 0 && rc.To.NodeId == child.Id;
            });
        if (removed == 0) return;

        bool stillHasParent = DependentConns().Any(t => t.Conn.To.NodeId == child.Id);
        if (!stillHasParent) OrphanChildrenToRoots(child.Id);
        Commit();
        Status?.Invoke("Removed from this parent", false);
    }

    /// <summary>Outgoing dependent connections go; their children become explicit roots.</summary>
    private void OrphanChildrenToRoots(string nodeId)
    {
        var orphans = new List<string>();
        Vm.LayoutConnections.RemoveAll(c =>
        {
            var rc = GraphRegistryReader.ReadConn(c);
            if (rc.Type != "dependent" || rc.From.NodeId != nodeId) return false;
            orphans.Add(rc.To.NodeId);
            return true;
        });
        if (orphans.Count > 0) SetTreeRoots(TreeRoots().Concat(orphans));
    }

    /// <summary>Web removeFromTree: incoming dependent links go, the node leaves
    /// the roots, its children become roots. The node itself stays in the graph.</summary>
    public void TreeRemove(GraphNodeVm node)
    {
        Vm.LayoutConnections.RemoveAll(c => { var rc = GraphRegistryReader.ReadConn(c); return rc.Type == "dependent" && rc.To.NodeId == node.Id; });
        SetTreeRoots(TreeRoots().Where(r => r != node.Id));
        OrphanChildrenToRoots(node.Id);
        Commit();
        Status?.Invoke("Removed from tree", false);
    }

    /// <summary>Web toggleConnectionRequired / selectRequiredValue. A node-level
    /// parent link is split into value-level links first (splitNodeLevelConnection)
    /// so each parent value has its own required state. <paramref name="on"/> false
    /// = optional again (the connection's target goes back to the node-level port).
    /// On with several values and no <paramref name="valueName"/>: returns FALSE
    /// so the caller can ask which value (the web's picker modal).</summary>
    public bool TreeSetRequired(GraphNodeVm child, string parentId, int parentVi, string? valueName, bool on)
    {
        var conn = TreeFindParentConnection(child.Id, parentId, parentVi);
        if (conn == null) return true;
        if (on && valueName == null)
        {
            // Decide BEFORE touching the JSON: the web split first and left the
            // split uncommitted when the picker was cancelled.
            if (child.Values.Count != 1) return false;
            valueName = child.Values[0].Name;
        }
        if (GraphRegistryReader.ReadConn(conn).From.ValueIndex < 0)
        {
            conn = TreeSplitNodeLevel(conn, parentVi);
            if (conn == null) return true;
        }
        var to = conn["to"] as JsonObject ?? new JsonObject();
        conn["to"] = to;

        if (!on)
        {
            conn["required"] = false;
            conn.Remove("requiredValue");
            if (conn["_origToValueIndex"] is JsonNode orig) { to["valueIndex"] = orig.DeepClone(); conn.Remove("_origToValueIndex"); }
            else to["valueIndex"] = "node";
            Commit();
            Status?.Invoke($"{child.Code} is now optional", false);
            return true;
        }

        conn["required"] = true;
        conn["requiredValue"] = valueName!;
        int vi = -1;
        for (int i = 0; i < child.Values.Count; i++) if (child.Values[i].Name == valueName) { vi = i; break; }
        if (vi >= 0)
        {
            if (to["valueIndex"] is JsonNode cur) conn["_origToValueIndex"] = cur.DeepClone();
            to["valueIndex"] = vi;
        }
        Commit();
        Status?.Invoke($"{child.Code}:{valueName} is now required", false);
        return true;
    }

    /// <summary>Web splitNodeLevelConnection: the node-level link becomes one
    /// value-level link per parent value (existing ones kept); returns the one
    /// for <paramref name="targetVi"/>.</summary>
    private JsonObject? TreeSplitNodeLevel(JsonObject nodeLevel, int targetVi)
    {
        var rc = GraphRegistryReader.ReadConn(nodeLevel);
        var parent = NodeById(rc.From.NodeId);
        if (parent == null) return null;
        Vm.LayoutConnections.Remove(nodeLevel);
        JsonObject? target = null;
        for (int i = 0; i < parent.Values.Count; i++)
        {
            int vi = i;
            var existing = Vm.LayoutConnections.FirstOrDefault(c =>
            {
                var x = GraphRegistryReader.ReadConn(c);
                return x.Type == "dependent" && x.From.NodeId == rc.From.NodeId && x.From.ValueIndex == vi && x.To.NodeId == rc.To.NodeId;
            });
            if (existing != null) { if (vi == targetVi) target = existing; continue; }
            var nc = new JsonObject
            {
                ["id"] = "conn-" + Vm.ConnectionIdCounter++,
                ["type"] = "dependent",
                ["required"] = false,
                ["from"] = new JsonObject { ["nodeId"] = rc.From.NodeId, ["valueIndex"] = vi, ["portIndex"] = 0 },
                ["to"] = new JsonObject { ["nodeId"] = rc.To.NodeId, ["valueIndex"] = nodeLevel["to"]?["valueIndex"]?.DeepClone() ?? "node", ["portIndex"] = 0 },
            };
            Vm.LayoutConnections.Add(nc);
            if (vi == targetVi) target = nc;
        }
        return target;
    }

    /// <summary>Web toggleValueDisabled: the child value is N/A under this parent value.</summary>
    public void TreeToggleValueDisabled(GraphNodeVm child, string valueName, string parentId, int parentVi)
    {
        var conn = TreeFindParentConnection(child.Id, parentId, parentVi);
        if (conn == null) return;
        if (conn["disabledValues"] is not JsonArray dv) { dv = new JsonArray(); conn["disabledValues"] = dv; }
        int idx = -1;
        for (int i = 0; i < dv.Count; i++)
            if (dv[i] is JsonValue v && v.TryGetValue(out string? s) && s == valueName) { idx = i; break; }
        if (idx < 0) { dv.Add(valueName); Status?.Invoke($"{valueName} marked as N/A", false); }
        else { dv.RemoveAt(idx); Status?.Invoke($"{valueName} re-enabled", false); }
        Commit();
    }

    // -------------------------------------------------------------------------

    public static readonly IReadOnlyList<CategoryDef> DefaultCategories = new[]
    {
        new CategoryDef { Code = "STR",   DisplayName = "Structural",  ZonePositionDx =  0, ZonePositionDy =  1 },
        new CategoryDef { Code = "CAB",   DisplayName = "Cabinetry",   ZonePositionDx =  1, ZonePositionDy =  1 },
        new CategoryDef { Code = "PLB",   DisplayName = "Plumbing",    ZonePositionDx =  1, ZonePositionDy =  0 },
        new CategoryDef { Code = "ELC",   DisplayName = "Electrical",  ZonePositionDx =  1, ZonePositionDy = -1 },
        new CategoryDef { Code = "HVC",   DisplayName = "HVAC",        ZonePositionDx =  0, ZonePositionDy = -1 },
        new CategoryDef { Code = "LVT",   DisplayName = "Low Voltage", ZonePositionDx = -1, ZonePositionDy = -1 },
        new CategoryDef { Code = "WIN",   DisplayName = "Windows",     ZonePositionDx = -1, ZonePositionDy =  0 },
        new CategoryDef { Code = "EXT",   DisplayName = "Exterior",    ZonePositionDx = -1, ZonePositionDy =  1 },
        new CategoryDef { Code = "Other", DisplayName = "Other",       ZonePositionDx =  0, ZonePositionDy =  2 },
    };

    public static readonly IReadOnlyList<LocationDef> DefaultLocations = new[]
    {
        new LocationDef { Code = "F", DisplayName = "Front" },
        new LocationDef { Code = "R", DisplayName = "Rear" },
        new LocationDef { Code = "G", DisplayName = "Garage" },
        new LocationDef { Code = "I", DisplayName = "Interior" },
    };

    /// <summary>Project catalogue when customised, else the defaults ("Other" always present).</summary>
    public IReadOnlyList<CategoryDef> Categories
    {
        get
        {
            var list = new List<CategoryDef>();
            if (Vm.Registry?["Categories"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is not JsonObject o) continue;
                    string code = GraphRegistryReader.Str(o, "Code");
                    if (code.Length == 0) continue;
                    list.Add(new CategoryDef
                    {
                        Code = code,
                        DisplayName = GraphRegistryReader.Str(o, "DisplayName", code),
                        ZonePositionDx = GraphRegistryReader.Int(o, "ZonePositionDx", 0),
                        ZonePositionDy = GraphRegistryReader.Int(o, "ZonePositionDy", 0),
                    });
                }
            }
            if (list.Count == 0) return DefaultCategories;
            if (!list.Any(c => c.Code == "Other")) list.Add(DefaultCategories[^1]);
            return list;
        }
    }

    public IReadOnlyList<LocationDef> Locations
    {
        get
        {
            var names = GraphRegistryReader.ReadLocations(Vm.Registry ?? new JsonObject());
            return DefaultLocations.Select(d => new LocationDef { Code = d.Code, DisplayName = names.TryGetValue(d.Code, out var n) ? n : d.DisplayName }).ToList();
        }
    }

    public string LocationName(string code)
        => Locations.FirstOrDefault(l => l.Code == code)?.DisplayName ?? code;

    /// <summary>Web saveCategoriesModal: codes non-empty and unique, "Other" ensured.</summary>
    public string? SetCategories(IEnumerable<CategoryDef> categories)
    {
        var cleaned = new List<CategoryDef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in categories)
        {
            string code = (c.Code ?? string.Empty).Trim();
            if (code.Length == 0) return "Every category needs a non-empty Code.";
            if (!seen.Add(code)) return $"Duplicate category code: \"{code}\".";
            cleaned.Add(new CategoryDef
            {
                Code = code,
                DisplayName = string.IsNullOrWhiteSpace(c.DisplayName) ? code : c.DisplayName.Trim(),
                ZonePositionDx = c.ZonePositionDx,
                ZonePositionDy = c.ZonePositionDy,
            });
        }
        if (!cleaned.Any(c => c.Code == "Other")) cleaned.Add(DefaultCategories[^1]);

        var registry = Vm.Registry ??= new JsonObject();
        registry["Categories"] = new JsonArray(cleaned.Select(c => (JsonNode)new JsonObject
        {
            ["Code"] = c.Code,
            ["DisplayName"] = c.DisplayName,
            ["ZonePositionDx"] = c.ZonePositionDx,
            ["ZonePositionDy"] = c.ZonePositionDy,
        }).ToArray());
        Commit();
        Status?.Invoke("Category catalogue updated", false);
        return null;
    }

    /// <summary>Web saveLocationsModal: every name non-empty with a distinct
    /// first letter; the key is dropped when the names equal the defaults.</summary>
    public string? SetLocations(IEnumerable<LocationDef> locations)
    {
        var byCode = locations.ToDictionary(l => l.Code, l => (l.DisplayName ?? string.Empty).Trim());
        var firsts = new HashSet<string>();
        var cleaned = new List<LocationDef>();
        foreach (var d in DefaultLocations)
        {
            string name = byCode.TryGetValue(d.Code, out var n) && n.Length > 0 ? n : string.Empty;
            if (name.Length == 0) return "Every location needs a name";
            if (!firsts.Add(name[..1].ToUpperInvariant())) return "Location names must start with different letters (the spinner shows the first letter)";
            cleaned.Add(new LocationDef { Code = d.Code, DisplayName = name });
        }

        var registry = Vm.Registry ??= new JsonObject();
        bool isDefault = cleaned.Zip(DefaultLocations).All(p => p.First.DisplayName == p.Second.DisplayName);
        if (isDefault) registry.Remove("Locations");
        else registry["Locations"] = new JsonArray(cleaned.Select(l => (JsonNode)new JsonObject { ["Code"] = l.Code, ["DisplayName"] = l.DisplayName }).ToArray());
        Commit();
        Status?.Invoke("Location names updated", false);
        return null;
    }

    // -------------------------------------------------------------------------
    // Cycle checks
    // -------------------------------------------------------------------------

    /// <summary>Node-level: would "source depends on … depends on target" close a
    /// loop? Walks the dependent parents of <paramref name="sourceNodeId"/>.
    /// (The web's creation-time check is a no-op due to an argument mix-up;
    /// this is the check it meant to do.)</summary>
    private bool WouldCreateNodeCycle(string sourceNodeId, string targetNodeId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(sourceNodeId);
        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            if (cur == targetNodeId) return true;
            if (!visited.Add(cur)) continue;
            foreach (var c in Vm.LayoutConnections)
            {
                var rc = GraphRegistryReader.ReadConn(c);
                if (rc.Type == "dependent" && rc.To.NodeId == cur) stack.Push(rc.From.NodeId);
            }
        }
        return false;
    }

    /// <summary>Web wouldCreateDependencyCycle(fromNodeId, fromValueIndex,
    /// toNodeId, toValueIndex): walk upward from the source value through
    /// dependent connections; reaching the target value (or revisiting) = cycle.</summary>
    private bool WouldCreateValueCycle(string fromNodeId, int fromVi, string toNodeId, int toVi)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string curNode = fromNodeId;
        int curVi = fromVi;
        while (true)
        {
            string key = curNode + ":" + curVi;
            if (!visited.Add(key)) return true;
            if (curNode == toNodeId && curVi == toVi) return true;

            GraphRegistryReader.RawConn? dep = null;
            foreach (var c in Vm.LayoutConnections)
            {
                var rc = GraphRegistryReader.ReadConn(c);
                if (rc.To.NodeId == curNode && rc.To.ValueIndex == curVi && rc.Type == "dependent") { dep = rc; break; }
            }
            if (dep == null) return false;
            curNode = dep.From.NodeId;
            curVi = dep.From.ValueIndex;
        }
    }
}
