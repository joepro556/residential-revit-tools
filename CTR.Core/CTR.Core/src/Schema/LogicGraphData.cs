// =============================================================================
// CTR.Core — Strongly-Typed Schema POCOs
// =============================================================================
// Mirror of the JSON document stored in ExtensibleStorage by the CT | Revit tools.
// Property names are PascalCase to round-trip with the existing Python writer
// (json.dumps preserves dict keys verbatim, and ctr_storage.py uses
// PascalCase keys throughout).
//
// Lowercase keys (e.g. GroupData.x / GraphLayout.nodes) are tagged with
// [JsonPropertyName].
//
// Reference for the JSON shape: lib/ctr_storage.py header docstring.
// =============================================================================

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CTR.Core.Schema;

/// <summary>
/// Base for every stored POCO: round-trips JSON keys this version of the
/// schema doesn't model (e.g. the graph editor's multi-parent "ParentValues"
/// on option values, or "Id" on actions) so a typed Load→Save cycle can never
/// silently strip data written by the web editor or the Python tools. Without
/// this, every typed Save (Generate Containers, Settings, Wall Type Mapper,
/// Solve) was deleting unmodeled keys from the model's storage.
/// </summary>
public abstract class SchemaExtensible
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }
}

/// <summary>Root document persisted to the CTRLogicGraphStorage entity.</summary>
public class LogicGraphData : SchemaExtensible
{
    public Dictionary<string, OptionData>     Options           { get; set; } = new();
    public Dictionary<string, SubOptionData>  SubOptions        { get; set; } = new();
    public Dictionary<string, GroupData>      Groups            { get; set; } = new();
    public GraphLayoutData?                   GraphLayout       { get; set; }
    public Dictionary<string, ContainerData>  Containers        { get; set; } = new();
    public ContainerSettingsData?             ContainerSettings { get; set; }
    public List<ActionData>                   Actions           { get; set; } = new();
    public CtrSettings?                   Settings          { get; set; }
    public WallTypeMappingsData?              WallTypeMappings  { get; set; }

    /// <summary>
    /// Base House mode bookkeeping — non-null with <see cref="BaseHouseStateData.Active"/>
    /// true while base option groups are temporarily moved into the Core (see
    /// BaseHousePipeline). Null / inactive in the normal state.
    /// </summary>
    public BaseHouseStateData?                BaseHouse         { get; set; }

    /// <summary>
    /// Project-scoped category catalogue used by the Logic Graph editor and
    /// downstream tools (container layout, dialog dropdowns). When empty,
    /// callers fall back to <see cref="OptionCategories"/>'s hardcoded
    /// defaults — so existing projects keep working without migration.
    /// </summary>
    public List<CategoryDef>                  Categories        { get; set; } = new();

    /// <summary>
    /// Project-scoped display names for the four Container Location codes
    /// (F/R/G/I), edited in the Logic Graph's "Container Location Names"
    /// dialog. Empty = the editor's defaults (Front / Rear / Garage /
    /// Interior). The CODES never change — the layout engine reads them —
    /// only what the editor shows (first letter of the name on the spinner).
    /// </summary>
    public List<LocationDef>                  Locations         { get; set; } = new();
}

/// <summary>
/// What an option is to the configurator (<see cref="OptionData.Role"/>).
/// Stored as these strings; null / unknown = <see cref="Choice"/>.
/// </summary>
public static class OptionRoles
{
    /// <summary>A buyer choice: its values are items the buyer selects (cards in the viewer).</summary>
    public const string Choice  = "Choice";

    /// <summary>
    /// A drawing variant: never picked directly. Each value is placed when
    /// every item in its <see cref="OptionValue.Conditions"/> is selected
    /// (e.g. "garage 4 ft extension at elevation G" = elevation G AND the
    /// 4 ft extension). Its values are not items in the export manifest.
    /// </summary>
    public const string Drawing = "Drawing";

    /// <summary>
    /// Always selected (plan locations such as "Kitchen LOCATION"): never a
    /// card, never picked, and a dependency on it always holds.
    /// </summary>
    public const string Fixed   = "Fixed";

    /// <summary>The canonical role for a stored value (null / blank / unknown → Choice).</summary>
    public static string Normalize(string? role)
    {
        if (string.Equals(role, Drawing, System.StringComparison.OrdinalIgnoreCase)) return Drawing;
        if (string.Equals(role, Fixed,   System.StringComparison.OrdinalIgnoreCase)) return Fixed;
        return Choice;
    }

    public static bool IsDrawing(string? role) => Normalize(role) == Drawing;
    public static bool IsFixed(string? role)   => Normalize(role) == Fixed;
    public static bool IsChoice(string? role)  => Normalize(role) == Choice;
}

/// <summary>One entry in <see cref="LogicGraphData.Locations"/>.</summary>
public class LocationDef : SchemaExtensible
{
    public string Code        { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

/// <summary>
/// One entry in <see cref="LogicGraphData.Categories"/>. Code is the short
/// trade prefix (e.g. "STR") that's stored on Options/SubOptions and parsed
/// out of option codes. DisplayName is the user-facing label shown in the
/// editor's dropdowns. ZonePositionDx/Dy are the direction multipliers off
/// the Core used by the directional container layout — (0, 1) means north
/// of Core, (1, 0) is east, etc. (0, 0) falls back to the "Other" zone
/// position at generation time.
/// </summary>
public class CategoryDef : SchemaExtensible
{
    public string Code            { get; set; } = string.Empty;
    public string DisplayName     { get; set; } = string.Empty;
    public int    ZonePositionDx  { get; set; }
    public int    ZonePositionDy  { get; set; }
}

// -----------------------------------------------------------------------------
// Options & SubOptions
// -----------------------------------------------------------------------------

public class OptionData : SchemaExtensible
{
    public string  Description { get; set; } = string.Empty;
    public string  Category    { get; set; } = OptionCategories.Other;
    public bool    Required    { get; set; }

    /// <summary>
    /// Per-option directional placement tag: "F" (Front), "R" (Rear),
    /// "G" (Garage), or "I" (Interior). Combined with the model orientation
    /// (CtrSettings.ModelFrontFaces + ModelGarageSide) to map to a
    /// cardinal direction during container generation. Defaults to "F".
    /// </summary>
    public string  Location    { get; set; } = "F";

    /// <summary>
    /// "No Container" — when true, Generate Containers creates no container
    /// for any value of this option, Assign Option doesn't offer it, and the
    /// Option Solver moves/deletes nothing for it (its values still take
    /// part in dependencies, recorded actions and wall-type mapping). Set in
    /// the Logic Graph editor's Edit Option dialog or the Schema Viewer.
    /// </summary>
    public bool    NoContainer { get; set; }

    /// <summary>
    /// <see cref="OptionRoles"/>: Choice (null), Drawing or Fixed. Set in the
    /// Logic Graph editor's Edit Option flyout.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role        { get; set; }

    public Dictionary<string, OptionValue> OptionValues { get; set; } = new();

    /// <summary>
    /// Required-by-parent links — when one of these parent values is selected,
    /// the solver auto-selects the named value (or the first value, if
    /// <see cref="RequiredByParentEntry.RequiredValue"/> is null). Written by
    /// the graph editor's <c>buildRequiredByParent</c>.
    /// </summary>
    public List<RequiredByParentEntry> RequiredByParent { get; set; } = new();
}

public class SubOptionData : SchemaExtensible
{
    public string  Description  { get; set; } = string.Empty;
    public string  Category     { get; set; } = OptionCategories.Other;
    public string? ParentOption { get; set; }
    public bool    Universal    { get; set; }
    public bool    Required     { get; set; }

    /// <summary>See <see cref="OptionData.Location"/>.</summary>
    public string  Location     { get; set; } = "F";

    /// <summary>See <see cref="OptionData.NoContainer"/>.</summary>
    public bool    NoContainer  { get; set; }

    /// <summary>See <see cref="OptionData.Role"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role         { get; set; }

    public Dictionary<string, OptionValue> OptionValues { get; set; } = new();

    /// <summary>See <see cref="OptionData.RequiredByParent"/>.</summary>
    public List<RequiredByParentEntry> RequiredByParent { get; set; } = new();
}

/// <summary>
/// Edge in the required-by-parent graph: "selecting <see cref="Parent"/>
/// (formatted as <c>OPT:Value</c>) auto-selects this option's
/// <see cref="RequiredValue"/>". Null <see cref="RequiredValue"/> means
/// "any value" — the solver falls back to the first declared value.
/// JSON keys are lowercase to round-trip with the graph editor's output.
/// </summary>
public class RequiredByParentEntry : SchemaExtensible
{
    [JsonPropertyName("parent")]        public string  Parent        { get; set; } = string.Empty;
    [JsonPropertyName("requiredValue")] public string? RequiredValue { get; set; }
}

public class OptionValue : SchemaExtensible
{
    public bool          Dependent      { get; set; }
    public string?       ParentValue    { get; set; }            // "OPT:Value" or null

    /// <summary>
    /// Every parent of a Dependent value ("OPT:Value"), one per incoming
    /// dependent wire; <see cref="ParentValue"/> is the first of them. Combined
    /// with OR, or AND when <see cref="HasAnd"/>. Null when not dependent.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ParentValues   { get; set; }

    public List<string>  AncestorChain  { get; set; } = new();   // ["OPT:Val", "OPT2:Val2"]
    public int           Depth          { get; set; }
    public bool          HasAnd         { get; set; }
    public bool          HasOr          { get; set; }
    public int?          HostElementId  { get; set; }            // Revit ElementId (integer)
    public double?       Width          { get; set; }            // mm, optional
    public double?       Height         { get; set; }            // mm, optional

    /// <summary>
    /// True when this value is part of the Base House — the configuration the
    /// model documents when Base House mode is toggled on (BaseHousePipeline
    /// moves the value's groups into the Core, reversibly). At most one value
    /// per option should carry the flag; the UIs enforce that.
    /// </summary>
    public bool          IsBase         { get; set; }

    /// <summary>
    /// Buyer-facing name of this value (e.g. "Chef Kitchen 1"), shown as the
    /// card name in the configurator. Null = fall back to the value name.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string?       DisplayName    { get; set; }

    /// <summary>
    /// Drawing options only (<see cref="OptionRoles.Drawing"/>): the items
    /// ("OPT:Value") that must ALL be selected for this drawing to be placed —
    /// the source of every wire into the value, of any wire type. Written by
    /// the Logic Graph editor; null for Choice and Fixed options.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Conditions     { get; set; }
}

// -----------------------------------------------------------------------------
// Groups (visual containers in the graph editor)
// -----------------------------------------------------------------------------

public class GroupData : SchemaExtensible
{
    public string       Description       { get; set; } = string.Empty;
    public string       Category          { get; set; } = OptionCategories.Other;
    public string       Value             { get; set; } = string.Empty;
    public List<string> ContainedOptions  { get; set; } = new();
    public List<string> ContainedGroups   { get; set; } = new();

    [JsonPropertyName("x")]      public double X      { get; set; }
    [JsonPropertyName("y")]      public double Y      { get; set; }
    [JsonPropertyName("width")]  public double Width  { get; set; }
    [JsonPropertyName("height")] public double Height { get; set; }
}

// -----------------------------------------------------------------------------
// Graph editor visual layout — opaque to most C# tools, kept as a JsonObject
// so we can round-trip without modelling every node/connection field.
// -----------------------------------------------------------------------------

public class GraphLayoutData : SchemaExtensible
{
    [JsonPropertyName("nodes")]                public JsonArray? Nodes               { get; set; }
    [JsonPropertyName("groups")]               public JsonArray? Groups              { get; set; }
    [JsonPropertyName("connections")]          public JsonArray? Connections         { get; set; }
    [JsonPropertyName("nodeIdCounter")]        public int        NodeIdCounter       { get; set; }
    [JsonPropertyName("groupIdCounter")]       public int        GroupIdCounter      { get; set; }
    [JsonPropertyName("connectionIdCounter")]  public int        ConnectionIdCounter { get; set; }
}

// -----------------------------------------------------------------------------
// Containers (generated by the Containers tool)
// -----------------------------------------------------------------------------

public class ContainerData : SchemaExtensible
{
    // mm coordinates — typed as double because the visualizer (JS) writes
    // decimal values. Most data is whole-mm but we accept fractional cleanly.
    public double  X          { get; set; }
    public double  Y          { get; set; }
    public double  Width      { get; set; }
    public double  Height     { get; set; }
    public string  Zone       { get; set; } = "CORE";      // STR/CAB/CORE/...
    public string  OptionCode { get; set; } = string.Empty;
    public string  ValueName  { get; set; } = string.Empty;
    public bool    Dependent  { get; set; }

    /// <summary>
    /// Source option's directional tag at generation time: "F"/"R"/"G"/"I".
    /// Stored on each container so downstream tools (Solver, AssignOption)
    /// don't need to re-derive it from the option definition.
    /// </summary>
    public string? Location   { get; set; }

    /// <summary>
    /// "OPT_CODE:ValueName" pointer to the parent value, or null for roots.
    /// Cached on the container so ContainerBoxes can build nesting groups
    /// without re-walking Options/SubOptions.
    /// </summary>
    public string? ParentValue { get; set; }

    /// <summary>0 = root option, 1 = direct child, 2 = grandchild, ...</summary>
    public int     Depth       { get; set; }

    public int?    ViewId     { get; set; }                // Revit ElementId
    public string? LevelName  { get; set; }                // optional, set by Flatshot
}

public class ContainerSettingsData : SchemaExtensible
{
    public double  ContainerWidth  { get; set; }
    public double  ContainerHeight { get; set; }
    public double  CoreCenterX     { get; set; }
    public double  CoreCenterY     { get; set; }

    /// <summary>Crop extent (mm) — the user-defined model area inside each container.</summary>
    public double  CropWidth       { get; set; }
    public double  CropHeight      { get; set; }

    /// <summary>Algorithm last used to generate positions: "directional", "graph", or "zone".</summary>
    public string? LayoutMode      { get; set; }

    /// <summary>Cardinal direction the home's front faces ("N"/"S"/"E"/"W") at generation time.</summary>
    public string? ModelFrontFaces { get; set; }

    /// <summary>Garage side ("L"/"R") at generation time.</summary>
    public string? ModelGarageSide { get; set; }

    /// <summary>Plan style ("standard"/"linear") chosen in the Generate
    /// Containers dialog. Persisted so the dialog round-trips the choice; the
    /// layout engine does not branch on it yet.</summary>
    public string? PlanStyle       { get; set; }

    public string? GeneratedAt     { get; set; }   // ISO datetime, set on first generation
    public string? LastUpdated     { get; set; }   // ISO datetime, set on subsequent runs
}

// -----------------------------------------------------------------------------
// Actions (recorded by Action Builder, executed by the Solver)
// -----------------------------------------------------------------------------

public class ActionData : SchemaExtensible
{
    public string  ActionType         { get; set; } = string.Empty;  // Add/Move/Trim/Change/Swap/SetParam/Remove
    public string  OptionCode         { get; set; } = string.Empty;
    public string  ValueName          { get; set; } = string.Empty;
    public string  ElementUniqueId    { get; set; } = string.Empty;
    public long    ElementId          { get; set; } = -1;   // Revit 2025 ElementId.Value is long
    public string  ElementDescription { get; set; } = "Element";

    /// <summary>
    /// Heterogeneous parameter bag. Keys depend on ActionType — see
    /// ActionExecutor for the contract per action type. Use the typed
    /// accessor extension methods in ActionParams.
    /// </summary>
    public Dictionary<string, JsonNode?> Params { get; set; } = new();
}

// -----------------------------------------------------------------------------
// Settings & Wall Type Mappings
// -----------------------------------------------------------------------------

public class CtrSettings : SchemaExtensible
{
    public bool   PreserveElementIDsInGroups { get; set; } = false;
    public bool   AddGridlinesToContainers   { get; set; } = false;
    public string MasterSetTitleBlock        { get; set; } = string.Empty;
    public bool   GenerateViewForNewLevels   { get; set; } = true;

    /// <summary>Cardinal direction the home's front faces. "N"/"S"/"E"/"W". Default "N".</summary>
    public string ModelFrontFaces            { get; set; } = "N";

    /// <summary>Side of the home the garage sits on. "L"/"R". Default "R".</summary>
    public string ModelGarageSide            { get; set; } = "R";

    /// <summary>
    /// Plan style: "standard" | "linear". Default "standard". The live value,
    /// shared by the Settings dialog and the Generate Containers dialog;
    /// snapshotted onto ContainerSettings.PlanStyle at generation time (the
    /// same dual treatment as ModelFrontFaces / ModelGarageSide).
    /// </summary>
    public string PlanStyle                   { get; set; } = "standard";

    /// <summary>
    /// Name of the active CAD2Revit map profile — the folder of map JSONs the
    /// Map Editor edits and the importer consumes. Empty (or "Default") means
    /// the maps directly in <c>_InteropMaps\</c>; a named profile lives in
    /// <c>_InteropMaps\Profiles\&lt;name&gt;\</c>. Profiles let ACA standards
    /// vary by job region. Per-project so each .rvt remembers its region.
    /// </summary>
    public string ActiveMapProfile           { get; set; } = string.Empty;

    public static CtrSettings Defaults() => new();
}

/// <summary>
/// WallTypeMapper rules. The Option Solver pipeline applies these between
/// HostElementSizer and ActionExecutor: any wall whose type matches
/// <see cref="PlaceholderWallType"/> gets re-typed to the
/// <see cref="WallTypeMapping.TargetWallType"/> of the first matching rule.
/// A rule matches when its <see cref="WallTypeMapping.OptionValue"/> is in
/// the user's effective selection AND either (a) its
/// <see cref="WallTypeMapping.MaterialID"/> equals the wall's
/// <c>Opt.MaterialID</c> instance parameter, or (b) the rule has a null
/// MaterialID (the per-OptionValue default for walls with no specific tag).
/// Algorithm mirrors <c>option_solver_logic.py.apply_wall_type_mappings</c>.
/// </summary>
public class WallTypeMappingsData : SchemaExtensible
{
    public bool   Enabled              { get; set; } = false;
    public string PlaceholderWallType  { get; set; } = "EXT - Placeholder";
    public List<WallTypeMapping> Mappings { get; set; } = new();
}

public class WallTypeMapping : SchemaExtensible
{
    /// <summary><c>OPT:Value</c> (e.g. "ELEV:A"). Rule fires only when this
    /// pair is in the user's effective selection.</summary>
    public string  OptionValue    { get; set; } = string.Empty;

    /// <summary>Optional. When set, the rule applies only to walls whose
    /// <c>Opt.MaterialID</c> instance parameter equals this. When null, the
    /// rule is the per-OptionValue default for walls with no MaterialID
    /// match (Python treats 0 as null too — same here).</summary>
    public int?    MaterialID     { get; set; }

    /// <summary>Wall type to switch the placeholder wall to. Must already
    /// exist in the project at Solve time.</summary>
    public string  TargetWallType { get; set; } = string.Empty;
}

// -----------------------------------------------------------------------------
// Base House mode (BaseHousePipeline)
// -----------------------------------------------------------------------------

/// <summary>
/// Persistent record of an active Base House session: which groups were moved
/// into the Core and by what translation, so Deactivate can replay the exact
/// inverse even if containers are later regenerated or edited. Travels with
/// the model (a colleague opening a model left in Base House mode sees the
/// toggle on and can turn it off).
/// </summary>
public class BaseHouseStateData : SchemaExtensible
{
    /// <summary><see cref="Mode"/> value: only base-flagged values were moved (Base House).</summary>
    public const string BaseHouseMode = "BaseHouse";
    /// <summary><see cref="Mode"/> value written by the Solve All toggle (REMOVED 2026-09-21; kept so legacy records still read).</summary>
    public const string SolveAllMode  = "SolveAll";

    public bool                Active      { get; set; }
    public string?             ActivatedAt { get; set; }   // ISO datetime

    /// <summary>
    /// Which tool activated the session — <see cref="BaseHouseMode"/>, or
    /// <see cref="SolveAllMode"/> in a model saved while the removed Solve All
    /// toggle (2026-09-14 .. 2026-09-21) was on. Absent → Base House.
    /// Deactivate replays whatever was recorded, regardless of mode.
    /// </summary>
    public string?             Mode        { get; set; }

    public List<BaseHouseMove> Moves       { get; set; } = new();

    /// <summary>
    /// Views where the moved base groups were halftoned at activation
    /// (Revit ElementId.Value), so Deactivate clears exactly those overrides.
    /// </summary>
    public List<long>          HalftonedViewIds { get; set; } = new();

    /// <summary>
    /// LEGACY: 3D views created by the removed Solve All toggle (Revit
    /// ElementId.Value). Deactivate still deletes exactly these
    /// (DxViewBuilder.DeleteRecordedViews). Always empty for Base House sessions.
    /// </summary>
    public List<long>          SolveAllViewIds  { get; set; } = new();
}

/// <summary>One container's worth of moved groups. Translation is in feet
/// (container → Core, as applied); Deactivate moves by the negation.</summary>
public class BaseHouseMove : SchemaExtensible
{
    public string     ValueCode    { get; set; } = string.Empty;  // "{Code}_{Value}"
    public List<long> GroupIds     { get; set; } = new();         // Revit ElementId.Value
    public double     TranslationX { get; set; }                  // feet
    public double     TranslationY { get; set; }                  // feet
}
