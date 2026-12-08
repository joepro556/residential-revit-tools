// =============================================================================
// CTR.App — Auto Dimensions: Supported categories
// =============================================================================
// The single source of truth for which element categories Auto Dimensions can
// dimension. Shared by the dialog (the Category Selection checkbox list + the
// model-selection filter) and the engine (reference gathering dispatch).
//
// Adding a category is a one-line edit here plus a gather branch in
// DimensionTargetFactory.
// =============================================================================

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.AutoDimension;

/// <summary>One supported category: its BuiltInCategory + a friendly label.</summary>
public sealed record DimCategory(BuiltInCategory Category, string Display);

public static class AutoDimensionCategories
{
    /// <summary>
    /// Supported categories, in dialog display order. The by-side layout
    /// dimensions walls, doors, and windows; grids / columns / casework /
    /// light fixtures are intentionally out of scope for this tool.
    /// </summary>
    public static readonly IReadOnlyList<DimCategory> Supported = new[]
    {
        new DimCategory(BuiltInCategory.OST_Walls,   "Walls"),
        new DimCategory(BuiltInCategory.OST_Doors,   "Doors"),
        new DimCategory(BuiltInCategory.OST_Windows, "Windows"),
    };

    private static readonly HashSet<BuiltInCategory> SupportedSet =
        new(Supported.Select(c => c.Category));

    /// <summary>The element's BuiltInCategory, or null if it has no category.</summary>
    public static BuiltInCategory? CategoryOf(Element e)
    {
        var id = e?.Category?.Id;
        if (id == null) return null;
        // Category.Id maps to a BuiltInCategory for built-in categories.
        var bic = (BuiltInCategory)id.Value;
        return SupportedSet.Contains(bic) ? bic : (BuiltInCategory?)null;
    }

    /// <summary>True if the element belongs to a category Auto Dimensions supports.</summary>
    public static bool IsSupported(Element e) => CategoryOf(e) != null;
}
