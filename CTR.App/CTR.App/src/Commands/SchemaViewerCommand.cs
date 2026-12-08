// =============================================================================
// CTR.App — Schema Viewer Command
// =============================================================================
// Read-only view of every section in the CT | Revit ExtensibleStorage document.
// Pairs with PurgeSchemaCommand under a SplitButton in the Options panel —
// the safe primary action sitting on top of the destructive one.
//
// Port of Ba.Projects.tab/.../SchemaViewer.pushbutton/script.py.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.ReadOnly)]
public sealed class SchemaViewerCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Schema Viewer", "No active document.");
            return Result.Cancelled;
        }

        var dialog = new SchemaViewerDialog(doc, new LogicGraphStorage());
        dialog.ShowAsRevitDialog();
        return Result.Succeeded;
    }
}
