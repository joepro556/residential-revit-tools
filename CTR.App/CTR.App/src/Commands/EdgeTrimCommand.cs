// =============================================================================
// CTR.App — Edge Trim
// =============================================================================
// Launches Revit's own Wall Sweep placement tool (PostableCommand.SweepWall) —
// the native tool the user asked to standardise on after trying it: it shows
// the sweep type selector directly in the Properties palette and Horizontal/
// Vertical on the ribbon, placement-mode UI that add-ins can't replicate.
//
// History: the first build of this button was a custom pick-an-edge tool
// (dialog + WallSweep.Create + edge classifier in Facade/WallEdgeClassifier)
// mimicking the roof fascia workflow. It placed sweeps but the placement
// conventions weren't quite right in testing, and the native tool covered the
// need — so the custom implementation was retired (2026-08-12) in favour of
// this launcher. The retired code is recoverable from this repo's Claude
// transcript if a phase two (sloped rake trim via line-based families) needs
// its edge classification math.
//
// The native tool is disabled in plan views — Revit silently ignores a posted
// command that's contextually disabled, so guard on the view type here and
// tell the user instead of doing nothing.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class EdgeTrimCommand : IExternalCommand
{
    private const string DialogTitle = "Edge Trim";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiApp = commandData.Application;
        var uiDoc = uiApp.ActiveUIDocument;
        if (uiDoc?.Document == null)
        {
            TaskDialog.Show(DialogTitle, "No active document.");
            return Result.Cancelled;
        }

        var viewType = uiDoc.ActiveView?.ViewType;
        bool viewOk = viewType is ViewType.ThreeD or ViewType.Elevation or ViewType.Section;
        if (!viewOk)
        {
            TaskDialog.Show(DialogTitle,
                "Wall sweeps are placed in a 3D, elevation, or section view.\n\n"
              + "Open one of those views, then run Edge Trim again. Pick the "
              + "trim profile from the type selector in the Properties palette, "
              + "choose Horizontal or Vertical on the ribbon, and click walls "
              + "to place the sweep.");
            return Result.Cancelled;
        }

        uiApp.PostCommand(RevitCommandId.LookupPostableCommandId(PostableCommand.SweepWall));
        return Result.Succeeded;
    }
}
