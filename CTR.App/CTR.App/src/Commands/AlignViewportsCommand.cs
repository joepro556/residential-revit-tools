// =============================================================================
// CTR.App — Align Viewports Command
// =============================================================================
// Lines viewports on other sheets up with a reference viewport.
//
//   1. Reference = the one viewport selected, else a pick on the active sheet.
//   2. AlignViewportsDialog: tick targets (matching ones pre-ticked), mode
//      (same model position | same viewport centre), crop / title extras.
//   3. One transaction "CT | Revit — Align Viewports" → ViewportAligner.Run.
//   4. Results TaskDialog (moved / already aligned / skipped with reasons).
// =============================================================================

using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.DrawingPackage;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class AlignViewportsCommand : IExternalCommand
{
    private const string Title = "CT | Revit — Align Viewports";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        UIDocument? uiDoc = commandData.Application.ActiveUIDocument;
        if (uiDoc?.Document is not Document doc || doc.IsFamilyDocument)
        {
            TaskDialog.Show(Title, "Please open a Revit project first.");
            return Result.Cancelled;
        }

        try
        {
            Viewport? reference = FromSelection(uiDoc);
            if (reference == null)
            {
                if (doc.ActiveView is not ViewSheet)
                {
                    TaskDialog.Show(Title,
                        "Open the sheet holding the viewport to align to, then select that "
                      + "viewport (or run the tool and pick it).");
                    return Result.Cancelled;
                }
                try
                {
                    var r = uiDoc.Selection.PickObject(ObjectType.Element, new ViewportFilter(),
                        "Pick the viewport the others should line up with");
                    reference = doc.GetElement(r) as Viewport;
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }
            }
            if (reference == null) return Result.Cancelled;

            var candidates = ViewportAligner.Candidates(doc, reference);
            if (candidates.Count == 0)
            {
                TaskDialog.Show(Title, "There are no other viewports in this project to align.");
                return Result.Cancelled;
            }

            var refView = doc.GetElement(reference.ViewId) as View;
            string refText = ViewportAligner.Label(doc, reference)
                + (refView != null ? $"   ({ViewportAligner.KindLabel(refView.ViewType)}, 1:{SafeScale(refView)})" : "");

            var dialog = new AlignViewportsDialog(refText, candidates);
            if (dialog.ShowAsRevitDialog() != true) return Result.Cancelled;

            ViewportAlignResult result;
            using (var t = new Transaction(doc, Title))
            {
                var fho = t.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(new WarningSwallower());
                t.SetFailureHandlingOptions(fho);
                t.Start();

                result = ViewportAligner.Run(doc, reference, dialog.SelectedIds, dialog.Options);

                if (result.Moved + result.CropsCopied + result.TitlesMatched == 0)
                    t.RollBack();
                else if (t.Commit() != TransactionStatus.Committed)
                {
                    TaskDialog.Show(Title, "Revit refused to commit the changes — nothing was moved.");
                    return Result.Failed;
                }
            }

            ShowResults(result);
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            TaskDialog.Show(Title, "Align Viewports failed:\n\n" + ex.Message);
            return Result.Failed;
        }
    }

    private static Viewport? FromSelection(UIDocument uiDoc)
    {
        var ids = uiDoc.Selection.GetElementIds();
        if (ids.Count != 1) return null;
        return uiDoc.Document.GetElement(ids.First()) as Viewport;
    }

    private static void ShowResults(ViewportAlignResult r)
    {
        var main = new StringBuilder();
        main.AppendLine($"Moved: {r.Moved} viewport(s)");
        if (r.AlreadyAligned > 0) main.AppendLine($"Already aligned: {r.AlreadyAligned}");
        if (r.CropsCopied > 0)    main.AppendLine($"Crop regions copied: {r.CropsCopied}");
        if (r.TitlesMatched > 0)  main.AppendLine($"View titles matched: {r.TitlesMatched}");
        if (r.Skipped.Count > 0)  main.AppendLine($"Skipped: {r.Skipped.Count} (see details)");
        if (r.Notes.Count > 0)    main.AppendLine($"Notes: {r.Notes.Count} (see details)");

        var td = new TaskDialog(Title)
        {
            MainInstruction = r.Moved > 0 ? "Viewports aligned" : "No viewports were moved",
            MainContent     = main.ToString().TrimEnd(),
        };
        var details = r.Skipped.Select(s => "Skipped — " + s).Concat(r.Notes).ToList();
        if (details.Count > 0)
            td.ExpandedContent = string.Join("\n", details.Take(60))
                + (details.Count > 60 ? $"\n… and {details.Count - 60} more" : "");
        td.Show();
    }

    private static int SafeScale(View v)
    {
        try { return v.Scale; } catch { return 0; }
    }

    private sealed class ViewportFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is Viewport;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    private sealed class WarningSwallower : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            foreach (var f in accessor.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning)
                    accessor.DeleteWarning(f);
            }
            return FailureProcessingResult.Continue;
        }
    }
}
