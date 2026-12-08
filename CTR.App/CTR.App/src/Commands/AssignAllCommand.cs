// =============================================================================
// CTR.App — Copy Group to All Containers
// =============================================================================
// Copies the user-selected model group to every other Option container,
// preserving its position relative to the source container's bottom-left.
//
// Workflow:
//   1. Validate CT | Revit data + containers exist.
//   2. Resolve the selected element to a single Group.
//   3. Locate the source container by point-in-rect (fall back to _CORE_).
//   4. Confirm with a TaskDialog.
//   5. For each destination container, place a new instance of the same
//      GroupType at (destMin + offsetFromSourceMin).
//
// Port of Ba.Projects.tab/.../ContainerTools.splitpushbutton/AssignAll.pushbutton.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.Core.Containers;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class AssignAllCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Copy to All Containers", "No active document.");
            return Result.Cancelled;
        }

        // ---- Load CT | Revit data ----------------------------------------------
        LogicGraphData? data;
        try
        {
            data = new LogicGraphStorage().Load(doc);
        }
        catch (InvalidOperationException ex)
        {
            TaskDialog.Show("Copy to All Containers",
                "Failed to load CT | Revit data:\n\n" + ex.Message);
            return Result.Failed;
        }

        if (data == null)
        {
            TaskDialog.Show("Copy to All Containers",
                "No CT | Revit data found in this model.\n\n"
              + "Use the Logic Graph Editor and Generate Containers first.");
            return Result.Cancelled;
        }

        if (data.Containers.Count == 0)
        {
            TaskDialog.Show("Copy to All Containers",
                "No containers found.\n\nRun 'Generate Containers' first.");
            return Result.Cancelled;
        }

        // ---- Resolve selection to a single Group ---------------------------
        var group = GroupSelectionHelper.ResolveSelectedGroup(uiDoc!, doc,
            "Please select a group to copy to all containers.",
            "Selected element is not a group.\n\nPlease select a group to copy.",
            out string? selectionError);
        if (group == null)
        {
            TaskDialog.Show("Copy to All Containers", selectionError ?? "Invalid selection.");
            return Result.Cancelled;
        }

        // ---- Find source container -----------------------------------------
        var center = GroupGeometry.GetCenterPoint(group);
        if (center == null)
        {
            TaskDialog.Show("Copy to All Containers",
                "Could not determine the group's location.");
            return Result.Cancelled;
        }

        var (sourceCode, sourceContainer) =
            GroupSelectionHelper.FindSourceContainer(data.Containers, center);
        if (sourceContainer == null)
        {
            TaskDialog.Show("Copy to All Containers",
                "Could not determine the group's current container.\n\n"
              + "The group must be inside a container's footprint.");
            return Result.Cancelled;
        }

        // ---- Build destination list (every container except the source) ----
        var destinations = data.Containers
            .Where(kvp => kvp.Key != sourceCode)
            .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
            .ToList();

        if (destinations.Count == 0)
        {
            TaskDialog.Show("Copy to All Containers",
                $"No other containers to copy to.\n\n"
              + $"Only the source container '{sourceCode}' exists.");
            return Result.Cancelled;
        }

        // ---- Confirm --------------------------------------------------------
        if (!Confirm(group.Name, sourceCode!, destinations.Count))
            return Result.Cancelled;

        // ---- Compute offset and place copies -------------------------------
        var sourceMin = sourceContainer.MinPoint();
        var offset    = new XYZ(center.X - sourceMin.X, center.Y - sourceMin.Y, center.Z);
        var groupType = group.GroupType;

        using var t = new Transaction(doc, "CT | Revit: Copy Group to All Containers");
        t.Start();
        try
        {
            int   successCount = 0;
            var   failed       = new List<string>();

            foreach (var (destCode, destContainer) in destinations)
            {
                try
                {
                    var destMin = destContainer.MinPoint();
                    var newPoint = new XYZ(
                        destMin.X + offset.X,
                        destMin.Y + offset.Y,
                        offset.Z);

                    var newGroup = doc.Create.PlaceGroup(newPoint, groupType);
                    if (newGroup != null) successCount++;
                    else                  failed.Add(destCode);
                }
                catch (Exception ex)
                {
                    failed.Add($"{destCode} ({ex.Message})");
                }
            }

            if (successCount > 0)
            {
                t.Commit();

                var msg = $"Group '{group.Name}' copied to {successCount}/{destinations.Count} containers.";
                if (failed.Count > 0)
                    msg += "\n\nFailed:\n" + string.Join("\n", failed);

                TaskDialog.Show("Copy to All Containers", msg);
                return Result.Succeeded;
            }

            t.RollBack();
            TaskDialog.Show("Copy to All Containers",
                "Failed to copy group to any container.\n\n"
              + string.Join("\n", failed));
            return Result.Failed;
        }
        catch (Exception ex)
        {
            // !HasEnded guard: the result dialogs run inside the try after
            // Commit()/RollBack(); rolling back an ended transaction throws.
            if (t.HasStarted() && !t.HasEnded()) t.RollBack();
            TaskDialog.Show("Copy to All Containers",
                "Error copying group:\n\n" + ex.Message);
            return Result.Failed;
        }
    }

    // Selection + source-container resolution moved to GroupSelectionHelper
    // (shared with AssignOptionCommand), 2026-07-29.

    // -------------------------------------------------------------------------
    // Confirmation dialog
    // -------------------------------------------------------------------------

    private static bool Confirm(string groupName, string sourceCode, int destCount)
    {
        var dialog = new TaskDialog("Copy to All Containers")
        {
            MainInstruction = $"Copy group '{groupName}' from '{sourceCode}' to {destCount} containers?",
            MainContent     =
                "A copy will be placed in every other container at the same "
              + "relative position from the container's bottom-left corner.",
            CommonButtons   = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            DefaultButton   = TaskDialogResult.Yes
        };
        return dialog.Show() == TaskDialogResult.Yes;
    }
}
