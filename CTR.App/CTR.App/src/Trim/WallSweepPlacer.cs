// =============================================================================
// CTR.App — Wall Sweep: Revit wall sweeps on the selected walls
// =============================================================================
// User request 2026-10-15, after the Manual Trim round (Slab Edges on model
// lines: hard to edit, Add/Remove Segments only takes model lines, the host
// lines show up in exports): "a tool that will simply apply a wall sweep to a
// selected wall". A wall sweep is Revit's own trim element: hosted by the
// wall (moves with it, no model lines), cut by doors and windows when its
// type's Cut by Inserts is on, and edited with Revit's own tools — Add/Remove
// Walls, Modify Returns, its end grips, Properties.
//
// Per wall and side: one WallSweep.Create(wall, type, info) — the API makes a
// sweep on ONE wall (there is no API to add walls to a sweep; the UI's
// Add/Remove Walls does that). The height is checked after creation and the
// sweep's Level + Offset From Level set when Revit put it elsewhere (an
// earlier custom wall-sweep tool, retired 2026-08-12, had its distance
// conventions wrong — so this one measures instead of trusting); the log
// records what Revit did for the field round.
//
// The type is one of the project's wall sweep types, or one from the office
// library (<library>\_RevitStandards\WallTypes.rvt, the Content Browser's
// "Wall Sweeps" list) copied in on use. Each wall runs in its own
// transaction inside one transaction group (= one undo step), so a wall
// Revit refuses is rolled back and reported without losing the others.
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace CTR.App.Trim;

/// <summary>A wall sweep type the dialog offers.</summary>
public sealed class WallSweepTypeItem
{
    public string     Name      { get; init; } = "";
    /// <summary>The project's type; null = only in the office library (copied in on use).</summary>
    public ElementId? ProjectId { get; init; }
    /// <summary>Profile / material line for the dialog.</summary>
    public string     Detail    { get; init; } = "";

    public string Label => ProjectId == null ? Name + "   (office library)" : Name;
    public override string ToString() => Label;
}

public sealed class WallSweepRequest
{
    public IList<ElementId>  WallIds     { get; init; } = new List<ElementId>();
    public WallSweepTypeItem Type        { get; init; } = new();
    /// <summary>WallTypes.rvt — needed when <see cref="Type"/> is a library type.</summary>
    public string?           LibraryPath { get; init; }
    public SweepMeasure      Measure     { get; init; }
    /// <summary>Feet above the wall's base (FromBase) or below its top (FromTop).</summary>
    public double            Distance    { get; init; }
    public SweepSideChoice   Side        { get; init; }
    /// <summary>Feet, + away from the wall.</summary>
    public double            Offset      { get; init; }
    public bool              Flip        { get; init; }
}

public sealed class WallSweepResult
{
    public List<ElementId> Created      { get; } = new();
    public int             WallsSwept   { get; set; }
    public int             AlreadyThere { get; set; }
    public List<string>    Skipped      { get; } = new();
    public List<string>    Failed       { get; } = new();
    public List<string>    Notes        { get; } = new();
    /// <summary>Nothing could be done at all (the type could not be found or copied).</summary>
    public string?         Error        { get; set; }
    public string          TypeName     { get; set; } = "";
}

public static class WallSweepPlacer
{
    public const string TransactionName = "CT | Revit — Wall Sweep";

    /// <summary>Two sweeps closer than this (1/8") on the same wall, side and type are the same sweep.</summary>
    private const double SameHeight = 0.125 / 12;
    /// <summary>Height error Revit may leave before the sweep is moved (1/16").</summary>
    private const double HeightTolerance = 1.0 / 16 / 12;

    public static string LogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "WallSweep.log");

    // =========================================================================
    // Types
    // =========================================================================

    /// <summary>Wall sweep types are plain ElementTypes in the Wall Sweeps category (OST_Cornices).</summary>
    public static List<ElementType> ProjectTypes(Document doc) =>
        new FilteredElementCollector(doc)
            .OfCategory(BuiltInCategory.OST_Cornices)
            .WhereElementIsElementType()
            .Cast<ElementType>()
            .Where(t => !string.IsNullOrEmpty(SafeName(t)))
            .OrderBy(t => SafeName(t), StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>"Profile: X · Material: Y" for the dialog.</summary>
    public static string Describe(Document doc, ElementType type)
    {
        string profile  = ElementParamName(doc, type, BuiltInParameter.WALL_SWEEP_PROFILE_PARAM, "Profile") ?? "default (rectangle)";
        string material = ElementParamName(doc, type, BuiltInParameter.MATERIAL_ID_PARAM, "Material") ?? "by category";
        string cut = "";
        try
        {
            var p = type.get_Parameter(BuiltInParameter.WALL_SWEEP_CUT_BY_INSERTS_PARAM);
            if (p != null && p.StorageType == StorageType.Integer)
                cut = p.AsInteger() != 0 ? " · cut by doors and windows" : " · NOT cut by doors and windows";
        }
        catch { }
        return $"Profile: {profile} · Material: {material}{cut}";
    }

    private static string? ElementParamName(Document doc, Element e, BuiltInParameter bip, string fallbackName)
    {
        try
        {
            var p = e.get_Parameter(bip) ?? e.LookupParameter(fallbackName);
            var id = p?.AsElementId();
            if (id == null || id == ElementId.InvalidElementId) return null;
            var target = doc.GetElement(id);
            if (target is FamilySymbol fs) return $"{fs.FamilyName} : {fs.Name}";
            string? name = target?.Name;
            return string.IsNullOrEmpty(name) ? null : name;
        }
        catch { return null; }
    }

    private static string SafeName(Element e)
    {
        try { return e.Name ?? ""; } catch { return ""; }
    }

    // =========================================================================
    // Run
    // =========================================================================

    /// <summary>
    /// Place the sweeps. Call OUTSIDE any transaction: a library type means
    /// opening WallTypes.rvt, and every wall gets its own transaction inside
    /// one group.
    /// </summary>
    public static WallSweepResult Run(Document doc, WallSweepRequest req, StringBuilder log)
    {
        var r = new WallSweepResult { TypeName = req.Type.Name };
        log.AppendLine($"Wall Sweep — {DateTime.Now:yyyy-MM-dd HH:mm:ss} — {doc.Title}, Revit {doc.Application.VersionNumber}");
        log.AppendLine($"  type \"{req.Type.Name}\" ({(req.Type.ProjectId != null ? "project" : "library")}), "
                     + $"{(req.Measure == SweepMeasure.FromTop ? "below the top" : "above the base")} {req.Distance * 12:0.###}\", "
                     + $"side {req.Side}, offset {req.Offset * 12:0.###}\", flip {req.Flip}; {req.WallIds.Count} wall(s)");

        // A library type: open the library BEFORE the group (another document).
        Document? lib = null;
        bool closeLib = false;
        if (req.Type.ProjectId == null)
        {
            if (string.IsNullOrEmpty(req.LibraryPath) || !File.Exists(req.LibraryPath))
            {
                r.Error = "The office library (WallTypes.rvt) could not be found, so the library type could not be copied in.";
                return r;
            }
            try
            {
                lib = doc.Application.Documents.Cast<Document>()
                    .FirstOrDefault(d => !d.IsFamilyDocument
                                      && string.Equals(d.PathName, req.LibraryPath, StringComparison.OrdinalIgnoreCase));
                if (lib == null)
                {
                    lib = doc.Application.OpenDocumentFile(req.LibraryPath);
                    closeLib = true;
                }
            }
            catch (Exception ex)
            {
                r.Error = "The office library could not be opened: " + ex.Message;
                return r;
            }
        }

        try
        {
            using var tg = new TransactionGroup(doc, TransactionName);
            tg.Start();

            var type = ResolveType(doc, req.Type, lib, log, out bool copied, out string? typeError);
            if (type == null)
            {
                tg.RollBack();
                r.Error = typeError ?? $"The wall sweep type \"{req.Type.Name}\" is not available.";
                return r;
            }
            if (copied) r.Notes.Add($"\"{type.Name}\" was copied in from the office library.");
            try
            {
                var cut = type.get_Parameter(BuiltInParameter.WALL_SWEEP_CUT_BY_INSERTS_PARAM);
                if (cut != null && cut.StorageType == StorageType.Integer && cut.AsInteger() == 0)
                    r.Notes.Add($"\"{type.Name}\" has Cut by Inserts off, so doors and windows do not cut it. "
                              + "Turn it on in Type Properties to stop the sweep at doors.");
            }
            catch { }

            var existing = ExistingSweeps(doc);
            foreach (var id in req.WallIds)
            {
                if (doc.GetElement(id) is not Wall wall)
                {
                    r.Skipped.Add($"#{id.Value}: no longer a wall in the model");
                    continue;
                }
                PlaceOnWall(doc, wall, type, req, existing, r, log);
            }

            if (r.Created.Count > 0 || copied) tg.Assimilate();
            else tg.RollBack();
        }
        finally
        {
            if (closeLib) { try { lib?.Close(false); } catch { /* best effort */ } }
        }

        log.AppendLine($"  {r.Created.Count} sweep(s) on {r.WallsSwept} wall(s); {r.AlreadyThere} already there; "
                     + $"{r.Skipped.Count} skipped; {r.Failed.Count} failed");
        return r;
    }

    /// <summary>The project's type, or the library type copied in (own transaction inside the group).</summary>
    private static ElementType? ResolveType(Document doc, WallSweepTypeItem item, Document? lib, StringBuilder log,
                                            out bool copied, out string? error)
    {
        copied = false; error = null;
        if (item.ProjectId != null)
            return doc.GetElement(item.ProjectId) as ElementType;

        // Copied earlier in this session?
        var already = ProjectTypes(doc).FirstOrDefault(t => SafeName(t) == item.Name);
        if (already != null) return already;

        var libType = lib == null ? null : ProjectTypes(lib).FirstOrDefault(t => SafeName(t) == item.Name);
        if (libType == null)
        {
            error = $"The wall sweep type \"{item.Name}\" is no longer in the office library.";
            return null;
        }
        try
        {
            var options = new CopyPasteOptions();
            options.SetDuplicateTypeNamesHandler(new KeepDestinationTypes());
            using var t = new Transaction(doc, "CT | Revit — Load Wall Sweep Type");
            t.Start();
            ElementTransformUtils.CopyElements(lib!, new[] { libType.Id }, doc, Transform.Identity, options);
            t.Commit();
        }
        catch (Exception ex)
        {
            error = $"\"{item.Name}\" could not be copied from the office library: {ex.Message}";
            return null;
        }
        copied = true;
        log.AppendLine($"  copied \"{item.Name}\" from the library");
        return ProjectTypes(doc).FirstOrDefault(t => SafeName(t) == item.Name);
    }

    // =========================================================================
    // One wall
    // =========================================================================

    private static void PlaceOnWall(Document doc, Wall wall, ElementType type, WallSweepRequest req,
                                    List<SweepFacts> existing, WallSweepResult r, StringBuilder log)
    {
        string label = WallLabel(wall);

        double? baseZ = BaseZ(doc, wall), topZ = TopZ(doc, wall);
        if (baseZ == null || (req.Measure == SweepMeasure.FromTop && topZ == null))
        {
            r.Skipped.Add($"{label}: its base / top height could not be read");
            return;
        }
        double targetZ = req.Measure == SweepMeasure.FromTop ? topZ!.Value - req.Distance : baseZ.Value + req.Distance;

        // Stacked walls host sweeps on their member walls only.
        Wall host = wall;
        if (wall.IsStackedWall)
        {
            var member = StackedMemberAt(doc, wall, targetZ);
            if (member == null)
            {
                r.Skipped.Add($"{label}: stacked wall with no member at that height");
                return;
            }
            host = member;
        }

        bool allowed;
        try { allowed = WallSweep.WallAllowsWallSweep(host); } catch { allowed = false; }
        if (!allowed)
        {
            r.Skipped.Add($"{label}: Revit does not allow a wall sweep on it (curtain wall?)");
            return;
        }

        var sides = new List<WallSide>();
        switch (req.Side)
        {
            case SweepSideChoice.Interior: sides.Add(WallSide.Interior); break;
            case SweepSideChoice.Exterior: sides.Add(WallSide.Exterior); break;
            case SweepSideChoice.Both:     sides.Add(WallSide.Interior); sides.Add(WallSide.Exterior); break;
            default:
                var (ext, inn) = RoomSides(doc, host, baseZ.Value);   // the side is the host's (a stacked member's)
                if (inn) sides.Add(WallSide.Interior);
                if (ext) sides.Add(WallSide.Exterior);
                log.AppendLine($"  {label}: room on the interior side {inn}, exterior side {ext}");
                if (sides.Count == 0)
                {
                    r.Skipped.Add($"{label}: no room on either side — choose Interior, Exterior or Both sides");
                    return;
                }
                break;
        }

        // Skip a side that already has this sweep.
        int before = sides.Count;
        sides.RemoveAll(side => existing.Any(e => e.TypeId == type.Id && e.Side == side
                                               && e.HostIds.Contains(host.Id.Value)
                                               && e.Z is double z && Math.Abs(z - targetZ) < SameHeight));
        r.AlreadyThere += before - sides.Count;
        if (sides.Count == 0)
        {
            log.AppendLine($"  {label}: already has this sweep");
            return;
        }

        var failures = new FailureCollector(log);
        var made = new List<WallSweep>();
        using (var t = new Transaction(doc, "CT | Revit — Wall Sweep on " + label))
        {
            var fho = t.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(failures);
            fho.SetForcedModalHandling(false);
            fho.SetClearAfterRollback(true);
            t.SetFailureHandlingOptions(fho);
            t.Start();
            try
            {
                foreach (var side in sides)
                {
                    var ws = Create(doc, host, type, side, req, targetZ, log, label);
                    if (ws != null) made.Add(ws);
                }
            }
            catch (Exception ex)
            {
                r.Failed.Add($"{label}: {ex.Message}");
                log.AppendLine($"  {label}: FAILED {ex}");
                t.RollBack();
                return;
            }

            if (made.Count == 0)
            {
                t.RollBack();
                r.Failed.Add($"{label}: Revit returned no sweep");
                return;
            }
            if (t.Commit() != TransactionStatus.Committed)
            {
                r.Failed.Add($"{label}: Revit refused it"
                           + (failures.Errors.Count > 0 ? " — " + string.Join("; ", failures.Errors.Distinct()) : ""));
                return;
            }
        }

        foreach (var ws in made)
        {
            r.Created.Add(ws.Id);
            existing.Add(Facts(doc, ws));
            LogPlaced(doc, ws, baseZ.Value, targetZ, log);
        }
        r.WallsSwept++;
    }

    /// <summary>Create one sweep, then put it at <paramref name="targetZ"/> and the wall offset if Revit did not.</summary>
    private static WallSweep? Create(Document doc, Wall host, ElementType type, WallSide side, WallSweepRequest req,
                                     double targetZ, StringBuilder log, string label)
    {
        var info = new WallSweepInfo(WallSweepType.Sweep, false);
        try { info.Id = -1; } catch { }
        info.WallSide             = side;
        info.DistanceMeasuredFrom = req.Measure == SweepMeasure.FromTop ? DistanceMeasuredFrom.Top : DistanceMeasuredFrom.Base;
        info.Distance             = req.Distance;
        info.WallOffset           = req.Offset;
        info.IsProfileFlipped     = req.Flip;

        var ws = WallSweep.Create(host, type.Id, info);
        if (ws == null) return null;
        doc.Regenerate();

        // What Revit made of the info (the field log answers how it treats Distance).
        try
        {
            var got = ws.GetWallSweepInfo();
            log.AppendLine($"  {label} {side}: info back — distance {got.Distance * 12:0.###}\" from {got.DistanceMeasuredFrom}, "
                         + $"side {got.WallSide}, wall offset {got.WallOffset * 12:0.###}\", flipped {got.IsProfileFlipped}");
        }
        catch (Exception ex) { log.AppendLine($"  {label} {side}: info not readable — {ex.Message}"); }

        // Height: Level + Offset From Level must land on targetZ.
        try
        {
            var lvlP = ws.get_Parameter(BuiltInParameter.WALL_SWEEP_LEVEL_PARAM);
            var offP = ws.get_Parameter(BuiltInParameter.WALL_SWEEP_OFFSET_PARAM);
            var level = lvlP != null ? doc.GetElement(lvlP.AsElementId()) as Level : null;
            if (level != null && offP != null && offP.StorageType == StorageType.Double)
            {
                double z = level.ProjectElevation + offP.AsDouble();
                log.AppendLine($"  {label} {side}: level \"{level.Name}\" offset {offP.AsDouble() * 12:0.###}\" "
                             + $"→ {(z - targetZ) * 12:+0.###;-0.###;0}\" from the wanted height");
                if (Math.Abs(z - targetZ) > HeightTolerance)
                {
                    if (offP.IsReadOnly) log.AppendLine($"  {label} {side}: Offset From Level is read-only — left");
                    else
                    {
                        offP.Set(targetZ - level.ProjectElevation);
                        doc.Regenerate();
                        log.AppendLine($"  {label} {side}: Offset From Level set to {offP.AsDouble() * 12:0.###}\"");
                    }
                }
            }
            else log.AppendLine($"  {label} {side}: no Level / Offset From Level parameter — height left as created");
        }
        catch (Exception ex) { log.AppendLine($"  {label} {side}: height not checked — {ex.Message}"); }

        // Offset from the wall.
        try
        {
            var wo = ws.get_Parameter(BuiltInParameter.WALL_SWEEP_WALL_OFFSET_PARAM);
            if (wo != null && wo.StorageType == StorageType.Double && !wo.IsReadOnly
                && Math.Abs(wo.AsDouble() - req.Offset) > HeightTolerance)
            {
                log.AppendLine($"  {label} {side}: Offset From Wall {wo.AsDouble() * 12:0.###}\" → {req.Offset * 12:0.###}\"");
                wo.Set(req.Offset);
            }
        }
        catch (Exception ex) { log.AppendLine($"  {label} {side}: wall offset not checked — {ex.Message}"); }

        return ws;
    }

    private static void LogPlaced(Document doc, WallSweep ws, double baseZ, double targetZ, StringBuilder log)
    {
        try
        {
            var bb = ws.get_BoundingBox(null);
            if (bb == null) return;
            log.AppendLine($"    sweep {ws.Id.Value}: geometry {(bb.Min.Z - baseZ) * 12:0.##}\"..{(bb.Max.Z - baseZ) * 12:0.##}\" "
                         + $"above the wall base (wanted {(targetZ - baseZ) * 12:0.##}\"), length "
                         + $"{(ws.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH)?.AsDouble() ?? 0) * 12:0.#}\"");
        }
        catch { }
    }

    // =========================================================================
    // Wall facts
    // =========================================================================

    private static string WallLabel(Wall w)
    {
        string type = "";
        try { type = w.WallType?.Name ?? w.Name; } catch { }
        return $"wall #{w.Id.Value} ({type})";
    }

    /// <summary>Bottom of the wall in model coordinates: base level + base offset, else its bounding box.</summary>
    private static double? BaseZ(Document doc, Wall w)
    {
        try
        {
            if (doc.GetElement(w.LevelId) is Level lvl)
            {
                double off = w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0;
                return lvl.ProjectElevation + off;
            }
        }
        catch { }
        try { return w.get_BoundingBox(null)?.Min.Z; } catch { return null; }
    }

    /// <summary>Top of the wall: base + its (computed) height, else its bounding box.</summary>
    private static double? TopZ(Document doc, Wall w)
    {
        var b = BaseZ(doc, w);
        try
        {
            double h = w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0;
            if (b != null && h > 1e-6) return b + h;
        }
        catch { }
        try { return w.get_BoundingBox(null)?.Max.Z; } catch { return null; }
    }

    private static Wall? StackedMemberAt(Document doc, Wall stacked, double z)
    {
        try
        {
            foreach (var id in stacked.GetStackedWallMemberIds())
            {
                if (doc.GetElement(id) is not Wall m) continue;
                var bb = m.get_BoundingBox(null);
                if (bb != null && z >= bb.Min.Z - 1e-3 && z <= bb.Max.Z + 1e-3) return m;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Whether a room sits on the wall's exterior / interior side: probes 6"
    /// out from each face at a quarter, half and three quarters of its length,
    /// 1 ft above its base (a door at mid-length still leaves the others).
    /// </summary>
    private static (bool exterior, bool interior) RoomSides(Document doc, Wall w, double baseZ)
    {
        bool ext = false, inn = false;
        try
        {
            if (w.Location is not LocationCurve lc || lc.Curve == null) return (false, false);
            var c = lc.Curve;
            var orient = w.Orientation;
            double reach = w.Width / 2 + 0.5;
            foreach (double t in new[] { 0.25, 0.5, 0.75 })
            {
                var p   = c.Evaluate(t, true);
                var tan = c.ComputeDerivatives(t, true).BasisX;
                var flat = new XYZ(tan.X, tan.Y, 0);
                if (flat.GetLength() < 1e-9) continue;
                var left = XYZ.BasisZ.CrossProduct(flat.Normalize());
                var outDir = left.DotProduct(orient) >= 0 ? left : -left;   // toward the exterior side
                var at = new XYZ(p.X, p.Y, baseZ + 1.0);
                if (!ext && doc.GetRoomAtPoint(at + outDir * reach) != null) ext = true;
                if (!inn && doc.GetRoomAtPoint(at - outDir * reach) != null) inn = true;
                if (ext && inn) break;
            }
        }
        catch { }
        return (ext, inn);
    }

    // =========================================================================
    // Sweeps already in the model
    // =========================================================================

    private sealed class SweepFacts
    {
        public ElementId     TypeId  { get; init; } = ElementId.InvalidElementId;
        public WallSide      Side    { get; init; }
        public HashSet<long> HostIds { get; init; } = new();
        public double?       Z       { get; init; }
    }

    private static List<SweepFacts> ExistingSweeps(Document doc)
    {
        var list = new List<SweepFacts>();
        foreach (var ws in new FilteredElementCollector(doc).OfClass(typeof(WallSweep)).Cast<WallSweep>())
        {
            try { list.Add(Facts(doc, ws)); } catch { /* next */ }
        }
        return list;
    }

    private static SweepFacts Facts(Document doc, WallSweep ws)
    {
        WallSide side = WallSide.Exterior;
        try { side = ws.GetWallSweepInfo().WallSide; } catch { }
        double? z = null;
        try
        {
            var level = doc.GetElement(ws.get_Parameter(BuiltInParameter.WALL_SWEEP_LEVEL_PARAM)?.AsElementId()
                                       ?? ElementId.InvalidElementId) as Level;
            var off = ws.get_Parameter(BuiltInParameter.WALL_SWEEP_OFFSET_PARAM);
            if (level != null && off != null) z = level.ProjectElevation + off.AsDouble();
        }
        catch { }
        var hosts = new HashSet<long>();
        try { foreach (var id in ws.GetHostIds()) hosts.Add(id.Value); } catch { }
        return new SweepFacts { TypeId = ws.GetTypeId(), Side = side, HostIds = hosts, Z = z };
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    public static void WriteLog(StringBuilder log)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.WriteAllText(LogPath, log.ToString());
        }
        catch { /* best effort */ }
    }

    /// <summary>Warnings are deleted; any error rolls that wall back and is reported.</summary>
    private sealed class FailureCollector : IFailuresPreprocessor
    {
        private readonly StringBuilder _log;
        public List<string> Errors { get; } = new();
        public FailureCollector(StringBuilder log) { _log = log; }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            bool error = false;
            foreach (var f in accessor.GetFailureMessages())
            {
                string text = f.GetDescriptionText();
                _log.AppendLine($"    Revit {f.GetSeverity()}: {text}");
                if (f.GetSeverity() == FailureSeverity.Warning) accessor.DeleteWarning(f);
                else { Errors.Add(text); error = true; }
            }
            return error ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    /// <summary>On duplicate support-type names (materials, profiles) keep the project's versions.</summary>
    private sealed class KeepDestinationTypes : IDuplicateTypeNamesHandler
    {
        public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args)
            => DuplicateTypeAction.UseDestinationTypes;
    }
}
