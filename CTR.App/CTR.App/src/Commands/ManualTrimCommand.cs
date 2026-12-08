// =============================================================================
// CTR.App — Manual Trim (base / crown from a profile, drawn or picked)
// =============================================================================
// Crown Molding + the old Manual Trim became one tool on 2026-10-08 (named
// Manual Trim 2026-10-09): the modeless
// sketch-and-finish window of Crown Molding carrying Manual Trim's base /
// crown modes, placement preview, pick-walls and draw-lines inputs, with
// every connected run one Slab Edge (a Revit hosted sweep) on model lines —
// Revit miters its corners, its own tools edit it — instead of a DirectShape.
// See UI/ManualTrimDialog.xaml.cs, Trim/MoldingPlanner.cs and Trim/TrimSweeps.cs.
//
// This command only snapshots what the window binds (levels, profiles,
// settings) inside its API context and shows it; one window per session.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.DockablePanes;
using CTR.App.Trim;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class ManualTrimCommand : IExternalCommand
{
    private const string DialogTitle = "Manual Trim";

    // Static reference prevents GC from collecting the modeless window.
    private static ManualTrimDialog? _window;

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return ExecuteCore(commandData);
        }
        catch (Exception ex)
        {
            message = ex.Message;
            new TaskDialog(DialogTitle + " — Error")
            {
                MainInstruction = "Manual Trim failed to open.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(ExternalCommandData commandData)
    {
        var uiApp = commandData.Application;
        var doc   = uiApp.ActiveUIDocument?.Document;
        if (doc == null || doc.IsFamilyDocument)
        {
            TaskDialog.Show(DialogTitle, "Open a project first.");
            return Result.Cancelled;
        }

        if (_window != null && _window.IsVisible)
        {
            _window.Activate();
            return Result.Succeeded;
        }

        var levels = ProfileCatalog.CollectLevels(doc);
        if (levels.Count == 0)
        {
            TaskDialog.Show(DialogTitle, "The project has no levels.");
            return Result.Cancelled;
        }
        ElementId defaultLevel = (doc.ActiveView as ViewPlan)?.GenLevel?.Id ?? levels[0].Id;

        var settings = WallTrimSettings.Load(FamilyBrowserConfig.GetLibraryPath());
        var profiles = ProfileCatalog.CollectProfiles(doc);
        if (profiles.Count == 0)
        {
            TaskDialog.Show(DialogTitle,
                "No profile families are loaded in this project.\n\n"
              + "Use the \"…\" button beside the profile list to load one.");
        }

        _window = new ManualTrimDialog(uiApp, doc, settings, levels, defaultLevel, profiles);
        _window.Closed += (_, _) => _window = null;
        _window.ShowAsRevitModeless();
        return Result.Succeeded;
    }
}
