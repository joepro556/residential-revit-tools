// =============================================================================
// CTR.App — Keynote Editor Command
// =============================================================================
// Opens the office keynote database editor (Keynotes.json) modally. Pure file
// I/O — no document needed, so it also works with no project open.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.DockablePanes;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class KeynoteEditorCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            var dlg = new KeynoteEditorDialog(FamilyBrowserConfig.GetLibraryPath());
            dlg.ShowAsRevitDialog();
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            TaskDialog.Show("Keynote Editor — Error", ex.Message);
            return Result.Failed;
        }
    }
}
