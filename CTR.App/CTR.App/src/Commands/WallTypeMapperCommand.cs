// =============================================================================
// CTR.App — Wall Type Mapper Command
// =============================================================================
// Opens the Wall Type Mapper dialog. Lives in the Options-panel slide-out
// (sits next to Option Solver visually but is one click deeper since it's
// a Solver-prep step, not the Solver itself). Saves directly to the CT | Revit
// schema; the Option Solver picks the rules up on its next run.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class WallTypeMapperCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Wall Type Mapper", "No active document.");
            return Result.Cancelled;
        }

        var dialog = new WallTypeMapperDialog(doc, new LogicGraphStorage());
        dialog.ShowAsRevitDialog();
        return Result.Succeeded;
    }
}
