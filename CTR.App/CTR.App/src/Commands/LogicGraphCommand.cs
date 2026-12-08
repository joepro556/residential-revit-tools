// =============================================================================
// CT | Revit Logic Graph Editor — Revit Command
// =============================================================================
// Entry point: registers as an ExternalCommand that opens the Logic Graph
// Editor in a modeless, native WPF window (Logic Graph / Logic Tree / Action Builder).
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.LogicGraph.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public class LogicGraphCommand : IExternalCommand
{
    // Static reference prevents GC from collecting the modeless window
    private static LogicGraphWindow? _window;

    public Result Execute(
        ExternalCommandData commandData,
        ref string message,
        ElementSet elements)
    {
        try
        {
            UIApplication uiApp = commandData.Application;
            UIDocument? uiDoc = uiApp.ActiveUIDocument;

            // Verify a document is open
            if (uiDoc?.Document == null)
            {
                TaskDialog.Show(
                    "CT | Revit Logic Graph",
                    "Please open a Revit project before launching the Logic Graph Editor.");
                return Result.Cancelled;
            }

            // If the window is already open, bring it to the front
            if (_window != null && _window.IsVisible)
            {
                _window.Activate();
                return Result.Succeeded;
            }

            // Create and show the modeless window
            _window = new LogicGraphWindow(uiApp);
            _window.Closed += (_, _) => _window = null;
            _window.Show();

            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            TaskDialog.Show(
                "CT | Revit Logic Graph — Error",
                $"Failed to open the Logic Graph Editor:\n\n{ex.Message}");
            return Result.Failed;
        }
    }
}
