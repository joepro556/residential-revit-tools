// =============================================================================
// CTR.App — Nested Parameter Reader
// =============================================================================
// Read-only side of Parameter Copy. Lists the families nested inside the
// family document being edited and, for one of them, every family parameter
// it defines — name, data type, group, instance/type, shared GUID, formula,
// current value — by opening the nested family with Document.EditFamily and
// closing it again without saving.
//
// EditFamily MUST run outside any open transaction on the parent document.
// Both methods here only read; nothing in either document changes.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.FamilyParams;

/// <summary>A family nested in the parent family document.</summary>
public sealed class NestedFamilyEntry
{
    public NestedFamilyEntry(ElementId id, string name, string category, int instanceCount)
    {
        Id            = id;
        Name          = name;
        Category      = category;
        InstanceCount = instanceCount;
    }

    public ElementId Id            { get; }
    public string    Name          { get; }
    public string    Category      { get; }
    public int       InstanceCount { get; }

    public string Display => InstanceCount switch
    {
        0 => $"{Name}  (not placed)",
        1 => $"{Name}  (1 instance)",
        _ => $"{Name}  ({InstanceCount} instances)",
    };
}

/// <summary>One family parameter of a nested family, as read from its own document.</summary>
public sealed class NestedParamInfo
{
    public string      Name       { get; init; } = string.Empty;
    public ForgeTypeId DataType   { get; init; } = new();
    public ForgeTypeId Group      { get; init; } = GroupTypeId.General;
    public bool        IsInstance { get; init; }
    public bool        IsShared   { get; init; }
    public Guid        SharedGuid { get; init; }
    public string?     Formula    { get; init; }
    public bool        IsReporting{ get; init; }
    public bool        IsBuiltIn  { get; init; }
    public StorageType Storage    { get; init; }
    /// <summary>double / int / string from the nested family's current type; null when
    /// unset or when the value is an ElementId (materials, family types) that cannot
    /// cross documents.</summary>
    public object?     Value      { get; init; }
    public string      ValueText  { get; init; } = string.Empty;
    /// <summary>True when the data type is a family category (a "Family Type" parameter).</summary>
    public bool        IsFamilyTypeParam { get; init; }

    public bool HasFormula => !string.IsNullOrWhiteSpace(Formula);

    public string KindText => IsInstance ? "instance" : "type";
}

public static class NestedParameterReader
{
    /// <summary>Every loadable family nested in <paramref name="doc"/>, by name.</summary>
    public static List<NestedFamilyEntry> NestedFamilies(Document doc)
    {
        var counts = new Dictionary<ElementId, int>();
        foreach (var fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
        {
            var famId = fi.Symbol?.Family?.Id;
            if (famId == null) continue;
            counts[famId] = counts.TryGetValue(famId, out int n) ? n + 1 : 1;
        }

        var list = new List<NestedFamilyEntry>();
        foreach (var f in new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>())
        {
            bool editable;
            try { editable = f.IsEditable && !f.IsInPlace; } catch { editable = false; }
            if (!editable) continue;

            string cat;
            try { cat = f.FamilyCategory?.Name ?? string.Empty; } catch { cat = string.Empty; }
            list.Add(new NestedFamilyEntry(f.Id, f.Name, cat, counts.TryGetValue(f.Id, out int n) ? n : 0));
        }
        return list.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Open <paramref name="nested"/> for reading and collect its family
    /// parameters. Must run outside any transaction on <paramref name="parentDoc"/>.
    /// Returns an empty list with <paramref name="error"/> set when the family
    /// could not be opened.
    /// </summary>
    public static List<NestedParamInfo> ReadParameters(Document parentDoc, Family nested, out string? error)
    {
        error = null;
        var result = new List<NestedParamInfo>();
        Document? famDoc = null;
        try
        {
            famDoc = parentDoc.EditFamily(nested);
            if (famDoc == null)
            {
                error = $"Revit could not open \"{nested.Name}\" for reading.";
                return result;
            }

            var fm      = famDoc.FamilyManager;
            var current = fm.CurrentType;
            foreach (FamilyParameter fp in fm.Parameters)
            {
                try { result.Add(Describe(fp, current)); }
                catch (Exception ex)
                {
                    string name;
                    try { name = fp.Definition.Name; } catch { name = "?"; }
                    result.Add(new NestedParamInfo { Name = name, ValueText = $"(unreadable: {ex.Message})" });
                }
            }
        }
        catch (Exception ex)
        {
            error = $"Could not read \"{nested.Name}\": {ex.Message}";
        }
        finally
        {
            try { famDoc?.Close(false); } catch { /* already closed */ }
        }

        return result
            .OrderBy(p => p.IsInstance ? 1 : 0)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static NestedParamInfo Describe(FamilyParameter fp, FamilyType? current)
    {
        var def      = fp.Definition;
        var dataType = def.GetDataType();
        ForgeTypeId group;
        try { group = def.GetGroupTypeId(); } catch { group = GroupTypeId.General; }

        bool isShared = false; Guid guid = Guid.Empty;
        try { isShared = fp.IsShared; if (isShared) guid = fp.GUID; } catch { isShared = false; }

        bool builtIn = false;
        try { builtIn = def is InternalDefinition idef && idef.BuiltInParameter != BuiltInParameter.INVALID; } catch { }

        string? formula = null;
        try { formula = fp.Formula; } catch { }

        bool reporting = false;
        try { reporting = fp.IsReporting; } catch { }

        bool familyType = false;
        try { familyType = Category.IsBuiltInCategory(dataType); } catch { }

        object? value = null; string text = string.Empty;
        if (current != null)
        {
            try
            {
                if (current.HasValue(fp))
                {
                    switch (fp.StorageType)
                    {
                        case StorageType.Double:
                            double? d = current.AsDouble(fp);
                            if (d.HasValue)
                            {
                                value = d.Value;
                                text  = current.AsValueString(fp) ?? d.Value.ToString();
                            }
                            break;
                        case StorageType.Integer:
                            int? i = current.AsInteger(fp);
                            if (i.HasValue)
                            {
                                value = i.Value;
                                text  = current.AsValueString(fp) ?? i.Value.ToString();
                            }
                            break;
                        case StorageType.String:
                            value = current.AsString(fp);
                            text  = (string?)value ?? string.Empty;
                            break;
                        case StorageType.ElementId:
                            text  = current.AsValueString(fp) ?? string.Empty;
                            break;
                    }
                }
            }
            catch { /* value stays unknown */ }
        }

        return new NestedParamInfo
        {
            Name              = def.Name,
            DataType          = dataType,
            Group             = group,
            IsInstance        = fp.IsInstance,
            IsShared          = isShared,
            SharedGuid        = guid,
            Formula           = string.IsNullOrWhiteSpace(formula) ? null : formula,
            IsReporting       = reporting,
            IsBuiltIn         = builtIn,
            Storage           = fp.StorageType,
            Value             = value,
            ValueText         = text,
            IsFamilyTypeParam = familyType,
        };
    }
}
