// =============================================================================
// CTR.App — Wall Sweep
// =============================================================================
// Selected walls (or walls picked when nothing is selected) → WallSweepDialog
// (base / crown, type, height, side, offset) → one Revit wall sweep per wall
// and side (Trim/WallSweepPlacer.cs), one undo step → the new sweeps are
// selected and a results dialog lists what was placed, skipped or refused.
//
// User request 2026-10-15: "a tool that will simply apply a wall sweep to a
// selected wall" — after Slab Edges on model lines (Manual / Auto Trim)
// proved hard to edit with Revit's own tools and their host lines showed up in
// exports. A wall sweep has no host lines and Revit's Wall Sweep tools edit it.
// Works in any view (plan included) — unlike Revit's own Wall Sweep command,
// which needs a 3D, elevation or section view (Edge Trim launches that one).
// =============================================================================

using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.DockablePanes;
using CTR.App.Trim;
using CTR.App.UI;
using RevitExceptions = Autodesk.Revit.Exceptions;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class WallSweepCommand : IExternalCommand
{
    private const string DialogTitle = "Wall Sweep";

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
                MainInstruction = "Wall Sweep failed.",
                MainContent     = ex.Message,
                ExpandedContent = ex.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(UIApplication uiApp)
    {
        var uidoc = uiApp.ActiveUIDocument;
        var doc   = uidoc?.Document;
        if (uidoc == null || doc == null)
        {
            TaskDialog.Show(DialogTitle, "No active document.");
            return Result.Cancelled;
        }
        if (doc.IsFamilyDocument)
        {
            TaskDialog.Show(DialogTitle, "Open a project, not a family.");
            return Result.Cancelled;
        }

        // ---- Walls -----------------------------------------------------------------------------
        var walls = SelectedWalls(uidoc, doc);
        if (walls.Count == 0)
        {
            try
            {
                var refs = uidoc.Selection.PickObjects(ObjectType.Element, new WallFilter(),
                    "Select the walls that get a wall sweep, then click Finish");
                walls = refs.Select(r => doc.GetElement(r) as Wall).OfType<Wall>()
                            .GroupBy(w => w.Id.Value).Select(g => g.First()).ToList();
            }
            catch (RevitExceptions.OperationCanceledException) { return Result.Cancelled; }
        }
        if (walls.Count == 0) return Result.Cancelled;

        // ---- Types: the project's, then the office library's ------------------------------------
        var types = new List<WallSweepTypeItem>();
        foreach (var t in WallSweepPlacer.ProjectTypes(doc))
            types.Add(new WallSweepTypeItem { Name = t.Name, ProjectId = t.Id, Detail = WallSweepPlacer.Describe(doc, t) });

        string? libraryRvt = null;
        string? libraryNote = null;
        string? library = FamilyBrowserConfig.GetLibraryPath();
        if (!string.IsNullOrEmpty(library))
        {
            libraryRvt = Cad2Revit.MapPaths.WallTypesRvtIn(library);
            var (entries, error) = WallTypeCatalog.Scan(uiApp.Application, libraryRvt, forceRescan: false);
            if (error != null) libraryNote = error;
            var have = new HashSet<string>(types.Select(t => t.Name), StringComparer.Ordinal);
            foreach (var e in entries.Where(e => e.IsSweep && !have.Contains(e.Name)))
                types.Add(new WallSweepTypeItem
                {
                    Name   = e.Name,
                    Detail = "From the office library (" + System.IO.Path.GetFileName(libraryRvt)
                           + "); copied into the project when used.",
                });
        }
        if (types.Count == 0)
        {
            TaskDialog.Show(DialogTitle,
                "This project has no wall sweep types and none were found in the office library"
              + (libraryNote != null ? $" ({libraryNote})" : "") + ".\n\n"
              + "Make one first: load a profile family (Profile Usage: Wall Sweeps or Generic), then in any wall "
              + "sweep's Type Properties duplicate a type and pick the profile — or transfer wall sweep types in with "
              + "Transfer Project Standards.");
            return Result.Cancelled;
        }

        // ---- Options -----------------------------------------------------------------------------
        double crownDefault = 8.0;
        try { crownDefault = RoomTrimPlanner.TypicalRoomHeight(doc, walls[0].LevelId); } catch { }
        var settings = WallSweepSettings.Load();
        var dlg = new WallSweepDialog(doc, walls.Count, types, settings, crownDefault);
        if (dlg.ShowAsRevitDialog() != true || dlg.ChosenType == null) return Result.Cancelled;
        settings.Save();
        var m = settings.For(settings.Mode);

        // ---- Place -------------------------------------------------------------------------------
        var log = new StringBuilder();
        var result = WallSweepPlacer.Run(doc, new WallSweepRequest
        {
            WallIds     = walls.Select(w => w.Id).ToList(),
            Type        = dlg.ChosenType,
            LibraryPath = libraryRvt,
            Measure     = m.Measure,
            Distance    = m.Distance ?? 0,
            Side        = m.Side,
            Offset      = m.Offset,
            Flip        = m.Flip,
        }, log);
        WallSweepPlacer.WriteLog(log);

        if (result.Created.Count > 0)
        {
            try { uidoc.Selection.SetElementIds(result.Created); } catch { /* a nicety */ }
        }
        ShowResults(result, walls.Count);
        return result.Created.Count > 0 ? Result.Succeeded : Result.Cancelled;
    }

    private static List<Wall> SelectedWalls(UIDocument uidoc, Document doc)
    {
        try
        {
            return uidoc.Selection.GetElementIds()
                .Select(id => doc.GetElement(id)).OfType<Wall>()
                .ToList();
        }
        catch { return new List<Wall>(); }
    }

    private static void ShowResults(WallSweepResult r, int wallCount)
    {
        if (r.Error != null)
        {
            new TaskDialog(DialogTitle)
            {
                MainInstruction = "No wall sweeps were placed.",
                MainContent     = r.Error,
                ExpandedContent = "Log: " + WallSweepPlacer.LogPath,
            }.Show();
            return;
        }

        var main = new StringBuilder();
        if (r.Created.Count > 0)
            main.AppendLine($"\"{r.TypeName}\" on {r.WallsSwept} of {wallCount} wall(s). The new sweeps are selected.");
        if (r.AlreadyThere > 0)
            main.AppendLine($"{r.AlreadyThere} wall side(s) already had this sweep and were left alone.");
        if (r.Skipped.Count > 0) main.AppendLine($"{r.Skipped.Count} wall(s) skipped — see the details.");
        if (r.Failed.Count > 0)  main.AppendLine($"{r.Failed.Count} wall(s) refused by Revit — see the details.");
        if (r.Created.Count > 0)
        {
            main.AppendLine();
            main.Append("Each wall gets its own sweep. Where two meet at a corner without mitering, delete one, select "
                      + "the other, click Add/Remove Walls and click the wall it should continue onto — one sweep across "
                      + "both walls miters. Modify Returns, the end grips and Properties edit it further.");
        }

        var expanded = new StringBuilder();
        foreach (var n in r.Notes) expanded.AppendLine("• " + n);
        foreach (var s in r.Skipped.Take(40)) expanded.AppendLine("Skipped " + s);
        if (r.Skipped.Count > 40) expanded.AppendLine($"…and {r.Skipped.Count - 40} more skipped.");
        foreach (var f in r.Failed.Take(40)) expanded.AppendLine("Refused " + f);
        if (r.Failed.Count > 40) expanded.AppendLine($"…and {r.Failed.Count - 40} more refused.");
        expanded.AppendLine();
        expanded.Append("Log: " + WallSweepPlacer.LogPath);

        new TaskDialog(DialogTitle)
        {
            MainInstruction = r.Created.Count > 0
                ? $"{r.Created.Count} wall sweep(s) placed"
                : "No wall sweeps were placed",
            MainContent     = main.ToString().TrimEnd(),
            ExpandedContent = expanded.ToString(),
        }.Show();
    }

    private sealed class WallFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
        {
            if (elem is not Wall w) return false;
            try { return w.WallType?.Kind != WallKind.Curtain; } catch { return true; }
        }
        public bool AllowReference(Reference reference, XYZ position) => true;
    }
}
