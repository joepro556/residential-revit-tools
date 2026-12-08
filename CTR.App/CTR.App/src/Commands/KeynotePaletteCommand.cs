// =============================================================================
// CTR.App — Keynote Palette Command
// =============================================================================
// Ribbon entry point for the CT-R keynote system (the primary of the Keynotes
// split button). Opens the MODELESS keynote palette: pick a keynote, click
// elements in the view, ESC, pick the next. Everything Revit-side runs through
// the palette's ExternalEvent — see KeynotePaletteWindow / KeynotePlacer.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class KeynotePaletteCommand : IExternalCommand
{
    // Static reference prevents GC from collecting the modeless window.
    private static KeynotePaletteWindow? _window;

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            var uiApp = commandData.Application;
            var doc   = uiApp.ActiveUIDocument?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                TaskDialog.Show("Keynotes", "Open a project document first.");
                return Result.Cancelled;
            }

            if (_window != null && _window.IsVisible)
            {
                _window.Activate();
                return Result.Succeeded;
            }

            _window = new KeynotePaletteWindow(uiApp);
            _window.Closed += (_, _) => _window = null;
            _window.ShowAsRevitModeless();
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            new TaskDialog("Keynotes — Error")
            {
                MainInstruction = "The keynote palette failed to open.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }
}
