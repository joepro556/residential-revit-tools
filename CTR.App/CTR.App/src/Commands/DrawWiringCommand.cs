// =============================================================================
// CTR.App — Draw from Lines (3D Wiring)
// =============================================================================
// Draws wiring runs as conduit along detail (or model) lines the user sketched
// in plan — select the lines first, or pick them when the command asks. Each
// chain of lines joined end to end becomes one run from a device to the panel
// (or between two devices on one circuit), at the 3D Wiring heights, dropping
// into the box and the top of the panel (Wiring/WireLineDrawer.cs). The runs
// use the conduit type and size last chosen in 3D Wiring, replace the run
// between the same two ends, are kept when 3D Wiring runs again
// (Wire.Edited = Yes), and are edited afterwards with Revit's own tools.
// =============================================================================

using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.Wiring;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class DrawWiringCommand : IExternalCommand
{
    private const string DialogTitle = "Draw from Lines";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return Run(commandData.Application.ActiveUIDocument);
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            return Result.Cancelled;
        }
        catch (Exception ex)
        {
            new TaskDialog(DialogTitle + " — Error")
            {
                MainInstruction = "Draw from Lines failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result Run(UIDocument? uidoc)
    {
        var doc = uidoc?.Document;
        if (uidoc == null || doc == null || doc.IsFamilyDocument)
        {
            TaskDialog.Show(DialogTitle, "Open a project with circuited devices first.");
            return Result.Cancelled;
        }
        if (!CircuitReportBuilder.HasCircuits(doc))
        {
            TaskDialog.Show(DialogTitle, "This model has no electrical circuits. Circuit the devices to a panel first.");
            return Result.Cancelled;
        }

        var settings = Wiring3DSettings.Load();
        var spec = ConduitCatalog.Resolve(ConduitCatalog.Read(doc), settings.ConduitType, settings.ConduitSize);
        if (spec == null)
        {
            TaskDialog.Show(DialogTitle, "This project has no conduit type with a bend. Transfer conduit types from "
                                       + "an electrical template (Manage → Transfer Project Standards → Conduit Types).");
            return Result.Cancelled;
        }

        // ---- The lines: the selection, else pick them ---------------------------------------------
        var lines = uidoc.Selection.GetElementIds()
            .Select(doc.GetElement).OfType<CurveElement>().Where(IsLine).ToList();
        if (lines.Count == 0)
        {
            var refs = uidoc.Selection.PickObjects(ObjectType.Element, new LineFilter(),
                "Select the lines to draw the wiring along — from a device to the panel, or between two devices "
              + "— then click Finish");
            lines = refs.Select(r => doc.GetElement(r)).OfType<CurveElement>().ToList();
        }
        if (lines.Count == 0) return Result.Cancelled;

        var results = WireLineDrawer.Draw(doc, lines, settings, spec);

        var ok = results.Where(r => r.Ok).ToList();
        var failedLines = results.Where(r => !r.Ok).SelectMany(r => r.Lines).ToList();
        try
        {
            var show = failedLines.Count > 0 ? failedLines : ok.SelectMany(r => r.Created).ToList();
            if (show.Count > 0) uidoc.Selection.SetElementIds(show);
        }
        catch { /* a nicety */ }

        ShowResults(results, spec);
        return ok.Count > 0 ? Result.Succeeded : Result.Cancelled;
    }

    private static void ShowResults(List<DrawnRun> results, ConduitSpec spec)
    {
        var ok = results.Where(r => r.Ok).ToList();
        var bad = results.Where(r => !r.Ok).ToList();

        var main = new StringBuilder();
        foreach (var r in ok) main.AppendLine("• " + r.Text);
        if (ok.Count > 0)
        {
            main.AppendLine();
            main.AppendLine($"Drawn as {spec.SizeLabel} {spec.TypeName}, marked Wire.Edited = Yes so 3D Wiring keeps "
                          + "them; the lines were deleted. Edit the runs with Revit's own conduit tools.");
        }
        if (bad.Count > 0)
        {
            if (ok.Count > 0) main.AppendLine();
            main.AppendLine(ok.Count > 0 ? "Not drawn (their lines are selected):" : "Nothing was drawn (the lines are selected):");
            foreach (var r in bad) main.AppendLine("• " + r.Text);
        }

        new TaskDialog(DialogTitle)
        {
            MainInstruction = ok.Count switch
            {
                0 => "No run was drawn",
                1 => "1 run drawn",
                _ => $"{ok.Count} runs drawn",
            },
            MainContent = main.ToString().TrimEnd(),
        }.Show();
    }

    /// <summary>A detail or model line (any line style) — not a room / area / space separation line.</summary>
    private static bool IsLine(CurveElement e)
    {
        var cat = e.Category;
        if (cat == null) return false;
        long lines = (long)BuiltInCategory.OST_Lines;
        return cat.Id.Value == lines || cat.Parent?.Id.Value == lines;
    }

    private sealed class LineFilter : ISelectionFilter
    {
        public bool AllowElement(Element e) => e is CurveElement ce && IsLine(ce);
        public bool AllowReference(Reference r, XYZ p) => true;
    }
}
