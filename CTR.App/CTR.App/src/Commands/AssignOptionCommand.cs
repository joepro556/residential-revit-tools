// =============================================================================
// CTR.App — Move (or Copy) a Group to an Option Container
// =============================================================================
// Lets the user pick a destination Option:Value from a categorised picker and
// then either move or copy the selected group there. Position is preserved
// relative to the source container's bottom-left corner so layouts transfer
// cleanly between containers of equal size.
//
// Move strategy depends on the PreserveElementIDsInGroups setting:
//   - true  → ElementTransformUtils.MoveElement (preserves Element IDs and
//             keeps Action Builder connections intact).
//   - false → PlaceGroup at the destination + Delete the source (matches the
//             pyRevit default). Element IDs change.
//
// Group type renaming: the destination GroupType is duplicated to a unique
// "{Code}_{Value}.NN" name BEFORE placement so the new group inherits the
// rename without a second rename step (which would otherwise reposition the
// group in some Revit versions).
//
// Port of Ba.Projects.tab/.../ContainerTools.splitpushbutton/AssignOption.pushbutton.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Common;
using CTR.Core.Containers;
using CTR.Core.Schema;
using CTR.Core.Settings;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class AssignOptionCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        => RunWithUiApp(commandData.Application);

    /// <summary>
    /// Execute body, callable with just a UIApplication. Lets the contextual-
    /// tab clone of this command (see ContextualRibbonHelper) invoke the same
    /// logic via ExternalEvent without going through Revit's IExternalCommand
    /// dispatch — Revit's internal CommandHandler.CanExecute rejects clones
    /// of a button that don't share the originating tab context, so the
    /// CommandHandler can't be shared. An ExternalEvent-fronted static
    /// method works for both call sites.
    /// </summary>
    public static Result RunWithUiApp(UIApplication uiApp)
    {
        var uiDoc = uiApp.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Move to Container", "No active document.");
            return Result.Cancelled;
        }

        // ---- Load CT | Revit data ----------------------------------------------
        var storage = new LogicGraphStorage();
        LogicGraphData? data;
        try
        {
            data = storage.Load(doc);
        }
        catch (InvalidOperationException ex)
        {
            TaskDialog.Show("Move to Container",
                "Failed to load CT | Revit data:\n\n" + ex.Message);
            return Result.Failed;
        }

        if (data == null)
        {
            TaskDialog.Show("Move to Container",
                "No CT | Revit data found in this model.\n\n"
              + "Use the Logic Graph Editor and Generate Containers first.");
            return Result.Cancelled;
        }

        if (data.Containers.Count == 0)
        {
            TaskDialog.Show("Move to Container",
                "No containers found.\n\nRun 'Generate Containers' first.");
            return Result.Cancelled;
        }

        // ---- Resolve selection ----------------------------------------------
        var group = GroupSelectionHelper.ResolveSelectedGroup(uiDoc!, doc,
            "Please select a group to move.",
            "Selected element is not a group.\n\nPlease select a group to move.",
            out string? selectionError);
        if (group == null)
        {
            TaskDialog.Show("Move to Container", selectionError ?? "Invalid selection.");
            return Result.Cancelled;
        }

        // ---- Find source container -----------------------------------------
        var center = GroupGeometry.GetCenterPoint(group);
        if (center == null)
        {
            TaskDialog.Show("Move to Container",
                "Could not determine the group's location.");
            return Result.Cancelled;
        }

        var (sourceCode, sourceContainer) =
            GroupSelectionHelper.FindSourceContainer(data.Containers, center);
        if (sourceContainer == null)
        {
            TaskDialog.Show("Move to Container",
                "Could not determine the group's current container.\n\n"
              + "The group must be inside a container's footprint.");
            return Result.Cancelled;
        }

        // ---- Build picker entries ------------------------------------------
        var entries = BuildOptionEntries(data);
        if (entries.Count == 0)
        {
            TaskDialog.Show("Move to Container",
                "No options defined in CT | Revit data.\n\n"
              + "Add options in the Logic Graph Editor first.");
            return Result.Cancelled;
        }

        // ---- Show dialog ----------------------------------------------------
        var dialog = new AssignOptionDialog(entries);
        if (dialog.ShowAsRevitDialog() != true || dialog.SelectedOption == null)
            return Result.Cancelled;

        var picked       = dialog.SelectedOption;
        bool preserveCpy = dialog.PreserveOriginal;

        // ---- Resolve destination container ---------------------------------
        string destCode = ValueCodes.Make(picked.OptionCode, picked.ValueName);
        if (!data.Containers.TryGetValue(destCode, out var destContainer))
        {
            TaskDialog.Show("Move to Container",
                $"Container not found for:\n{picked.OptionCode} - {picked.ValueName}\n\n"
              + "Run 'Generate Containers' to create it.");
            return Result.Cancelled;
        }

        if (string.Equals(sourceCode, destCode, StringComparison.Ordinal))
        {
            TaskDialog.Show("Move to Container",
                $"Group '{group.Name}' is already in the selected container.");
            return Result.Cancelled;
        }

        // ---- Resolve setting -----------------------------------------------
        var settings = new SettingsService(storage).Resolve(doc);
        bool preserveIds = settings.PreserveElementIDsInGroups;

        // ---- Compute new position ------------------------------------------
        var sourceMin   = sourceContainer.MinPoint();
        var destMin     = destContainer.MinPoint();
        var newPosition = new XYZ(
            destMin.X + (center.X - sourceMin.X),
            destMin.Y + (center.Y - sourceMin.Y),
            center.Z);

        // ---- Mutate inside a single transaction ----------------------------
        string action = preserveCpy ? "Copy" : "Move";
        using var t = new Transaction(doc, $"CT | Revit: {action} Group to Container");
        t.Start();
        try
        {
            // Pre-duplicate the GroupType so PlaceGroup can use it directly
            // without a second rename pass that may reposition the group.
            string baseName = $"{picked.OptionCode}_{picked.ValueName}";
            var (renamedType, renamedName) = DuplicateGroupType(group.GroupType, baseName);

            string originalName = group.Name;
            var resultGroup = ApplyMove(doc, group, newPosition, center, preserveCpy, preserveIds, renamedType);

            if (resultGroup == null)
            {
                t.RollBack();
                TaskDialog.Show("Move to Container",
                    $"Failed to {action.ToLowerInvariant()} group.");
                return Result.Failed;
            }

            // If the move path didn't pre-apply the renamed type, do it now.
            if (renamedType != null && resultGroup.GroupType.Id != renamedType.Id)
            {
                try { resultGroup.GroupType = renamedType; }
                catch { /* ignore — original type stays in use */ }
            }

            // "Is Base Option" checkbox: set or clear OptionValue.IsBase for
            // the picked value (checkbox tracked the entry's current flag, so
            // unchanged means leave storage alone). Same transaction — one
            // undo step covers move + flag.
            if (dialog.IsBaseOption != picked.IsBase)
                ApplyBaseFlag(doc, storage, data, picked, dialog.IsBaseOption);

            t.Commit();

            // Post-commit niceties: navigate + select.
            bool navigated = NavigateToContainerView(uiDoc!, destCode);
            try
            {
                uiDoc!.Selection.SetElementIds(new List<ElementId> { resultGroup.Id });
            }
            catch { /* ignore */ }

            string finalName = renamedName ?? originalName;
            string msg =
                $"Group '{originalName}' {action.ToLowerInvariant()}d to container:\n"
              + $"{picked.OptionCode} - {picked.ValueName}\n"
              + $"Renamed to: {finalName}";
            if (!navigated)
                msg += $"\n\n(View OPT_{destCode} not found)";

            TaskDialog.Show("Move to Container", msg);
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            if (t.HasStarted() && !t.HasEnded()) t.RollBack();
            TaskDialog.Show("Move to Container",
                "Error moving group:\n\n" + ex.Message);
            return Result.Failed;
        }
    }

    // Selection + source-container resolution moved to GroupSelectionHelper
    // (shared with AssignAllCommand), 2026-07-29.

    // -------------------------------------------------------------------------
    // Base Option flag
    // -------------------------------------------------------------------------

    /// <summary>
    /// Set (clearing the option's other values — at most one base value per
    /// option) or clear OptionValue.IsBase for the picked entry. Writes only
    /// the touched section back. Transaction must be open.
    /// </summary>
    private static void ApplyBaseFlag(
        Document doc,
        ILogicGraphStorage storage,
        LogicGraphData data,
        OptionEntry picked,
        bool makeBase)
    {
        if (data.Options.TryGetValue(picked.OptionCode, out var opt))
        {
            SetBaseValue(opt.OptionValues, picked.ValueName, makeBase);
            storage.SetOptions(doc, data.Options);
        }
        else if (data.SubOptions.TryGetValue(picked.OptionCode, out var sub))
        {
            SetBaseValue(sub.OptionValues, picked.ValueName, makeBase);
            storage.SetSubOptions(doc, data.SubOptions);
        }
    }

    private static void SetBaseValue(
        Dictionary<string, OptionValue> values, string valueName, bool makeBase)
    {
        foreach (var (name, value) in values)
            value.IsBase = makeBase && string.Equals(name, valueName, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Picker entry construction
    // -------------------------------------------------------------------------

    private static List<OptionEntry> BuildOptionEntries(LogicGraphData data)
    {
        var list = new List<OptionEntry>();

        foreach (var (code, opt) in data.Options)
        {
            if (opt.NoContainer) continue;   // "No Container" in the Logic Graph — nothing to move into
            foreach (var (valueName, value) in opt.OptionValues)
            {
                list.Add(new OptionEntry
                {
                    OptionCode = code,
                    ValueName  = valueName,
                    Category   = opt.Category,
                    Required   = opt.Required,
                    Dependent  = value.Dependent,
                    IsBase     = value.IsBase
                });
            }
        }

        foreach (var (code, sub) in data.SubOptions)
        {
            if (sub.NoContainer) continue;
            foreach (var (valueName, value) in sub.OptionValues)
            {
                list.Add(new OptionEntry
                {
                    OptionCode = code,
                    ValueName  = valueName,
                    Category   = sub.Category,
                    Required   = sub.Required,
                    Dependent  = value.Dependent,
                    IsBase     = value.IsBase
                });
            }
        }

        // Sort within each entry list so the dialog renders deterministically;
        // the dialog itself groups by category, so we just need stable order
        // within a (category, code) cluster.
        return list
            .OrderBy(e => e.OptionCode, StringComparer.Ordinal)
            .ThenBy (e => e.ValueName,  StringComparer.Ordinal)
            .ToList();
    }

    // -------------------------------------------------------------------------
    // Group type duplication
    // -------------------------------------------------------------------------

    private static (GroupType? Type, string? Name) DuplicateGroupType(GroupType source, string baseName)
    {
        for (int counter = 1; counter <= 99; counter++)
        {
            string candidate = $"{baseName}.{counter:D2}";
            try
            {
                var dup = source.Duplicate(candidate) as GroupType;
                if (dup != null)
                    return (dup, candidate);
            }
            catch
            {
                // Name collides or duplicate failed — try the next suffix.
            }
        }
        return (null, null);
    }

    // -------------------------------------------------------------------------
    // Move / copy execution
    // -------------------------------------------------------------------------

    private static Group? ApplyMove(
        Document  doc,
        Group     group,
        XYZ       newPosition,
        XYZ       currentPosition,
        bool      preserveCopy,
        bool      preserveIds,
        GroupType? renamedType)
    {
        if (preserveCopy)
        {
            // Place a copy at the destination and leave the source alone.
            var typeForPlace = renamedType ?? group.GroupType;
            return doc.Create.PlaceGroup(newPosition, typeForPlace);
        }

        if (preserveIds)
        {
            // Direct move keeps the same Element IDs (so Action Builder
            // connections survive).
            var moveVector = newPosition - currentPosition;
            ElementTransformUtils.MoveElement(doc, group.Id, moveVector);
            return group;
        }

        // Default: re-place + delete. Element IDs change.
        var newGroup = doc.Create.PlaceGroup(newPosition, group.GroupType);
        if (newGroup == null) return null;
        doc.Delete(group.Id);
        return newGroup;
    }

    // -------------------------------------------------------------------------
    // Post-commit navigation
    // -------------------------------------------------------------------------

    private static bool NavigateToContainerView(UIDocument uiDoc, string destCode)
    {
        string viewName = ContainerNames.OptViewPrefix + destCode;

        var match = new FilteredElementCollector(uiDoc.Document)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.Name == viewName);

        if (match == null) return false;

        try { uiDoc.ActiveView = match; return true; }
        catch { return false; }
    }
}
