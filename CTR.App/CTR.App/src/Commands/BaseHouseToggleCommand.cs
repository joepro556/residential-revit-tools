// =============================================================================
// CTR.App — Base House Toggle
// =============================================================================
// OFF → ON moves every group in a BASE-flagged option container
// (OptionValue.IsBase) into the Core — a reversible, move-only "solve" for
// documenting the base configuration. ON → OFF replays the recorded moves in
// reverse. Every click is a single undo step. Success is communicated by the
// ribbon button state (BaseHouseUi: "ON" badge + text); a TaskDialog only
// appears when something went wrong or nothing could be done.
//
// Solve / Solve Preview deactivate the mode automatically before running
// (SolverEngine.DeactivateBaseHouse) so moved groups never conflict with the
// chosen options.
//
// HISTORY: a second mode, Solve All (every container stacked into the Core +
// per-value DX_ views), shared this command from 2026-09-14 until it was
// removed on 2026-09-21 (Option 3D Views + baked container offsets replaced
// it). A model saved while Solve All was ON still carries its record; turning
// Base House off replays it (all moves are recorded per group) and deletes
// the recorded views, so those models come back clean.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Solver;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class BaseHouseToggleCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        => MoveOnlySolveToggle.Run(commandData);
}

/// <summary>Body of the Base House toggle (kept separate so the view helpers are reusable).</summary>
internal static class MoveOnlySolveToggle
{
    public static Result Run(ExternalCommandData commandData)
    {
        const string title = BaseHousePipeline.Label;

        // EVERY exit path below re-syncs the ribbon button on the document's
        // real state via BaseHouseUi.Refresh, so a cancelled or failed click
        // never leaves a stale "ON" marker behind.
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show(title, "No active document.");
            BaseHouseUi.Refresh(null);
            return Result.Cancelled;
        }

        var storage  = new LogicGraphStorage();
        var pipeline = new BaseHousePipeline(doc, storage);

        bool turningOn = !pipeline.IsActive();
        string txnName = $"CT | Revit — {title} {(turningOn ? "On" : "Off")}";

        var result = new SolverResult();

        // A legacy Solve All record carries 3D views that Deactivate deletes,
        // and Revit refuses to delete the ACTIVE view — step off it first
        // (outside the transaction; switching views inside one throws).
        if (!turningOn)
            LeaveRecordedViews(commandData.Application.ActiveUIDocument, doc, storage);

        using var t = new Transaction(doc, txnName);
        t.Start();
        try
        {
            if (turningOn) pipeline.Activate(result);
            else           pipeline.Deactivate(result);

            // Activate refuses (and stores nothing) when there is nothing to
            // do — no base flags / containers, no Core, no groups. Roll back
            // so the model is untouched and tell the user why.
            if (!result.HasResults || (turningOn && !pipeline.IsActive()))
            {
                t.RollBack();
                TaskDialog.Show(title,
                    result.HasErrors
                        ? string.Join("\n\n", result.Errors)
                        : "Nothing to do.");
                BaseHouseUi.Refresh(doc);
                return Result.Cancelled;
            }

            t.Commit();
        }
        catch (Exception ex)
        {
            if (t.HasStarted() && !t.HasEnded()) t.RollBack();
            TaskDialog.Show(title, $"{title} toggle failed:\n\n" + ex.Message);
            BaseHouseUi.Refresh(doc);
            return Result.Failed;
        }

        BaseHouseUi.Refresh(doc);

        // Quiet on clean success (the button state + moved geometry are the
        // feedback); partial failures still deserve a dialog.
        if (result.HasErrors)
        {
            TaskDialog.Show(title,
                string.Join("\n", result.Results)
              + "\n\nWith errors:\n"
              + string.Join("\n", result.Errors.Take(15))
              + (result.Errors.Count > 15 ? $"\n… and {result.Errors.Count - 15} more" : ""));
        }

        return Result.Succeeded;
    }

    /// <summary>
    /// If the active view is one of the views a legacy Solve All record is
    /// about to delete, activate another view first. Never throws.
    /// </summary>
    private static void LeaveRecordedViews(UIDocument? uiDoc, Document doc, ILogicGraphStorage storage)
    {
        try
        {
            var state = storage.GetBaseHouse(doc);
            if (state == null || state.SolveAllViewIds.Count == 0) return;
            LeaveViews(uiDoc, doc, new HashSet<long>(state.SolveAllViewIds));
        }
        catch
        {
            // Leaving the view is a courtesy; the cleanup copes with a refusal.
        }
    }

    /// <summary>
    /// If the active view is one of <paramref name="viewIds"/> (views about to
    /// be deleted), activate another view: an open tab first, else any
    /// non-template plan or 3D view of the model. Never throws. Shared with
    /// Option 3D Views (which replaces same-named views).
    /// </summary>
    internal static void LeaveViews(UIDocument? uiDoc, Document doc, HashSet<long> viewIds)
    {
        try
        {
            if (uiDoc == null || viewIds.Count == 0) return;

            var activeView = uiDoc.ActiveView;
            if (activeView == null || !viewIds.Contains(activeView.Id.Value)) return;

            View? fallback = uiDoc.GetOpenUIViews()
                .Select(v => doc.GetElement(v.ViewId) as View)
                .FirstOrDefault(v => v != null && !viewIds.Contains(v.Id.Value) && CanActivate(v));

            fallback ??= new FilteredElementCollector(doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => !viewIds.Contains(v.Id.Value) && CanActivate(v))
                .OrderBy(v => v.ViewType == ViewType.FloorPlan ? 0 : v.ViewType == ViewType.ThreeD ? 1 : 2)
                .ThenBy(v => v.Name, StringComparer.Ordinal)
                .FirstOrDefault();

            if (fallback != null)
                uiDoc.ActiveView = fallback;
        }
        catch
        {
            // Leaving the view is a courtesy; the caller copes with a refusal.
        }
    }

    private static bool CanActivate(View v)
    {
        try
        {
            if (v.IsTemplate) return false;
            return v.ViewType is ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.ThreeD
                or ViewType.Elevation or ViewType.Section or ViewType.AreaPlan
                or ViewType.EngineeringPlan or ViewType.DraftingView or ViewType.DrawingSheet;
        }
        catch { return false; }
    }
}
