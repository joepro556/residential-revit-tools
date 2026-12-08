// =============================================================================
// CTR.App — Workset Assigner
// =============================================================================
// Shared "put this element on its mapped workset" logic, used two ways:
//
//   • WorksetAssigner.AssignExisting — the one-shot sweep behind the "Assign
//     Existing Elements" button in Settings → Project Standards. Walks every
//     element of the mapped categories in one transaction. It NEVER creates,
//     renames, or deletes project worksets (that's the Create Worksets button
//     / Revit's own Worksets dialog) — categories mapped to a workset this
//     project doesn't have are reported and skipped.
//
//   • WorksetAssigner.TryAssign — per-element core, also called by
//     WorksetAssignUpdater for elements as they're created (the updater runs
//     inside the triggering transaction, so it never opens its own).
//
// An element is only ever MOVED between user worksets — elements whose
// Workset parameter is missing or read-only (view-specific elements, members
// of model groups) are skipped and counted, never errored.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.Worksets;

/// <summary>Result of an <see cref="WorksetAssigner.AssignExisting"/> sweep.</summary>
public sealed class WorksetAssignResult
{
    /// <summary>Mapped workset names this project doesn't have — their
    /// categories were skipped entirely (nothing is ever created).</summary>
    public List<string> MissingWorksets { get; } = new();
    public int Assigned       { get; set; }
    public int AlreadyCorrect { get; set; }
    public int Skipped        { get; set; }   // read-only Workset param (groups, view-specific)
}

public static class WorksetAssigner
{
    /// <summary>
    /// Name → id of every user workset in <paramref name="doc"/>
    /// (case-insensitive). Cheap enough to rebuild per call.
    /// </summary>
    public static Dictionary<string, WorksetId> UserWorksetsByName(Document doc)
    {
        var byName = new Dictionary<string, WorksetId>(StringComparer.OrdinalIgnoreCase);
        foreach (var ws in new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset))
            byName[ws.Name] = ws.Id;
        return byName;
    }

    /// <summary>
    /// Move one element to <paramref name="target"/> if its Workset parameter
    /// exists, is writable, and differs. Returns: true = changed,
    /// false = already correct, null = not assignable (skipped).
    /// Must be called inside an open transaction (or an updater's Execute).
    /// </summary>
    public static bool? TryAssign(Element element, WorksetId target)
    {
        var param = element.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM);
        if (param == null || param.IsReadOnly)
            return null;
        if (param.AsInteger() == target.IntegerValue)
            return false;
        param.Set(target.IntegerValue);
        return true;
    }

    /// <summary>
    /// Parse the "OST_Walls" → workset-name map into BuiltInCategory keys,
    /// dropping unparseable entries (from a hand-edited or future-version file).
    /// </summary>
    public static Dictionary<BuiltInCategory, string> ParseCategoryMap(
        IReadOnlyDictionary<string, string> categoryWorksets)
    {
        var map = new Dictionary<BuiltInCategory, string>();
        foreach (var (key, ws) in categoryWorksets)
        {
            if (Enum.TryParse<BuiltInCategory>(key, ignoreCase: true, out var bic)
                && bic != BuiltInCategory.INVALID
                && !string.IsNullOrWhiteSpace(ws))
                map[bic] = ws;
        }
        return map;
    }

    /// <summary>
    /// Sweep the whole model: every element of a mapped category is moved to
    /// its mapped workset. Assign-only — mapped worksets missing from the
    /// project are reported in the result and their categories skipped. One
    /// transaction; throws only on transaction-level failure (the caller
    /// reports it). The document must be workshared.
    /// </summary>
    public static WorksetAssignResult AssignExisting(
        Document doc, IReadOnlyDictionary<string, string> categoryWorksets)
    {
        var result = new WorksetAssignResult();
        var map    = ParseCategoryMap(categoryWorksets);
        if (map.Count == 0) return result;

        // Drop mappings whose workset doesn't exist here (never create).
        var byName = UserWorksetsByName(doc);
        result.MissingWorksets.AddRange(map.Values
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => !byName.ContainsKey(n)));
        foreach (var bic in map.Where(kv => !byName.ContainsKey(kv.Value))
                               .Select(kv => kv.Key).ToList())
            map.Remove(bic);
        if (map.Count == 0) return result;

        using var tx = new Transaction(doc, "Assign Worksets by Category");
        tx.Start();

        var collector = new FilteredElementCollector(doc)
            .WherePasses(new ElementMulticategoryFilter(map.Keys.ToList()))
            .WhereElementIsNotElementType();

        foreach (var element in collector)
        {
            var bic = element.Category?.BuiltInCategory ?? BuiltInCategory.INVALID;
            if (!map.TryGetValue(bic, out var wsName)
                || !byName.TryGetValue(wsName, out var target))
                continue;

            switch (TryAssign(element, target))
            {
                case true:  result.Assigned++;       break;
                case false: result.AlreadyCorrect++; break;
                case null:  result.Skipped++;        break;
            }
        }

        tx.Commit();
        return result;
    }
}
