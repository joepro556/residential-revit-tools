// =============================================================================
// CTR.App — Toggle Crop Box Visibility on Section Views
// =============================================================================
// Flips CropBoxVisible across every Section view in the active project, in
// one transaction. Target state is "the opposite of unanimously visible":
//
//   • All sections currently show their crop box → turn them all OFF.
//   • Any section is currently hidden            → turn them all ON.
//
// Only true `ViewType.Section` views are touched. Elevations and detail views
// are also instances of `ViewSection` but use the same ViewType filter the
// original Python script applied so the tool keeps the same scope.
//
// Port of Ba.Projects.tab/Sheets.panel/ToggleCropBox.pushbutton/script.py.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class ToggleCropBoxCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Toggle Crop Box", "No active document.");
            return Result.Cancelled;
        }

        var sections = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewSection))
            .Cast<ViewSection>()
            .Where(v => !v.IsTemplate && v.ViewType == ViewType.Section)
            .ToList();

        if (sections.Count == 0)
        {
            TaskDialog.Show("Toggle Crop Box", "No section views found.");
            return Result.Succeeded;
        }

        bool allVisible    = sections.All(v => v.CropBoxVisible);
        bool targetVisible = !allVisible;
        string action      = targetVisible ? "ON" : "OFF";

        int changed = 0;
        using (var t = new Transaction(doc, $"Toggle Crop Box Visibility {action}"))
        {
            t.Start();
            try
            {
                foreach (var v in sections)
                {
                    if (v.CropBoxVisible == targetVisible) continue;
                    v.CropBoxVisible = targetVisible;
                    changed++;
                }
                t.Commit();
            }
            catch (Exception ex)
            {
                if (t.HasStarted()) t.RollBack();
                TaskDialog.Show("Toggle Crop Box",
                    $"Failed to toggle crop boxes:\n\n{ex.Message}");
                return Result.Failed;
            }
        }

        TaskDialog.Show("Toggle Crop Box",
            $"Crop box visibility turned {action} for {changed} section view{(changed == 1 ? "" : "s")}.");
        return Result.Succeeded;
    }
}
