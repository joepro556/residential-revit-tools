// =============================================================================
// CTR.App — Flex Duct Skins (first iteration)
// =============================================================================
// Wraps flex ducts in a pleated DirectShape skin (FlexSkin/*.cs):
//
//   1. Count the flex ducts in the selection / active view / model and the
//      skins already there; ask Revit which categories take a DirectShape.
//   2. FlexDuctSkinDialog: scope, pleat shape, material, plan plate, category
//      (remembered in FlexSkinSettings) — or remove every skin.
//   3. One transaction "CT | Revit — Flex Duct Skins": the two subcategories,
//      then one skin per duct (rebuilt in place when it already exists).
//   4. The skins are selected and a results dialog says what was built, which
//      subcategories to hide in plan templates, and where the log is.
//
// From then on FlexSkinUpdater keeps every skin in step with its duct.
// =============================================================================

using System.Diagnostics;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.UI;
using CTR.App.FlexSkin;
using CTR.App.Trim;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class FlexDuctSkinCommand : IExternalCommand
{
    private const string DialogTitle     = "Flex Duct Skins";
    private const string TransactionName = "CT | Revit — Flex Duct Skins";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return ExecuteCore(commandData.Application.ActiveUIDocument);
        }
        catch (Exception ex)
        {
            new TaskDialog(DialogTitle + " — Error")
            {
                MainInstruction = "Flex Duct Skins failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(UIDocument? uidoc)
    {
        var doc = uidoc?.Document;
        if (uidoc == null || doc == null)
        {
            TaskDialog.Show(DialogTitle, "No active document.");
            return Result.Cancelled;
        }
        if (doc.IsFamilyDocument)
        {
            TaskDialog.Show(DialogTitle, "Open a project, not a family.");
            return Result.Cancelled;
        }

        var all   = new FilteredElementCollector(doc).OfClass(typeof(FlexDuct)).Cast<FlexDuct>().ToList();
        var skins = FlexSkinBuilder.ExistingSkins(doc);
        if (all.Count == 0 && skins.Count == 0)
        {
            TaskDialog.Show(DialogTitle, "This model has no flex ducts.");
            return Result.Cancelled;
        }

        var selected   = SelectedFlexDucts(uidoc, doc);
        var inView     = FlexDuctsInView(doc, ActiveView(uidoc));
        var categories = FlexSkinBuilder.ValidCategories(doc);
        if (categories.Count == 0)
        {
            TaskDialog.Show(DialogTitle,
                "Revit refused every candidate category for a DirectShape skin (Flex Ducts, Ducts, Duct Accessories, "
              + "Mechanical Equipment, Generic Models). Nothing was changed.");
            return Result.Failed;
        }
        var materials = new List<FlexSkinMaterial> { new(ElementId.InvalidElementId, "(By category)") };
        materials.AddRange(new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
            .OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(m => new FlexSkinMaterial(m.Id, m.Name)));

        // ---- Options -------------------------------------------------------------------------
        var settings = FlexSkinSettings.Load();
        var dlg = new FlexDuctSkinDialog(doc, settings, selected.Count, inView.Count, all.Count,
                                         categories, materials, skins.Count);
        if (dlg.ShowAsRevitDialog() != true) return Result.Cancelled;

        if (dlg.RemoveAllRequested)
            return RemoveAll(doc, skins);

        settings.Save();
        var targets = settings.Scope switch
        {
            FlexSkinScope.Selected => selected,
            FlexSkinScope.View     => inView,
            _                      => all,
        };
        if (targets.Count == 0)
        {
            TaskDialog.Show(DialogTitle, "No flex ducts in that scope.");
            return Result.Cancelled;
        }

        var options = FlexSkinOptions.From(settings, doc, categories);
        string categoryName = categories.FirstOrDefault(c => new ElementId(c.Category) == options.CategoryId)?.Name
                              ?? "the category";
        string materialName = materials.FirstOrDefault(m => m.Id == options.MaterialId)?.Name ?? "(By category)";

        var log = new StringBuilder();
        log.AppendLine($"Flex Duct Skins — {DateTime.Now:yyyy-MM-dd HH:mm:ss} — {doc.Title}");
        log.AppendLine($"  options: pleat height {LengthText.FtIn(options.PleatHeight)}, spacing {LengthText.FtIn(options.Pitch)}, "
                     + $"collar {LengthText.FtIn(options.Collar)}, {options.Around} facets around, {options.PerPitch} per pleat, "
                     + $"plate {(options.Plate ? "on" : "off")}, category {categoryName}, material {materialName}");
        log.AppendLine("  categories Revit accepts for a DirectShape: " + string.Join(", ",
            categories.Select(c => c.Name + (c.TakesSubcategories ? " (subcategories ok)" : " (no subcategories)"))));
        log.AppendLine($"  scope {settings.Scope}: {targets.Count} flex duct(s); {skins.Count} skin(s) already in the model");

        // ---- Build -----------------------------------------------------------------------------
        var results = new List<FlexSkinResult>();
        var ids     = new List<ElementId>();
        var patternNotes = new List<string>();
        int patternChanged = 0, patternAlready = 0;
        var styles  = new FlexSkinStyles();
        int built   = 0;
        var sw = Stopwatch.StartNew();
        using (var t = new Transaction(doc, TransactionName))
        {
            var fho = t.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(new WarningSwallower());
            t.SetFailureHandlingOptions(fho);
            t.Start();

            styles = FlexSkinBuilder.Styles(doc, options.CategoryId, log);
            if (settings.FlexPatternUndefined)
                (patternChanged, patternAlready) = FlexSkinBuilder.SetFlexPatternUndefined(doc, targets, log, patternNotes);
            foreach (var flex in targets)
            {
                var r = new FlexSkinResult(flex.Id.Value);
                results.Add(r);
                skins.TryGetValue(flex.UniqueId, out var existing);
                try
                {
                    var ds = FlexSkinBuilder.Build(doc, flex, existing, options, styles, log, r);
                    if (ds != null)
                    {
                        built++;
                        ids.Add(ds.Id);
                    }
                }
                catch (Exception ex)
                {
                    r.Notes.Add("failed: " + ex.Message);
                    log.AppendLine($"  #{flex.Id.Value}: FAILED {ex}");
                }
            }

            if (built == 0) t.RollBack(); else t.Commit();
        }
        sw.Stop();
        log.AppendLine($"  {built} skin(s) built in {sw.Elapsed.TotalSeconds:0.0} s");
        FlexSkinBuilder.WriteLog(log.ToString());

        if (ids.Count > 0)
        {
            try { uidoc.Selection.SetElementIds(ids); } catch { /* a nicety */ }
        }
        ShowResults(results, built, sw.Elapsed, styles, categoryName,
                    settings.FlexPatternUndefined, patternChanged, patternAlready, patternNotes);
        return built > 0 ? Result.Succeeded : Result.Cancelled;
    }

    // -------------------------------------------------------------------------
    // Scope
    // -------------------------------------------------------------------------

    private static View? ActiveView(UIDocument uidoc)
    {
        try { return uidoc.ActiveGraphicalView; } catch { return null; }
    }

    /// <summary>Selected flex ducts — a selected skin counts for its duct.</summary>
    private static List<FlexDuct> SelectedFlexDucts(UIDocument uidoc, Document doc)
    {
        var list = new List<FlexDuct>();
        var seen = new HashSet<long>();
        try
        {
            foreach (var id in uidoc.Selection.GetElementIds())
            {
                var e = doc.GetElement(id);
                var flex = e as FlexDuct;
                if (flex == null && e is DirectShape ds)
                {
                    var key = FlexSkinBuilder.FlexUniqueIdOf(ds);
                    if (key != null) flex = doc.GetElement(key) as FlexDuct;
                }
                if (flex != null && seen.Add(flex.Id.Value)) list.Add(flex);
            }
        }
        catch { /* no selection */ }
        return list;
    }

    private static List<FlexDuct> FlexDuctsInView(Document doc, View? view)
    {
        if (view == null || view.IsTemplate) return new List<FlexDuct>();
        try
        {
            return new FilteredElementCollector(doc, view.Id).OfClass(typeof(FlexDuct)).Cast<FlexDuct>().ToList();
        }
        catch
        {
            return new List<FlexDuct>();
        }
    }

    // -------------------------------------------------------------------------
    // Remove
    // -------------------------------------------------------------------------

    private static Result RemoveAll(Document doc, Dictionary<string, DirectShape> skins)
    {
        int n;
        using (var t = new Transaction(doc, "CT | Revit — Remove Flex Duct Skins"))
        {
            t.Start();
            n = FlexSkinBuilder.DeleteSkins(doc, skins.Values);
            t.Commit();
        }
        TaskDialog.Show(DialogTitle, $"Removed {n} skin(s).");
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Results
    // -------------------------------------------------------------------------

    private static void ShowResults(List<FlexSkinResult> results, int built, TimeSpan elapsed,
                                    FlexSkinStyles styles, string categoryName,
                                    bool flexPattern, int patternChanged, int patternAlready, List<string> patternNotes)
    {
        int created = results.Count(r => r.Created);
        int updated = results.Count(r => r.Updated);
        int skipped = results.Count(r => !r.Built);
        long triangles   = results.Sum(r => (long)r.Triangles);
        int plates       = results.Sum(r => r.PlatePieces);
        int plateSkipped = results.Sum(r => r.PlateSkipped);
        var outcomes = results.Where(r => r.Built && r.Outcome != null).Select(r => r.Outcome!).Distinct().ToList();
        string pleatsName = styles.Pleats?.Name ?? FlexSkinBuilder.PleatSubcategory;
        string plateName  = styles.Plate?.Name ?? FlexSkinBuilder.PlateSubcategory;

        var main = new StringBuilder();
        main.AppendLine($"{built} flex duct(s) skinned ({created} new, {updated} updated)"
                      + (skipped > 0 ? $", {skipped} skipped" : "")
                      + $" in {elapsed.TotalSeconds:0.0} s: {triangles:N0} triangles, {plates} plan plate piece(s)"
                      + (plateSkipped > 0 ? $" ({plateSkipped} skipped)" : "") + ".");
        if (outcomes.Count > 0) main.AppendLine($"Pleats built as: {string.Join(", ", outcomes)}.");
        if (flexPattern && built > 0)
            main.AppendLine($"Flex Pattern = Undefined set on {patternChanged} flex duct type(s)"
                          + (patternAlready > 0 ? $" ({patternAlready} already were)" : "")
                          + (patternNotes.Count > 0 ? $"; {patternNotes.Count} type(s) could not be set — see below" : "") + ".");
        main.AppendLine();
        main.AppendLine(styles.Describe());
        main.AppendLine();
        string ductLines = flexPattern
            ? "the duct itself draws only its centre line, over the plate, and its tags keep working"
            : "hide Flex Ducts too, or set the types' Flex Pattern to Undefined, so the duct's own lines don't show";
        main.AppendLine($"PLAN VIEWS: hide {categoryName} › {pleatsName} in the view template — the plate then draws the "
                      + $"pleated outline with a clean centre and hides what is under the duct; {ductLines}. 3D views "
                      + $"need nothing (the plate sits inside the skin). Sections: hide {categoryName} › {plateName} too.");
        main.AppendLine();
        main.Append("Skins are pinned and follow their flex duct when it is moved, resized or deleted. Turn off "
                  + "\"Select pinned elements\" (status bar) to click through to the flex duct. Remove All Skins deletes them.");

        var expanded = new StringBuilder();
        foreach (var r in results.Take(60))
        {
            string state = r.Created ? "new" : r.Updated ? "updated" : "skipped";
            expanded.Append($"#{r.ElementId}: {state}");
            if (r.Built)
                expanded.Append($" — {r.Length * 12:0}\" long, {r.Pleats} pleats, {r.Triangles:N0} triangles ({r.Outcome}), "
                              + $"plate {r.PlatePieces} piece(s)");
            if (r.Notes.Count > 0) expanded.Append(" — " + string.Join("; ", r.Notes));
            expanded.AppendLine();
        }
        if (results.Count > 60) expanded.AppendLine($"…and {results.Count - 60} more.");
        if (patternNotes.Count > 0)
        {
            expanded.AppendLine();
            foreach (var n in patternNotes) expanded.AppendLine("• " + n);
        }
        expanded.AppendLine();
        expanded.AppendLine("Log: " + FlexSkinBuilder.LogPath);

        new TaskDialog(DialogTitle)
        {
            MainInstruction = built > 0 ? "Flex duct skins built" : "No skins were built",
            MainContent     = main.ToString(),
            ExpandedContent = expanded.ToString(),
        }.Show();
    }

    /// <summary>Deletes every warning raised while building so the user isn't clicked through one bubble per skin.</summary>
    private sealed class WarningSwallower : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            foreach (var f in accessor.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning)
                    accessor.DeleteWarning(f);
            }
            return FailureProcessingResult.Continue;
        }
    }
}
