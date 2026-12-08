// =============================================================================
// CTR.App — Facade Join
// =============================================================================
// Joins each exterior finish/veneer wall to the structural wall it sits
// against, so door and window openings in the host wall cut through the
// finish wall automatically — Revit's standard behaviour for joined parallel
// walls. Both walls stay separate elements (separate schedules, materials,
// options); the join is what keeps the openings live: move or add a window
// later and the finish wall follows with no re-run needed.
//
// Scope mirrors Smart Filter: a pre-selection of walls seeds the candidate
// set (those walls are paired against the whole model, no function filter);
// with nothing selected the whole model is scanned and only pairs where at
// least one wall has an Exterior-function type are joined — interior double
// walls are left alone.
//
// Pair detection lives in Facade/FacadeWallPairFinder.cs (parallel location
// curves, faces touching, real side-by-side overlap). Already-joined pairs
// are counted and skipped, so re-running after adding facade walls is safe.
// Walls inside model groups can't have their join state edited outside group
// edit mode — they're reported, not silently skipped.
//
// First stage of the facade-cleanup toolset; later stages (opening fallbacks
// for gapped walls, sweep/reveal tidy-up, …) will join it on the ribbon.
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
public sealed class FacadeJoinCommand : IExternalCommand
{
    private const string DialogTitle = "Facade Join";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (uiDoc == null || doc == null)
        {
            TaskDialog.Show(DialogTitle, "No active document.");
            return Result.Cancelled;
        }

        // ---- Scope: selection seeds the candidate set -----------------------
        var selectedWalls = uiDoc.Selection.GetElementIds()
            .Select(doc.GetElement)
            .OfType<Wall>()
            .Where(FacadeWallPairFinder.IsJoinableWall)
            .ToList();
        bool scoped = selectedWalls.Count > 0;

        var allWalls = new FilteredElementCollector(doc)
            .OfClass(typeof(Wall))
            .Cast<Wall>()
            .Where(FacadeWallPairFinder.IsJoinableWall)
            .ToList();

        var pairs = FacadeWallPairFinder.FindPairs(
            scoped ? selectedWalls : allWalls,
            allWalls,
            requireExterior: !scoped);

        if (pairs.Count == 0)
        {
            TaskDialog.Show(DialogTitle, scoped
                ? "No adjacent parallel walls found for the selected wall(s).\n\n"
                  + "Walls pair when they are parallel, their faces touch, and "
                  + "they run side-by-side."
                : "No adjacent exterior wall pairs found in the model.\n\n"
                  + "The whole-model scan only pairs walls where at least one "
                  + "has an Exterior-function wall type. Select the finish "
                  + "walls first to pair regardless of wall function.");
            return Result.Succeeded;
        }

        // ---- Join ------------------------------------------------------------
        int joined = 0, already = 0;
        var joinedDesc = new List<string>();
        var grouped    = new List<string>();
        var failures   = new List<string>();

        using (var tx = new Transaction(doc, "Join Facade Walls"))
        {
            // Joining nearly-coplanar walls tends to raise benign warnings
            // ("elements are joined but do not intersect" and friends) — one
            // per pair adds up fast, so swallow warnings; errors still fail
            // the pair and are reported below.
            var fho = tx.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(new WarningSwallower());
            fho.SetForcedModalHandling(false);
            tx.SetFailureHandlingOptions(fho);

            tx.Start();

            foreach (var (host, finish) in pairs)
            {
                try
                {
                    if (JoinGeometryUtils.AreElementsJoined(doc, host, finish))
                    {
                        already++;
                        continue;
                    }

                    // Join state can't be edited on group members outside
                    // group edit mode — report instead of throwing.
                    if (host.GroupId != ElementId.InvalidElementId
                        || finish.GroupId != ElementId.InvalidElementId)
                    {
                        grouped.Add(PairLabel(host, finish));
                        continue;
                    }

                    JoinGeometryUtils.JoinGeometry(doc, host, finish);
                    joined++;
                    joinedDesc.Add(PairLabel(host, finish));
                }
                catch (Exception ex)
                {
                    failures.Add($"{PairLabel(host, finish)} — {ex.Message}");
                }
            }

            tx.Commit();
        }

        ShowReport(scoped, pairs.Count, joined, already, joinedDesc, grouped, failures);
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Reporting
    // -------------------------------------------------------------------------

    private static string PairLabel(Wall host, Wall finish) =>
        $"{host.Name} (id {host.Id})  ↔  {finish.Name} (id {finish.Id})";

    private static void ShowReport(
        bool scoped, int pairCount, int joined, int already,
        List<string> joinedDesc, List<string> grouped, List<string> failures)
    {
        var content = new StringBuilder();
        content.AppendLine(scoped
            ? $"Scanned the selected wall(s) against the model: {pairCount} adjacent pair(s) found."
            : $"Scanned the model for exterior facade pairs: {pairCount} pair(s) found.");
        content.AppendLine();
        if (already > 0)
            content.AppendLine($"Already joined (skipped): {already}");
        if (grouped.Count > 0)
            content.AppendLine($"In model groups (can't join outside group edit): {grouped.Count}");
        if (failures.Count > 0)
            content.AppendLine($"Failed to join: {failures.Count}");
        if (joined > 0)
        {
            content.AppendLine();
            content.AppendLine("Openings in either wall of a joined pair now cut "
                + "through both, and stay in sync when doors/windows are moved "
                + "or added. Re-running this tool is always safe.");
        }

        var expanded = new StringBuilder();
        if (joinedDesc.Count > 0)
        {
            expanded.AppendLine("Joined:");
            foreach (var s in joinedDesc) expanded.AppendLine("  • " + s);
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

        var td = new TaskDialog(DialogTitle)
        {
            MainInstruction   = $"Joined {joined} wall pair(s).",
            MainContent       = content.ToString().TrimEnd(),
            CommonButtons     = TaskDialogCommonButtons.Close,
            DefaultButton     = TaskDialogResult.Close,
        };
        if (expanded.Length > 0)
            td.ExpandedContent = expanded.ToString().TrimEnd();
        td.Show();
    }

    /// <summary>Deletes every warning raised during the join transaction so
    /// the user isn't clicked-through one "joined but do not intersect"
    /// bubble per pair. Errors are untouched.</summary>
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
