// =============================================================================
// CTR.App — Auto Trim (rooms → hosted-sweep trim)
// =============================================================================
// Select rooms (or pick them when asked), choose profile / placement /
// elevation in the trim dialog, and every room's walls get trim along the
// finish face (RoomTrimPlanner: corners meet exactly, doors and openings cut
// out). Every connected run becomes ONE hosted sweep — a Slab Edge (Fascia /
// Gutter as fallbacks) on model lines — so Revit miters its corners itself;
// see Trim/TrimSweeps.cs for the host lines, the types and the orientation
// calibration.
//
// Replace (default on) first deletes this tool's trim of the same mode in
// the selected rooms (sweeps with their host lines, and family-instance
// pieces from earlier versions). A diagnostic log is appended to
// %APPDATA%\CTR\Revit\TrimFamily.log.
//
// History: 2026-09-27 → 10-09 the pieces were family instances (Trim_BaseCrown,
// then a generated beam family); neither mitered in the field — git history.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.DockablePanes;
using CTR.App.Trim;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class AutoTrimCommand : IExternalCommand
{
    private const string DialogTitle = "Auto Trim";

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var log = new StringBuilder();
        try
        {
            return ExecuteCore(commandData, log);
        }
        catch (Exception ex)
        {
            message = ex.Message;
            log.AppendLine("UNHANDLED: " + ex);
            TrimFamily.AppendToLogFile(log);
            new TaskDialog(DialogTitle + " — Error")
            {
                MainInstruction = "Auto Trim failed.",
                MainContent     = ex.Message,
                ExpandedContent = log.ToString(),
            }.Show();
            return Result.Failed;
        }
    }

    private static Result ExecuteCore(ExternalCommandData commandData, StringBuilder log)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (uiDoc == null || doc == null || doc.IsFamilyDocument)
        {
            TaskDialog.Show(DialogTitle, "Open a project first.");
            return Result.Cancelled;
        }

        // ---- the rooms: the selection, else pick them -----------------------------
        var rooms = uiDoc.Selection.GetElementIds().Select(id => doc.GetElement(id)).OfType<Room>()
            .Where(r => r.Area > 0).ToList();
        if (rooms.Count == 0)
        {
            try
            {
                var refs = uiDoc.Selection.PickObjects(ObjectType.Element, new RoomFilter(),
                    "Auto Trim: pick the room(s) to trim, then Finish");
                rooms = refs.Select(r => doc.GetElement(r)).OfType<Room>().Where(r => r.Area > 0).ToList();
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
        }
        if (rooms.Count == 0)
        {
            TaskDialog.Show(DialogTitle, "No placed, enclosed rooms were picked.");
            return Result.Cancelled;
        }

        var settings = WallTrimSettings.Load(FamilyBrowserConfig.GetLibraryPath());
        var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
            .OrderBy(l => l.Elevation)
            .Select(l => new LevelItem(l.Id, l.Name, l.Elevation))
            .ToList();
        ElementId defaultLevel = rooms[0].LevelId;

        var profiles = ProfileCatalog.CollectProfiles(doc);
        var dialog = new WallTrimDialog(doc, settings, levels, defaultLevel, new TrimScope(rooms.Count, 0), profiles);
        if (dialog.ShowAsRevitDialog() != true || dialog.Result == null)
            return Result.Cancelled;
        var req = dialog.Result;

        log.AppendLine($"Auto Trim — {doc.Title}, Revit {doc.Application.VersionNumber}");
        log.AppendLine($"Profile: {req.ProfileName}, {req.Mode}, elevation {req.Elevation * 12:0.##}\" above each room's level");
        log.AppendLine("Rooms: " + string.Join(", ", rooms.Select(RoomTrimPlanner.RoomLabel)));

        if (doc.GetElement(req.ProfileId) is not FamilySymbol profileSym)
        {
            TaskDialog.Show(DialogTitle, "The chosen profile no longer exists.");
            return Result.Cancelled;
        }
        var sp = TrimFamily.Decompose(req.ProfileMap);

        // ---- the pieces -----------------------------------------------------------
        var plan = RoomTrimPlanner.Plan(doc, rooms, new TrimPlanOptions
        {
            Mode           = req.Mode,
            Elevation      = req.Elevation,
            Loops          = req.FinalLoops,
            ProfileName    = req.ProfileName,
            MaterialId     = req.MaterialId,
            CutOpenings    = req.CutOpenings,
            IncludeColumns = req.IncludeColumns,
            WrapOpenings   = false,          // family trim does not wrap reveals
            Settings       = settings,
        });
        log.AppendLine($"Plan: {plan.Pieces.Count} piece(s), {plan.Segments} segment(s), {plan.Gaps} gap(s), {plan.Miters} miter(s)");
        foreach (var w in plan.Warnings) log.AppendLine("  plan warning: " + w);
        foreach (var n in plan.Notes)    log.AppendLine("  plan note: " + n);
        if (plan.Pieces.Count == 0)
        {
            TrimFamily.AppendToLogFile(log);
            new TaskDialog(DialogTitle)
            {
                MainInstruction = "Nothing to trim.",
                MainContent     = plan.Warnings.Count > 0 ? string.Join("\n", plan.Warnings) : "",
            }.Show();
            return Result.Cancelled;
        }

        // ---- place: one hosted sweep per connected run, one transaction ----------
        var r = TrimSweeps.Run(doc, new TrimSweepRequest
        {
            Pieces          = plan.Pieces,
            FinalLoops      = req.FinalLoops,
            Placement       = sp,
            ProfileId       = profileSym.Id,
            MaterialId      = req.MaterialId,
            Mode            = req.Mode,
            TransactionName = "CT | Revit — Auto Trim",
            BeforePlace     = req.Replace
                ? d =>
                {
                    int n = TrimFamily.DeleteExisting(d, rooms, req.Mode);
                    if (n > 0) log.AppendLine($"Replaced: {n} earlier {req.Mode} trim element(s) in these rooms");
                    return n;
                }
                : null,
        }, log);

        log.AppendLine($"Placed {r.Sweeps.Count} run(s) ({r.Kind ?? "nothing"}) from {plan.Pieces.Count} piece(s), {r.TotalLength:0.#} ft.");
        TrimFamily.AppendToLogFile(log);
        try { if (r.Sweeps.Count > 0) uiDoc.Selection.SetElementIds(r.Sweeps); } catch { }

        var details = plan.Warnings.Concat(r.Notes).Concat(r.Failures.Distinct()).ToList();
        var td = new TaskDialog(DialogTitle)
        {
            MainInstruction = r.Sweeps.Count > 0
                ? $"{r.Sweeps.Count} trim run(s) placed — {r.TotalLength:0.#} ft in {plan.RoomsPlanned} room(s)."
                : "No trim could be placed.",
            MainContent = (r.Replaced > 0 ? $"{r.Replaced} earlier trim element(s) replaced.\n" : "")
                        + (r.Sweeps.Count > 0
                            ? $"Each run is one {r.Kind} on model lines (line style \"{TrimSweeps.LineStyleName}\"); "
                            + "Revit miters its corners.\n"
                            : "")
                        + (r.Failures.Count > 0 ? $"{r.Failures.Count} problem(s) — see the details." : ""),
        };
        if (details.Count > 0) td.ExpandedContent = string.Join("\n", details);
        td.Show();
        return r.Sweeps.Count > 0 ? Result.Succeeded : Result.Cancelled;
    }

    private sealed class RoomFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is Room;
        public bool AllowReference(Reference reference, XYZ position) => true;
    }
}
