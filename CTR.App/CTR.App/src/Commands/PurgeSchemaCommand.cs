// =============================================================================
// CTR.App — Purge Schema Command
// =============================================================================
// IExternalCommand port of Ba.Projects.tab/.../PurgeSchema.pushbutton/script.py.
//
// Works with the raw JSON document (JsonObject) rather than the typed POCOs.
// Reasons:
//   - Robust to any POCO/on-disk schema drift.
//   - Round-trips unknown fields written by other tool versions.
//   - Mirrors the Python script, which works directly on dicts.
//
// Flow:
//   1) Load CT | Revit JSON via Core.
//   2) Inventory non-empty top-level sections + OPT_ views + OptBox family
//      instances ("Container Boxes" — every Container/Core/Node/Group box
//      drawn into any view).
//   3) Show multi-select WPF dialog (PurgeSchemaDialog).
//   4) Confirm via Revit TaskDialog.
//   5) Single transaction:
//        - If every populated section is selected → delete the whole DataStorage.
//        - Else → strip each selected section from the JSON and rewrite.
//        - Delete each selected OPT_ view.
//        - Delete each OptBox family instance (selected).
//   6) Show summary TaskDialog.
// =============================================================================

using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Containers;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class PurgeSchemaCommand : IExternalCommand
{
    // Section keys + display labels — must match the keys written by every tool.
    private static readonly (string Key, string Label)[] DataSections =
    {
        ("Options",           "Options"),
        ("SubOptions",        "SubOptions"),
        ("Groups",            "Groups"),
        ("GraphLayout",       "Graph Layout"),
        ("Containers",        "Containers"),
        ("ContainerSettings", "Container Settings"),
        ("Actions",           "Actions"),
        ("Settings",          "Settings"),
    };

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Purge CT | Revit Data", "No active document.");
            return Result.Cancelled;
        }

        var storage  = new LogicGraphStorage();
        var json     = storage.LoadAsJson(doc);
        var optViews = CollectOptViews(doc);
        var optBoxes = CollectOptBoxInstances(doc);

        var items = BuildPurgeItems(json, optViews, optBoxes);
        if (items.Count == 0)
        {
            TaskDialog.Show("Purge CT | Revit Data", "No CT | Revit data found in this project.");
            return Result.Succeeded;
        }

        // ---- Selection dialog ------------------------------------------------
        var dialog = new PurgeSchemaDialog(items);
        if (dialog.ShowAsRevitDialog() != true)
            return Result.Cancelled;

        var selected = dialog.SelectedItems;
        if (selected.Count == 0)
            return Result.Cancelled;

        // ---- Confirmation ----------------------------------------------------
        var confirm = new TaskDialog("Confirm Purge")
        {
            MainInstruction = "Permanently delete the selected CT | Revit data?",
            MainContent     = string.Join("\n", selected.ConvertAll(i => "  • " + i.Label))
                            + "\n\nThis action CANNOT be undone.",
            CommonButtons   = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            DefaultButton   = TaskDialogResult.No
        };
        if (confirm.Show() != TaskDialogResult.Yes)
            return Result.Cancelled;

        // ---- Purge in a single transaction -----------------------------------
        var deleted = new List<string>();
        var errors  = new List<string>();

        using (var t = new Transaction(doc, "Purge CT | Revit Data"))
        {
            t.Start();
            try
            {
                PurgeDataSections(doc, storage, json, selected, deleted, errors);
                PurgeOptViews(doc, optViews, selected, deleted, errors);
                PurgeOptBoxInstances(doc, optBoxes, selected, deleted, errors);
                t.Commit();
            }
            catch (System.Exception ex)
            {
                if (t.HasStarted())
                    t.RollBack();
                errors.Add($"Transaction failed: {ex.Message}");
            }
        }

        ShowResults(deleted, errors);
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Inventory
    // -------------------------------------------------------------------------

    private static List<PurgeItem> BuildPurgeItems(
        JsonObject? json,
        List<View> optViews,
        List<FamilyInstance> optBoxes)
    {
        var items = new List<PurgeItem>();

        if (json != null)
        {
            foreach (var (key, label) in DataSections)
            {
                int count = SectionCount(json[key]);
                if (count > 0)
                    items.Add(PurgeItem.Section(key, label, count));
            }
        }

        if (optBoxes.Count > 0)
            items.Add(PurgeItem.OptBoxes(optBoxes.Count));

        if (optViews.Count > 0)
            items.Add(PurgeItem.Views(optViews.Count));

        return items;
    }

    /// <summary>
    /// Mirror of get_section_count() in the Python script:
    ///   dict  → number of keys
    ///   list  → number of items
    ///   else  → 0
    /// </summary>
    private static int SectionCount(JsonNode? node)
    {
        return node switch
        {
            JsonObject obj => obj.Count,
            JsonArray  arr => arr.Count,
            _              => 0
        };
    }

    private static List<View> CollectOptViews(Document doc)
    {
        var views = new List<View>();
        foreach (ViewPlan v in new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)))
        {
            if (!v.IsTemplate && v.Name.StartsWith("OPT_", System.StringComparison.Ordinal))
                views.Add(v);
        }
        return views;
    }

    /// <summary>
    /// Every OptBox family instance placed in any view, across all four types
    /// (Container / Core / Node / Group). Returns an empty list when the
    /// OptBox family isn't loaded in the project.
    /// </summary>
    private static List<FamilyInstance> CollectOptBoxInstances(Document doc)
    {
        var family = new FilteredElementCollector(doc).OfClass(typeof(Family))
            .Cast<Family>()
            .FirstOrDefault(f => f.Name == OptBoxFamilyLoader.FamilyName);
        if (family == null) return new List<FamilyInstance>();

        var symbolIds = new HashSet<ElementId>(family.GetFamilySymbolIds());
        if (symbolIds.Count == 0) return new List<FamilyInstance>();

        return new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance))
            .Cast<FamilyInstance>()
            .Where(fi => symbolIds.Contains(fi.Symbol.Id))
            .ToList();
    }

    // -------------------------------------------------------------------------
    // Purge actions
    // -------------------------------------------------------------------------

    private static void PurgeDataSections(
        Document doc,
        ILogicGraphStorage storage,
        JsonObject? json,
        List<PurgeItem> selected,
        List<string> deleted,
        List<string> errors)
    {
        if (json == null) return;

        var dataSelections = selected.FindAll(s => s.Kind == PurgeItemKind.Section);
        if (dataSelections.Count == 0) return;

        // Are we purging every populated section? If so, drop the storage entirely.
        var populated = new HashSet<string>();
        foreach (var (key, _) in DataSections)
        {
            if (SectionCount(json[key]) > 0)
                populated.Add(key);
        }

        var selectedKeys = new HashSet<string>();
        foreach (var s in dataSelections) selectedKeys.Add(s.Key);

        bool purgingEverything = selectedKeys.IsSupersetOf(populated);

        try
        {
            if (purgingEverything)
            {
                storage.Delete(doc);
                deleted.Add("All CT | Revit Data Storage");
                return;
            }

            // Selectively remove each chosen section. Removing the key is
            // equivalent to setting it to {} or [] — readers default to empty.
            foreach (var key in selectedKeys)
                json.Remove(key);

            storage.SaveJson(doc, json);

            foreach (var s in dataSelections)
                deleted.Add(s.Label);
        }
        catch (System.Exception ex)
        {
            errors.Add($"Failed to purge data sections: {ex.Message}");
        }
    }

    private static void PurgeOptViews(
        Document doc,
        List<View> optViews,
        List<PurgeItem> selected,
        List<string> deleted,
        List<string> errors)
    {
        if (!selected.Exists(s => s.Kind == PurgeItemKind.Views) || optViews.Count == 0)
            return;

        int count = 0;
        foreach (var view in optViews)
        {
            try
            {
                doc.Delete(view.Id);
                count++;
            }
            catch (System.Exception ex)
            {
                errors.Add($"Failed to delete view '{view.Name}': {ex.Message}");
            }
        }
        if (count > 0)
            deleted.Add($"{count} OPT_ view{(count == 1 ? "" : "s")}");
    }

    private static void PurgeOptBoxInstances(
        Document doc,
        List<FamilyInstance> optBoxes,
        List<PurgeItem> selected,
        List<string> deleted,
        List<string> errors)
    {
        if (!selected.Exists(s => s.Kind == PurgeItemKind.OptBoxInstances) || optBoxes.Count == 0)
            return;

        int count = 0;
        foreach (var instance in optBoxes)
        {
            try
            {
                doc.Delete(instance.Id);
                count++;
            }
            catch (System.Exception ex)
            {
                errors.Add($"Failed to delete OptBox instance {instance.Id.Value}: {ex.Message}");
            }
        }
        if (count > 0)
            deleted.Add($"{count} container box{(count == 1 ? "" : "es")}");
    }

    // -------------------------------------------------------------------------
    // Result presentation
    // -------------------------------------------------------------------------

    private static void ShowResults(List<string> deleted, List<string> errors)
    {
        if (deleted.Count > 0)
        {
            string body = "Successfully deleted:\n  " + string.Join("\n  ", deleted);
            if (errors.Count > 0)
                body += "\n\nErrors:\n  " + string.Join("\n  ", errors);
            TaskDialog.Show("Purge Complete", body);
        }
        else
        {
            string body = "Nothing was deleted.";
            if (errors.Count > 0)
                body += "\n\nErrors:\n  " + string.Join("\n  ", errors);
            TaskDialog.Show("Purge Failed", body);
        }
    }
}
