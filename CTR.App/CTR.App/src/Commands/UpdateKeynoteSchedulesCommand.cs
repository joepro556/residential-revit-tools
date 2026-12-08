// =============================================================================
// CTR.App — Update Keynote Schedules Command
// =============================================================================
// Runs the keynote schedule sweep (KeynoteScheduleBuilder) on the active
// document from the ribbon: rebuilds the per-sheet Note Block schedules from
// the keynote tags visible on each sheet's views. Same operation as the
// palette's "Update Schedules" button, minus the palette.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.DockablePanes;
using CTR.App.Keynotes;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class UpdateKeynoteSchedulesCommand : IExternalCommand
{
    private const string DialogTitle = "Keynote Schedules";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            var doc = commandData.Application.ActiveUIDocument?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                TaskDialog.Show(DialogTitle, "Open a project document first.");
                return Result.Cancelled;
            }

            var db = KeynoteDatabase.Load(FamilyBrowserConfig.GetLibraryPath());
            var report = KeynoteScheduleBuilder.Run(doc, db, out var error);
            if (report == null)
            {
                TaskDialog.Show(DialogTitle, error ?? "Unknown error.");
                return Result.Cancelled;
            }

            new TaskDialog(DialogTitle)
            {
                MainInstruction = report.SheetsWithKeynotes > 0
                    ? $"Keynote schedules updated on {report.SheetsWithKeynotes} sheet(s)."
                    : "No sheets carry keynote tags yet.",
                MainContent = report.Summary(),
            }.Show();
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            TaskDialog.Show(DialogTitle + " — Error", ex.Message);
            return Result.Failed;
        }
    }
}
