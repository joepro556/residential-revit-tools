// =============================================================================
// CTR.App — Copy Views to Sheets
// =============================================================================
// Clones the viewports and schedule instances from the currently-active sheet
// onto every target sheet picked from a list dialog.
//
// Flow:
//   1. Active view must be a ViewSheet (the source).
//   2. SheetPickerDialog → user ticks target sheets (excluding the source).
//   3. UIDocument.Selection.PickObjects with a filter that only allows
//      Viewport + ScheduleSheetInstance — user clicks the items on the source
//      to copy/update.
//   4. Single transaction. For each target sheet, for each picked element:
//        Viewport →
//          - If a viewport with the same ViewId is already on the target,
//            update its BoxCenter + TypeId from the source viewport.
//          - Else, if the underlying view is "placeable on multiple sheets"
//            (Schedule / Drafting / Legend / Cost / Loads / Column / Panel),
//            create a fresh Viewport at the same center + type.
//          - Else, the view is single-sheet-bound (Plan / Section / 3D / …),
//            skip it with a warning in the result dialog.
//        ScheduleSheetInstance →
//          - If a schedule with the same ScheduleId is on the target, update
//            its Point from the source instance.
//          - Else, create a new ScheduleSheetInstance at the same Point.
//
// Port of Ba.Projects.tab/Sheets.panel/CopyViews2Sheet.pushbutton/script.py.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class CopyViews2SheetCommand : IExternalCommand
{
    // View types that can be placed on more than one sheet. Anything else is
    // single-sheet-bound and gets skipped with a warning.
    private static readonly HashSet<ViewType> PlaceableMultiSheet = new()
    {
        ViewType.Schedule,
        ViewType.DraftingView,
        ViewType.Legend,
        ViewType.CostReport,
        ViewType.LoadsReport,
        ViewType.ColumnSchedule,
        ViewType.PanelSchedule,
    };

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return ExecuteCore(commandData);
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            return Result.Cancelled;
        }
        catch (Exception ex)
        {
            new TaskDialog("Copy Views to Sheets — Error")
            {
                MainInstruction = "Copy Views to Sheets failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(ExternalCommandData commandData)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (doc == null || uiDoc == null)
        {
            TaskDialog.Show("Copy Views to Sheets", "No active document.");
            return Result.Cancelled;
        }

        // ---- Source sheet must be active ------------------------------------
        if (uiDoc.ActiveGraphicalView is not ViewSheet source)
        {
            TaskDialog.Show("Copy Views to Sheets",
                "Open the sheet containing the viewports you want to copy first, "
              + "then run this tool.");
            return Result.Cancelled;
        }

        // ---- Pick target sheets ---------------------------------------------
        var allSheets = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewSheet))
            .Cast<ViewSheet>()
            .Where(s => !s.IsTemplate && !s.IsPlaceholder)
            .ToList();

        if (allSheets.Count <= 1)
        {
            TaskDialog.Show("Copy Views to Sheets",
                "No other sheets in this project to copy to.");
            return Result.Cancelled;
        }

        var picker = new SheetPickerDialog(
            title:        "Copy Views to Sheets — Select Targets",
            prompt:       $"Source sheet: {source.SheetNumber} — {source.Name}\n\n" +
                          "Tick the sheets you want to copy viewports and schedules to:",
            sheets:       allSheets,
            excludeSheet: source);

        if (picker.ShowAsRevitDialog() != true || picker.SelectedSheets.Count == 0)
            return Result.Cancelled;

        var targetSheets = picker.SelectedSheets;

        // ---- Pick viewports / schedules from the source ---------------------
        // PickObjects throws OperationCanceledException on Esc — handled in
        // Execute. The selection filter restricts the pick to relevant types
        // so the user can't accidentally pick title-block lines etc.
        IList<Reference> picks;
        try
        {
            picks = uiDoc.Selection.PickObjects(
                ObjectType.Element,
                new ViewportOrScheduleFilter(),
                "Pick viewports and schedules to copy. Press Esc when done.");
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            return Result.Cancelled;
        }

        if (picks == null || picks.Count == 0)
        {
            TaskDialog.Show("Copy Views to Sheets",
                "No viewports or schedules selected.");
            return Result.Cancelled;
        }

        var pickedViewports = new List<Viewport>();
        var pickedSchedules = new List<ScheduleSheetInstance>();
        foreach (var r in picks)
        {
            var el = doc.GetElement(r);
            if (el is Viewport vp)                  pickedViewports.Add(vp);
            else if (el is ScheduleSheetInstance s) pickedSchedules.Add(s);
        }

        // ---- Copy --------------------------------------------------------------
        var stats = new CopyStats();

        // Cache once: ScheduleSheetInstance has no owning-sheet collector
        // overload, so we scan all instances and bucket by OwnerViewId.
        var allScheduleInstances = new FilteredElementCollector(doc)
            .OfClass(typeof(ScheduleSheetInstance))
            .Cast<ScheduleSheetInstance>()
            .ToList();

        using var t = new Transaction(doc, "Copy Viewports to Sheets");
        t.Start();
        try
        {
            foreach (var target in targetSheets)
            {
                var existingVps = target.GetAllViewports()
                    .Select(id => doc.GetElement(id) as Viewport)
                    .Where(v => v != null)
                    .Cast<Viewport>()
                    .ToList();

                var existingSchedules = allScheduleInstances
                    .Where(s => s.OwnerViewId == target.Id)
                    .ToList();

                foreach (var srcVp in pickedViewports)
                    HandleViewport(doc, target, srcVp, existingVps, stats);

                foreach (var srcSch in pickedSchedules)
                    HandleSchedule(doc, target, srcSch, existingSchedules, stats);
            }
            t.Commit();
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            stats.Errors.Add($"Transaction failed: {ex.Message}");
        }

        ShowResults(targetSheets.Count, stats);
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Per-element handlers
    // -------------------------------------------------------------------------

    private static void HandleViewport(Document doc, ViewSheet target,
                                       Viewport srcVp,
                                       List<Viewport> existingVps,
                                       CopyStats stats)
    {
        // If a viewport for the same source view already lives on the target,
        // update its position + type instead of creating a duplicate.
        var match = existingVps.FirstOrDefault(v => v.ViewId == srcVp.ViewId);
        if (match != null)
        {
            try
            {
                match.SetBoxCenter(srcVp.GetBoxCenter());
                match.ChangeTypeId(srcVp.GetTypeId());
                stats.ViewportsUpdated++;
            }
            catch (Exception ex)
            {
                stats.Errors.Add($"Update viewport on {target.SheetNumber}: {ex.Message}");
            }
            return;
        }

        // New viewport — must be a view type that can sit on multiple sheets.
        var srcView = doc.GetElement(srcVp.ViewId) as View;
        if (srcView == null)
        {
            stats.Errors.Add($"Source view for viewport not found (sheet {target.SheetNumber}).");
            return;
        }
        if (!PlaceableMultiSheet.Contains(srcView.ViewType))
        {
            stats.SkippedSingleSheet.Add($"{srcView.Name} ({srcView.ViewType})");
            return;
        }

        try
        {
            var newVp = Viewport.Create(doc, target.Id, srcVp.ViewId, srcVp.GetBoxCenter());
            if (newVp != null)
            {
                newVp.ChangeTypeId(srcVp.GetTypeId());
                stats.ViewportsCreated++;
            }
            else
            {
                stats.Errors.Add($"Create viewport on {target.SheetNumber}: returned null.");
            }
        }
        catch (Exception ex)
        {
            stats.Errors.Add($"Create viewport on {target.SheetNumber}: {ex.Message}");
        }
    }

    private static void HandleSchedule(Document doc, ViewSheet target,
                                       ScheduleSheetInstance srcSch,
                                       List<ScheduleSheetInstance> existing,
                                       CopyStats stats)
    {
        var match = existing.FirstOrDefault(s => s.ScheduleId == srcSch.ScheduleId);
        if (match != null)
        {
            try
            {
                match.Point = srcSch.Point;
                stats.SchedulesUpdated++;
            }
            catch (Exception ex)
            {
                stats.Errors.Add($"Update schedule on {target.SheetNumber}: {ex.Message}");
            }
            return;
        }

        try
        {
            var newSch = ScheduleSheetInstance.Create(doc, target.Id, srcSch.ScheduleId, srcSch.Point);
            if (newSch != null) stats.SchedulesCreated++;
            else                stats.Errors.Add($"Create schedule on {target.SheetNumber}: returned null.");
        }
        catch (Exception ex)
        {
            stats.Errors.Add($"Create schedule on {target.SheetNumber}: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // Selection filter
    // -------------------------------------------------------------------------

    /// <summary>Restrict PickObjects to viewports + schedule instances.</summary>
    private sealed class ViewportOrScheduleFilter : ISelectionFilter
    {
        public bool AllowElement(Element e)
            => e is Viewport || e is ScheduleSheetInstance;
        public bool AllowReference(Reference reference, XYZ position) => true;
    }

    // -------------------------------------------------------------------------
    // Result presentation
    // -------------------------------------------------------------------------

    private sealed class CopyStats
    {
        public int ViewportsCreated;
        public int ViewportsUpdated;
        public int SchedulesCreated;
        public int SchedulesUpdated;
        public readonly List<string> SkippedSingleSheet = new();
        public readonly List<string> Errors             = new();
    }

    private static void ShowResults(int targetSheetCount, CopyStats s)
    {
        int total = s.ViewportsCreated + s.ViewportsUpdated
                  + s.SchedulesCreated + s.SchedulesUpdated;

        var lines = new List<string>
        {
            $"Target sheets:       {targetSheetCount}",
            $"Viewports created:   {s.ViewportsCreated}",
            $"Viewports updated:   {s.ViewportsUpdated}",
            $"Schedules created:   {s.SchedulesCreated}",
            $"Schedules updated:   {s.SchedulesUpdated}",
        };

        if (s.SkippedSingleSheet.Count > 0)
        {
            // Views like plans/sections/3D can only live on one sheet — collapse
            // duplicates (same view appearing for multiple target sheets) so the
            // dialog stays short.
            var unique = s.SkippedSingleSheet.Distinct().ToList();
            lines.Add("");
            lines.Add($"Skipped (single-sheet view types, can't be on multiple sheets):");
            foreach (var name in unique.Take(10))
                lines.Add($"  • {name}");
            if (unique.Count > 10)
                lines.Add($"  …and {unique.Count - 10} more");
        }

        if (s.Errors.Count > 0)
        {
            lines.Add("");
            lines.Add($"Errors ({s.Errors.Count}):");
            foreach (var err in s.Errors.Take(15))
                lines.Add($"  • {err}");
            if (s.Errors.Count > 15)
                lines.Add($"  …and {s.Errors.Count - 15} more");
        }

        new TaskDialog(total > 0 ? "Copy Views to Sheets" : "Nothing Copied")
        {
            MainInstruction = total > 0
                ? $"Copied/updated {total} item(s) across {targetSheetCount} sheet(s)."
                : "Nothing was copied.",
            MainContent = string.Join("\n", lines),
        }.Show();
    }
}
