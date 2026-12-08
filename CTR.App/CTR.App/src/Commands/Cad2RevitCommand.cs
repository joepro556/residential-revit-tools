// =============================================================================
// CTR.App — CAD2Revit Command
// =============================================================================
// Ribbon entry point for the ACA-DWG → native-Revit importer. Pipeline:
//   1. Show Cad2RevitDialog to collect DWG, level, and per-category flags.
//   2. Hand the request off to Cad2RevitImporter (owns its own Transaction).
//   3. Surface the Cad2RevitImportResult in the feedback window.
//
// All Revit-side work (LoadFamily, CopyElements wall types, Wall.Create,
// NewFamilyInstance) happens inside the importer's transaction, started
// from this command's call stack — no ExternalEvent needed.
//
// Report memory: the most recent Cad2RevitImportResult is cached per open
// document (ConditionalWeakTable — auto-evicts when the model is closed/GC'd,
// so a fresh open of the same file starts clean). Clicking the button again
// in a model that already has a report prompts "view previous" vs "new import",
// so the user can revisit the last report after closing the feedback window.
// =============================================================================

using System.Runtime.CompilerServices;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Cad2Revit;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class Cad2RevitCommand : IExternalCommand
{
    /// <summary>
    /// Last import report per open document. Keyed by the live Document
    /// instance so closing the model drops its cached report; reopening the
    /// same file yields a new instance and therefore a clean slate.
    /// </summary>
    private static readonly ConditionalWeakTable<Document, Cad2RevitImportResult> _lastResults = new();

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        UIApplication uiApp = commandData.Application;
        UIDocument? uiDoc = uiApp.ActiveUIDocument;

        if (uiDoc?.Document is not Document doc)
        {
            TaskDialog.Show(
                "CT | Revit — CAD2Revit",
                "Please open a Revit project before running CAD2Revit.");
            return Result.Cancelled;
        }

        try
        {
            // Already imported into this model this session? Offer the cached
            // report instead of forcing a re-run.
            if (_lastResults.TryGetValue(doc, out var previous))
            {
                switch (PromptPreviousOrNew())
                {
                    case PreviousReportChoice.ViewPrevious:
                        new Cad2RevitFeedbackWindow(previous).ShowAsRevitDialog();
                        return Result.Succeeded;
                    case PreviousReportChoice.Cancel:
                        return Result.Cancelled;
                    // PreviousReportChoice.NewImport → fall through and re-import.
                }
            }

            var levels = new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .OrderBy(l => l.Elevation)
                .ToList();
            if (levels.Count == 0)
            {
                TaskDialog.Show(
                    "CT | Revit — CAD2Revit",
                    "No levels found in this project. Create at least one level first.");
                return Result.Cancelled;
            }

            var dialog = new Cad2RevitDialog(doc, levels);
            if (dialog.ShowAsRevitDialog() != true || dialog.Result is null)
                return Result.Cancelled;

            var result = Cad2RevitImporter.Import(doc, dialog.Result);

            // Remember this run so a later click can reopen the report. Remove
            // first — ConditionalWeakTable.Add throws if the key already exists.
            _lastResults.Remove(doc);
            _lastResults.Add(doc, result);

            new Cad2RevitFeedbackWindow(result).ShowAsRevitDialog();
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            TaskDialog.Show(
                "CT | Revit — CAD2Revit Error",
                $"Failed to run CAD2Revit:\n\n{ex.Message}");
            return Result.Failed;
        }
    }

    private enum PreviousReportChoice { ViewPrevious, NewImport, Cancel }

    /// <summary>
    /// Ask whether to reopen the previous import report or discard it and start
    /// a new import. Cancel / closing the dialog aborts the command.
    /// </summary>
    private static PreviousReportChoice PromptPreviousOrNew()
    {
        var td = new TaskDialog("CT | Revit — CAD2Revit")
        {
            MainInstruction = "A CAD2Revit report already exists for this model.",
            MainContent =
                "You can reopen the results from your last import in this model, " +
                "or discard them and start a new import.",
            CommonButtons = TaskDialogCommonButtons.Cancel,
            DefaultButton = TaskDialogResult.CommandLink1,
        };
        td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "View previous report",
            "Reopen the results window from your last CAD2Revit run in this model.");
        td.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Start a new import",
            "Discard the previous report and import a DWG into this model again.");

        return td.Show() switch
        {
            TaskDialogResult.CommandLink1 => PreviousReportChoice.ViewPrevious,
            TaskDialogResult.CommandLink2 => PreviousReportChoice.NewImport,
            _                             => PreviousReportChoice.Cancel,
        };
    }
}
