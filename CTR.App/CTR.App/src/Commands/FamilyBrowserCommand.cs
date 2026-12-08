// =============================================================================
// CTR.App — Family Browser Command (Content Browser ribbon toggle)
// =============================================================================
// The "Content Browser" half of the Content-panel toggle group. Acts as the
// Families-tab selector for the Content Browser dock:
//
//   • dock hidden                 → show it on the Families tab
//   • dock shown, Templates tab   → switch to the Families tab (stay open)
//   • dock shown, Families tab    → hide the dock
//
// The matching ribbon toggle highlight is driven by CtrApplication
// (DockableFrameVisibilityChanged + the pane's ModeChanged event).
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Application;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class FamilyBrowserCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            // The Content Browser ribbon toggle uses Revit's default
            // availability (no AvailabilityClassName), so it greys out when
            // no document is open — this command can assume there's an
            // active doc by the time it runs.
            var paneId = new DockablePaneId(CtrApplication.FamilyBrowserPaneGuid);
            var pane   = commandData.Application.GetDockablePane(paneId);
            if (pane is null) return Result.Succeeded;

            var browser = CtrApplication.FamilyBrowserPane;
            bool onFamiliesTab = browser != null && !browser.IsTemplatesTabActive;

            if (pane.IsShown() && onFamiliesTab)
            {
                // Already on the Families tab — the toggle closes the dock.
                pane.Hide();
            }
            else
            {
                pane.Show();
                browser?.ShowFamiliesTab();
            }
            return Result.Succeeded;
        }
        catch (System.Exception ex)
        {
            message = ex.Message;
            return Result.Failed;
        }
    }
}
