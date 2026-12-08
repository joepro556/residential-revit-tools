// =============================================================================
// CTR.App — Smart Filter Command
// =============================================================================
// Ribbon entry point for Smart Filter: refine a selection by parameter values.
//
// The dialog is MODAL, so every Document read it performs (category pick,
// parameter/value catalogs, filter counts) happens inside this command's API
// context — no ExternalEvent plumbing needed. The only write-adjacent call is
// Selection.SetElementIds, which runs here after the dialog returns.
//
// If the user already has elements selected when the tool runs, that selection
// becomes the working set and the dialog skips straight to the parameter
// lists — this is what makes iterative narrowing work: filter, Apply, run the
// tool again on the survivors, filter on a second parameter, Apply…
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.SmartFilter;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class SmartFilterCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return ExecuteCore(commandData);
        }
        catch (Exception ex)
        {
            message = ex.Message;
            new TaskDialog("Smart Filter — Error")
            {
                MainInstruction = "Smart Filter failed.",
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
        if (uiDoc == null || doc == null)
        {
            TaskDialog.Show("Smart Filter", "No active document.");
            return Result.Cancelled;
        }

        var view = doc.ActiveView;
        if (view == null)
        {
            TaskDialog.Show("Smart Filter", "No active view.");
            return Result.Cancelled;
        }

        // Capture whatever is already selected — a prior Apply, or a manual
        // pick — so the dialog can seed its working set from it.
        var preSelected = uiDoc.Selection.GetElementIds()
            .Select(doc.GetElement)
            .Where(e => e is { Category: not null } && e is not ElementType)
            .ToList();

        var categories = SmartFilterEngine.CategoriesInView(doc, view);
        if (categories.Count == 0 && preSelected.Count == 0)
        {
            TaskDialog.Show("Smart Filter",
                $"No filterable elements found in \"{view.Name}\".");
            return Result.Cancelled;
        }

        var dialog = new SmartFilterDialog(doc, view, categories, preSelected);
        if (dialog.ShowAsRevitDialog() != true)
            return Result.Cancelled;

        uiDoc.Selection.SetElementIds(dialog.ResultIds);
        return Result.Succeeded;
    }
}
