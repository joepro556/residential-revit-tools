// =============================================================================
// CTR.App — Map Editor Command
// =============================================================================
// Opens the CAD2Revit Map Editor modally. Reads the active document so we
// can build the in-project Family→Type catalog for the dropdown column.
// All file I/O happens against <library>\_InteropMaps (configured via the
// Family Browser pane).
//
// Port of Ba.Models.tab/Arch.panel/ACAImporter.splitpushbutton/MapEditor.pushbutton.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class MapEditorCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Map Editor", "No active document.");
            return Result.Cancelled;
        }

        // The editor edits whichever map profile this project has active
        // (Settings → Project Standards). Default when unset.
        string profile = new LogicGraphStorage().GetSettings(doc).ActiveMapProfile ?? string.Empty;

        var dialog = new MapEditorDialog(doc, profile);
        dialog.ShowAsRevitDialog();
        return Result.Succeeded;
    }
}
