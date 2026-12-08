// =============================================================================
// CTR.App — Drawing Package Command
// =============================================================================
// Ribbon entry point for the Drawing Package wizard. Collects the modal
// dialog's inputs that need the Revit API up front (titleblock types, whether
// CT | Revit container data exists), then shows the wizard MODALLY — the
// dialog's event handlers run inside this command's API context, which is
// what lets the wizard create option/section views and export thumbnails
// mid-flight without ExternalEvent plumbing.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.DrawingPackage;
using CTR.App.UI;
using CTR.App.UI.ViewModels;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class DrawingPackageCommand : IExternalCommand
{
    public Result Execute(
        ExternalCommandData commandData,
        ref string message,
        ElementSet elements)
    {
        UIDocument? uiDoc = commandData.Application.ActiveUIDocument;
        if (uiDoc?.Document is not Document doc || doc.IsFamilyDocument)
        {
            TaskDialog.Show(
                "CT | Revit — Drawing Package",
                "Please open a Revit project before running the Drawing Package wizard.");
            return Result.Cancelled;
        }

        try
        {
            var titleblocks = CollectTitleblocks(doc);

            // Option data is optional — without it the wizard simply disables
            // the Options step.
            ILogicGraphStorage storage = new LogicGraphStorage();
            bool hasOptionData = false;
            try
            {
                hasOptionData = storage.HasData(doc) && storage.GetContainers(doc).Count > 0;
            }
            catch { /* treat unreadable data as absent */ }

            // Base House interaction: with the mode on, base option geometry
            // sits in the Core — exactly what base-configuration sheets want,
            // but option views copy Core context around their footprint, so an
            // option that ALTERNATES with a base value can get that base
            // geometry copied into its context. Let the user decide.
            try
            {
                bool baseHouseOn = hasOptionData
                    && new CTR.Core.Solver.BaseHousePipeline(doc, storage).IsActive();
                if (baseHouseOn)
                {
                    var choice = TaskDialog.Show(
                        "CT | Revit — Drawing Package",
                        "Base House mode is ON — base option groups are currently in "
                      + "the Core.\n\nPlans will document the base configuration, but "
                      + "option views that replace a base option may pick up its "
                      + "geometry in their copied Core context.\n\nContinue with Base "
                      + "House on?",
                        TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
                        TaskDialogResult.Yes);
                    if (choice != TaskDialogResult.Yes)
                        return Result.Cancelled;
                }
            }
            catch { /* unreadable state — proceed */ }

            var vm = new DrawingPackageViewModel(titleblocks, hasOptionData);
            var dialog = new DrawingPackageDialog(doc, vm, hasOptionData ? storage : null);

            // One undo step for the whole wizard: every mid-wizard transaction
            // (option views, sections, context copies, crops) and the final
            // sheet generation run inside this group. Assimilate merges them
            // into a single undo item named after the group; a discarded
            // session is simply rolled back. Image exports between the inner
            // transactions are fine — the document is only "modifiable"
            // while an inner transaction is open.
            using var group = new TransactionGroup(doc, "CT | Revit — Drawing Package");
            group.Start();
            try
            {
                dialog.ShowAsRevitDialog();
            }
            catch
            {
                if (group.HasStarted()) group.RollBack();
                throw;
            }

            if (dialog.KeepChanges) group.Assimilate();
            else                    group.RollBack();

            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            TaskDialog.Show(
                "CT | Revit — Drawing Package Error",
                $"The Drawing Package wizard failed:\n\n{ex.Message}");
            return Result.Failed;
        }
    }

    private static List<TitleblockChoice> CollectTitleblocks(Document doc)
    {
        var list = new FilteredElementCollector(doc)
            .OfCategory(BuiltInCategory.OST_TitleBlocks)
            .WhereElementIsElementType()
            .Cast<FamilySymbol>()
            .OrderBy(s => s.FamilyName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s =>
            {
                var (w, h) = ReadSheetSize(s);
                return new TitleblockChoice($"{s.FamilyName} : {s.Name}", s.Id, w, h);
            })
            .ToList();

        list.Add(new TitleblockChoice("None (bare sheets)", ElementId.InvalidElementId, 3.0, 2.0));
        return list;
    }

    /// <summary>Sheet size (feet) from the titleblock type's SHEET_WIDTH /
    /// SHEET_HEIGHT parameters; ARCH D landscape when unreadable.</summary>
    private static (double W, double H) ReadSheetSize(FamilySymbol titleblock)
    {
        try
        {
            double w = titleblock.get_Parameter(BuiltInParameter.SHEET_WIDTH)?.AsDouble()  ?? 0;
            double h = titleblock.get_Parameter(BuiltInParameter.SHEET_HEIGHT)?.AsDouble() ?? 0;
            if (w > 0.1 && h > 0.1) return (w, h);
        }
        catch { /* fall through */ }
        return (3.0, 2.0);
    }
}
