// =============================================================================
// CTR.App — Draw Container Boxes in Active View
// =============================================================================
// Re-renders the stored container layout into any plan view. Useful for:
//   - Recreating the _OptionSets master view after accidental deletion.
//   - Visualising container extents in working plan views.
//
// Two render paths, picked at runtime:
//   1) OptBox family (preferred). A single FamilyInstance per container with
//      Size.X / Size.Y / Label.Container parameters set and the container's
//      value code stamped on it. Existing OptBox instances are deleted first
//      to avoid duplicates — in the view for the legacy detail family, in the
//      WHOLE MODEL for the model-based (Generic Model) family, whose boxes
//      are the user's handles on the container records (ContainerMoveUpdater).
//   2) Detail-line fallback. Four detail lines per container plus a text-note
//      label. No existing-instance cleanup since we can't safely tell which
//      detail lines are ours.
//
// Nesting group boxes (when more than one container shares a root option)
// are drawn in the same pass — Node group boxes around same-option stacks
// and Group boxes around dependency groups.
//
// Port of Ba.Projects.tab/.../Containers.splitpushbutton/ContainerBoxes.pushbutton.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Containers;
using CTR.Core.Containers;
using CTR.Core.Layout;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class ContainerBoxesCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Container Boxes", "No active document.");
            return Result.Cancelled;
        }

        // ---- Load CT | Revit data ---------------------------------------------
        LogicGraphData? data;
        try
        {
            data = new LogicGraphStorage().Load(doc);
        }
        catch (InvalidOperationException ex)
        {
            TaskDialog.Show("Container Boxes",
                "Failed to load CT | Revit data:\n\n" + ex.Message);
            return Result.Failed;
        }

        if (data == null)
        {
            TaskDialog.Show("Container Boxes",
                "No CT | Revit data found in this model.\n\n"
              + "Use the Logic Graph Editor to save data first.");
            return Result.Cancelled;
        }

        var containers = data.Containers;
        if (containers.Count == 0)
        {
            TaskDialog.Show("Container Boxes",
                "No containers found in CT | Revit data.\n\n"
              + "Run 'Generate Containers' first.");
            return Result.Cancelled;
        }

        // ---- Validate active view -----------------------------------------
        if (uiDoc!.ActiveGraphicalView is not ViewPlan view)
        {
            TaskDialog.Show("Container Boxes",
                "Please open a Floor Plan view first.\n\n"
              + "Container boxes can only be drawn in plan views.");
            return Result.Cancelled;
        }

        // ---- Family flavour (read-only peek; Load() needs a transaction) ----
        bool modelBased = false;
        try
        {
            var fam = OptBoxFamilyLoader.FindLoadedFamily(doc);
            modelBased = fam != null && OptBoxFamilyLoader.IsModelFamily(fam);
        }
        catch { /* treat as detail family */ }

        // ---- Confirm -------------------------------------------------------
        if (!Confirm(view.Name, containers.Count, modelBased))
            return Result.Cancelled;

        // ---- Apply --------------------------------------------------------
        using var t = new Transaction(doc, "CT | Revit: Draw Container Boxes");
        t.Start();
        try
        {
            int placed, groupsDrawn, deleted = 0;
            OptBoxSymbols? symbols;
            using (ContainerMoveUpdater.Suppress())
            {
                symbols = OptBoxFamilyLoader.Load(doc);
                if (symbols != null)
                    deleted = ContainerBoundaryDrawer.DeleteOptBoxInstances(doc, view, symbols);

                placed      = DrawContainers(doc, view, containers, symbols);
                groupsDrawn = DrawNestingGroups(doc, view, containers, symbols);
            }

            t.Commit();

            ShowSummary(view.Name, placed, groupsDrawn, symbols, deleted);
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            // !HasEnded guard: ShowSummary runs inside the try after Commit();
            // rolling back an ended transaction throws.
            if (t.HasStarted() && !t.HasEnded()) t.RollBack();
            TaskDialog.Show("Container Boxes",
                "Error drawing container boxes:\n\n" + ex.Message);
            return Result.Failed;
        }
    }

    // -------------------------------------------------------------------------
    // Per-container rendering
    // -------------------------------------------------------------------------

    private static int DrawContainers(
        Document doc, View view,
        IReadOnlyDictionary<string, ContainerData> containers,
        OptBoxSymbols? symbols)
    {
        int placed = 0;

        foreach (var (code, container) in containers)
        {
            if (symbols != null)
            {
                var symbol = container.IsCore() ? symbols.Core : symbols.Container;
                if (symbol == null)
                    continue; // Family loaded but the needed type is missing — skip.

                var instance = ContainerBoundaryDrawer.PlaceInstance(doc, view, container, symbol, code);
                if (instance != null) placed++;
            }
            else
            {
                ContainerBoundaryDrawer.DrawWithLabel(doc, view, container);
                placed++;
            }
        }

        return placed;
    }

    // -------------------------------------------------------------------------
    // Nesting groups
    // -------------------------------------------------------------------------

    private static int DrawNestingGroups(
        Document doc, View view,
        IReadOnlyDictionary<string, ContainerData> containers,
        OptBoxSymbols? symbols)
    {
        var nesting = NestingGroupAnalyzer.Analyse(containers);
        if (nesting.IsEmpty) return 0;

        int drawn = 0;

        foreach (var (rootOpt, members) in nesting.NodeGroups)
        {
            if (DrawGroupBox(doc, view, members, containers, rootOpt, symbols?.Node))
                drawn++;
        }

        foreach (var (rootOpt, members) in nesting.DependencyGroups)
        {
            if (DrawGroupBox(doc, view, members, containers, $"GROUP: {rootOpt}", symbols?.Group))
                drawn++;
        }

        return drawn;
    }

    private static bool DrawGroupBox(
        Document doc, View view,
        IReadOnlyList<string> members,
        IReadOnlyDictionary<string, ContainerData> containers,
        string label,
        FamilySymbol? symbol)
    {
        var bounds = NestingGroupAnalyzer.BoundsForGroup(
            members, containers, LayoutConstants.NestingGroupMargin);
        if (bounds == null) return false;

        var (minX, minY, maxX, maxY) = bounds.Value;
        double width  = maxX - minX;
        double height = maxY - minY;
        double cx     = (minX + maxX) / 2.0;
        double cy     = (minY + maxY) / 2.0;

        if (symbol != null)
        {
            var inst = ContainerBoundaryDrawer.PlaceInstance(
                doc, view, cx, cy, width, height, symbol, label);
            return inst != null;
        }

        // Detail-line fallback: rectangle + corner label.
        ContainerBoundaryDrawer.DrawRectangleAt(doc, view, minX, minY, maxX, maxY);
        ContainerBoundaryDrawer.DrawLabelAt(doc, view, minX + 2.0, maxY - 2.0, label);
        return true;
    }

    // -------------------------------------------------------------------------
    // UX
    // -------------------------------------------------------------------------

    private static bool Confirm(string viewName, int containerCount, bool modelBased)
    {
        string replaced = modelBased
            ? "The OptBox family is a MODEL family: every existing OptBox "
            + "element in the model is replaced (one box per container, "
            + "placed on this view's level). Moving a box afterwards moves "
            + "its container record with it."
            : "Existing OptBox family instances in this view will be "
            + "replaced. Detail-line fallback boundaries (when the OptBox "
            + "family isn't loaded) are NOT cleaned up — you may end up "
            + "with duplicates if the view already has them.";

        var dialog = new TaskDialog("Container Boxes")
        {
            MainInstruction = $"Draw container boxes in: {viewName}?",
            MainContent     = $"Containers to draw: {containerCount}\n\n" + replaced,
            CommonButtons   = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            DefaultButton   = TaskDialogResult.Yes
        };
        return dialog.Show() == TaskDialogResult.Yes;
    }

    private static void ShowSummary(
        string viewName, int placed, int groupsDrawn,
        OptBoxSymbols? symbols, int deleted)
    {
        var lines = new List<string>
        {
            $"View: {viewName}",
            $"Container boundaries placed: {placed}"
        };
        if (groupsDrawn > 0)
            lines.Add($"Nesting group boxes drawn: {groupsDrawn}");
        if (symbols != null)
        {
            lines.Add(string.Empty);
            lines.Add($"OptBox family: in use (replaced {deleted} prior instance{(deleted == 1 ? string.Empty : "s")})");
            if (symbols.IsModelBased)
                lines.Add("Model-based boxes: move or resize a box and its container "
                        + "record follows (Core box is pinned).");
        }
        else
        {
            lines.Add(string.Empty);
            lines.Add("OptBox family not loaded — used detail-line fallback.");
        }

        TaskDialog.Show("Container Boxes",
            "Container Boxes Drawn\n\n" + string.Join("\n", lines));
    }
}
