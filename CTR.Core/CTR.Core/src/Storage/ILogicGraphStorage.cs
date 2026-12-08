// =============================================================================
// CTR.Core — Typed Storage Interface
// =============================================================================
// Strongly-typed CRUD over the CT | Revit ExtensibleStorage document. Every C#
// tool consumes this interface; production code uses LogicGraphStorage, tests
// can substitute an in-memory fake that doesn't touch Revit.
//
// Conventions:
//   - Read methods do NOT require a transaction.
//   - Write methods (Save*, Set*, Update*, Delete*) DO require an active
//     transaction. Caller owns the transaction lifecycle.
//   - Section setters preserve all other sections (read-modify-write).
// =============================================================================

using System.Collections.Generic;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using CTR.Core.Schema;

namespace CTR.Core.Storage;

public interface ILogicGraphStorage
{
    // -------------------------------------------------------------------------
    // Document-level
    // -------------------------------------------------------------------------

    bool HasData(Document doc);

    LogicGraphData? Load(Document doc);

    /// <summary>
    /// Untyped read — returns the document parsed as a JsonObject, or null if
    /// no data exists. Use this for tools that only inspect or rewrite top-level
    /// sections (e.g. PurgeSchema) and don't need typed access. Survives any
    /// POCO mismatch between this code and the on-disk JSON.
    /// </summary>
    JsonObject? LoadAsJson(Document doc);

    /// <summary>Save the entire document. Transaction required.</summary>
    void Save(Document doc, LogicGraphData data);

    /// <summary>
    /// Untyped write — pairs with LoadAsJson. Round-trips unknown fields
    /// because we never deserialise into POCOs. Transaction required.
    /// </summary>
    void SaveJson(Document doc, JsonObject json);

    /// <summary>Delete the CT | Revit DataStorage element entirely. Transaction required.</summary>
    bool Delete(Document doc);

    // -------------------------------------------------------------------------
    // Section getters (return empty if section / data missing)
    // -------------------------------------------------------------------------

    IReadOnlyDictionary<string, OptionData>     GetOptions(Document doc);
    IReadOnlyDictionary<string, SubOptionData>  GetSubOptions(Document doc);

    /// <summary>Options + SubOptions merged into one dictionary, keyed by code.</summary>
    IReadOnlyDictionary<string, OptionData>     GetAllOptions(Document doc);

    IReadOnlyDictionary<string, GroupData>      GetGroups(Document doc);
    GraphLayoutData?                            GetGraphLayout(Document doc);
    IReadOnlyDictionary<string, ContainerData>  GetContainers(Document doc);
    ContainerSettingsData?                      GetContainerSettings(Document doc);
    IReadOnlyList<ActionData>                   GetActions(Document doc);

    /// <summary>Returns settings with defaults applied for any missing fields.</summary>
    CtrSettings                             GetSettings(Document doc);
    WallTypeMappingsData                        GetWallTypeMappings(Document doc);

    /// <summary>Base House mode state — null when the mode has never been used.</summary>
    BaseHouseStateData?                         GetBaseHouse(Document doc);

    // -------------------------------------------------------------------------
    // Section setters (transaction REQUIRED)
    // -------------------------------------------------------------------------

    void SetOptions(Document doc, IDictionary<string, OptionData> options);
    void SetSubOptions(Document doc, IDictionary<string, SubOptionData> suboptions);
    void SetGroups(Document doc, IDictionary<string, GroupData> groups);
    void SetGraphLayout(Document doc, GraphLayoutData layout);
    void SetContainers(Document doc, IDictionary<string, ContainerData> containers);
    void SetContainerSettings(Document doc, ContainerSettingsData settings);
    void SetActions(Document doc, IList<ActionData> actions);
    void SetSettings(Document doc, CtrSettings settings);
    void SetWallTypeMappings(Document doc, WallTypeMappingsData mappings);

    /// <summary>Set (or clear, with null) the Base House mode state.</summary>
    void SetBaseHouse(Document doc, BaseHouseStateData? state);

    // -------------------------------------------------------------------------
    // Single-item helpers (transaction REQUIRED)
    // -------------------------------------------------------------------------

    void UpdateContainer(Document doc, string valueCode, ContainerData container);
    void DeleteContainer(Document doc, string valueCode);

    // -------------------------------------------------------------------------
    // Convenience queries
    // -------------------------------------------------------------------------

    /// <summary>True once Containers have been generated (ContainerSettings.GeneratedAt is set).</summary>
    bool ContainersGenerated(Document doc);

    /// <summary>Find a container by an "OPT_*" view name (or by raw value code).</summary>
    (string? ValueCode, ContainerData? Container) GetContainerByViewName(Document doc, string viewName);

    /// <summary>Flat list of every option value, useful for selectors and dialogs.</summary>
    IReadOnlyList<OptionValueListItem> GetOptionValuesList(Document doc);
}

/// <summary>Flattened option-value record for UI lists.</summary>
public sealed class OptionValueListItem
{
    public string       Code          { get; init; } = string.Empty;
    public string       Value         { get; init; } = string.Empty;
    public string       Display       { get; init; } = string.Empty;  // "CODE - Value"
    public string       Category      { get; init; } = OptionCategories.Other;
    public bool         Dependent     { get; init; }
    public bool         Required      { get; init; }
    public List<string> AncestorChain { get; init; } = new();
    public int          Depth         { get; init; }
    public string       Type          { get; init; } = "Option";       // "Option" | "SubOption"
    public string?      Parent        { get; init; }                   // SubOptions only
}
