// =============================================================================
// CTR.App — CabSpec (casework family generator)
// =============================================================================
// Content panel. A six-step wizard (TYPE → STYLE → SIZE → OVERRIDES → REVIEW →
// GENERATE, UI/CabSpecWindow) configures a hand-built master family — every
// base drawer layout comes from Base_Cab_Std.rfa — and CabSpec/CabSpecGenerator
// writes ONE family with a type per chosen width: saved as a loadable .rfa
// (+ type catalog) or loaded straight into an open project.
//
// User request 2026-10-16 (mock-ups of the CabSpec wizard). Masters and the
// type / style → parameter catalog live outside the add-in (masters folder +
// optional CabSpec.json), so the families can change without a rebuild.
// Available with no document open: a loadable family needs no project.
// =============================================================================

using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.CabSpec;
using CTR.App.UI;
using CTR.App.UI.ViewModels;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class CabSpecCommand : IExternalCommand
{
    private const string DialogTitle = "CabSpec";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            return ExecuteCore(commandData.Application);
        }
        catch (Exception ex)
        {
            new TaskDialog(DialogTitle + " — Error")
            {
                MainInstruction = "CabSpec failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(UIApplication uiApp)
    {
        var app       = uiApp.Application;
        var activeDoc = uiApp.ActiveUIDocument?.Document;

        var projects = app.Documents.Cast<Document>()
            .Where(d => !d.IsFamilyDocument && !d.IsLinked)
            .ToList();
        string? active = activeDoc != null && !activeDoc.IsFamilyDocument ? activeDoc.Title : null;

        Units? units = null;
        try { units = activeDoc?.GetUnits(); } catch { }

        var settings = CabSpecSettings.Load();
        var vm = new CabSpecViewModel(settings, units, projects.Select(d => d.Title).ToList(), active,
                                      path => MasterInventoryReader.Read(app, path));
        var window = new CabSpecWindow(vm);
        if (window.ShowAsRevitDialog() != true) { settings.Save(); return Result.Cancelled; }
        settings.Save();

        var request = vm.BuildRequest();
        var plan    = CabSpecPlanner.Build(vm.Catalog, request, vm.MastersFolder);
        var target  = request.Output == CabSpecOutput.Project
            ? projects.FirstOrDefault(d => d.Title == request.TargetProject)
            : null;

        var result = CabSpecGenerator.Run(app, plan, request, target);
        ShowResults(result, plan);
        return result.Error == null ? Result.Succeeded : Result.Failed;
    }

    private static void ShowResults(CabSpecResult r, GenerationPlan plan)
    {
        var expanded = new StringBuilder();
        if (r.MadeType.Count > 0)
            expanded.AppendLine("Made type parameters (they were instance in the master): " + string.Join(", ", r.MadeType));
        foreach (var f in r.TypesFailed) expanded.AppendLine("Refused: " + f);
        foreach (var s in r.Skipped.Distinct().Take(30)) expanded.AppendLine("Skipped " + s);
        foreach (var n in r.Notes) expanded.AppendLine("• " + n);
        expanded.AppendLine();
        expanded.Append("Log: " + CabSpecGenerator.LogPath);

        if (r.Error != null && r.SavedPath == null)
        {
            new TaskDialog(DialogTitle)
            {
                MainInstruction = "Nothing was generated",
                MainContent     = r.Error,
                ExpandedContent = expanded.ToString(),
            }.Show();
            return;
        }

        var main = new StringBuilder();
        main.AppendLine($"{r.FamilyName}: {r.TypesCreated.Count} of {plan.Types.Count} type(s).");
        if (r.LoadedInto != null) main.AppendLine($"Loaded into {r.LoadedInto} — place it from the Project Browser or Component.");
        else if (r.SavedPath != null) main.AppendLine("Saved to " + r.SavedPath);
        if (r.CatalogPath != null) main.AppendLine("Type catalog: " + System.IO.Path.GetFileName(r.CatalogPath));
        if (r.TypesFailed.Count > 0) main.AppendLine($"{r.TypesFailed.Count} size(s) were refused by Revit — see the details.");
        if (r.Skipped.Count > 0) main.AppendLine($"{r.Skipped.Distinct().Count()} value(s) were skipped — see the details.");
        if (r.Error != null) main.AppendLine().AppendLine(r.Error);

        new TaskDialog(DialogTitle)
        {
            MainInstruction = r.Error == null ? "Family generated" : "Family generated with a problem",
            MainContent     = main.ToString().TrimEnd(),
            ExpandedContent = expanded.ToString(),
        }.Show();
    }
}
