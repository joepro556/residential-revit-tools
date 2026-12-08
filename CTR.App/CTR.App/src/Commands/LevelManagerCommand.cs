// =============================================================================
// CTR.App — Project Levels Manager Command
// =============================================================================
// Opens the LevelManagerDialog. Resolves CtrSettings up front so the
// "Generate Plan View for new levels" checkbox defaults correctly. The dialog
// owns its own Transaction(s) on Apply / Save and Close — this command
// declares Manual transaction mode but does not start one.
//
// Port of Ba.Projects.tab/Project.panel/Levels.pushbutton.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Settings;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class LevelManagerCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Project Levels", "No active document.");
            return Result.Cancelled;
        }

        var storage  = new LogicGraphStorage();
        var settings = new SettingsService(storage).Resolve(doc);

        var dialog = new LevelManagerDialog(doc, settings);
        dialog.ShowAsRevitDialog();
        return Result.Succeeded;
    }
}
