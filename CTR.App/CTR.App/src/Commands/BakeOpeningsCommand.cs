// =============================================================================
// CTR.App — Bake Openings
// =============================================================================
// Companion to Facade Join. A geometry join makes the doors and windows in a
// structural wall cut through the finish wall joined to it — but the join
// itself doesn't travel: group the finish wall without its partner, move that
// group into an option container (Assign Option re-places it, Assign All
// copies it), and the holes are gone. This tool converts every hole the join
// currently cuts through a wall into a real, hosted Wall Opening — the same
// element the Architecture > Opening > Wall tool makes — so the holes stay
// with the wall no matter where it goes. Run it BEFORE grouping.
//
// Scope mirrors Facade Join: a pre-selection of walls is the target set;
// with nothing selected every joined wall in the model is measured and the
// user confirms the count before anything is created. Holes are baked into
// the target walls only (from inserts hosted in their face-adjacent joined
// partners) — select both walls of a pair to bake both directions.
//
// Measurement + creation live in Facade/JoinOpeningBaker.cs. Re-running is
// safe: a hole that already has a matching rectangular opening is reported
// as already baked and skipped. Walls inside model groups can't take new
// members outside group edit mode — they're reported, not silently skipped.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Facade;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class BakeOpeningsCommand : IExternalCommand
{
    private const string DialogTitle = "Bake Openings";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (uiDoc == null || doc == null)
        {
            TaskDialog.Show(DialogTitle, "No active document.");
            return Result.Cancelled;
        }

        // ---- Scope: selection seeds the target set ---------------------------
        var selectedWalls = uiDoc.Selection.GetElementIds()
            .Select(doc.GetElement)
            .OfType<Wall>()
            .Where(FacadeWallPairFinder.IsJoinableWall)
            .ToList();
        bool scoped = selectedWalls.Count > 0;

        var targets = scoped
            ? selectedWalls
            : new FilteredElementCollector(doc)
                .OfClass(typeof(Wall))
                .Cast<Wall>()
                .Where(FacadeWallPairFinder.IsJoinableWall)
                .ToList();

        // ---- Measure (read-only, no transaction) -----------------------------
        var plans     = new List<JoinOpeningBaker.WallBakePlan>();
        var grouped   = new List<string>();
        int noPartner = 0;

        foreach (var wall in targets)
        {
            var plan = JoinOpeningBaker.Measure(wall);
            if (plan.PartnerCount == 0)
            {
                noPartner++;
                continue;
            }

            // NewOpening on a group member would land outside the group (or
            // fail) — either way the opening wouldn't travel with the wall.
            if (plan.Candidates.Count > 0 && wall.GroupId != ElementId.InvalidElementId)
            {
                grouped.Add(WallLabel(wall));
                continue;
            }
            plans.Add(plan);
        }

        int toBake  = plans.Sum(p => p.ToBake.Count());
        int already = plans.Sum(p => p.Candidates.Count(c => c.AlreadyBaked));

        if (toBake == 0)
        {
            ShowNothingToDo(scoped, targets.Count, noPartner, already, grouped, plans);
            return Result.Succeeded;
        }

        // ---- Whole-model runs confirm before creating anything ---------------
        if (!scoped)
        {
            int wallCount = plans.Count(p => p.ToBake.Any());
            var confirm = new TaskDialog(DialogTitle)
            {
                MainInstruction = "No walls selected — bake the whole model?",
                MainContent     = $"{toBake} opening(s) would be created in {wallCount} joined wall(s).\n\n"
                                + "Select walls first to limit the run to just those walls.",
                CommonButtons   = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
                DefaultButton   = TaskDialogResult.No
            };
            if (confirm.Show() != TaskDialogResult.Yes)
                return Result.Cancelled;
        }

        // ---- Bake -------------------------------------------------------------
        int baked = 0;
        var newIds     = new List<ElementId>();
        var perWall    = new List<string>();
        var failures   = new List<string>();

        using (var tx = new Transaction(doc, "Bake Join Openings"))
        {
            // Openings flush with a wall edge or a corner join raise benign
            // warnings; swallow them so a dozen holes don't mean a dozen
            // bubbles. Errors still fail the individual opening.
            var fho = tx.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(new WarningSwallower());
            fho.SetForcedModalHandling(false);
            tx.SetFailureHandlingOptions(fho);

            tx.Start();

            foreach (var plan in plans)
            {
                int bakedHere = 0;
                foreach (var cand in plan.ToBake)
                {
                    try
                    {
                        var opening = JoinOpeningBaker.Create(doc, plan, cand.Rect);
                        newIds.Add(opening.Id);
                        baked++;
                        bakedHere++;
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{WallLabel(plan.Wall)} — {Describe(cand.Rect)}: {ex.Message}");
                    }
                }
                if (bakedHere > 0)
                {
                    perWall.Add($"{WallLabel(plan.Wall)}: {bakedHere} opening(s)");
                    foreach (var cand in plan.ToBake)
                        perWall.Add($"    {Describe(cand.Rect)}  ←  {string.Join("; ", cand.Sources)}");
                }
            }

            tx.Commit();
        }

        // Select what was made so the user can see it immediately.
        if (newIds.Count > 0)
        {
            try { uiDoc.Selection.SetElementIds(newIds); } catch { /* ignore */ }
        }

        ShowReport(scoped, targets.Count, baked, already, perWall, grouped, failures, plans);
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Reporting
    // -------------------------------------------------------------------------

    private static string WallLabel(Wall w) => $"{w.Name} (id {w.Id})";

    /// <summary>Feet → feet-inches for the report (no unit setup needed).</summary>
    private static string Describe(JoinOpeningBaker.CutRect r) =>
        $"{FtIn(r.Width)} wide × {FtIn(r.Height)} high";

    private static string FtIn(double feet)
    {
        int totalEighths = (int)Math.Round(feet * 12 * 8);
        int ft  = totalEighths / (12 * 8);
        int rem = totalEighths - ft * 12 * 8;
        int inch = rem / 8;
        int eighths = rem % 8;
        string frac = eighths switch
        {
            0 => "",
            2 => " 1/4",
            4 => " 1/2",
            6 => " 3/4",
            _ => $" {eighths}/8"
        };
        return ft > 0 ? $"{ft}'-{inch}{frac}\"" : $"{inch}{frac}\"";
    }

    private static void ShowNothingToDo(
        bool scoped, int targetCount, int noPartner, int already,
        List<string> grouped, List<JoinOpeningBaker.WallBakePlan> plans)
    {
        var content = new StringBuilder();
        if (scoped)
        {
            content.AppendLine($"Checked {targetCount} selected wall(s).");
            if (noPartner > 0)
                content.AppendLine($"Not joined to a face-adjacent wall: {noPartner} — run Facade Join first.");
        }
        else
        {
            content.AppendLine($"Scanned {targetCount} wall(s) in the model.");
            if (noPartner == targetCount)
                content.AppendLine("None are joined to a face-adjacent wall — run Facade Join first.");
        }
        if (already > 0)
            content.AppendLine($"Already baked (matching openings exist): {already}");
        if (grouped.Count > 0)
            content.AppendLine($"In model groups (can't add openings outside group edit): {grouped.Count}");

        var notes = plans.SelectMany(p => p.Notes.Select(n => $"{WallLabel(p.Wall)}: {n}")).ToList();
        var td = new TaskDialog(DialogTitle)
        {
            MainInstruction = "Nothing to bake.",
            MainContent     = content.ToString().TrimEnd(),
            CommonButtons   = TaskDialogCommonButtons.Close,
            DefaultButton   = TaskDialogResult.Close
        };
        var expanded = new StringBuilder();
        if (grouped.Count > 0)
        {
            expanded.AppendLine("In model groups:");
            foreach (var g in grouped) expanded.AppendLine("  • " + g);
        }
        if (notes.Count > 0)
        {
            expanded.AppendLine("Details:");
            foreach (var n in notes) expanded.AppendLine("  • " + n);
        }
        if (expanded.Length > 0)
            td.ExpandedContent = expanded.ToString().TrimEnd();
        td.Show();
    }

    private static void ShowReport(
        bool scoped, int targetCount, int baked, int already,
        List<string> perWall, List<string> grouped, List<string> failures,
        List<JoinOpeningBaker.WallBakePlan> plans)
    {
        var content = new StringBuilder();
        content.AppendLine(scoped
            ? $"Checked {targetCount} selected wall(s)."
            : $"Scanned {targetCount} wall(s) in the model.");
        if (already > 0)
            content.AppendLine($"Already baked (skipped): {already}");
        if (grouped.Count > 0)
            content.AppendLine($"In model groups (skipped): {grouped.Count}");
        if (failures.Count > 0)
            content.AppendLine($"Failed: {failures.Count}");
        if (baked > 0)
        {
            content.AppendLine();
            content.AppendLine("The new openings are hosted by their walls, so they now "
                + "survive grouping, Assign Option / Assign All, and the Solver. They "
                + "are a snapshot of the join — re-run after moving or adding doors "
                + "and windows in the joined walls (re-running is safe).");
        }

        var expanded = new StringBuilder();
        if (perWall.Count > 0)
        {
            expanded.AppendLine("Baked:");
            foreach (var s in perWall) expanded.AppendLine("  " + s);
        }
        if (grouped.Count > 0)
        {
            expanded.AppendLine("In model groups:");
            foreach (var s in grouped) expanded.AppendLine("  • " + s);
        }
        if (failures.Count > 0)
        {
            expanded.AppendLine("Failed:");
            foreach (var s in failures) expanded.AppendLine("  • " + s);
        }
        var notes = plans.SelectMany(p => p.Notes.Select(n => $"{WallLabel(p.Wall)}: {n}")).ToList();
        if (notes.Count > 0)
        {
            expanded.AppendLine("Inserts without a cut in the target wall:");
            foreach (var n in notes) expanded.AppendLine("  • " + n);
        }

        var td = new TaskDialog(DialogTitle)
        {
            MainInstruction = $"Baked {baked} opening(s).",
            MainContent     = content.ToString().TrimEnd(),
            CommonButtons   = TaskDialogCommonButtons.Close,
            DefaultButton   = TaskDialogResult.Close
        };
        if (expanded.Length > 0)
            td.ExpandedContent = expanded.ToString().TrimEnd();
        td.Show();
    }

    /// <summary>Deletes every warning raised during the bake transaction so
    /// the user isn't clicked through one bubble per opening. Errors are
    /// untouched.</summary>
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
