// =============================================================================
// CTR.App — Option 3D Views
// =============================================================================
// One-shot creator of the office's DX_ 3D views, built IN PLACE: one
// "DX_{option} - {value}" isometric per option value showing only the groups
// sitting in that value's container (Core and every other value hidden), plus
// "DX_Core" with every option group hidden. Nothing moves, nothing is
// persisted — the views are ordinary views the user keeps or deletes.
//
// Flow: refuse while Base House is on (base groups are not at their
// containers then) → Prepare (read-only) → confirmation TaskDialog with the
// counts, empty containers and any same-named existing views (Replace /
// Keep both) → one transaction → results dialog.
//
// Lives in the Base House split's dropdown (Layout panel).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.Core.Solver;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class OptionViewsCommand : IExternalCommand
{
    private const string Title = "Option 3D Views";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (doc == null)
        {
            TaskDialog.Show(Title, "No active document.");
            return Result.Cancelled;
        }

        var storage = new LogicGraphStorage();

        // The groups must be at their container locations — while Base House
        // is on the base groups are in the Core and the views would lie.
        if (new BaseHousePipeline(doc, storage).IsActive())
        {
            TaskDialog.Show(Title,
                "Base House is currently ON, so the base option groups are sitting in the Core "
              + "rather than in their containers.\n\nTurn Base House off first, then run Option 3D Views.");
            return Result.Cancelled;
        }

        var result = new SolverResult();
        var plan   = InPlaceOptionViewFactory.Prepare(doc, storage, includeCore: true, result);
        if (plan.Values.Count == 0)
        {
            TaskDialog.Show(Title,
                result.HasErrors ? string.Join("\n\n", result.Errors) : "Nothing to do.");
            return Result.Cancelled;
        }

        // ---- Confirm --------------------------------------------------------
        var replace = new List<ElementId>();
        {
            var td = new TaskDialog(Title)
            {
                MainInstruction = $"Create {plan.ViewCount} 3D view(s) in place?",
                MainContent     = BuildSummary(plan),
                CommonButtons   = TaskDialogCommonButtons.Cancel
            };

            if (plan.ExistingViews.Count > 0)
            {
                td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1,
                    $"Replace the {plan.ExistingViews.Count} existing view(s)",
                    "Delete the same-named views and create fresh ones.");
                td.AddCommandLink(TaskDialogCommandLinkId.CommandLink2,
                    "Keep the existing views",
                    "Create the new views alongside them with a \"(2)\" suffix.");
            }
            else
            {
                td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1,
                    $"Create {plan.ViewCount} view(s)");
            }

            // DefaultButton is validated at assignment, so it must follow the
            // AddCommandLink calls ("Corresponding button not found" otherwise).
            td.DefaultButton = TaskDialogResult.CommandLink1;

            var choice = td.Show();
            if (choice == TaskDialogResult.CommandLink1 && plan.ExistingViews.Count > 0)
                replace.AddRange(plan.ExistingViews.Select(e => e.ViewId));
            else if (choice != TaskDialogResult.CommandLink1 && choice != TaskDialogResult.CommandLink2)
                return Result.Cancelled;
        }

        // Revit refuses to delete the active view — step off it first, outside
        // the transaction (switching views inside one throws).
        if (replace.Count > 0)
            MoveOnlySolveToggle.LeaveViews(uiDoc, doc, new HashSet<long>(replace.Select(id => id.Value)));

        // ---- Create ---------------------------------------------------------
        List<long> created;
        using (var t = new Transaction(doc, "CT | Revit — Option 3D Views"))
        {
            t.Start();
            try
            {
                created = InPlaceOptionViewFactory.Create(doc, plan, replace, result);
                if (created.Count == 0)
                {
                    t.RollBack();
                    TaskDialog.Show(Title,
                        "No views were created."
                      + (result.HasErrors ? "\n\n" + string.Join("\n", result.Errors.Take(15)) : ""));
                    return Result.Cancelled;
                }
                t.Commit();
            }
            catch (Exception ex)
            {
                if (t.HasStarted() && !t.HasEnded()) t.RollBack();
                TaskDialog.Show(Title, "Option 3D Views failed:\n\n" + ex.Message);
                return Result.Failed;
            }
        }

        // ---- Report ---------------------------------------------------------
        var names = created
            .Select(id => doc.GetElement(new ElementId(id)) as View)
            .Where(v => v != null)
            .Select(v => v!.Name)
            .ToList();

        var body = new System.Text.StringBuilder();
        body.Append(string.Join("\n", result.Results));
        if (names.Count > 0)
        {
            body.Append("\n\nViews:\n");
            body.Append(string.Join("\n", names.Take(20).Select(n => "  " + n)));
            if (names.Count > 20) body.Append($"\n  … and {names.Count - 20} more");
        }
        if (plan.EmptyContainers.Count > 0)
        {
            body.Append($"\n\n{plan.EmptyContainers.Count} container(s) hold no groups and were skipped:\n  ");
            body.Append(string.Join(", ", plan.EmptyContainers.Take(12)));
            if (plan.EmptyContainers.Count > 12) body.Append(", …");
        }
        if (result.HasErrors)
        {
            body.Append("\n\nWith errors:\n");
            body.Append(string.Join("\n", result.Errors.Take(15)));
            if (result.Errors.Count > 15) body.Append($"\n… and {result.Errors.Count - 15} more");
        }

        TaskDialog.Show(Title, body.ToString());
        return Result.Succeeded;
    }

    private static string BuildSummary(InPlaceOptionViewFactory.Plan plan)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"{plan.Values.Count} option value(s) have groups in their containers");
        int baseCount = plan.Values.Count(v => v.IsBase);
        if (baseCount > 0) sb.Append($" ({baseCount} base)");
        sb.Append(".\n\nEach view shows only that value's groups where they sit; the Core and every other value are hidden. ");
        sb.Append($"'{plan.CoreViewName}' shows the model with every option group hidden. ");
        sb.Append($"Views are filed under View.Group = {DxViewBuilder.ViewGroupValue} when the project has that parameter.");

        if (plan.EmptyContainers.Count > 0)
        {
            sb.Append($"\n\n{plan.EmptyContainers.Count} container(s) hold no groups and will be skipped: ");
            sb.Append(string.Join(", ", plan.EmptyContainers.Take(8)));
            if (plan.EmptyContainers.Count > 8) sb.Append(", …");
        }
        if (plan.ExistingViews.Count > 0)
        {
            sb.Append($"\n\n{plan.ExistingViews.Count} view(s) with the same names already exist: ");
            sb.Append(string.Join(", ", plan.ExistingViews.Take(6).Select(e => e.Name)));
            if (plan.ExistingViews.Count > 6) sb.Append(", …");
        }
        return sb.ToString();
    }
}
