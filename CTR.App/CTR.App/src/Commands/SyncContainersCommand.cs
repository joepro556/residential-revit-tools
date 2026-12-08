// =============================================================================
// CTR.App — Sync Containers Command
// =============================================================================
// Manual counterpart of ContainerMoveUpdater. Compares every keyed OptBox
// instance in the model with its stored container record and, for the ones
// that drifted, brings the record (plus stranded groups and the OPT_ /
// _OptionSets crops) in line with the box — in ONE transaction.
//
// Needed when the live updater could not do it: the user declined the
// optional updater, the model was edited on a machine without the add-in,
// the box was moved while the add-in was unloaded, or a Generate Containers
// run reported moved boxes. Also reports containers with no box at all.
//
// RENAMED OPTIONS FIRST (2026-10-15, user: "build this into the Sync
// Containers tool so we can perform this automatically"): a renamed option
// leaves its old container record behind as an orphan holding the groups,
// boxes and OPT_ view, while Generate makes an empty record for the new code
// (the primary suite on TM_Alder_8035). ContainerReassociation pairs each
// orphan with the graph value of the same name and re-associates it when the
// case is unambiguous; the drift sync then runs on the re-keyed boxes — one
// confirmation, one transaction. Refused while Base House is on (the groups
// sit in the Core, so every old rectangle would look empty).
//
// Lives in the Options panel's Containers split-button next to Container
// Boxes.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Containers;
using CTR.Core.Containers;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class SyncContainersCommand : IExternalCommand
{
    private const string Title = "Sync Containers";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show(Title, "No active document.");
            return Result.Cancelled;
        }

        var storage = new LogicGraphStorage();
        LogicGraphData? data;
        try
        {
            data = storage.Load(doc);
        }
        catch (InvalidOperationException ex)
        {
            TaskDialog.Show(Title, "Failed to load CT | Revit data:\n\n" + ex.Message);
            return Result.Failed;
        }

        if (data == null || data.Containers.Count == 0)
        {
            TaskDialog.Show(Title,
                "No containers found in CT | Revit data.\n\n"
              + "Run 'Generate Containers' first.");
            return Result.Cancelled;
        }

        // ---- Renamed options: orphan records → their graph value (read-only) --
        var reassociation = new ReassociatePlan();
        string? reassociationNote = null;
        try
        {
            reassociation = ContainerReassociation.Plan(doc, data);
            if (data.BaseHouse?.Active == true && reassociation.Orphans.Count > 0)
            {
                reassociationNote = $"{reassociation.Orphans.Count} container record(s) belong to no graph value, but Base House is ON "
                                  + "(the groups sit in the Core, so their containers look empty) — turn Base House off and run Sync again to re-associate them.";
                reassociation = new ReassociatePlan();
            }
        }
        catch (Exception ex)
        {
            reassociationNote = "Checking for renamed options failed: " + ex.Message;
        }
        var reassociate = reassociation.Actionable.ToList();
        var undecided   = reassociation.Undecided.ToList();
        var leaving     = new HashSet<string>(reassociate.Select(o => o.Code), StringComparer.Ordinal);

        // ---- Measure (read-only) ---------------------------------------------
        var boxes  = ContainerReconciler.FindBoxes(doc, out var duplicates);
        var drifts = new List<ContainerDrift>();
        foreach (var (_, box) in boxes)
        {
            var d = ContainerReconciler.Measure(box, data.Containers);
            if (d != null) drifts.Add(d);
        }
        drifts.Sort((a, b) => string.CompareOrdinal(a.Code, b.Code));

        var missing = data.Containers.Keys
            .Where(code => !boxes.ContainsKey(code) && !leaving.Contains(code))
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();

        if (drifts.Count == 0 && reassociate.Count == 0)
        {
            TaskDialog.Show(Title,
                "All container records match their OptBox elements.\n\n"
              + $"Containers: {data.Containers.Count}\n"
              + $"Boxes found: {boxes.Count}"
              + UndecidedSummary(undecided, reassociationNote)
              + MissingSummary(missing)
              + DuplicateSummary(duplicates));
            return Result.Succeeded;
        }

        // ---- Confirm -----------------------------------------------------------
        if (!Confirm(reassociate, undecided, reassociationNote, drifts, missing, duplicates))
            return Result.Cancelled;

        // ---- Apply -------------------------------------------------------------
        using var t = new Transaction(doc, "CT | Revit: Sync Containers");
        t.Start();
        ReassociateResult? reassociated = null;
        ContainerReconcileResult result;
        try
        {
            using (ContainerMoveUpdater.Suppress())
            {
                if (reassociate.Count > 0)
                {
                    reassociated = ContainerReassociation.Apply(doc, data, reassociate);

                    // The re-keyed boxes now answer to the new codes: measure again.
                    drifts.Clear();
                    foreach (var (_, box) in ContainerReconciler.FindBoxes(doc, out _))
                    {
                        var d = ContainerReconciler.Measure(box, data.Containers);
                        if (d != null) drifts.Add(d);
                    }
                }

                result = ContainerReconciler.Apply(doc, data, drifts, moveGroups: true);
                if (result.ContainersUpdated > 0 || reassociated?.Changed == true)
                    storage.Save(doc, data);
            }
            t.Commit();
        }
        catch (Exception ex)
        {
            if (t.HasStarted() && !t.HasEnded()) t.RollBack();
            TaskDialog.Show(Title, "Error syncing containers:\n\n" + ex.Message);
            return Result.Failed;
        }

        try { CTR.App.Application.CtrApplication.OptionSetsBrowserPane?.LoadContainers(); }
        catch { /* cosmetic */ }

        ShowSummary(reassociated, undecided, reassociationNote, result, missing);
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // UX
    // -------------------------------------------------------------------------

    private static bool Confirm(
        IReadOnlyList<ReassociateOrphan> reassociate, IReadOnlyList<ReassociateOrphan> undecided,
        string? reassociationNote,
        IReadOnlyList<ContainerDrift> drifts, IReadOnlyList<string> missing,
        IReadOnlyList<string> duplicates)
    {
        const int maxLines = 15;
        string content = string.Empty;

        if (reassociate.Count > 0)
        {
            int actions = reassociate.Sum(o => o.ActionCount);
            content +=
                $"{reassociate.Count} container record(s) belong to options that were RENAMED in the Logic Graph "
              + "and will be re-associated with the new option (same value name):\n\n"
              + string.Join("\n", reassociate.Select(o => "• " + o.Describe()))
              + "\n\nTheir OptBoxes are re-keyed and relabelled, the OPT_ view follows, "
              + (actions > 0 ? $"{actions} recorded action(s) move to the new value, " : string.Empty)
              + "and the old records are removed. Old OPT_ views are never deleted.";
        }

        if (drifts.Count > 0)
        {
            var lines = drifts.Take(maxLines).Select(d => "• " + d.Describe()).ToList();
            if (drifts.Count > maxLines)
                lines.Add($"… and {drifts.Count - maxLines} more");

            int coreCount = drifts.Count(d => d.IsCore);
            if (content.Length > 0) content += "\n\n";
            content +=
                $"{drifts.Count} container box(es) no longer match their stored record:\n\n"
              + string.Join("\n", lines)
              + "\n\nThe records will follow the boxes. Groups that were inside the old "
              + "rectangle and are not inside the new one are moved with it; the "
              + "OPT_ views and _OptionSets are re-cropped."
              + (coreCount > 0
                    ? "\n\nThe Core box is locked and will be moved BACK to its stored position."
                    : string.Empty);
        }

        content += UndecidedSummary(undecided, reassociationNote)
                 + MissingSummary(missing)
                 + DuplicateSummary(duplicates);

        var dialog = new TaskDialog(Title)
        {
            MainInstruction = reassociate.Count > 0 && drifts.Count > 0
                ? "Re-associate renamed containers and update moved boxes?"
                : reassociate.Count > 0
                    ? "Re-associate renamed containers with the Logic Graph?"
                    : "Update container records from the OptBox elements?",
            MainContent     = content,
            CommonButtons   = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            DefaultButton   = TaskDialogResult.Yes
        };
        return dialog.Show() == TaskDialogResult.Yes;
    }

    private static void ShowSummary(
        ReassociateResult? reassociated, IReadOnlyList<ReassociateOrphan> undecided, string? reassociationNote,
        ContainerReconcileResult result, IReadOnlyList<string> missing)
    {
        var lines = new List<string>();
        if (reassociated != null)
        {
            lines.Add($"Renamed containers re-associated: {reassociated.Reassociated}");
            if (reassociated.RecordsRemoved > 0)
                lines.Add($"Empty old records removed:         {reassociated.RecordsRemoved}");
            lines.Add($"OptBoxes re-keyed / relabelled / moved / deleted: {reassociated.BoxesRekeyed} / "
                    + $"{reassociated.BoxesRelabeled} / {reassociated.BoxesMoved} / {reassociated.BoxesDeleted}");
            lines.Add($"OPT_ views renamed / re-cropped: {reassociated.ViewsRenamed} / {reassociated.ViewsRecropped}");
            if (reassociated.ActionsMoved > 0)
                lines.Add($"Recorded actions moved:            {reassociated.ActionsMoved}");
            lines.AddRange(reassociated.Done.Select(d => "• " + d));
            if (reassociated.Notes.Count > 0)
            {
                lines.Add(string.Empty);
                lines.AddRange(reassociated.Notes.Distinct());
            }
            lines.Add(string.Empty);
        }

        lines.Add($"Containers updated: {result.ContainersUpdated}");
        lines.Add($"Groups moved:       {result.GroupsMoved}");
        lines.Add($"Views re-cropped:   {result.ViewsRecropped}");
        if (result.CoreSnappedBack > 0)
            lines.Add("Core box moved back to its stored position.");
        if (result.UpdatedCodes.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Updated: " + string.Join(", ", result.UpdatedCodes));
        }
        if (result.Notes.Count > 0)
        {
            lines.Add(string.Empty);
            lines.AddRange(result.Notes.Distinct());
        }

        TaskDialog.Show(Title,
            "Containers Synced\n\n" + string.Join("\n", lines)
          + UndecidedSummary(undecided, reassociationNote) + MissingSummary(missing)
          + "\n\nNesting-group boxes (Node / Group) are not tracked — run Container "
          + "Boxes to redraw them around the new layout.");
    }

    /// <summary>Orphan records Sync would not decide for the user.</summary>
    private static string UndecidedSummary(IReadOnlyList<ReassociateOrphan> undecided, string? note)
    {
        string text = string.Empty;
        if (undecided.Count > 0)
            text += $"\n\n{undecided.Count} container record(s) belong to no graph value and were left alone:\n"
                  + string.Join("\n", undecided.Select(o => "• " + o.Describe()));
        if (note != null) text += "\n\n" + note;
        return text;
    }

    private static string MissingSummary(IReadOnlyList<string> missing)
    {
        if (missing.Count == 0) return string.Empty;
        return $"\n\nNo OptBox element for {missing.Count} container(s): "
             + string.Join(", ", missing)
             + "\nRun Container Boxes to place them.";
    }

    private static string DuplicateSummary(IReadOnlyList<string> duplicates)
    {
        if (duplicates.Count == 0) return string.Empty;
        var distinct = duplicates.Distinct().ToList();
        return $"\n\nMore than one OptBox carries the same container key ({distinct.Count}): "
             + string.Join(", ", distinct)
             + "\nOnly the first is used — delete the extras (a legacy per-view family "
             + "places one per view; a model-based OptBox should have exactly one).";
    }
}
