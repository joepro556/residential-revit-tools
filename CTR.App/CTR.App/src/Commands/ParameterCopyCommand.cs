// =============================================================================
// CTR.App — Parameter Copy Command
// =============================================================================
// Ribbon entry point for Parameter Copy: in the Family Editor, copy chosen
// parameters (and their formulas) from a nested family up into the family
// being edited, and link the nested instances' same-named parameters to the
// new parent parameters so the parent drives them.
//
// The dialog is MODAL, so reading nested families and the Apply transaction
// run inside this command's API context. The only step the dialog cannot do
// itself is PickObject (Revit's view takes no clicks behind a modal window):
// Pick hides the window, which returns from ShowDialog; the loop below runs
// the pick, hands the family back, and shows the same window again.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.FamilyParams;
using CTR.App.UI;
using RevitExceptions = Autodesk.Revit.Exceptions;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class ParameterCopyCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return ExecuteCore(commandData);
        }
        catch (Exception ex)
        {
            message = ex.Message;
            new TaskDialog("Parameter Copy — Error")
            {
                MainInstruction = "Parameter Copy failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(ExternalCommandData commandData)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (uiDoc == null || doc == null)
        {
            TaskDialog.Show("Parameter Copy", "No active document.");
            return Result.Cancelled;
        }

        if (!doc.IsFamilyDocument)
        {
            TaskDialog.Show("Parameter Copy",
                "Parameter Copy works in the Family Editor. Open the parent family "
              + "(the one that should receive the parameters) and run it there.");
            return Result.Cancelled;
        }

        var families = NestedParameterReader.NestedFamilies(doc);
        if (families.Count == 0)
        {
            TaskDialog.Show("Parameter Copy",
                $"\"{doc.Title}\" has no nested loadable families to copy parameters from.");
            return Result.Cancelled;
        }

        var dialog = new ParameterCopyDialog(doc, families);
        while (true)
        {
            dialog.ShowAsRevitDialog();
            if (!dialog.PickRequested) break;
            dialog.PickRequested = false;

            var familyId = PickNestedFamily(uiDoc, doc);
            if (familyId != null) dialog.SelectFamily(familyId);
        }

        return Result.Succeeded;
    }

    /// <summary>Let the user click a nested instance; null on Esc.</summary>
    private static ElementId? PickNestedFamily(UIDocument uiDoc, Document doc)
    {
        try
        {
            var picked = uiDoc.Selection.PickObject(
                ObjectType.Element,
                new NestedInstanceFilter(),
                "Select an instance of the nested family to copy parameters from");
            return (doc.GetElement(picked.ElementId) as FamilyInstance)?.Symbol?.Family?.Id;
        }
        catch (RevitExceptions.OperationCanceledException)
        {
            return null;
        }
    }

    private sealed class NestedInstanceFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is FamilyInstance;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }
}
