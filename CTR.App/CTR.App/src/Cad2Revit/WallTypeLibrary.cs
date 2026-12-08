// =============================================================================
// CTR.App — Wall Type Library
// =============================================================================
// Resolves ACA wall styles to Revit WallTypes via wall_type_map.json + the
// curated WallTypes.rvt library (under <library>\_RevitStandards\). WallType
// is a system family so LoadFamily doesn't apply; instead we open the library
// .rvt as a background document and CopyElements the requested wall types
// into the active doc. Materials and the compound structure travel with each
// copied type.
//
// Caller must already be inside an active Transaction in the active doc
// (CopyElements is a model mutation).
// =============================================================================

using System.IO;
using Autodesk.Revit.DB;

namespace CTR.App.Cad2Revit;

public sealed record WallTypeResolveResult(
    Dictionary<string, WallType>      Resolved,        // ACA style → WallType in active doc
    List<(string AcaStyle, string Reason)> Skipped,    // unmappable styles + why
    List<string>                       NewlyImported); // Revit type names freshly copied this run

public static class WallTypeLibrary
{
    /// <summary>
    /// Resolve every ACA style in <paramref name="referencedStyles"/> to a
    /// Revit WallType in the active document. Existing types are reused;
    /// missing types are copied from <c>WallTypes.rvt</c> under
    /// <c>&lt;libraryRoot&gt;\_RevitStandards\</c>. Caller owns the
    /// surrounding Transaction.
    /// </summary>
    public static WallTypeResolveResult Resolve(
        Document doc,
        IEnumerable<string> referencedStyles,
        Dictionary<string, WallType> wallTypesByName,
        WallTypeMap mapping,
        string libraryRoot)
    {
        string wallTypesRvt = MapPaths.WallTypesRvtIn(libraryRoot);
        var resolved = new Dictionary<string, WallType>(StringComparer.Ordinal);
        var skipped  = new List<(string, string)>();
        var newlyImported = new List<string>();

        // Group ACA styles by their target Revit type name; lookup misses
        // accumulate into need_copy so we open the library once at the end.
        var needCopy = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var raw in referencedStyles)
        {
            string style = (raw ?? string.Empty).Trim();
            if (style.Length == 0) continue;

            string revitName = mapping.AcaToRevit.TryGetValue(style, out var rn)
                ? (rn ?? string.Empty).Trim()
                : string.Empty;

            if (revitName.Length == 0)
            {
                skipped.Add((style, "no mapping in wall_type_map.json"));
                continue;
            }

            if (wallTypesByName.TryGetValue(revitName, out var existing))
            {
                resolved[style] = existing;
                continue;
            }

            if (!needCopy.TryGetValue(revitName, out var bucket))
                needCopy[revitName] = bucket = new();
            bucket.Add(style);
        }

        if (needCopy.Count == 0)
            return new WallTypeResolveResult(resolved, skipped, newlyImported);

        if (!File.Exists(wallTypesRvt))
        {
            string reason = $"library .rvt not found: {wallTypesRvt}";
            foreach (var (_, acaStyles) in needCopy)
                foreach (var s in acaStyles) skipped.Add((s, reason));
            return new WallTypeResolveResult(resolved, skipped, newlyImported);
        }

        Document? libDoc = null;
        try
        {
            libDoc = doc.Application.OpenDocumentFile(wallTypesRvt);
        }
        catch (Exception ex)
        {
            string reason = $"failed to open library .rvt: {ex.Message}";
            foreach (var (_, acaStyles) in needCopy)
                foreach (var s in acaStyles) skipped.Add((s, reason));
            return new WallTypeResolveResult(resolved, skipped, newlyImported);
        }

        try
        {
            // Index the library's wall types by name.
            var libTypes = new Dictionary<string, WallType>(StringComparer.Ordinal);
            foreach (WallType wt in new FilteredElementCollector(libDoc).OfClass(typeof(WallType)))
                libTypes[GetName(wt)] = wt;

            // Stage the IDs we can copy and remember which we can't.
            var idsToCopy = new List<ElementId>();
            var missingInLib = new HashSet<string>(StringComparer.Ordinal);
            foreach (var revitName in needCopy.Keys)
            {
                if (libTypes.TryGetValue(revitName, out var wt))
                    idsToCopy.Add(wt.Id);
                else
                    missingInLib.Add(revitName);
            }

            foreach (var revitName in missingInLib)
                foreach (var s in needCopy[revitName])
                    skipped.Add((s, $"wall type '{revitName}' not found in library"));

            if (idsToCopy.Count > 0)
            {
                ElementTransformUtils.CopyElements(
                    libDoc, idsToCopy, doc, Transform.Identity, new CopyPasteOptions());

                // Re-scan active doc so newly-copied types are indexed by name.
                foreach (WallType wt in new FilteredElementCollector(doc).OfClass(typeof(WallType)))
                {
                    string nm = GetName(wt);
                    if (needCopy.ContainsKey(nm))
                        wallTypesByName[nm] = wt;
                }

                foreach (var (revitName, acaStyles) in needCopy)
                {
                    if (missingInLib.Contains(revitName)) continue;
                    if (wallTypesByName.TryGetValue(revitName, out var wt))
                    {
                        foreach (var s in acaStyles) resolved[s] = wt;
                        newlyImported.Add(revitName);
                    }
                    else
                    {
                        foreach (var s in acaStyles)
                            skipped.Add((s, $"copy from library did not produce '{revitName}'"));
                    }
                }
            }
        }
        finally
        {
            try { libDoc?.Close(false); } catch { /* best effort */ }
        }

        return new WallTypeResolveResult(resolved, skipped, newlyImported);
    }

    internal static string GetName(Element e)
    {
        try { return e.Name ?? string.Empty; }
        catch
        {
            try { return e.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_NAME)?.AsString() ?? string.Empty; }
            catch { return string.Empty; }
        }
    }
}
