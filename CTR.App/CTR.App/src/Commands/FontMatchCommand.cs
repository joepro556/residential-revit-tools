// =============================================================================
// CTR.App — Standardize Annotation Fonts
// =============================================================================
// Sweeps annotation type fonts (and optionally annotation family contents) to
// a single user-picked font, with optional color override.
//
// Two phases:
//
//   1. Project annotation types — one transaction in the active doc covers
//      TextNoteType, DimensionType, SpotDimensionType, TextElementType. We
//      only Set() params that are writable and actually differ from target
//      (cuts down on unnecessary "modified" markers).
//
//   2. Loaded annotation families (optional) — for each Family with
//      CategoryType.Annotation, EditFamily → background doc, transaction in
//      that doc to update its inner type params, LoadFamily back into the
//      project with overwrite. Close family doc without saving.
//
// Color encoding: Revit packs RGB into an int as (B << 16) | (G << 8) | R.
// Applied to both BuiltInParameter.TEXT_COLOR (text-bearing types) and
// LINE_COLOR (dimensions + some annotations).
//
// Port of Ba.Projects.tab/Project.panel/FontMatch.pushbutton/script.py.
// =============================================================================

using System.Windows.Input;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class FontMatchCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        // Top-level catch so unexpected failures surface a real message+stack
        // in a TaskDialog instead of Revit's generic "Command Failure" dialog.
        // Anything inside the try/catch can throw freely; the outer handler
        // turns it into useful diagnostics.
        try
        {
            return ExecuteCore(commandData);
        }
        catch (Exception ex)
        {
            new TaskDialog("Font Match — Error")
            {
                MainInstruction = "Font Match failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(ExternalCommandData commandData)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Font Match", "No active document.");
            return Result.Cancelled;
        }

        // ---- Prompt ---------------------------------------------------------
        // ShowAsRevitDialog wires the Revit main-window Hwnd via
        // WindowInteropHelper — every other command in this assembly uses it.
        // (Setting Owner = System.Windows.Application.Current?.MainWindow is
        // unreliable in a Revit-hosted process; it throws unhandled.)
        var dialog = new FontMatchDialog();
        if (dialog.ShowAsRevitDialog() != true)
            return Result.Cancelled;

        string targetFont    = dialog.TargetFont;
        bool   changeColor   = dialog.ChangeColor;
        int?   colorInt      = changeColor ? PackRgb(dialog.R, dialog.G, dialog.B) : null;
        bool   processFams   = dialog.ProcessFamilies;

        // ---- Run -------------------------------------------------------------
        var cursorBefore = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            int projectUpdated = ApplyToProjectTypes(doc, targetFont, colorInt, out var projectErrors);

            int famUpdated = 0, famSkipped = 0;
            var famErrors = new List<string>();
            if (processFams)
                ApplyToAnnotationFamilies(doc, targetFont, colorInt,
                    out famUpdated, out famSkipped, famErrors);

            ShowResults(targetFont, colorInt, processFams,
                projectUpdated, projectErrors,
                famUpdated, famSkipped, famErrors);
        }
        finally
        {
            Mouse.OverrideCursor = cursorBefore;
        }

        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Phase 1 — project annotation types
    // -------------------------------------------------------------------------

    private static int ApplyToProjectTypes(Document doc, string targetFont, int? colorInt,
                                           out List<string> errors)
    {
        errors = new List<string>();
        int updated = 0;

        using var t = new Transaction(doc, "CT | Revit: Standardize Annotation Fonts (Project)");
        t.Start();
        try
        {
            updated += UpdateTypes<TextNoteType>(doc,     targetFont, colorInt, errors);
            updated += UpdateTypes<DimensionType>(doc,    targetFont, colorInt, errors);
            updated += UpdateTypes<SpotDimensionType>(doc, targetFont, colorInt, errors);
            updated += UpdateTypes<TextElementType>(doc,  targetFont, colorInt, errors);
            t.Commit();
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            errors.Add($"Transaction failed: {ex.Message}");
        }
        return updated;
    }

    private static int UpdateTypes<T>(Document doc, string targetFont, int? colorInt,
                                      List<string> errors) where T : ElementType
    {
        int changed = 0;
        var types = new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>().ToList();
        foreach (var et in types)
        {
            string name = SafeName(et);
            try
            {
                bool anyChange = false;
                if (TrySetFont (et, targetFont)) anyChange = true;
                if (colorInt.HasValue && TrySetColor(et, colorInt.Value)) anyChange = true;
                if (anyChange) changed++;
            }
            catch (Exception ex)
            {
                errors.Add($"{typeof(T).Name} '{name}': {ex.Message}");
            }
        }
        return changed;
    }

    // -------------------------------------------------------------------------
    // Phase 2 — annotation families
    // -------------------------------------------------------------------------

    private static void ApplyToAnnotationFamilies(Document doc, string targetFont, int? colorInt,
                                                  out int updated, out int skipped,
                                                  List<string> errors)
    {
        updated = 0;
        skipped = 0;

        var families = new FilteredElementCollector(doc).OfClass(typeof(Family))
            .Cast<Family>()
            .Where(f => f.IsEditable && IsAnnotationFamily(f))
            .ToList();

        var loadOpts = new OverwriteFamilyLoadOptions();

        foreach (var family in families)
        {
            string famName = SafeName(family);
            Document? famDoc = null;
            try
            {
                famDoc = doc.EditFamily(family);
                if (famDoc == null) { skipped++; continue; }

                bool anyChange = false;
                using (var t = new Transaction(famDoc, "CT | Revit: Standardize Fonts (Family)"))
                {
                    t.Start();
                    try
                    {
                        var inner = new List<string>();
                        if (UpdateTypes<TextNoteType>   (famDoc, targetFont, colorInt, inner) > 0) anyChange = true;
                        if (UpdateTypes<TextElementType>(famDoc, targetFont, colorInt, inner) > 0) anyChange = true;
                        if (UpdateTypes<DimensionType>  (famDoc, targetFont, colorInt, inner) > 0) anyChange = true;

                        // Inner errors aren't fatal — keep the transaction so
                        // whatever did succeed sticks, but surface them.
                        foreach (var msg in inner)
                            errors.Add($"{famName}: {msg}");

                        t.Commit();
                    }
                    catch (Exception ex)
                    {
                        if (t.HasStarted()) t.RollBack();
                        errors.Add($"{famName}: {ex.Message}");
                        anyChange = false;
                    }
                }

                if (anyChange)
                {
                    famDoc.LoadFamily(doc, loadOpts);
                    updated++;
                }
                else
                {
                    skipped++;
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{famName}: {ex.Message}");
            }
            finally
            {
                try { famDoc?.Close(false); } catch { /* best effort */ }
            }
        }
    }

    private static bool IsAnnotationFamily(Family f)
    {
        try
        {
            var cat = f.FamilyCategory;
            return cat != null && cat.CategoryType == CategoryType.Annotation;
        }
        catch { return false; }
    }

    // -------------------------------------------------------------------------
    // Parameter helpers
    // -------------------------------------------------------------------------

    private static bool TrySetFont(ElementType et, string targetFont)
    {
        var p = et.get_Parameter(BuiltInParameter.TEXT_FONT);
        if (p == null || p.IsReadOnly) return false;
        string current = p.AsString() ?? string.Empty;
        if (string.Equals(current, targetFont, StringComparison.Ordinal)) return false;
        p.Set(targetFont);
        return true;
    }

    private static bool TrySetColor(ElementType et, int newColor)
    {
        bool changed = false;
        // TEXT_COLOR — text + most annotation types
        var p = et.get_Parameter(BuiltInParameter.TEXT_COLOR);
        if (p != null && !p.IsReadOnly && p.AsInteger() != newColor)
        {
            p.Set(newColor);
            changed = true;
        }
        // LINE_COLOR — dimensions + some annotations write here too
        var pl = et.get_Parameter(BuiltInParameter.LINE_COLOR);
        if (pl != null && !pl.IsReadOnly && pl.AsInteger() != newColor)
        {
            pl.Set(newColor);
            changed = true;
        }
        return changed;
    }

    /// <summary>Pack (R,G,B) into Revit's int color: (B&lt;&lt;16) | (G&lt;&lt;8) | R.</summary>
    private static int PackRgb(byte r, byte g, byte b) => (b << 16) | (g << 8) | r;

    private static string SafeName(Element e)
    {
        // Element.Name throws for some derived types whose Name property has
        // been removed in newer Revit (formerly common for read-only types).
        // Fall back to ALL_MODEL_TYPE_NAME, then empty.
        try { return e.Name ?? string.Empty; }
        catch
        {
            try { return e.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_NAME)?.AsString() ?? string.Empty; }
            catch { return string.Empty; }
        }
    }

    // -------------------------------------------------------------------------
    // Load options — silently overwrite when re-loading edited families
    // -------------------------------------------------------------------------

    // OverwriteFamilyLoadOptions moved to the shared CTR.App.UI class, 2026-07-29.

    // -------------------------------------------------------------------------
    // Result presentation
    // -------------------------------------------------------------------------

    private static void ShowResults(string targetFont, int? colorInt, bool processFams,
                                    int projectUpdated, List<string> projectErrors,
                                    int famUpdated, int famSkipped, List<string> famErrors)
    {
        var lines = new List<string>
        {
            $"Target font:  {targetFont}",
        };
        if (colorInt.HasValue)
        {
            int c = colorInt.Value;
            lines.Add($"Target color: RGB({c & 0xFF}, {(c >> 8) & 0xFF}, {(c >> 16) & 0xFF})");
        }
        lines.Add("");
        lines.Add($"Project types updated:  {projectUpdated}");
        if (processFams)
        {
            lines.Add($"Families updated:       {famUpdated}");
            lines.Add($"Families skipped:       {famSkipped}");
        }
        else
        {
            lines.Add("Families: not processed");
        }

        int totalErrors = projectErrors.Count + famErrors.Count;
        if (totalErrors > 0)
        {
            lines.Add("");
            lines.Add($"Errors ({totalErrors}):");
            foreach (var msg in projectErrors.Concat(famErrors).Take(15))
                lines.Add($"  • {msg}");
            if (totalErrors > 15)
                lines.Add($"  …and {totalErrors - 15} more");
        }

        new TaskDialog("Font Match")
        {
            MainInstruction = projectUpdated + famUpdated > 0
                ? "Font standardization complete."
                : "Nothing was changed.",
            MainContent = string.Join("\n", lines),
        }.Show();
    }
}
