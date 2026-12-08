// =============================================================================
// CTR.App — Auto Dimensions
// =============================================================================
// Automatically adds dimension strings to the active plan view. The user picks
// element categories + specific model elements and configures how the strings
// are built (type / style / alignment / direction); DimensionEngine does the
// geometry and placement.
//
// Flow mirrors Frame Walls: a modal WPF dialog can't run PickObjects, so the
// "> Select" button closes the dialog with Action = PickElements; the command
// runs the pick and reopens the dialog. AutoDimensionsSelection carries every
// other choice across that round trip.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.AutoDimension;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class AutoDimensionsCommand : IExternalCommand
{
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
            new TaskDialog("Auto Dimensions — Error")
            {
                MainInstruction = "Auto Dimensions failed.",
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
            TaskDialog.Show("Auto Dimensions", "No active document.");
            return Result.Cancelled;
        }

        if (uiDoc.ActiveView is not ViewPlan view || view.IsTemplate)
        {
            TaskDialog.Show("Auto Dimensions",
                "Open a floor / ceiling plan view first — Auto Dimensions runs on the active plan view.");
            return Result.Cancelled;
        }

        var state = AutoDimensionsSelection.Default() with
        {
            PickedIds = GetPreselected(uiDoc),
        };

        // Dialog loop — "> Select" closes the dialog so PickObjects can run,
        // then reopens it with the new selection.
        while (true)
        {
            var dlg = new AutoDimensionsDialog(doc, state);
            if (dlg.ShowAsRevitDialog() != true)
                return Result.Cancelled;

            state = dlg.CurrentState;

            switch (dlg.Action)
            {
                case AutoDimensionsAction.PickElements:
                    var picked = PromptForElements(uiDoc, state.CheckedCategories);
                    if (picked.Count > 0)
                        state = state with { PickedIds = picked };
                    continue;

                case AutoDimensionsAction.EraseAll:
                    return EraseAll(doc, view);

                case AutoDimensionsAction.Create:
                    return Create(doc, view, state);

                default:
                    return Result.Cancelled;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Create
    // -------------------------------------------------------------------------

    private static Result Create(Document doc, ViewPlan view, AutoDimensionsSelection state)
    {
        if (doc.GetElement(state.DimTypeId) is not DimensionType dimType)
        {
            TaskDialog.Show("Auto Dimensions", "The chosen Dimension Type could not be found.");
            return Result.Cancelled;
        }

        // Picked elements, filtered to the checked categories (Select narrows;
        // categories filter).
        var elements = state.PickedIds
            .Select(doc.GetElement)
            .Where(e => e != null)
            .Where(e =>
            {
                var c = AutoDimensionCategories.CategoryOf(e);
                return c != null && state.CheckedCategories.Contains(c.Value);
            })
            .ToList();

        if (elements.Count == 0)
        {
            TaskDialog.Show("Auto Dimensions",
                "None of the selected elements belong to a checked category.");
            return Result.Cancelled;
        }

        var opts = AutoDimensionOptions.Default();

        List<DimensionResult> results;
        using (var tx = new Transaction(doc, "Auto Dimensions"))
        {
            tx.Start();
            results = DimensionEngine.Run(doc, view, elements, dimType, opts);
            tx.Commit();
        }

        Report(results);
        return Result.Succeeded;
    }

    private static void Report(List<DimensionResult> results)
    {
        int placed  = results.Count(r => r.Placed);
        int skipped = results.Count - placed;

        var sb = new StringBuilder();
        foreach (var r in results)
        {
            sb.AppendLine(r.Placed
                ? $"placed [{r.Label}] — {r.RefCount} refs (dim {r.DimensionId?.Value})"
                : $"{r.Status} [{r.Label}]");
        }

        new TaskDialog("Auto Dimensions")
        {
            MainInstruction = $"Placed {placed} dimension string(s).",
            MainContent     = skipped > 0 ? $"{skipped} item(s) skipped — see details." : "All strings placed.",
            ExpandedContent = sb.ToString(),
        }.Show();
    }

    // -------------------------------------------------------------------------
    // Erase All
    // -------------------------------------------------------------------------

    private static Result EraseAll(Document doc, ViewPlan view)
    {
        var confirm = new TaskDialog("Auto Dimensions")
        {
            MainInstruction = "Erase dimensions in this view?",
            MainContent     =
                "Removes dimensions Auto Dimensions created in the active view. "
              + "If none are tagged as tool-created, ALL dimensions in this view are removed.",
            CommonButtons   = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            DefaultButton   = TaskDialogResult.No,
        };
        if (confirm.Show() != TaskDialogResult.Yes)
            return Result.Cancelled;

        int deleted;
        using (var tx = new Transaction(doc, "Erase Auto Dimensions"))
        {
            tx.Start();
            deleted = DimensionEngine.EraseCreated(doc, view);
            tx.Commit();
        }

        TaskDialog.Show("Auto Dimensions",
            deleted == 1 ? "Deleted 1 dimension." : $"Deleted {deleted} dimensions.");
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Selection
    // -------------------------------------------------------------------------

    /// <summary>Supported-category elements already selected when the command started.</summary>
    private static List<ElementId> GetPreselected(UIDocument uiDoc)
    {
        var doc = uiDoc.Document;
        return uiDoc.Selection.GetElementIds()
            .Where(id => AutoDimensionCategories.IsSupported(doc.GetElement(id)))
            .ToList();
    }

    /// <summary>PickObjects restricted to the chosen categories; deduped in pick order.</summary>
    private static List<ElementId> PromptForElements(UIDocument uiDoc, ISet<BuiltInCategory> categories)
    {
        IList<Reference> picks;
        try
        {
            picks = uiDoc.Selection.PickObjects(
                ObjectType.Element,
                new CategoryFilter(categories),
                "Pick elements to dimension, then click Finish.");
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            return new List<ElementId>();
        }

        var result = new List<ElementId>();
        var seen   = new HashSet<ElementId>();
        foreach (var r in picks)
        {
            if (seen.Add(r.ElementId))
                result.Add(r.ElementId);
        }
        return result;
    }

    /// <summary>Allows only elements whose category is one of the chosen categories.</summary>
    private sealed class CategoryFilter : ISelectionFilter
    {
        private readonly ISet<BuiltInCategory> _categories;
        public CategoryFilter(ISet<BuiltInCategory> categories) => _categories = categories;

        public bool AllowElement(Element e)
        {
            var c = AutoDimensionCategories.CategoryOf(e);
            return c != null && _categories.Contains(c.Value);
        }
        public bool AllowReference(Reference reference, XYZ position) => true;
    }
}
