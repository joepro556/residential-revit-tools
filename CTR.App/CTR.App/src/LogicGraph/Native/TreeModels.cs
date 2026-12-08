// =============================================================================
// CTR.App — Native Logic Tree (pass 4) — view models + builder
// =============================================================================
// The Logic Tree is the SAME graph shown as a hierarchy: a node's values are
// rows, and every node with a dependent connection INTO it from a parent
// value hangs under that value (web logic_tree.js renderTree / renderTreeNode
// / buildChildrenMap / getRootNodes). Nothing here owns data — every VM wraps
// the graph VM it was built from, so the census badges, statuses and node
// fields are the live ones, and every edit goes through GraphEditSession's
// Tree* ops, after which the session rebuilds and this tree is rebuilt too.
// =============================================================================

using System.Collections.ObjectModel;

namespace CTR.App.LogicGraph.Native;

/// <summary>Which parent value a tree node instance hangs under (a SubOption
/// can appear under several parents — one TreeNodeVm per appearance).</summary>
internal sealed class TreeParentContext
{
    public GraphNodeVm Node { get; init; } = null!;
    public int ValueIndex { get; init; }
    public string NodeId => Node.Id;
    public string ValueName => ValueIndex >= 0 && ValueIndex < Node.Values.Count ? Node.Values[ValueIndex].Name : "?";
    public string Label => Node.Code + " : " + ValueName;
}

/// <summary>One appearance of a graph node in the tree.</summary>
internal sealed class TreeNodeVm : GraphObservable
{
    public TreeNodeVm(GraphNodeVm graph, TreeParentContext? parent, string key)
    {
        Graph = graph; Parent = parent; Key = key;
    }

    public GraphNodeVm Graph { get; }
    public TreeParentContext? Parent { get; }
    /// <summary>"{parentId}:{vi}>{nodeId}" — stable across rebuilds (expansion memory).</summary>
    public string Key { get; }

    public string Id => Graph.Id;
    public string Code => Graph.Code;
    public string Description => Graph.Description;
    public bool HasDescription => Graph.Description.Length > 0;
    public bool Required => Graph.Required;
    public bool IsSubOption => Graph.IsSubOption;
    public string TypeBadge => Graph.IsSubOption ? "SUB" : "OPT";

    /// <summary>Dependent connections INTO this node (web parentCount).</summary>
    public int ParentCount { get; init; }
    public bool IsSharedSub => IsSubOption && ParentCount > 1;
    public string SharedTooltip => $"Shared across {ParentCount} parent values";
    public bool HasParent => Parent != null;
    /// <summary>Web: a shared SubOption under a parent offers "remove from this parent", everything else "remove from tree".</summary>
    public bool CanRemoveFromParent => IsSubOption && ParentCount > 1 && Parent != null;
    public string RemoveTooltip => CanRemoveFromParent ? "Remove from this parent" : "Remove from tree";

    /// <summary>The connection from Parent into this node is marked required (+ which value).</summary>
    public bool ConnRequired { get; init; }
    public string? ConnRequiredValue { get; init; }
    public string RequiredTooltip => ConnRequired ? "Click to make optional" : "Click to make required";

    public ObservableCollection<TreeValueVm> Values { get; } = new();

    private bool _isExpanded = true;
    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

/// <summary>One value row of a tree node, with the children hanging under it.</summary>
internal sealed class TreeValueVm : GraphObservable
{
    public TreeValueVm(GraphValueVm graph, TreeNodeVm owner, string key)
    {
        Graph = graph; Owner = owner; Key = key;
    }

    public GraphValueVm Graph { get; }
    public TreeNodeVm Owner { get; }
    public string Key { get; }

    public string Name => Graph.Name;
    public int Index => Graph.Index;
    /// <summary>This value is the one auto-selected when the parent value is chosen (connection requiredValue).</summary>
    public bool IsRequiredValue { get; init; }
    /// <summary>N/A under the current parent (connection disabledValues).</summary>
    public bool IsDisabled { get; init; }
    /// <summary>The N/A toggle only makes sense under a parent (web: parentContext).</summary>
    public bool ShowNaToggle => Owner.Parent != null;
    public string NaTooltip => IsDisabled ? "Re-enable this value" : "Mark as N/A for this parent";

    public ObservableCollection<TreeNodeVm> Children { get; } = new();
    public int ChildCount => Children.Count;
    public bool HasChildren => Children.Count > 0;
    public string ChildCountText => Children.Count == 1 ? "1 child" : Children.Count + " children";

    private bool _isSelectedParent;
    /// <summary>The value picked as the parent for the next Available click / drop.</summary>
    public bool IsSelectedParent { get => _isSelectedParent; set => Set(ref _isSelectedParent, value); }

    private bool _isExpanded = true;
    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

/// <summary>Row of the Available panel (every option / sub-option node).</summary>
internal sealed class AvailableItemVm
{
    public AvailableItemVm(GraphNodeVm graph, bool placed) { Graph = graph; IsPlaced = placed; }
    public GraphNodeVm Graph { get; }
    public bool IsPlaced { get; }
    public string Code => Graph.Code.Length > 0 ? Graph.Code : "Unnamed";
    public string Description => Graph.Description;
    public bool HasDescription => Graph.Description.Length > 0;
    public bool IsSubOption => Graph.IsSubOption;
    public string TypeBadge => Graph.IsSubOption ? "SUB" : "OPT";
    /// <summary>Web: placed Options fade (they can be placed once); placed SubOptions stay solid.</summary>
    public double Opacity => IsPlaced && !IsSubOption ? 0.5 : 1.0;
    public string Tooltip => IsPlaced
        ? (IsSubOption ? "In the tree — can be added under more parents" : "In the tree")
        : "Click to add as a root, or as a child of the selected parent value; drag onto a value";
}

/// <summary>Panel-level bindings.</summary>
internal sealed class TreeVm : GraphObservable
{
    public ObservableCollection<TreeNodeVm> Roots { get; } = new();
    public ObservableCollection<AvailableItemVm> AvailableOptions { get; } = new();
    public ObservableCollection<AvailableItemVm> AvailableSubOptions { get; } = new();

    private string _parentLabel = string.Empty;
    public string ParentLabel { get => _parentLabel; set { if (Set(ref _parentLabel, value)) Raise(nameof(HasParent)); } }
    public bool HasParent => _parentLabel.Length > 0;

    private string _summary = string.Empty;
    public string Summary { get => _summary; set => Set(ref _summary, value); }

    private bool _isEmpty = true;
    public bool IsEmpty { get => _isEmpty; set => Set(ref _isEmpty, value); }

    private bool _noAvailable;
    public bool NoAvailable { get => _noAvailable; set => Set(ref _noAvailable, value); }
    private string _noAvailableText = string.Empty;
    public string NoAvailableText { get => _noAvailableText; set => Set(ref _noAvailableText, value); }

    private bool _hasOptions;
    public bool HasOptions { get => _hasOptions; set => Set(ref _hasOptions, value); }
    private bool _hasSubOptions;
    public bool HasSubOptions { get => _hasSubOptions; set => Set(ref _hasSubOptions, value); }
}

/// <summary>Builds the tree from a session (web renderTree + renderAvailablePanel, read-only).</summary>
internal static class TreeVmBuilder
{
    public sealed class Result
    {
        public List<TreeNodeVm> Roots { get; } = new();
        public List<AvailableItemVm> Options { get; } = new();
        public List<AvailableItemVm> SubOptions { get; } = new();
        public int PlacedCount { get; set; }
        public int Appearances { get; set; }
    }

    public static string NodeKey(string? parentId, int parentVi, string nodeId) => (parentId ?? "") + ":" + parentVi + ">" + nodeId;

    public static Result Build(GraphEditSession session,
                               ISet<string> collapsedKeys,
                               (string NodeId, int ValueIndex)? selectedParent,
                               string filter)
    {
        var vm = session.Vm;
        var result = new Result();
        var byId = vm.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);

        // Dependent connections, children map (node-level parents expand to every value), child ids.
        var dependent = vm.LayoutConnections.Select(GraphRegistryReader.ReadConn).Where(c => c.Type == "dependent").ToList();
        var children = new Dictionary<(string, int), List<string>>();
        var childIds = new HashSet<string>(StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in dependent)
        {
            childIds.Add(c.To.NodeId);
            placed.Add(c.From.NodeId); placed.Add(c.To.NodeId);
            if (!byId.TryGetValue(c.From.NodeId, out var from)) continue;
            if (c.From.ValueIndex < 0)
            {
                for (int vi = 0; vi < from.Values.Count; vi++) AddChild(children, (from.Id, vi), c.To.NodeId);
            }
            else AddChild(children, (from.Id, c.From.ValueIndex), c.To.NodeId);
        }

        var explicitRoots = session.TreeRoots();
        foreach (var r in explicitRoots) if (byId.ContainsKey(r)) placed.Add(r);

        // Roots: parents that are nobody's child + explicit roots (web renderTree).
        var rootIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in dependent) if (!childIds.Contains(c.From.NodeId) && byId.ContainsKey(c.From.NodeId)) rootIds.Add(c.From.NodeId);
        foreach (var r in explicitRoots) if (byId.ContainsKey(r)) rootIds.Add(r);

        var roots = rootIds.Select(id => byId[id]).OrderBy(n => n.Code, StringComparer.CurrentCulture).ToList();
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
            result.Roots.Add(BuildNode(root, null, byId, dependent, children, collapsedKeys, selectedParent, ancestors, result));

        // Available panel (web renderAvailablePanel): filter on code / description, sorted by code.
        string f = filter.Trim();
        foreach (var n in vm.Nodes.OrderBy(n => n.Code, StringComparer.CurrentCulture))
        {
            if (f.Length > 0
                && n.Code.IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0
                && n.Description.IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0) continue;
            var item = new AvailableItemVm(n, placed.Contains(n.Id));
            (n.IsSubOption ? result.SubOptions : result.Options).Add(item);
        }
        result.PlacedCount = placed.Count(id => byId.ContainsKey(id));
        return result;
    }

    private static void AddChild(Dictionary<(string, int), List<string>> map, (string, int) key, string childId)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = new List<string>();
        if (!list.Contains(childId)) list.Add(childId);
    }

    private static TreeNodeVm BuildNode(GraphNodeVm node,
                                        TreeParentContext? parent,
                                        Dictionary<string, GraphNodeVm> byId,
                                        List<GraphRegistryReader.RawConn> dependent,
                                        Dictionary<(string, int), List<string>> children,
                                        ISet<string> collapsedKeys,
                                        (string NodeId, int ValueIndex)? selectedParent,
                                        HashSet<string> ancestors,
                                        Result result)
    {
        int parentCount = dependent.Count(c => c.To.NodeId == node.Id);
        GraphRegistryReader.RawConn? conn = parent == null ? null : FindParentConnection(dependent, node.Id, parent.NodeId, parent.ValueIndex);
        bool connRequired = conn?.Required == true;
        string? connRequiredValue = connRequired ? conn!.Json["requiredValue"]?.GetValue<string>() : null;

        string key = NodeKey(parent?.NodeId, parent?.ValueIndex ?? -1, node.Id);
        var tn = new TreeNodeVm(node, parent, key)
        {
            ParentCount = parentCount,
            ConnRequired = connRequired,
            ConnRequiredValue = connRequiredValue,
            IsExpanded = !collapsedKeys.Contains(key),
        };
        result.Appearances++;

        ancestors.Add(node.Id);
        foreach (var value in node.Values)
        {
            string vkey = key + "#" + value.Index;
            var tv = new TreeValueVm(value, tn, vkey)
            {
                IsRequiredValue = connRequiredValue != null && connRequiredValue == value.Name,
                IsDisabled = conn != null && conn.DisabledValues.Contains(value.Name),
                IsExpanded = !collapsedKeys.Contains(vkey),
                IsSelectedParent = selectedParent != null && selectedParent.Value.NodeId == node.Id && selectedParent.Value.ValueIndex == value.Index,
            };
            if (children.TryGetValue((node.Id, value.Index), out var kids))
            {
                var ctx = new TreeParentContext { Node = node, ValueIndex = value.Index };
                foreach (var childId in kids)
                {
                    if (!byId.TryGetValue(childId, out var child)) continue;
                    if (ancestors.Contains(childId)) continue;   // cycle guard (the web would recurse forever)
                    tv.Children.Add(BuildNode(child, ctx, byId, dependent, children, collapsedKeys, selectedParent, ancestors, result));
                }
            }
            tn.Values.Add(tv);
        }
        ancestors.Remove(node.Id);
        return tn;
    }

    /// <summary>Web findParentConnection: exact value-level match, else the node-level one.</summary>
    private static GraphRegistryReader.RawConn? FindParentConnection(List<GraphRegistryReader.RawConn> dependent, string childId, string parentId, int parentVi)
    {
        GraphRegistryReader.RawConn? nodeLevel = null;
        foreach (var c in dependent)
        {
            if (c.From.NodeId != parentId || c.To.NodeId != childId) continue;
            if (c.From.ValueIndex == parentVi) return c;
            if (c.From.ValueIndex < 0) nodeLevel ??= c;
        }
        return nodeLevel;
    }
}
