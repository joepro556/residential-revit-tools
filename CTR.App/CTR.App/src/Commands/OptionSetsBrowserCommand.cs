// =============================================================================
// CTR.App — Option Sets Browser Command
// =============================================================================
// Toggles the OptionSetsBrowser dockable pane. The pane itself is registered
// once in CtrApplication.OnStartup; this command just looks it up by GUID
// and flips Show/Hide based on the pane's current state. The ribbon
// ToggleButton's pressed/unpressed visual is kept in sync via
// CtrApplication's Idling handler, which polls IsShown() every idle
// tick — that also catches users closing the pane via its X button or
// Revit's Window menu (no API event fires for those paths).
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Application;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class OptionSetsBrowserCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            var paneId = new DockablePaneId(CtrApplication.OptionSetsBrowserPaneGuid);
            var pane   = commandData.Application.GetDockablePane(paneId);
            if (pane is null) return Result.Succeeded;

            if (pane.IsShown()) pane.Hide();
            else                pane.Show();
            return Result.Succeeded;
        }
        catch (System.Exception ex)
        {
            message = ex.Message;
            return Result.Failed;
        }
    }
}
