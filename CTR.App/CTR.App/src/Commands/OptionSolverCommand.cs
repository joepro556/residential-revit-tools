// =============================================================================
// CTR.App — Option Solver Command
// =============================================================================
// Ribbon entry point. Loads CT | Revit data from the active document, builds
// the solver engine + view-model, and shows the MODELESS solver dialog.
//
// The dialog is modeless (ShowAsRevitModeless) so Revit stays interactive while
// it is open. Its Solve / Preview model work is routed through an ExternalEvent
// in the code-behind, which gives each operation a fresh, valid API context —
// required so Preview can be run more than once per session.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.App.UI.ViewModels;
using CTR.Core.Solver;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class OptionSolverCommand : IExternalCommand
{
    // Static reference prevents GC from collecting the modeless window.
    private static OptionSolverDialog? _window;

    public Result Execute(
        ExternalCommandData commandData,
        ref string message,
        ElementSet elements)
    {
        UIApplication uiApp = commandData.Application;
        UIDocument? uiDoc = uiApp.ActiveUIDocument;

        if (uiDoc?.Document is not Document doc)
        {
            TaskDialog.Show(
                "CT | Revit — Option Solver",
                "Please open a Revit project before running the Option Solver.");
            return Result.Cancelled;
        }

        try
        {
            // If the solver is already open, just bring it to the front.
            if (_window != null && _window.IsVisible)
            {
                _window.Activate();
                return Result.Succeeded;
            }

            ILogicGraphStorage storage = new LogicGraphStorage();

            if (!storage.HasData(doc))
            {
                TaskDialog.Show(
                    "CT | Revit — Option Solver",
                    "No CT | Revit data found in this model.\n\n" +
                    "Use the Logic Graph editor to define your options and " +
                    "run 'Generate Containers' before solving.");
                return Result.Cancelled;
            }

            var allOptions = storage.GetAllOptions(doc);
            if (allOptions.Count == 0)
            {
                TaskDialog.Show(
                    "CT | Revit — Option Solver",
                    "This model has no Options or SubOptions defined.\n\n" +
                    "Author them in the Logic Graph editor first.");
                return Result.Cancelled;
            }

            var containers = storage.GetContainers(doc);
            if (containers.Count == 0)
            {
                TaskDialog.Show(
                    "CT | Revit — Option Solver",
                    "No container data found in the model.\n\n" +
                    "Run 'Generate Containers' before solving.");
                return Result.Cancelled;
            }

            var solver = new SolverEngine(storage);
            var vm = new OptionSolverViewModel(allOptions);

            // Snapshot project stats once at open time. The reader is robust
            // to missing parameters / schedules — fields stay on "—" if a
            // source isn't there.
            ProjectStatsReader.Populate(vm.Stats, doc);

            _window = new OptionSolverDialog(uiApp, solver, vm);
            _window.Closed += (_, _) => _window = null;
            _window.ShowAsRevitModeless();

            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            TaskDialog.Show(
                "CT | Revit — Option Solver Error",
                $"Failed to open the Option Solver:\n\n{ex.Message}");
            return Result.Failed;
        }
    }
}
