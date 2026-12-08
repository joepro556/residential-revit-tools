// =============================================================================
// CTR.App — Family Loader
// =============================================================================
// The map files only store family + type names — not .rfa paths. If a
// referenced family isn't yet loaded in the project, we can find the matching
// .rfa by filename (convention: family name = rfa filename) under the shared
// X:\RevitLibrary root and call Document.LoadFamily on it. This saves the
// user from having to pre-load every family into their template.
//
// Caller owns the surrounding Transaction (LoadFamily mutates the model).
// LoadFamily is invoked through SilentFamilyLoadOptions so a name collision
// never opens a modal prompt — opening a modal dialog from inside an open
// Revit transaction is a documented crash trigger.
// =============================================================================

using System.IO;
using Autodesk.Revit.DB;
using Path = System.IO.Path;   // disambiguate vs Autodesk.Revit.DB.Path (geometry)

namespace CTR.App.Cad2Revit;

/// <summary>
/// Suppresses the "family already exists" / "shared family" prompts that
/// Document.LoadFamily would otherwise raise. We always overwrite project
/// values with the library file and reuse the project copy of any nested
/// shared family (matches the IronPython script's de-facto behaviour:
/// the script never had a chance to answer the prompt, so it just ate it).
/// </summary>
internal sealed class SilentFamilyLoadOptions : IFamilyLoadOptions
{
    public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
    {
        overwriteParameterValues = true;
        return true;
    }

    public bool OnSharedFamilyFound(
        Family sharedFamily,
        bool familyInUse,
        out FamilySource source,
        out bool overwriteParameterValues)
    {
        source = FamilySource.Family;
        overwriteParameterValues = false;
        return true;
    }
}

public sealed record FamilyLoadResult(
    HashSet<string> Loaded,           // family names successfully loaded this run
    HashSet<string> MissingInLibrary, // referenced names with no matching .rfa
    Dictionary<string, string> RequestedToActualName // map's family name → loaded Revit family.Name (only when they differ)
);

public static class FamilyLoader
{
    /// <summary>
    /// Walk <paramref name="rootDir"/> recursively and return
    /// {family_name → .rfa path}. The family name is the filename without
    /// the .rfa extension. Earliest-encounter wins on collisions, so the
    /// library should be organised so names are unique across subfolders.
    /// </summary>
    public static Dictionary<string, string> BuildRfaIndex(string rootDir)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(rootDir)) return index;

        foreach (var path in Directory.EnumerateFiles(rootDir, "*.rfa", SearchOption.AllDirectories))
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (!index.ContainsKey(name)) index[name] = path;
        }
        return index;
    }

    /// <summary>
    /// Pull every unique family name referenced across the supplied maps.
    /// </summary>
    public static HashSet<string> CollectRequiredFamilyNames(
        IEnumerable<SizedMap> sizedMaps,
        IEnumerable<FlatMap>  flatMaps)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var m in sizedMaps)
            foreach (var entry in m.ByStyle.Values)
            {
                string fam = (entry.Family ?? string.Empty).Trim();
                if (fam.Length > 0) names.Add(fam);
            }

        foreach (var m in flatMaps)
            foreach (var entry in m.ByStyle.Values)
            {
                string fam = (entry.Family ?? string.Empty).Trim();
                if (fam.Length > 0) names.Add(fam);
            }

        return names;
    }

    /// <summary>
    /// Load any required family that isn't already in the project. Returns
    /// (loaded, missing_in_library) — names that were loaded, and names we
    /// couldn't find a matching .rfa for. Must run inside an open Transaction.
    /// </summary>
    public static FamilyLoadResult LoadMissing(
        Document doc,
        IEnumerable<string> requiredNames,
        IReadOnlyDictionary<string, string> rfaIndex)
    {
        // Case-insensitive — the map text is user-typed and should not need
        // to match the family's casing exactly to be considered "already loaded".
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Family fam in new FilteredElementCollector(doc).OfClass(typeof(Family)))
        {
            string nm = WallTypeLibrary.GetName(fam);
            if (nm.Length > 0) existing.Add(nm);
        }

        var loaded  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var famName in requiredNames)
        {
            if (existing.Contains(famName)) continue;

            if (!rfaIndex.TryGetValue(famName, out var rfa))
            {
                missing.Add(famName);
                continue;
            }

            try
            {
                if (doc.LoadFamily(rfa, new SilentFamilyLoadOptions(), out var loadedFam))
                {
                    loaded.Add(famName);
                    existing.Add(famName);

                    // The .rfa filename does not always match the family's
                    // INTERNAL name (the name Revit shows under Project
                    // Browser → Families). Record an alias whenever they
                    // differ so the symbol-lookup pass can still find it.
                    string actualName = loadedFam != null
                        ? WallTypeLibrary.GetName(loadedFam)
                        : string.Empty;
                    if (actualName.Length > 0 &&
                        !string.Equals(actualName, famName, StringComparison.OrdinalIgnoreCase))
                    {
                        aliases[famName] = actualName;
                        existing.Add(actualName);
                    }
                }
                else
                {
                    // Already loaded under a different path — treat as present.
                    existing.Add(famName);
                }
            }
            catch
            {
                missing.Add(famName);
            }
        }

        return new FamilyLoadResult(loaded, missing, aliases);
    }
}
