// =============================================================================
// CTR.App — Drawing Package: View Thumbnail Cache
// =============================================================================
// Renders small PNG previews of views via Document.ExportImage and caches
// them per document under %TEMP%. ExportImage's output file name is not
// controllable (Revit appends " - <view type> - <view name>" to the prefix),
// so each export runs into a private scratch folder and whatever single PNG
// appears there is moved to the deterministic cache path "<viewId>.png".
//
// MUST be called with no open transaction (ExportImage refuses to run while
// the document is modifiable). The wizard only calls this between committed
// transactions, so that holds by construction.
// =============================================================================

using System.IO;
using Autodesk.Revit.DB;

namespace CTR.App.DrawingPackage;

public static class ViewThumbnailCache
{
    public const int DefaultPixelSize = 256;

    /// <summary>
    /// Return the cached thumbnail path for a view, exporting it first if
    /// missing (or if <paramref name="forceRefresh"/>). Null when the export
    /// fails (unprintable view, export blocked, ...).
    /// </summary>
    public static string? GetOrExport(Document doc, View view, bool forceRefresh = false)
    {
        try
        {
            string cacheDir = CacheDirFor(doc);
            Directory.CreateDirectory(cacheDir);

            string cachePath = Path.Combine(cacheDir, $"{view.Id.Value}.png");
            if (!forceRefresh && File.Exists(cachePath))
                return cachePath;

            string scratch = Path.Combine(cacheDir, "_export");
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
            Directory.CreateDirectory(scratch);

            var opts = new ImageExportOptions
            {
                ZoomType              = ZoomFitType.FitToPage,
                PixelSize             = DefaultPixelSize,
                FilePath              = Path.Combine(scratch, "thumb"),
                FitDirection          = FitDirectionType.Horizontal,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType   = ImageFileType.PNG,
                ImageResolution       = ImageResolution.DPI_72,
                ExportRange           = ExportRange.SetOfViews,
            };
            opts.SetViewsAndSheets(new List<ElementId> { view.Id });

            doc.ExportImage(opts);

            string? produced = Directory.GetFiles(scratch, "*.png").FirstOrDefault();
            if (produced == null) return null;

            File.Copy(produced, cachePath, overwrite: true);
            Directory.Delete(scratch, recursive: true);
            return cachePath;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Drop the cached PNG for one view (e.g. after its crop changed).</summary>
    public static void Invalidate(Document doc, ElementId viewId)
    {
        try
        {
            string path = Path.Combine(CacheDirFor(doc), $"{viewId.Value}.png");
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* best effort */ }
    }

    // Cache directories already purged of stale siblings this process.
    private static readonly HashSet<string> _purged = new(StringComparer.OrdinalIgnoreCase);

    private static string CacheDirFor(Document doc)
    {
        // Keyed by title + Revit process id: a fresh cache per Revit session,
        // so crops/model edits made between sessions can't leave stale
        // previews behind (the crop editor maps drags onto the live crop box,
        // so its image must match). Sibling dirs from earlier sessions of the
        // same title are removed on first use.
        string safeTitle = string.Concat(
            (doc.Title ?? "Untitled").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        string root = Path.Combine(Path.GetTempPath(), "CTR", "Revit", "ViewThumbs");
        string dir  = Path.Combine(root, $"{safeTitle}_{Environment.ProcessId}");

        if (_purged.Add(dir))
        {
            try
            {
                if (Directory.Exists(root))
                    foreach (var sibling in Directory.GetDirectories(root, $"{safeTitle}_*"))
                        if (!string.Equals(sibling, dir, StringComparison.OrdinalIgnoreCase))
                            try { Directory.Delete(sibling, recursive: true); } catch { /* in use elsewhere */ }
            }
            catch { /* best effort */ }
        }
        return dir;
    }
}
