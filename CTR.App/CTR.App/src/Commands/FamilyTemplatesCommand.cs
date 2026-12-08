// =============================================================================
// CTR.App — Family Templates Command (Templates ribbon toggle)
// =============================================================================
// The "Family Templates" half of the Content-panel toggle group. Routes to one
// of two surfaces based on document state:
//
//   • Active doc — Content Browser DOCK, Templates tab.
//                   • dock hidden                 → show on Templates tab
//                   • dock shown, Families tab    → switch to Templates tab
//                   • dock shown, Templates tab   → hide the dock
//
//   • No doc — floating FamilyTemplatesWindow (regular WPF Window — Revit's
//              dockable panes aren't created until a document has been opened,
//              so the dock simply can't render on the start screen).
//                   • window already open         → bring it to the front
//                   • window closed               → open it; on close, the
//                                                   ribbon toggle highlight
//                                                   resets
//
// Switching from no-doc to doc-open via this command closes the floating
// window so the user isn't left with two browsers on screen at once.
//
// The dock-toggle highlight is driven by CtrApplication
// (DockableFrameVisibilityChanged + the pane's ModeChanged event).
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Application;
using CTR.App.DockablePanes;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class FamilyTemplatesCommand : IExternalCommand
{
    /// <summary>Singleton floating-window instance. Cleared in the Closed handler.</summary>
    private static FamilyTemplatesWindow? _window;

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            // No active document → floating window (Revit dockable panes aren't
            // available until first document is opened).
            if (commandData.Application.ActiveUIDocument == null)
            {
                ShowFloatingWindow(commandData.Application);
                return Result.Succeeded;
            }

            // Active document → dock. If the floating window happens to be open
            // (user transitioned from no-doc to doc-open), close it so we don't
            // leave two browsers on screen.
            if (_window != null)
            {
                _window.Close();   // Closed handler nulls _window + resets highlight
            }

            return ShowDockOnTemplatesTab(commandData.Application);
        }
        catch (System.Exception ex)
        {
            message = ex.Message;
            return Result.Failed;
        }
    }

    // -------------------------------------------------------------------------
    // Floating window — no-doc path
    // -------------------------------------------------------------------------

    private static void ShowFloatingWindow(UIApplication app)
    {
        if (_window != null)
        {
            // Already open — bring it forward.
            try
            {
                if (_window.WindowState == System.Windows.WindowState.Minimized)
                    _window.WindowState = System.Windows.WindowState.Normal;
                _window.Activate();
            }
            catch { /* window in an odd state — let the next click rebuild it */ }
            return;
        }

        _window = new FamilyTemplatesWindow(app);

        _window.Closed += (_, _) =>
        {
            _window = null;
            CtrApplication.ResetContentBrowserHighlight();
        };

        // Parents to Revit's main window (via DialogHelper's authoritative
        // HWND) so it floats above Revit and Alt-Tabs with it correctly.
        _window.ShowAsRevitModeless();
    }

    // -------------------------------------------------------------------------
    // Dock — doc-open path (unchanged from the original behavior)
    // -------------------------------------------------------------------------

    private static Result ShowDockOnTemplatesTab(UIApplication app)
    {
        var paneId = new DockablePaneId(CtrApplication.FamilyBrowserPaneGuid);
        var pane   = app.GetDockablePane(paneId);
        if (pane is null) return Result.Succeeded;

        var browser = CtrApplication.FamilyBrowserPane;
        bool onTemplatesTab = browser?.IsTemplatesTabActive == true;

        if (pane.IsShown() && onTemplatesTab)
        {
            // Already on the Templates tab — the toggle closes the dock.
            pane.Hide();
        }
        else
        {
            pane.Show();
            browser?.ShowTemplatesTab();
        }
        return Result.Succeeded;
    }
}
