// =============================================================================
// CTR.App — Family Check Command
// =============================================================================
// Ribbon entry point for Family Check (Manage panel). Loads the office family
// standards file and opens the modal FamilyCheckDialog, which does all the
// work in this command's API context: reading the open family, opening the
// families of a folder one by one, the flex transaction (rolled back), the
// parameter fixes (committed), and capturing a new standard from a golden
// family. Works from the Family Editor (check / fix / capture this family)
// and from a project (folder batches only).
// =============================================================================

using System.IO;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.DockablePanes;
using CTR.App.FamilyCheck;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class FamilyCheckCommand : IExternalCommand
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
            new TaskDialog("Family Check — Error")
            {
                MainInstruction = "Family Check failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(ExternalCommandData commandData)
    {
        var uiApp = commandData.Application;
        Document? doc = null;
        try { doc = uiApp.ActiveUIDocument?.Document; } catch { }

        Document? familyDoc = doc != null && doc.IsFamilyDocument ? doc : null;

        string? library = FamilyBrowserConfig.GetLibraryPath();
        string  path    = FamilyStandardStore.ResolvePath(library);
        var     file    = FamilyStandardStore.Load(path, out string? loadError);

        string? defaultFolder = null;
        try
        {
            string? familyPath = familyDoc?.PathName;
            if (!string.IsNullOrEmpty(familyPath))
                defaultFolder = Path.GetDirectoryName(familyPath);
        }
        catch { }
        if (string.IsNullOrEmpty(defaultFolder) && !string.IsNullOrEmpty(library) && Directory.Exists(library))
            defaultFolder = library;

        var dialog = new FamilyCheckDialog(uiApp, familyDoc, path, file, loadError, defaultFolder);
        dialog.ShowAsRevitDialog();
        return Result.Succeeded;
    }
}
