// =============================================================================
// CTR.App — Smart Filter Engine
// =============================================================================
// Read-only queries behind the Smart Filter dialog. Everything here operates
// on an in-memory working set of elements (either the user's pre-existing
// selection or a category pick from the active view) — no transactions, no
// model mutation. The command applies the final result via
// Selection.SetElementIds after the dialog closes.
//
// Parameter values are compared as DISPLAY strings (AsValueString first, then
// a storage-type fallback), so what the user picks in the value dropdown is
// exactly what the filter matches — "8\"" matches the way the Properties
// palette shows it, not the internal decimal feet.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.SmartFilter;

/// <summary>One category row for the dialog's checkbox dropdown.</summary>
public sealed record CategoryEntry(ElementId Id, string Name, int Count);

public static class SmartFilterEngine
{
    /// <summary>
    /// Every category with at least one (non-type) element visible in
    /// <paramref name="view"/>, with its element count, sorted by name.
    /// </summary>
    public static List<CategoryEntry> CategoriesInView(Document doc, View view)
    {
        return new FilteredElementCollector(doc, view.Id)
            .WhereElementIsNotElementType()
            .Where(e => e.Category != null)
            .GroupBy(e => e.Category!.Id)
            .Select(g => new CategoryEntry(g.Key, g.First().Category!.Name, g.Count()))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>All elements of the given categories visible in the view.</summary>
    public static List<Element> CollectByCategories(
        Document doc, View view, ICollection<ElementId> categoryIds)
    {
        var wanted = new HashSet<ElementId>(categoryIds);
        return new FilteredElementCollector(doc, view.Id)
            .WhereElementIsNotElementType()
            .Where(e => e.Category != null && wanted.Contains(e.Category.Id))
            .ToList();
    }

    /// <summary>
    /// Names of instance parameters that carry a value on at least one element
    /// of the working set (a parameter no element has a value for can never
    /// match anything, so it's noise in the list).
    /// </summary>
    public static List<string> InstanceParameterNames(IEnumerable<Element> elements)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in elements)
            foreach (Parameter p in e.Parameters)
                if (p.HasValue && !string.IsNullOrEmpty(p.Definition?.Name))
                    names.Add(p.Definition!.Name);
        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Same as <see cref="InstanceParameterNames"/> but over each
    /// element's type (walls → wall type, instances → symbol, …).</summary>
    public static List<string> TypeParameterNames(Document doc, IEnumerable<Element> elements)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in DistinctTypes(doc, elements))
            foreach (Parameter p in t.Parameters)
                if (p.HasValue && !string.IsNullOrEmpty(p.Definition?.Name))
                    names.Add(p.Definition!.Name);
        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Distinct display values of an instance parameter across the set.</summary>
    public static List<string> InstanceValues(
        Document doc, IEnumerable<Element> elements, string paramName)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in elements)
        {
            string? v = DisplayValue(doc, e.LookupParameter(paramName));
            if (v != null) values.Add(v);
        }
        return values.OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Distinct display values of a type parameter across the set's types.</summary>
    public static List<string> TypeValues(
        Document doc, IEnumerable<Element> elements, string paramName)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in DistinctTypes(doc, elements))
        {
            string? v = DisplayValue(doc, t.LookupParameter(paramName));
            if (v != null) values.Add(v);
        }
        return values.OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Elements of the working set matching every active criterion (AND). A
    /// criterion is active when both its parameter name and value are non-null;
    /// with no active criteria the whole set passes (category-only filtering).
    /// </summary>
    public static List<Element> Filter(
        Document doc, IEnumerable<Element> elements,
        string? typeParam, string? typeValue,
        string? instParam, string? instValue)
    {
        bool byType = typeParam != null && typeValue != null;
        bool byInst = instParam != null && instValue != null;
        var typeCache = new Dictionary<ElementId, Element?>();

        return elements.Where(e =>
        {
            if (byInst
                && DisplayValue(doc, e.LookupParameter(instParam!)) != instValue)
                return false;
            if (byType)
            {
                var t = TypeOf(doc, e, typeCache);
                if (t == null
                    || DisplayValue(doc, t.LookupParameter(typeParam!)) != typeValue)
                    return false;
            }
            return true;
        }).ToList();
    }

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    private static IEnumerable<Element> DistinctTypes(Document doc, IEnumerable<Element> elements)
    {
        var seen  = new HashSet<ElementId>();
        var cache = new Dictionary<ElementId, Element?>();
        foreach (var e in elements)
        {
            var t = TypeOf(doc, e, cache);
            if (t != null && seen.Add(t.Id))
                yield return t;
        }
    }

    private static Element? TypeOf(Document doc, Element e, Dictionary<ElementId, Element?> cache)
    {
        var typeId = e.GetTypeId();
        if (typeId == ElementId.InvalidElementId) return null;
        if (!cache.TryGetValue(typeId, out var t))
        {
            t = doc.GetElement(typeId);
            cache[typeId] = t;
        }
        return t;
    }

    /// <summary>
    /// The parameter's user-facing value: AsValueString (unit-formatted, the
    /// Properties-palette rendering) when available, otherwise a raw
    /// storage-type fallback. Null when the parameter is missing or empty.
    /// </summary>
    public static string? DisplayValue(Document doc, Parameter? p)
    {
        if (p == null || !p.HasValue) return null;

        string? v = null;
        try { v = p.AsValueString(); } catch { /* not every param supports it */ }

        if (string.IsNullOrEmpty(v))
        {
            v = p.StorageType switch
            {
                StorageType.String    => p.AsString(),
                StorageType.Integer   => p.AsInteger().ToString(),
                StorageType.Double    => p.AsDouble().ToString("0.####"),
                StorageType.ElementId => NameOf(doc, p.AsElementId()),
                _                     => null,
            };
        }
        return string.IsNullOrEmpty(v) ? null : v;
    }

    private static string? NameOf(Document doc, ElementId id)
        => id == ElementId.InvalidElementId ? null : doc.GetElement(id)?.Name;
}
