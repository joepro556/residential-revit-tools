// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — view models
// =============================================================================
// Pure WPF/MVVM view models for the Nodify-hosted graph tab. No Revit types
// here: GraphRegistryReader builds these from the stored JSON, GraphPanel
// binds them, GraphRegistryWriter turns them back into the registry JSON.
//
// THE JSON IS THE MODEL. Every node / group / connection keeps the JsonObject
// it was loaded from (`Source`, exactly the web editor's working object) so a
// save round-trips fields this code doesn't model. The VM mirrors what the
// canvas needs; anything edited natively is written back into Source by the
// writer (positions today, everything else as editing lands).
//
// Naming mirrors option_graph_editor.js so the two editors can be compared:
//   web node.values[i].{name,outputPorts,inputPorts,isBase}  → GraphValueVm
//   web port  (data-value-index / data-port-index)           → GraphPortVm
//   web conn  {type, from:{nodeId,valueIndex,portIndex}, to} → GraphConnectionVm
//   web group {x,y,width,height,code,value}                  → GraphGroupVm
// =============================================================================

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;

namespace CTR.App.LogicGraph.Native;

internal abstract class GraphObservable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Colour family of a port / node accent — mirrors the web editor's
/// port classes (option / suboption / port-required / port-logic / port-dependent).</summary>
internal enum PortTone { Option, SubOption, Required, Logic, Dependent }

/// <summary>Connection type — the web editor's conn.type vocabulary.</summary>
internal enum ConnectionKind { Default, And, Or, Dependent }

/// <summary>Minimal ICommand over delegates (no MVVM framework in this add-in).</summary>
internal sealed class GraphCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public GraphCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Nodify's PendingConnection binds StartedCommand (parameter = the
/// source Connector's DataContext) and CompletedCommand (parameter = the
/// target's, or null when dropped in space). Hands the pair to the session.</summary>
internal sealed class GraphPendingConnectionVm
{
    private GraphPortVm? _source;

    public GraphPendingConnectionVm(Action<GraphPortVm, GraphPortVm?> onCompleted)
    {
        StartCommand = new GraphCommand(p => _source = p as GraphPortVm);
        FinishCommand = new GraphCommand(p =>
        {
            var src = _source;
            _source = null;
            if (src != null) onCompleted(src, p as GraphPortVm);
        });
    }

    public ICommand StartCommand { get; }
    public ICommand FinishCommand { get; }
}

/// <summary>What the Revit model holds for one option value (read-only census).</summary>
internal sealed class ValueModelStatus
{
    public string ValueCode { get; init; } = string.Empty;
    public string OptionCode { get; init; } = string.Empty;
    public string ValueName { get; init; } = string.Empty;
    public bool HasContainer { get; init; }
    public int GroupCount { get; init; }
    public int ElementCount { get; init; }
    public int ActionCount { get; set; }
    public List<long> GroupIds { get; init; } = new();
    public long? OptViewId { get; init; }
    public string? OptViewName { get; init; }
    public long? DxViewId { get; init; }
    public string? DxViewName { get; init; }
}

/// <summary>Snapshot of the model side of the graph, built inside a Revit API
/// context (GraphModelCensusBuilder) and applied to the VMs on the WPF thread.
/// Keys are "OptionCode:ValueName" (ordinal, as stored on the container).</summary>
internal sealed class GraphModelCensus
{
    public bool StackedAtCore { get; init; }
    public string? StackedMode { get; init; }
    public Dictionary<string, ValueModelStatus> ByKey { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, ValueModelStatus> ByValueCode { get; } = new(StringComparer.Ordinal);
    /// <summary>Element UniqueId -> value code (group members, nested groups expanded).</summary>
    public Dictionary<string, string> ElementValueCodes { get; } = new(StringComparer.Ordinal);
    public DateTime TakenAt { get; init; } = DateTime.Now;

    public static string Key(string optionCode, string valueName) => optionCode + ":" + valueName;

    public ValueModelStatus? Find(string optionCode, string valueName)
    {
        if (ByKey.TryGetValue(Key(optionCode, valueName), out var s)) return s;
        // Container records may carry a different case / sanitised value; fall back to the value code.
        try { return ByValueCode.TryGetValue(CTR.Core.Common.ValueCodes.Make(optionCode, valueName), out var t) ? t : null; }
        catch { return null; }
    }
}

/// <summary>One connector (port). Value-level ports carry the value index and
/// a port index (multi-port values); node-level header ports have
/// <see cref="ValueIndex"/> = -1.</summary>
internal sealed class GraphPortVm : GraphObservable
{
    private Point _anchor;
    private bool _isConnected;
    private PortTone _tone;

    public GraphPortVm(GraphNodeVm node, bool isInput, int valueIndex, int portIndex)
    {
        Node = node;
        IsInput = isInput;
        ValueIndex = valueIndex;
        PortIndex = portIndex;
    }

    public GraphNodeVm Node { get; }
    public bool IsInput { get; }
    public int ValueIndex { get; }
    public int PortIndex { get; }
    public bool IsNodeLevel => ValueIndex < 0;

    /// <summary>Set by Nodify's Connector (OneWayToSource) — the port centre in editor space.</summary>
    public Point Anchor { get => _anchor; set => Set(ref _anchor, value); }
    public bool IsConnected { get => _isConnected; set => Set(ref _isConnected, value); }
    public PortTone Tone { get => _tone; set => Set(ref _tone, value); }

    /// <summary>"1", "2", … shown beside the port when a value has several ports.</summary>
    public string IndexLabel => (PortIndex + 1).ToString();
}

/// <summary>One value row of a node.</summary>
internal sealed class GraphValueVm : GraphObservable
{
    public GraphValueVm(GraphNodeVm node, int index, string name)
    {
        Node = node;
        Index = index;
        Name = name;
    }

    public GraphNodeVm Node { get; }
    public int Index { get; }
    public string Name { get; }
    public string Number => (Index + 1) + ".";
    public bool IsBase { get; init; }

    /// <summary>Buyer-facing name (node value "displayName"); null = none.</summary>
    public string? DisplayName { get; init; }
    public bool HasDisplayName => !string.IsNullOrEmpty(DisplayName);

    /// <summary>Incoming-connection status (value-specific OR node-level).</summary>
    public bool IsDependent { get; set; }
    public bool HasAnd { get; set; }
    public bool HasOr { get; set; }
    /// <summary>Named in a dependent connection's disabledValues list.</summary>
    public bool IsDisabled { get; set; }

    public ObservableCollection<GraphPortVm> Inputs { get; } = new();
    public ObservableCollection<GraphPortVm> Outputs { get; } = new();

    public bool HasMultiPorts => Inputs.Count > 1 || Outputs.Count > 1;
    /// <summary>Web: the index label appears only on a side that has several ports.</summary>
    public bool ShowInputIndex => Inputs.Count > 1;
    public bool ShowOutputIndex => Outputs.Count > 1;

    /// <summary>Row accent: "dependent" / "logic" / "none" (web: value-dependent / value-and / value-or).</summary>
    public string RowAccent => HasAnd || HasOr ? "logic" : IsDependent ? "dependent" : "none";

    private ValueModelStatus? _model;
    /// <summary>Model census for this value (null = unknown / not loaded).</summary>
    public ValueModelStatus? Model
    {
        get => _model;
        set
        {
            _model = value;
            Raise(nameof(Model)); Raise(nameof(HasModelInfo)); Raise(nameof(ModelState));
            Raise(nameof(ModelBadge)); Raise(nameof(ModelTooltip)); Raise(nameof(CanShowInRevit));
            Raise(nameof(HasOptView)); Raise(nameof(HasDxView));
        }
    }
    public bool HasModelInfo => _model != null;
    /// <summary>"groups" (container with groups) / "empty" (container, no groups) / "none" (no container).</summary>
    public string ModelState => _model == null ? "unknown" : !_model.HasContainer ? "none" : _model.GroupCount == 0 ? "empty" : "groups";
    public string ModelBadge => _model == null ? string.Empty
        : !_model.HasContainer ? "no ctr"
        : _model.GroupCount == 0 ? "empty"
        : $"{_model.GroupCount}g · {_model.ElementCount}e" + (_model.ActionCount > 0 ? $" · {_model.ActionCount}a" : string.Empty);
    public string ModelTooltip => _model == null ? "Model status not loaded"
        : !_model.HasContainer ? "No container in the model for this value — run Generate Containers"
        : $"{_model.GroupCount} group(s), {_model.ElementCount} element(s), {_model.ActionCount} recorded action(s)"
          + (_model.GroupCount == 0 ? " — the container is empty (Assign Option adds groups)" : string.Empty)
          + (_model.OptViewName != null ? "\nView: " + _model.OptViewName : string.Empty)
          + (_model.DxViewName != null ? "\n3D: " + _model.DxViewName : string.Empty);
    public bool CanShowInRevit => _model != null && _model.GroupCount > 0;
    public bool HasOptView => _model?.OptViewId != null;
    public bool HasDxView => _model?.DxViewId != null;

    // Assigned by the panel (queued Revit ops).
    public ICommand? SelectInRevitCommand { get; set; }
    public ICommand? OpenContainerViewCommand { get; set; }
    public ICommand? OpenDxViewCommand { get; set; }

    // Card port +/- buttons (web .port-controls), assigned by the edit session.
    public ICommand? AddInputPortCommand { get; set; }
    public ICommand? RemoveInputPortCommand { get; set; }
    public ICommand? AddOutputPortCommand { get; set; }
    public ICommand? RemoveOutputPortCommand { get; set; }
}

internal sealed class GraphNodeVm : GraphObservable
{
    private Point _location;
    private Size _size;

    /// <summary>The web editor's node object (GraphLayout.nodes[i]) — the
    /// persisted truth. Positions are synced into it by the writer.</summary>
    public JsonObject Source { get; init; } = new();

    public string Id { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public bool IsSubOption { get; init; }
    public bool Universal { get; init; }
    public bool Required { get; init; }
    public bool NoContainer { get; init; }

    /// <summary>Option role (format v3): "choice" (default), "drawing" or "fixed" —
    /// GraphRegistryReader.Role* keys.</summary>
    public string Role { get; init; } = GraphRegistryReader.RoleChoice;
    public bool IsDrawing => Role == GraphRegistryReader.RoleDrawing;
    public bool IsFixed => Role == GraphRegistryReader.RoleFixed;

    /// <summary>Own location code F/R/G/I as stored on the node.</summary>
    public string LocationCode { get; init; } = "F";

    /// <summary>Effective location after inheritance from dependent parents
    /// (web: resolveEffectiveLocation).</summary>
    public string EffectiveLocation { get; set; } = "F";
    public string LocationLetter { get; set; } = "F";
    public string LocationName { get; set; } = "Front";
    public bool LocationInherited { get; set; }
    public bool LocationConflict { get; set; }
    public string LocationTooltip { get; set; } = string.Empty;

    /// <summary>Incoming-connection status at node level.</summary>
    public bool IsDependent { get; set; }
    public bool HasAnd { get; set; }
    public bool HasOr { get; set; }

    /// <summary>Top accent bar: required (red) &gt; logic (orange) &gt; dependent (grey) &gt; type colour.</summary>
    public string Accent => Required ? "required"
                          : HasAnd || HasOr ? "logic"
                          : IsDependent ? "dependent"
                          : IsSubOption ? "suboption" : "option";

    public string TypeBadge => IsSubOption ? "SUBOPTION" : "OPTION";

    private bool _staleNoContainer;
    /// <summary>NoContainer is set but a container still exists in the model for one of its values.</summary>
    public bool StaleNoContainer { get => _staleNoContainer; set => Set(ref _staleNoContainer, value); }

    public GraphPortVm NodeInput { get; }
    public GraphPortVm NodeOutput { get; }
    public ObservableCollection<GraphValueVm> Values { get; } = new();

    public GraphNodeVm()
    {
        NodeInput = new GraphPortVm(this, isInput: true, valueIndex: -1, portIndex: 0);
        NodeOutput = new GraphPortVm(this, isInput: false, valueIndex: -1, portIndex: 0);
    }

    /// <summary>Top-left in editor space (web node.x / node.y). TwoWay with
    /// Nodify's ItemContainer so dragging works; the writer copies it into
    /// <see cref="Source"/> on save.</summary>
    public Point Location { get => _location; set => Set(ref _location, value); }

    /// <summary>Measured container size (OneWayToSource from ItemContainer.ActualSize) — feeds the minimap.</summary>
    public Size Size { get => _size; set => Set(ref _size, value); }

    private bool _isSelected;
    /// <summary>TwoWay with ItemContainer.IsSelected; restored across rebuilds by the session.</summary>
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    // Card location spinner (web incrementLocation / decrementLocation), assigned by the edit session.
    public ICommand? LocationUpCommand { get; set; }
    public ICommand? LocationDownCommand { get; set; }
}

internal sealed class GraphGroupVm : GraphObservable
{
    private Point _location;
    private Size _size;
    private Size _groupSize;
    private bool _isSelected;

    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    /// <summary>The web editor's group object (GraphLayout.groups[i]).</summary>
    public JsonObject Source { get; init; } = new();

    public string Id { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public string Value { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;

    public string Title => string.IsNullOrWhiteSpace(Value) ? Code : $"{Code}: {Value}";

    public Point Location { get => _location; set => Set(ref _location, value); }

    /// <summary>Measured container size (written by the shared ItemContainer
    /// style). NOT what sizes the box — see <see cref="GroupSize"/>.</summary>
    public Size Size { get => _size; set => Set(ref _size, value); }

    /// <summary>The stored width/height of the group box (web group.width /
    /// height). Bound TwoWay to GroupingNode.ActualSize. Kept separate from
    /// <see cref="Size"/> because the ItemContainer measures the box BEFORE the
    /// GroupingNode has read its size, and that first (tiny) measurement would
    /// otherwise overwrite the stored size.</summary>
    public Size GroupSize { get => _groupSize; set => Set(ref _groupSize, value); }
}

internal sealed class GraphConnectionVm : GraphObservable
{
    public GraphConnectionVm(JsonObject source, string id, GraphPortVm sourcePort, GraphPortVm targetPort,
                             ConnectionKind kind, bool required)
    {
        Source = source;
        Id = id;
        SourcePort = sourcePort;
        TargetPort = targetPort;
        Kind = kind;
        Required = required;
        sourcePort.IsConnected = true;
        targetPort.IsConnected = true;
    }

    /// <summary>The web editor's connection object (post node-level collapse).</summary>
    public JsonObject Source { get; }

    public string Id { get; }
    public GraphPortVm SourcePort { get; }
    public GraphPortVm TargetPort { get; }
    public ConnectionKind Kind { get; }
    public bool Required { get; }

    private bool _isSelected;
    /// <summary>TwoWay with the attached BaseConnection.IsSelected.</summary>
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    /// <summary>Context-menu commands, assigned by the edit session (parameter = kind name).</summary>
    public ICommand? SetKindCommand { get; set; }
    public ICommand? DeleteCommand { get; set; }
    public bool IsDefault => Kind == ConnectionKind.Default;
    public bool IsAnd => Kind == ConnectionKind.And;
    public bool IsOr => Kind == ConnectionKind.Or;
    public bool IsDependent => Kind == ConnectionKind.Dependent;

    /// <summary>value→node connection (web: from.valueIndex === 'node' … drawn dashed).
    /// The web editor keys the dashed look on the SOURCE being node-level.</summary>
    public bool IsNodeLevel => SourcePort.IsNodeLevel;

    public string KindName => Kind switch
    {
        ConnectionKind.And => "and",
        ConnectionKind.Or => "or",
        ConnectionKind.Dependent => "dependent",
        _ => "default",
    };

    public string Tooltip
    {
        get
        {
            string from = SourcePort.IsNodeLevel
                ? SourcePort.Node.Code
                : $"{SourcePort.Node.Code} : {ValueName(SourcePort)}";
            string to = TargetPort.IsNodeLevel
                ? TargetPort.Node.Code
                : $"{TargetPort.Node.Code} : {ValueName(TargetPort)}";
            string kind = Kind == ConnectionKind.Default ? "" : $" [{KindName.ToUpperInvariant()}{(Required ? ", required" : "")}]";
            return $"{from} → {to}{kind}";
        }
    }

    private static string ValueName(GraphPortVm p)
        => p.ValueIndex >= 0 && p.ValueIndex < p.Node.Values.Count ? p.Node.Values[p.ValueIndex].Name : "?";
}

/// <summary>Root DataContext of the Nodify editor.</summary>
internal sealed class GraphEditorVm : GraphObservable
{
    private bool _flowAnimation = true;
    private bool _isDirty;
    private string _summary = string.Empty;

    /// <summary>Groups FIRST, then nodes — item order is z-order in the editor,
    /// so the dashed group boxes sit under the cards.</summary>
    public ObservableCollection<object> Items { get; } = new();
    /// <summary>Nodes in the web editor's `nodes` order (export order).</summary>
    public ObservableCollection<GraphNodeVm> Nodes { get; } = new();
    public ObservableCollection<GraphGroupVm> Groups { get; } = new();
    /// <summary>Drawable connections (both ends resolved).</summary>
    public ObservableCollection<GraphConnectionVm> Connections { get; } = new();

    /// <summary>EVERY connection object of the working graph after the node-level
    /// collapse — the web editor's `connections` array, including ones whose
    /// ends could not be resolved (the web keeps and re-saves those too).</summary>
    public List<JsonObject> LayoutConnections { get; } = new();

    /// <summary>The registry the graph was loaded from (null = model had none).
    /// Read by the writer for `_loadedOptionValues` (DB Manager fields that
    /// ride along on each value) and as the merge base of a save.</summary>
    public JsonObject? Registry { get; set; }

    public int NodeIdCounter { get; set; } = 1;
    public int GroupIdCounter { get; set; } = 1;
    public int ConnectionIdCounter { get; set; } = 1;

    /// <summary>Directional-arrow ("spark") animation on every connection.</summary>
    public bool FlowAnimation { get => _flowAnimation; set => Set(ref _flowAnimation, value); }

    // Editing surface — assigned by GraphEditSession.Wire.
    public GraphPendingConnectionVm? PendingConnection { get; set; }
    public ICommand? DisconnectConnectorCommand { get; set; }
    public ICommand? RemoveConnectionCommand { get; set; }
    public ICommand? UndoCommand { get; set; }
    public ICommand? RedoCommand { get; set; }

    /// <summary>Unsaved native edits (node/group moves for now).</summary>
    public bool IsDirty { get => _isDirty; set => Set(ref _isDirty, value); }

    private string _modelBanner = string.Empty;
    /// <summary>Warning strip text (Base House / Solve All ON); empty = hidden.</summary>
    public string ModelBanner { get => _modelBanner; set { if (Set(ref _modelBanner, value)) Raise(nameof(HasModelBanner)); } }
    public bool HasModelBanner => !string.IsNullOrEmpty(_modelBanner);

    private string _censusText = string.Empty;
    /// <summary>"n containers / m groups / k elements / a actions (hh:mm:ss)".</summary>
    public string CensusText { get => _censusText; set => Set(ref _censusText, value); }

    public string Summary { get => _summary; set => Set(ref _summary, value); }

    /// <summary>Notes from the loader (unknown node ids, missing ports…).</summary>
    public List<string> Warnings { get; } = new();
}
