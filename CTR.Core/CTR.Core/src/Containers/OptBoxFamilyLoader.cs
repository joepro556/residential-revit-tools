// =============================================================================
// CTR.Core — OptBox Family Loader
// =============================================================================
// Locates (and, if necessary, loads) the OptBox family used to render
// container boundaries. The family carries four named types: Container,
// Group, Node, Core. Each is exposed via a dedicated property on the result
// so callers can pick the right symbol per container.
//
// TWO FLAVOURS of the family exist in the wild:
//   • Legacy DETAIL COMPONENT — view-specific, placed once per view.
//   • MODEL-BASED (Generic Model, 2026-09-20) — one instance per container
//     for the whole model. Its location IS the container's location: the
//     ContainerMoveUpdater / Sync Containers write a moved box back into the
//     stored ContainerData (see ContainerReconciler). IsModelBased tells the
//     drawers which placement + cleanup rules apply.
//
// Used by ContainerBoxes (re-draws boundaries in any view), GenerateContainers
// and the container reconciler.
//
// All operations require an active transaction (LoadFamily mutates the doc;
// Activate mutates the symbol).
// =============================================================================

using System.IO;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.Core.Containers;

public sealed class OptBoxSymbols
{
    public FamilySymbol? Container { get; init; }
    public FamilySymbol? Group     { get; init; }
    public FamilySymbol? Node      { get; init; }
    public FamilySymbol? Core      { get; init; }

    /// <summary>
    /// True when the loaded OptBox family belongs to a MODEL category
    /// (Generic Model): boxes are model-wide, one per container, and a
    /// moved box is written back into the container record. False for the
    /// legacy detail-component family (view-specific, placed per view).
    /// </summary>
    public bool IsModelBased { get; init; }

    public bool HasAny => Container != null || Group != null || Node != null || Core != null;
}

public static class OptBoxFamilyLoader
{
    /// <summary>Legacy detail-component family.</summary>
    public const string FamilyName = "OptBox";

    /// <summary>
    /// Model-based (Generic Model) family, 2026-09-21: ONE type named after
    /// the family, instance params Size.X / Size.Y / Size.Z /
    /// Label.Container / Opt.ContainerID. Preferred whenever it is loaded.
    /// </summary>
    public const string FamilyName3D = "OptBox_3D";

    /// <summary>
    /// Default network path the original pyRevit script reads from. Override
    /// per-call when the family lives elsewhere on the user's machine.
    /// </summary>
    public const string DefaultFamilyPath = @"X:\RevitLibrary\MISC.lib\TOOLS.fldr\OptBox.rfa";

    /// <summary>Default network path of the model-based family (tried first).</summary>
    public const string DefaultFamilyPath3D = @"X:\RevitLibrary\MISC.lib\TOOLS.fldr\OptBox_3D.rfa";

    private const string TypeContainer = "Container";
    private const string TypeGroup     = "Group";
    private const string TypeNode      = "Node";
    private const string TypeCore      = "Core";

    /// <summary>
    /// Find OptBox in the current doc; if absent, try loading from
    /// <paramref name="familyPath"/> (defaults to <see cref="DefaultFamilyPath"/>).
    /// Returns null when the family can't be found OR can't be loaded.
    /// </summary>
    public static OptBoxSymbols? Load(Document doc, string? familyPath = null)
    {
        var family = FindFamily(doc)
                  ?? TryLoadFamily(doc, familyPath ?? DefaultFamilyPath3D)
                  ?? (familyPath == null ? TryLoadFamily(doc, DefaultFamilyPath) : null);
        if (family == null)
            return null;

        FamilySymbol? container = null, group = null, node = null, core = null;
        FamilySymbol? first = null;
        int symbolCount = 0;

        foreach (var symbolId in family.GetFamilySymbolIds())
        {
            if (doc.GetElement(symbolId) is not FamilySymbol symbol)
                continue;

            symbolCount++;
            first ??= symbol;

            string? typeName = symbol
                .get_Parameter(BuiltInParameter.SYMBOL_NAME_PARAM)?
                .AsString();

            if (string.IsNullOrEmpty(typeName))
                continue;

            if (!symbol.IsActive)
                symbol.Activate();

            switch (typeName)
            {
                case TypeContainer: container = symbol; break;
                case TypeGroup:     group     = symbol; break;
                case TypeNode:      node      = symbol; break;
                case TypeCore:      core      = symbol; break;
            }
        }

        // A family with one type (OptBox_3D) — or without the named types —
        // uses that type for the container and Core boxes. Nesting Group /
        // Node boxes need their own types; they stay null otherwise.
        if (container == null && core == null && first != null && symbolCount == 1)
        {
            container = first;
            core      = first;
        }
        container ??= core;
        core      ??= container;

        var result = new OptBoxSymbols
        {
            Container    = container,
            Group        = group,
            Node         = node,
            Core         = core,
            IsModelBased = IsModelFamily(family)
        };
        return result.HasAny ? result : null;
    }

    /// <summary>True when the family's category is a model category (Generic Model etc.).</summary>
    public static bool IsModelFamily(Family family)
    {
        try { return family.FamilyCategory?.CategoryType == CategoryType.Model; }
        catch { return false; }
    }

    /// <summary>True when the instance belongs to either OptBox family (any type).</summary>
    public static bool IsOptBoxInstance(FamilyInstance instance)
    {
        try { return IsOptBoxFamilyName(instance.Symbol?.FamilyName); }
        catch { return false; }
    }

    public static bool IsOptBoxFamilyName(string? name)
        => name == FamilyName3D || name == FamilyName;

    /// <summary>The OptBox family already loaded in the document, or null.</summary>
    public static Family? FindLoadedFamily(Document doc) => FindFamily(doc);

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    /// <summary>
    /// Recursive search for <c>OptBox.rfa</c> under a library root (e.g. the
    /// Content Browser library). Returns the first match, or null when
    /// <paramref name="libraryRoot"/> is missing or no copy is present.
    /// Used by callers that prefer the user's configured library over the
    /// hardcoded <see cref="DefaultFamilyPath"/>.
    /// </summary>
    public static string? FindRfaInLibrary(string? libraryRoot)
    {
        if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot))
            return null;
        try
        {
            // The model-based family wins when the library has both.
            return Directory
                       .EnumerateFiles(libraryRoot, FamilyName3D + ".rfa", SearchOption.AllDirectories)
                       .FirstOrDefault()
                ?? Directory
                       .EnumerateFiles(libraryRoot, FamilyName + ".rfa", SearchOption.AllDirectories)
                       .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>OptBox_3D when loaded, else the legacy OptBox, else null.</summary>
    private static Family? FindFamily(Document doc)
    {
        Family? legacy = null;
        foreach (Family fam in new FilteredElementCollector(doc).OfClass(typeof(Family)))
        {
            if (fam.Name == FamilyName3D) return fam;
            if (fam.Name == FamilyName)   legacy = fam;
        }
        return legacy;
    }

    private static Family? TryLoadFamily(Document doc, string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            return doc.LoadFamily(path, out var family) ? family : null;
        }
        catch
        {
            return null;
        }
    }
}
