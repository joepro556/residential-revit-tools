// =============================================================================
// CTR.App — Family Swap catalog
// =============================================================================
// Swapping is FAMILY-level: picking a family means every type inside it, and
// every instance of every one of those types, is replaced. So the dialog's
// trees list families (grouped by category), never individual types.
//
// Entries are a SNAPSHOT, built inside a Revit API context and handed to the
// modeless dialog. Everything the dialog needs to render — type names, the
// model-wide instance count — is baked in here, so the dialog never touches
// the Document off-context.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.FamilySwap;

public sealed class FamilyEntry
{
    public required ElementId Id           { get; init; }
    public required string    CategoryName { get; init; }
    public required string    Name         { get; init; }

    /// <summary>Type names inside this family, ordered as the dialog shows them.</summary>
    public required IReadOnlyList<string> TypeNames { get; init; }

    /// <summary>
    /// The subset of <see cref="TypeNames"/> with at least one instance in the
    /// model. Only these get swapped, so only these can be "unmatched" against
    /// a target family. Empty on target entries. See FamilySwapEngine.BuildTypeMap.
    /// </summary>
    public IReadOnlyList<string> UsedTypeNames { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Instances of this family across the whole model. Counted only for the
    /// source (active-view) catalog — it's what the swap will act on, and the
    /// target catalog would pay 166 collector sweeps to learn something the
    /// dialog never shows. Zero on target entries.
    /// </summary>
    public int InstanceCount { get; init; }

    public override string ToString() => Name;

    public bool Matches(string filter)
        => filter.Length == 0
        || CategoryName.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || Name        .Contains(filter, StringComparison.OrdinalIgnoreCase);
}

public static class FamilyCatalog
{
    /// <summary>
    /// Families with at least one instance in <paramref name="view"/> — the
    /// "what am I replacing" list. Scoped to the view so the user picks from
    /// what they can see, even though the swap itself is model-wide.
    /// </summary>
    public static List<FamilyEntry> InActiveView(Document doc, View view)
    {
        var familyIds = new FilteredElementCollector(doc, view.Id)
            .OfClass(typeof(FamilyInstance))
            .WhereElementIsNotElementType()
            .Cast<FamilyInstance>()
            .Select(fi => fi.Symbol?.Family?.Id)
            .Where(id => id != null && id != ElementId.InvalidElementId)
            .Distinct();

        return familyIds
            .Select(id => doc.GetElement(id) as Family)
            .Where(f => f is { IsInPlace: false })
            .Select(f => Build(doc, f!, withInstanceCount: true))
            .OrderBy(e => e.CategoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy (e => e.Name,         StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Every loadable family in the project. In-place families are excluded —
    /// they're bound to their host element and can't be placed elsewhere.
    /// </summary>
    public static List<FamilyEntry> LoadedInProject(Document doc)
        => new FilteredElementCollector(doc)
            .OfClass(typeof(Family))
            .Cast<Family>()
            .Where(f => !f.IsInPlace)
            .Select(f => Build(doc, f, withInstanceCount: false))
            .OrderBy(e => e.CategoryName, StringComparer.OrdinalIgnoreCase)
            .ThenBy (e => e.Name,         StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static FamilyEntry Build(Document doc, Family f, bool withInstanceCount)
    {
        var symbols = SymbolsOf(doc, f);

        if (!withInstanceCount)
        {
            return new FamilyEntry
            {
                Id           = f.Id,
                CategoryName = f.FamilyCategory?.Name ?? "(uncategorized)",
                Name         = SafeName(f),
                TypeNames    = symbols.Select(SafeName).ToList(),
            };
        }

        // One collector sweep per type, reused for both the total and the
        // used-type list — the dialog and the engine must agree on which types
        // count as "in use", so they're derived from the same numbers.
        var counts = symbols.ToDictionary(s => s, s => FamilySwapEngine.CountInstancesOf(doc, s.Id));

        return new FamilyEntry
        {
            Id            = f.Id,
            CategoryName  = f.FamilyCategory?.Name ?? "(uncategorized)",
            Name          = SafeName(f),
            TypeNames     = symbols.Select(SafeName).ToList(),
            UsedTypeNames = symbols.Where(s => counts[s] > 0).Select(SafeName).ToList(),
            InstanceCount = counts.Values.Sum(),
        };
    }

    /// <summary>
    /// The family's types, ordered by name. One ordering, used everywhere —
    /// the dialog's tooltip, the unmatched-type prompt, and the "first type"
    /// fallback all have to agree on which type is first.
    /// </summary>
    public static List<FamilySymbol> SymbolsOf(Document doc, Family f)
        => f.GetFamilySymbolIds()
            .Select(id => doc.GetElement(id) as FamilySymbol)
            .Where(s => s != null)
            .Select(s => s!)
            .OrderBy(s => SafeName(s), StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string SafeName(Element e)
    {
        try { return e.Name ?? string.Empty; }
        catch
        {
            try { return e.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_NAME)?.AsString() ?? string.Empty; }
            catch { return string.Empty; }
        }
    }
}
