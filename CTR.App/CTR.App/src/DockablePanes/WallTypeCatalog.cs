// =============================================================================
// CTR.App — Wall Type Catalog (Content Browser "System" tab)
// =============================================================================
// Scans <library>\_RevitStandards\WallTypes.rvt for every WallType AND every
// wall sweep type (category Wall Sweeps / OST_Cornices — the trim profiles the
// Edge Trim button places) and hands the Content Browser a name + details +
// thumbnail per type. The scan opens the .rvt as a background document
// (open → read → close, same pattern the Families tab uses for type lists),
// so results are cached two ways:
//
//   - Thumbnails: PNGs rendered by Revit itself via ElementType.GetPreviewImage
//     (the same image the Type Selector shows). Auto-generated files land in
//     WallTypes.thumbs\auto\ next to the .rvt so one scan serves every
//     workstation on the share; a PNG dropped DIRECTLY in WallTypes.thumbs\
//     (named "<Type Name>.png") overrides the auto one. Wall SWEEP thumbs use
//     a sweeps\ subfolder at both levels (WallTypes.thumbs\sweeps\ for
//     overrides, auto\sweeps\ for rendered) so a sweep type and a wall type
//     sharing a name can't clobber each other's image. If the share is
//     read-only the cache falls back to %APPDATA%\CTR\Revit\WallTypeThumbs.
//   - Metadata: manifest.json in the cache dir records each type's kind +
//     details plus the .rvt's last-write timestamp. While the timestamp (and
//     manifest schema version) match, later sessions build the tree without
//     opening the .rvt at all. The pane's Refresh button forces a rescan.
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace CTR.App.DockablePanes;

/// <summary>One system-family type from the standards library, ready for
/// display. <see cref="IsSweep"/> separates wall sweep types (trim profiles)
/// from wall types — they render under different roots and insert via
/// different operations.</summary>
public sealed class WallTypeCatalogEntry
{
    public string  Name            { get; init; } = string.Empty;
    public string  DetailsMarkdown { get; init; } = string.Empty;
    public bool    IsSweep         { get; init; }
    /// <summary>Absolute path to the thumbnail PNG, or null when neither an
    /// override nor an auto-generated image exists for this type.</summary>
    public string? ThumbPath       { get; set; }
}

public static class WallTypeCatalog
{
    private const string ThumbsFolderName = "WallTypes.thumbs";
    private const string AutoSubfolder    = "auto";
    private const string SweepSubfolder   = "sweeps";
    private const string ManifestFileName = "manifest.json";
    private const int    ThumbSizePx      = 96;

    /// <summary>Bump when the manifest schema or the set of scanned element
    /// kinds changes — a mismatched version forces a rescan, so caches written
    /// before wall sweeps were catalogued (version &lt; 2) refresh themselves
    /// without waiting for the .rvt to be touched.</summary>
    private const int ManifestVersion = 2;

    /// <summary>
    /// Return every wall type in <paramref name="wallTypesRvt"/>, from the
    /// manifest cache when it's still current, otherwise by opening the .rvt
    /// (which also regenerates the auto thumbnails). Error is null on success.
    /// </summary>
    public static (List<WallTypeCatalogEntry> Entries, string? Error) Scan(
        Autodesk.Revit.ApplicationServices.Application app,
        string wallTypesRvt,
        bool forceRescan)
    {
        if (!File.Exists(wallTypesRvt))
            return (new(), $"Wall types library not found: {wallTypesRvt}");

        long sourceTicks    = File.GetLastWriteTimeUtc(wallTypesRvt).Ticks;
        string cacheDir     = ResolveCacheDir(wallTypesRvt);
        string manifestPath = Path.Combine(cacheDir, ManifestFileName);

        if (!forceRescan)
        {
            var cached = TryLoadManifest(manifestPath, sourceTicks);
            if (cached != null)
            {
                AttachThumbs(cached, wallTypesRvt, cacheDir);
                return (cached, null);
            }
        }

        List<WallTypeCatalogEntry> entries;
        try
        {
            entries = ScanDocument(app, wallTypesRvt, cacheDir);
        }
        catch (Exception ex)
        {
            return (new(), "Could not scan wall types library: " + ex.Message);
        }

        SaveManifest(manifestPath, sourceTicks, entries);
        AttachThumbs(entries, wallTypesRvt, cacheDir);
        return (entries, null);
    }

    // -------------------------------------------------------------------------
    // Live scan (opens the .rvt)
    // -------------------------------------------------------------------------

    private static List<WallTypeCatalogEntry> ScanDocument(
        Autodesk.Revit.ApplicationServices.Application app,
        string wallTypesRvt,
        string cacheDir)
    {
        var entries = new List<WallTypeCatalogEntry>();
        string autoDir      = Path.Combine(cacheDir, AutoSubfolder);
        string autoSweepDir = Path.Combine(autoDir, SweepSubfolder);
        try { Directory.CreateDirectory(autoSweepDir); } catch { /* thumbs become best-effort */ }

        var doc = app.OpenDocumentFile(wallTypesRvt);
        try
        {
            var wallTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(WallType))
                .Cast<WallType>()
                .Select(wt => (Type: wt, Name: GetName(wt)))
                .Where(t => t.Name.Length > 0)
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var (wt, name) in wallTypes)
            {
                entries.Add(new WallTypeCatalogEntry
                {
                    Name            = name,
                    DetailsMarkdown = BuildDetails(doc, wt),
                });
                TryRenderThumb(wt, Path.Combine(autoDir, SafeFileName(name) + ".png"));
            }

            // Wall sweep types (trim profiles) — same open pass, sibling root
            // in the tree. OST_Cornices is the Wall Sweeps category; reveals
            // live in OST_Reveals and are not catalogued (yet).
            var sweepTypes = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Cornices)
                .WhereElementIsElementType()
                .Cast<ElementType>()
                .Select(et => (Type: et, Name: GetName(et)))
                .Where(t => t.Name.Length > 0)
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var (et, name) in sweepTypes)
            {
                entries.Add(new WallTypeCatalogEntry
                {
                    Name            = name,
                    DetailsMarkdown = BuildSweepDetails(doc, et),
                    IsSweep         = true,
                });
                TryRenderThumb(et, Path.Combine(autoSweepDir, SafeFileName(name) + ".png"));
            }
        }
        finally
        {
            try { doc.Close(false); } catch { /* best-effort */ }
        }

        return entries;
    }

    /// <summary>Markdown for the bottom "Wall Type Details" panel: function,
    /// kind, overall width, and the compound layer structure. Single-line
    /// facts are separated by blank lines because the renderer folds
    /// consecutive lines into one paragraph.</summary>
    private static string BuildDetails(Document doc, WallType wt)
    {
        var sb = new StringBuilder();

        try { sb.AppendLine($"**Kind:** {wt.Kind}");            sb.AppendLine(); } catch { }
        try { sb.AppendLine($"**Function:** {wt.Function}");    sb.AppendLine(); } catch { }
        try
        {
            if (wt.Kind == WallKind.Basic)
            {
                sb.AppendLine($"**Width:** {FormatInches(wt.Width)}");
                sb.AppendLine();
            }
        }
        catch { }

        CompoundStructure? cs = null;
        try { cs = wt.GetCompoundStructure(); } catch { }
        if (cs != null)
        {
            sb.AppendLine("**Layers (exterior to interior):**");
            foreach (var layer in cs.GetLayers())
            {
                string material = "(by category)";
                try
                {
                    var m = doc.GetElement(layer.MaterialId);
                    if (m != null && !string.IsNullOrEmpty(m.Name)) material = m.Name;
                }
                catch { }
                sb.AppendLine($"- {LayerFunctionLabel(layer.Function)}: {material} — {FormatInches(layer.Width)}");
            }
        }

        return sb.ToString();
    }

    /// <summary>Markdown for a wall sweep type: the profile family carrying
    /// the trim's cross-section and the material. "Default profile" = the
    /// type sweeps a plain rectangle.</summary>
    private static string BuildSweepDetails(Document doc, ElementType et)
    {
        var sb = new StringBuilder();
        sb.AppendLine("**Kind:** Wall Sweep (trim profile)");
        sb.AppendLine();
        sb.AppendLine($"**Profile:** {ElementParamName(doc, et, "Profile") ?? "Default (rectangle)"}");
        sb.AppendLine();
        sb.AppendLine($"**Material:** {ElementParamName(doc, et, "Material") ?? "(by category)"}");
        return sb.ToString();
    }

    /// <summary>Name of the element an ElementId-valued parameter points at,
    /// or null when the parameter is missing/unset.</summary>
    private static string? ElementParamName(Document doc, ElementType et, string paramName)
    {
        try
        {
            var id = et.LookupParameter(paramName)?.AsElementId();
            if (id == null || id == ElementId.InvalidElementId) return null;
            string? name = doc.GetElement(id)?.Name;
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch { return null; }
    }

    private static string LayerFunctionLabel(MaterialFunctionAssignment f) => f switch
    {
        MaterialFunctionAssignment.Structure      => "Structure",
        MaterialFunctionAssignment.Substrate      => "Substrate",
        MaterialFunctionAssignment.Insulation     => "Insulation",
        MaterialFunctionAssignment.Finish1        => "Finish 1",
        MaterialFunctionAssignment.Finish2        => "Finish 2",
        MaterialFunctionAssignment.Membrane       => "Membrane",
        MaterialFunctionAssignment.StructuralDeck => "Structural Deck",
        _                                         => f.ToString(),
    };

    /// <summary>Feet → fractional inches (nearest 1/32), e.g. 0.60417 ft → 7 1/4".</summary>
    private static string FormatInches(double feet)
    {
        double inches = feet * 12.0;
        int whole = (int)Math.Floor(inches + 1e-9);
        int num   = (int)Math.Round((inches - whole) * 32.0);
        int den   = 32;
        if (num == 32) { whole++; num = 0; }
        while (num > 0 && num % 2 == 0) { num /= 2; den /= 2; }
        return num == 0 ? $"{whole}\""
             : whole == 0 ? $"{num}/{den}\""
             : $"{whole} {num}/{den}\"";
    }

    /// <summary>Render the type's preview via Revit's own preview generator —
    /// the same image the Type Selector shows. Best-effort: some types return
    /// null (wall sweep types often do), and a read-only cache dir just means
    /// no thumbnail.</summary>
    private static void TryRenderThumb(ElementType et, string pngPath)
    {
        try
        {
            using var bmp = et.GetPreviewImage(new System.Drawing.Size(ThumbSizePx, ThumbSizePx));
            bmp?.Save(pngPath, System.Drawing.Imaging.ImageFormat.Png);
        }
        catch { /* fall back to the shared glyph */ }
    }

    // -------------------------------------------------------------------------
    // Cache locations
    // -------------------------------------------------------------------------

    /// <summary>WallTypes.thumbs\ next to the .rvt — where user override PNGs
    /// live, regardless of where the auto cache ends up.</summary>
    private static string OverrideDir(string wallTypesRvt)
        => Path.Combine(Path.GetDirectoryName(wallTypesRvt) ?? string.Empty, ThumbsFolderName);

    /// <summary>Preferred cache dir is the shared thumbs folder next to the
    /// .rvt (one scan serves everyone); falls back to a per-machine %APPDATA%
    /// dir when the share is read-only.</summary>
    private static string ResolveCacheDir(string wallTypesRvt)
    {
        string primary = OverrideDir(wallTypesRvt);
        try
        {
            Directory.CreateDirectory(Path.Combine(primary, AutoSubfolder));
            string probe = Path.Combine(primary, ".write_probe");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return primary;
        }
        catch { }

        string local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CTR", "Revit", "WallTypeThumbs",
            StableHash(wallTypesRvt.ToLowerInvariant()));
        try { Directory.CreateDirectory(Path.Combine(local, AutoSubfolder)); } catch { }
        return local;
    }

    private static void AttachThumbs(List<WallTypeCatalogEntry> entries, string wallTypesRvt, string cacheDir)
    {
        string overrideDir = OverrideDir(wallTypesRvt);
        string autoDir     = Path.Combine(cacheDir, AutoSubfolder);
        foreach (var e in entries)
        {
            // Sweep thumbs live in a sweeps\ subfolder at both levels so a
            // sweep type and a wall type sharing a name keep separate images.
            string sub  = e.IsSweep ? SweepSubfolder : string.Empty;
            string file = SafeFileName(e.Name) + ".png";
            string over = Path.Combine(overrideDir, sub, file);
            string auto = Path.Combine(autoDir, sub, file);
            e.ThumbPath = File.Exists(over) ? over
                        : File.Exists(auto) ? auto
                        : null;
        }
    }

    // -------------------------------------------------------------------------
    // Manifest (skip opening the .rvt while it hasn't changed)
    // -------------------------------------------------------------------------

    private sealed class ManifestDto
    {
        public int             Version        { get; set; }   // 0 when absent (pre-sweep manifests)
        public long            SourceTicksUtc { get; set; }
        public List<EntryDto>  Entries        { get; set; } = new();
    }

    private sealed class EntryDto
    {
        public string Name    { get; set; } = string.Empty;
        public string Details { get; set; } = string.Empty;
        public bool   IsSweep { get; set; }
    }

    private static List<WallTypeCatalogEntry>? TryLoadManifest(string manifestPath, long sourceTicks)
    {
        try
        {
            if (!File.Exists(manifestPath)) return null;
            var dto = JsonSerializer.Deserialize<ManifestDto>(File.ReadAllText(manifestPath));
            if (dto == null || dto.Version != ManifestVersion || dto.SourceTicksUtc != sourceTicks)
                return null;

            return dto.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .Select(e => new WallTypeCatalogEntry
                {
                    Name            = e.Name,
                    DetailsMarkdown = e.Details,
                    IsSweep         = e.IsSweep,
                })
                .ToList();
        }
        catch
        {
            return null;   // unreadable/corrupt manifest → rescan
        }
    }

    private static void SaveManifest(string manifestPath, long sourceTicks, List<WallTypeCatalogEntry> entries)
    {
        try
        {
            var dto = new ManifestDto
            {
                Version        = ManifestVersion,
                SourceTicksUtc = sourceTicks,
                Entries = entries.Select(e => new EntryDto
                {
                    Name    = e.Name,
                    Details = e.DetailsMarkdown,
                    IsSweep = e.IsSweep,
                }).ToList(),
            };
            File.WriteAllText(manifestPath,
                JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* cache is an optimization — scanning still worked */ }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string GetName(Element e)
    {
        try { return e.Name ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return sb.ToString();
    }

    /// <summary>FNV-1a — string.GetHashCode is randomized per process on .NET
    /// Core, so the %APPDATA% cache folder needs its own stable hash.</summary>
    private static string StableHash(string s)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return h.ToString("X8");
        }
    }
}
