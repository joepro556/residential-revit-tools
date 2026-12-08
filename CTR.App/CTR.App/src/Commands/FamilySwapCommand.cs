// =============================================================================
// CTR.App — Swap Family Command
// =============================================================================
// Ribbon entry point. Snapshots the family catalogs from the active document
// and shows the MODELESS swap dialog.
//
// The dialog is modeless (ShowAsRevitModeless) so Revit stays interactive while
// it's open — which is what lets its "▸ Pick" button call Selection.PickObject
// at all. Every model operation (pick, load, swap) is routed through an
// ExternalEvent in the code-behind, giving each a fresh, valid API context.
//
// The swap is MODEL-WIDE and FAMILY-WIDE: every type inside the source family,
// and every instance of every one of those types, is replaced. Types pair up by
// name; unmatched ones prompt before anything is touched. Placement, rotation,
// hosting and flip state are preserved. Same-category swaps go through
// Element.ChangeTypeId and keep their ElementId (so tags, dimensions and
// schedules survive); cross-category swaps fall back to delete + recreate.
// See FamilySwapEngine.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.FamilySwap;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class FamilySwapCommand : IExternalCommand
{
    // Static reference prevents GC from collecting the modeless window.
    private static FamilySwapDialog? _window;

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return ExecuteCore(commandData);
        }
        catch (Exception ex)
        {
            message = ex.Message;
            new TaskDialog("Swap Family — Error")
            {
                MainInstruction = "Swap Family failed to open.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(ExternalCommandData commandData)
    {
        var uiApp = commandData.Application;
        var doc   = uiApp.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Swap Family", "No active document.");
            return Result.Cancelled;
        }

        var view = doc.ActiveView;
        if (view == null)
        {
            TaskDialog.Show("Swap Family", "No active view.");
            return Result.Cancelled;
        }

        // Already open — bring it forward rather than stacking a second window
        // whose catalogs would immediately diverge from the first's.
        if (_window != null && _window.IsVisible)
        {
            _window.Activate();
            return Result.Succeeded;
        }

        // Snapshot both catalogs HERE, inside the command's API context. The
        // modeless dialog renders from these and never touches the Document
        // off-context; refreshes go back through its ExternalEvent.
        var sourceEntries = FamilyCatalog.InActiveView(doc, view);
        var targetEntries = FamilyCatalog.LoadedInProject(doc);

        if (sourceEntries.Count == 0)
        {
            TaskDialog.Show("Swap Family",
                $"No swappable families are placed in \"{view.Name}\".\n\n"
              + "Open a view containing loadable family instances and try again.");
            return Result.Cancelled;
        }

        _window = new FamilySwapDialog(uiApp, doc, view.Name, sourceEntries, targetEntries);
        _window.Closed += (_, _) => _window = null;
        _window.ShowAsRevitModeless();

        return Result.Succeeded;
    }
}
