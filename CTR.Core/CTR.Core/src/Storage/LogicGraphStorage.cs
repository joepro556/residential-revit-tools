// =============================================================================
// CTR.Core — Default ILogicGraphStorage Implementation
// =============================================================================
// Reads/writes the JSON blob via ExtensibleStorageManager and (de)serialises
// it into the typed schema POCOs.
//
// Section setters follow the read-modify-write pattern from
// ctr_storage.py: load full document, mutate one section, save the whole
// document back. This is intentional — partial writes would lose other tools'
// data because ExtensibleStorage only stores one JSON blob.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using CTR.Core.Schema;

namespace CTR.Core.Storage;

public sealed class LogicGraphStorage : ILogicGraphStorage
{
    // System.Text.Json options applied across the assembly. WriteIndented
    // mirrors the Python writer (json.dumps(..., indent=2)) so the on-disk
    // diffs are stable across language ports.
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    // -------------------------------------------------------------------------
    // Document-level
    // -------------------------------------------------------------------------

    public bool HasData(Document doc) => ExtensibleStorageManager.HasData(doc);

    public LogicGraphData? Load(Document doc)
    {
        string? raw = ExtensibleStorageManager.LoadRaw(doc);
        if (raw == null)
            return null;

        // Throw on parse failure rather than silently returning null. A null
        // here was historically indistinguishable from "no data exists" and
        // masked POCO/JSON drift. Callers that want graceful fallback should
        // catch InvalidOperationException or use LoadAsJson() instead.
        try
        {
            return JsonSerializer.Deserialize<LogicGraphData>(raw, Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                "Failed to parse CT | Revit JSON into typed schema. The on-disk "
              + "format may have evolved beyond what this version of the code "
              + "models. Use LoadAsJson() for tools that don't need typed "
              + "access, or update LogicGraphData.cs to match.",
                ex);
        }
    }

    public void Save(Document doc, LogicGraphData data)
    {
        string json = JsonSerializer.Serialize(data, Json);
        ExtensibleStorageManager.SaveRaw(doc, json);
    }

    public JsonObject? LoadAsJson(Document doc)
    {
        string? raw = ExtensibleStorageManager.LoadRaw(doc);
        if (raw == null)
            return null;
        try
        {
            return JsonNode.Parse(raw) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void SaveJson(Document doc, JsonObject json)
    {
        string raw = json.ToIndentedJson();
        ExtensibleStorageManager.SaveRaw(doc, raw);
    }

    public bool Delete(Document doc) => ExtensibleStorageManager.Delete(doc);

    // -------------------------------------------------------------------------
    // Section getters
    // -------------------------------------------------------------------------

    public IReadOnlyDictionary<string, OptionData> GetOptions(Document doc)
        => Load(doc)?.Options ?? new Dictionary<string, OptionData>();

    public IReadOnlyDictionary<string, SubOptionData> GetSubOptions(Document doc)
        => Load(doc)?.SubOptions ?? new Dictionary<string, SubOptionData>();

    public IReadOnlyDictionary<string, OptionData> GetAllOptions(Document doc)
    {
        var data = Load(doc);
        var combined = new Dictionary<string, OptionData>();
        if (data == null) return combined;

        foreach (var kv in data.Options) combined[kv.Key] = kv.Value;

        // SubOptions share enough fields with Options for the merge view; we
        // project the relevant ones here. Callers needing SubOption-specific
        // fields (ParentOption, Universal) should use GetSubOptions instead.
        // RequiredByParent and Location MUST be carried over — the solver's
        // DependencyResolver auto-selects forced children from them (dropping
        // them silently diverged C# solves from the Python reference).
        foreach (var kv in data.SubOptions)
        {
            combined[kv.Key] = new OptionData
            {
                Description      = kv.Value.Description,
                Category         = kv.Value.Category,
                Required         = kv.Value.Required,
                Location         = kv.Value.Location,
                NoContainer      = kv.Value.NoContainer,
                Role             = kv.Value.Role,
                OptionValues     = kv.Value.OptionValues,
                RequiredByParent = kv.Value.RequiredByParent
            };
        }
        return combined;
    }

    public IReadOnlyDictionary<string, GroupData> GetGroups(Document doc)
        => Load(doc)?.Groups ?? new Dictionary<string, GroupData>();

    public GraphLayoutData? GetGraphLayout(Document doc) => Load(doc)?.GraphLayout;

    public IReadOnlyDictionary<string, ContainerData> GetContainers(Document doc)
        => Load(doc)?.Containers ?? new Dictionary<string, ContainerData>();

    public ContainerSettingsData? GetContainerSettings(Document doc)
        => Load(doc)?.ContainerSettings;

    public IReadOnlyList<ActionData> GetActions(Document doc)
        => Load(doc)?.Actions ?? new List<ActionData>();

    public CtrSettings GetSettings(Document doc)
        => Load(doc)?.Settings ?? CtrSettings.Defaults();

    public WallTypeMappingsData GetWallTypeMappings(Document doc)
        => Load(doc)?.WallTypeMappings ?? new WallTypeMappingsData();

    public BaseHouseStateData? GetBaseHouse(Document doc)
        => Load(doc)?.BaseHouse;


    // -------------------------------------------------------------------------
    // Section setters — read-modify-write to preserve other sections
    // -------------------------------------------------------------------------

    public void SetOptions(Document doc, IDictionary<string, OptionData> options)
        => MutateAndSave(doc, d => d.Options = new Dictionary<string, OptionData>(options));

    public void SetSubOptions(Document doc, IDictionary<string, SubOptionData> suboptions)
        => MutateAndSave(doc, d => d.SubOptions = new Dictionary<string, SubOptionData>(suboptions));

    public void SetGroups(Document doc, IDictionary<string, GroupData> groups)
        => MutateAndSave(doc, d => d.Groups = new Dictionary<string, GroupData>(groups));

    public void SetGraphLayout(Document doc, GraphLayoutData layout)
        => MutateAndSave(doc, d => d.GraphLayout = layout);

    public void SetContainers(Document doc, IDictionary<string, ContainerData> containers)
        => MutateAndSave(doc, d => d.Containers = new Dictionary<string, ContainerData>(containers));

    public void SetContainerSettings(Document doc, ContainerSettingsData settings)
        => MutateAndSave(doc, d => d.ContainerSettings = settings);

    public void SetActions(Document doc, IList<ActionData> actions)
        => MutateAndSave(doc, d => d.Actions = new List<ActionData>(actions));

    public void SetSettings(Document doc, CtrSettings settings)
        => MutateAndSave(doc, d => d.Settings = settings);

    public void SetWallTypeMappings(Document doc, WallTypeMappingsData mappings)
        => MutateAndSave(doc, d => d.WallTypeMappings = mappings);

    public void SetBaseHouse(Document doc, BaseHouseStateData? state)
        => MutateAndSave(doc, d => d.BaseHouse = state);

    public void UpdateContainer(Document doc, string valueCode, ContainerData container)
        => MutateAndSave(doc, d => d.Containers[valueCode] = container);

    public void DeleteContainer(Document doc, string valueCode)
        => MutateAndSave(doc, d => d.Containers.Remove(valueCode));

    // -------------------------------------------------------------------------
    // Convenience queries
    // -------------------------------------------------------------------------

    public bool ContainersGenerated(Document doc)
    {
        var s = GetContainerSettings(doc);
        return !string.IsNullOrEmpty(s?.GeneratedAt);
    }

    public (string? ValueCode, ContainerData? Container) GetContainerByViewName(
        Document doc, string viewName)
    {
        if (string.IsNullOrEmpty(viewName))
            return (null, null);

        string code = viewName.StartsWith("OPT_", StringComparison.Ordinal)
            ? viewName[4..]
            : viewName;

        var containers = GetContainers(doc);
        return containers.TryGetValue(code, out var c) ? (code, c) : (null, null);
    }

    public IReadOnlyList<OptionValueListItem> GetOptionValuesList(Document doc)
    {
        var data = Load(doc);
        var list = new List<OptionValueListItem>();
        if (data == null) return list;

        foreach (var (optCode, opt) in data.Options)
        {
            string cat = OptionCategories.Normalize(opt.Category);
            foreach (var (valueName, valueData) in opt.OptionValues)
            {
                list.Add(new OptionValueListItem
                {
                    Code          = optCode,
                    Value         = valueName,
                    Display       = $"{optCode} - {valueName}",
                    Category      = cat,
                    Dependent     = valueData.Dependent,
                    Required      = opt.Required,
                    AncestorChain = valueData.AncestorChain,
                    Depth         = valueData.Depth,
                    Type          = "Option"
                });
            }
        }

        foreach (var (optCode, opt) in data.SubOptions)
        {
            string cat = OptionCategories.Normalize(opt.Category);
            foreach (var (valueName, valueData) in opt.OptionValues)
            {
                list.Add(new OptionValueListItem
                {
                    Code          = optCode,
                    Value         = valueName,
                    Display       = $"{optCode} - {valueName}",
                    Category      = cat,
                    Dependent     = valueData.Dependent,
                    Required      = opt.Required,
                    AncestorChain = valueData.AncestorChain,
                    Depth         = valueData.Depth,
                    Type          = "SubOption",
                    Parent        = opt.ParentOption
                });
            }
        }

        return list;
    }

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    private void MutateAndSave(Document doc, Action<LogicGraphData> mutator)
    {
        var data = Load(doc) ?? new LogicGraphData();
        mutator(data);
        Save(doc, data);
    }
}
