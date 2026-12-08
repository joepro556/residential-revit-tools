// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — node / group edit flyout VM
// =============================================================================
// The web editor's docked Edit flyout (renderNodeEditForm / openGroupEditModal)
// as a view model: one instance per open edit, filled from the node or group,
// harvested by GraphEditSession.ApplyNodeEdit / ApplyGroupEdit (the web's
// applyNodeEditForm / saveGroupModal). Dirty tracking mirrors _editDirty.
// Native additions (no web counterpart): the option Role (Choice / Drawing /
// Fixed) and a per-value Display Name.
// =============================================================================

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using CTR.Core.Schema;

namespace CTR.App.LogicGraph.Native;

internal sealed class CategoryChoice
{
    public CategoryChoice(string code, string label) { Code = code; Label = label; }
    public string Code { get; }
    public string Label { get; }
    public override string ToString() => Label;
}

internal sealed class ValueEditRowVm : GraphObservable
{
    private string _name = string.Empty;
    private string _displayName = string.Empty;
    private int _outputPorts = 1;
    private int _number;

    public NodeEditVm Owner { get; }

    public ValueEditRowVm(NodeEditVm owner, string name, int outputPorts, int inputPorts, int? originalIndex, string? displayName = null)
    {
        Owner = owner;
        _name = name;
        _displayName = displayName ?? string.Empty;
        _outputPorts = Math.Clamp(outputPorts, 1, 10);
        InputPorts = Math.Max(1, inputPorts);
        OriginalIndex = originalIndex;
        RemoveCommand = new GraphCommand(_ => owner.RemoveValue(this));
    }

    /// <summary>Index of the value this row came from (null = added in this edit).
    /// Lets the harvest keep per-value fields the form doesn't show (inputPorts).</summary>
    public int? OriginalIndex { get; }
    public int InputPorts { get; }

    public int Number { get => _number; set => Set(ref _number, value); }
    public string NumberLabel => Number + ".";

    public string Name
    {
        get => _name;
        set { if (Set(ref _name, value)) Owner.Touch(refreshBase: true); }
    }

    /// <summary>Buyer-facing name (blank = none; the box shows the value name as
    /// its placeholder). Survives a rename of the value — it rides on the row.</summary>
    public string DisplayName
    {
        get => _displayName;
        set { if (Set(ref _displayName, value ?? string.Empty)) Owner.Touch(); }
    }

    public int OutputPorts
    {
        get => _outputPorts;
        set { if (Set(ref _outputPorts, Math.Clamp(value, 1, 10))) Owner.Touch(); }
    }

    public ICommand RemoveCommand { get; }
}

internal sealed class NodeEditVm : GraphObservable
{
    private readonly Func<string, string> _locationName;
    private bool _loaded;
    private bool _isDirty;
    private string _code = string.Empty;
    private string _description = string.Empty;
    private string _category = string.Empty;
    private string _groupValue = string.Empty;
    private bool _required;
    private bool _isBase;
    private bool _noContainer;
    private string _role = RoleChoiceLabel;
    private int _baseIndex;
    private string _location = "F";

    public NodeEditVm(GraphNodeVm node, IReadOnlyList<CategoryDef> categories, Func<string, string> locationName)
    {
        _locationName = locationName;
        Node = node;
        IsGroup = false;
        TypeName = node.IsSubOption ? "SubOption" : "Option";
        Title = "Edit " + TypeName;
        Accent = node.Accent;

        _code = node.Code;
        _description = node.Description;
        _category = node.Category;
        _required = node.Required;
        _noContainer = node.NoContainer;
        _role = RoleLabel(node.Role);
        LocationInherited = node.LocationInherited;
        _location = node.LocationInherited ? node.EffectiveLocation : node.LocationCode;
        LocationHint = node.LocationInherited ? $"Inherited from {InheritedFrom(node)}"
                     : node.LocationConflict ? "⚠ Parents disagree — set explicitly" : string.Empty;

        var status = new List<string>();
        if (node.IsDependent) status.Add("Dependent");
        if (node.HasAnd) status.Add("AND");
        if (node.HasOr) status.Add("OR");
        StatusText = status.Count > 0 ? string.Join(", ", status) : "None";

        FillCategories(categories, node.Category);

        Values.CollectionChanged += OnValuesChanged;
        int idx = 0;
        foreach (var v in GraphRegistryReader.NormalizeValues(node.Source["values"]))
        {
            var row = new ValueEditRowVm(this, v.Name, v.OutputPorts, v.InputPorts, idx, v.DisplayName);
            if (v.IsBase) { _isBase = true; _baseIndex = idx; }
            Values.Add(row);
            idx++;
        }
        Renumber();

        AddValueCommand = new GraphCommand(_ => AddValue());
        LocationUpCommand = new GraphCommand(_ => BumpLocation(1), _ => !LocationLocked);
        LocationDownCommand = new GraphCommand(_ => BumpLocation(-1), _ => !LocationLocked);
        _loaded = true;
    }

    public NodeEditVm(GraphGroupVm group, IReadOnlyList<CategoryDef> categories, Func<string, string> locationName)
    {
        _locationName = locationName;
        Group = group;
        IsGroup = true;
        TypeName = "Group";
        Title = "Edit Group";
        Accent = "option";

        _code = group.Code;
        _description = group.Description;
        _category = GraphRegistryReader.Str(group.Source, "category", "STR");
        _groupValue = group.Value;
        int nodeCount = (group.Source["nodeIds"] as System.Text.Json.Nodes.JsonArray)?.Count ?? 0;
        int childCount = (group.Source["childGroupIds"] as System.Text.Json.Nodes.JsonArray)?.Count ?? 0;
        ContainsText = $"Contains: {nodeCount} node{(nodeCount == 1 ? "" : "s")}"
                     + (childCount > 0 ? $", {childCount} nested group{(childCount == 1 ? "" : "s")}" : "");
        StatusText = string.Empty;
        LocationHint = string.Empty;

        FillCategories(categories, _category);
        AddValueCommand = new GraphCommand(_ => { });
        LocationUpCommand = new GraphCommand(_ => { }, _ => false);
        LocationDownCommand = new GraphCommand(_ => { }, _ => false);
        _loaded = true;
    }

    private static string InheritedFrom(GraphNodeVm node)
    {
        // LocationTooltip is "Location: X — inherited from CODE"
        const string marker = "inherited from ";
        int i = node.LocationTooltip.IndexOf(marker, StringComparison.Ordinal);
        return i >= 0 ? node.LocationTooltip[(i + marker.Length)..] : "parent";
    }

    private void FillCategories(IReadOnlyList<CategoryDef> categories, string current)
    {
        bool known = false;
        foreach (var c in categories)
        {
            Categories.Add(new CategoryChoice(c.Code, $"{c.Code} - {(string.IsNullOrWhiteSpace(c.DisplayName) ? c.Code : c.DisplayName)}"));
            if (c.Code == current) known = true;
        }
        if (!string.IsNullOrEmpty(current) && !known)
            Categories.Add(new CategoryChoice(current, $"(unknown: {current})"));
    }

    // -------------------------------------------------------------------------
    // Identity
    // -------------------------------------------------------------------------

    public GraphNodeVm? Node { get; }
    public GraphGroupVm? Group { get; }
    public bool IsGroup { get; }
    public bool IsNode => !IsGroup;
    public string TypeName { get; }
    public string Title { get; }
    public string Accent { get; }
    public string StatusText { get; }
    public string ContainsText { get; } = string.Empty;
    public string RequiredHint => $"This {TypeName} is Required to complete Solve";

    // -------------------------------------------------------------------------
    // Fields
    // -------------------------------------------------------------------------

    public string Code { get => _code; set { if (Set(ref _code, value)) Touch(); } }
    public string Description { get => _description; set { if (Set(ref _description, value)) Touch(); } }
    public string GroupValue { get => _groupValue; set { if (Set(ref _groupValue, value)) Touch(); } }

    public ObservableCollection<CategoryChoice> Categories { get; } = new();
    public string Category { get => _category; set { if (Set(ref _category, value ?? string.Empty)) Touch(); } }

    public bool Required { get => _required; set { if (Set(ref _required, value)) Touch(); } }

    public bool IsBase
    {
        get => _isBase;
        set { if (Set(ref _isBase, value)) { Touch(); Raise(nameof(BaseEnabled)); } }
    }
    public bool BaseEnabled => IsBase && Values.Count > 0;
    public int BaseIndex { get => _baseIndex; set { if (Set(ref _baseIndex, value)) Touch(); } }

    public bool NoContainer
    {
        get => _noContainer;
        set
        {
            if (Set(ref _noContainer, value))
            {
                Touch();
                Raise(nameof(LocationLocked));
                Raise(nameof(ShowDrawingContainerWarning));
                (LocationUpCommand as GraphCommand)?.RaiseCanExecuteChanged();
                (LocationDownCommand as GraphCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    // -------------------------------------------------------------------------
    // Role (format v3): Choice / Drawing / Fixed
    // -------------------------------------------------------------------------

    private const string RoleChoiceLabel = "Choice", RoleDrawingLabel = "Drawing", RoleFixedLabel = "Fixed";

    /// <summary>The combo's items, in display order.</summary>
    public IReadOnlyList<string> RoleChoices { get; } = new[] { RoleChoiceLabel, RoleDrawingLabel, RoleFixedLabel };

    /// <summary>Combo text ("Choice" / "Drawing" / "Fixed").</summary>
    public string Role
    {
        get => _role;
        set
        {
            if (Set(ref _role, RoleLabel(GraphRegistryReader.NodeRole(value))))
            {
                Touch();
                Raise(nameof(RoleHint));
                Raise(nameof(ShowDrawingContainerWarning));
            }
        }
    }

    /// <summary>Node-object key for the harvest ("choice" / "drawing" / "fixed").</summary>
    public string RoleKey => GraphRegistryReader.NodeRole(_role);

    public string RoleHint => RoleKey switch
    {
        GraphRegistryReader.RoleDrawing => "Drawing: placed when every option wired into its value is selected",
        GraphRegistryReader.RoleFixed => "Fixed: always selected, e.g. a plan location",
        _ => "Choice: a buyer selection — its values are picked",
    };

    /// <summary>A drawing is placed by moving its container — it needs one.</summary>
    public bool ShowDrawingContainerWarning => RoleKey == GraphRegistryReader.RoleDrawing && NoContainer;

    private static string RoleLabel(string? nodeRole) => GraphRegistryReader.NodeRole(nodeRole) switch
    {
        GraphRegistryReader.RoleDrawing => RoleDrawingLabel,
        GraphRegistryReader.RoleFixed => RoleFixedLabel,
        _ => RoleChoiceLabel,
    };

    public bool LocationInherited { get; }
    public string LocationHint { get; }
    /// <summary>Web syncFlyoutDependentRows: locked while inherited or no Container.</summary>
    public bool LocationLocked => LocationInherited || NoContainer;

    public string Location
    {
        get => _location;
        private set
        {
            if (Set(ref _location, value))
            {
                Raise(nameof(LocationLetter));
                Raise(nameof(LocationName));
                Touch();
            }
        }
    }
    public string LocationName => _locationName(Location);
    public string LocationLetter
    {
        get
        {
            string n = LocationName.Trim();
            return (n.Length > 0 ? n[..1] : Location).ToUpperInvariant();
        }
    }

    public ObservableCollection<ValueEditRowVm> Values { get; } = new();

    public bool IsDirty { get => _isDirty; private set => Set(ref _isDirty, value); }

    // -------------------------------------------------------------------------
    // Commands
    // -------------------------------------------------------------------------

    public ICommand AddValueCommand { get; }
    public ICommand LocationUpCommand { get; }
    public ICommand LocationDownCommand { get; }

    public void AddValue()
    {
        Values.Add(new ValueEditRowVm(this, "New Value", 1, 1, null));
        Renumber();
        Touch(refreshBase: true);
    }

    public void RemoveValue(ValueEditRowVm row)
    {
        Values.Remove(row);
        Renumber();
        if (_baseIndex >= Values.Count) BaseIndex = Math.Max(0, Values.Count - 1);
        Touch(refreshBase: true);
    }

    public void BumpLocation(int direction)
    {
        if (LocationLocked) return;
        Location = GraphEditSession.CycleLocation(Location, direction);
    }

    private void OnValuesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Raise(nameof(BaseEnabled));

    private void Renumber()
    {
        for (int i = 0; i < Values.Count; i++) Values[i].Number = i + 1;
    }

    /// <summary>Catalogue edited while the form is open (web refreshAllCategoryDropdowns): refill, keep the pick.</summary>
    public void RefreshCategories(IReadOnlyList<CategoryDef> categories)
    {
        string current = Category;
        Categories.Clear();
        FillCategories(categories, current);
        Raise(nameof(Category));
    }

    /// <summary>Location names edited while the form is open: re-read letter + name.</summary>
    public void RefreshLocationNames()
    {
        Raise(nameof(LocationLetter));
        Raise(nameof(LocationName));
    }

    /// <summary>Marks the form dirty (after load). refreshBase re-raises the
    /// value names the Base Selection list shows.</summary>
    internal void Touch(bool refreshBase = false)
    {
        if (!_loaded) return;
        IsDirty = true;
        if (refreshBase) Raise(nameof(Values));
    }
}
