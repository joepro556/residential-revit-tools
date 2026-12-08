// =============================================================================
// CTR.App — Manual Trim: path sources → hosted-sweep trim
// =============================================================================
// The engine behind the Manual Trim tool (2026-10-08; named Molding for a day),
// which folded Crown Molding
// (sketch-and-finish dialog, casework edges) and the old Manual Trim (base / crown,
// placement preview, pick walls, draw lines, family instances) into
// one modeless window. The window collects THREE kinds of path and this file
// turns them into WallTrimRecords (room / profile side on the LEFT of the
// path, at level + elevation) and places them:
//
//   Picked walls   (wall, side point)   WallPiecePlanner — the wall's face
//                                       on that side, doors / openings cut.
//   Sketched lines (CurveElement ids)   ManualTrimSession's rule, extended:
//                                       profile AWAY from the nearest wall;
//                                       no wall → AWAY from the casework the
//                                       line runs along (Crown Molding's
//                                       rule); neither → LEFT of the drawing
//                                       direction. Chains flip as a whole so
//                                       corners still meet end to start.
//   Picked edges   (casework edge refs) CrownPathBuilder.Build at the fixed
//                                       elevation → runs oriented so the
//                                       outward side is on the left.
//
// Every fresh end meeting another fresh start is marked as a corner
// (RoomTrimPlanner.MiterFreshEnds across ALL sources, so a drawn line that
// ends where a picked wall's piece starts joins its run). Pieces linked by
// corners become ONE hosted sweep that Revit miters itself; trim already in
// the model is not joined. Placement = TrimSweeps (one transaction) — the sketch lines that
// produced pieces are deleted in the same transaction.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using CTR.App.Casework;

namespace CTR.App.Trim;

/// <summary>One wall the user picked and the side of it the trim goes on.</summary>
public sealed record MoldingWallPick(ElementId WallId, XYZ SidePoint);

/// <summary>What the Manual Trim window hands the planner (all snapshotted).</summary>
public sealed class MoldingInputs
{
    public TrimMode         Mode        { get; init; } = TrimMode.Base;
    /// <summary>Feet above the level.</summary>
    public double           Elevation   { get; init; }
    /// <summary>Final 2D profile (X into the room, Y up) — the same map as the preview.</summary>
    public List<CurveLoop>  Loops       { get; init; } = new();
    public string           ProfileName { get; init; } = "";
    public ElementId        MaterialId  { get; init; } = ElementId.InvalidElementId;
    public bool             CutOpenings { get; init; } = true;
    public WallTrimSettings Settings    { get; init; } = new();

    public List<MoldingWallPick> Walls     { get; init; } = new();
    public List<ElementId>       SketchIds { get; init; } = new();
    public List<Reference>       Edges     { get; init; } = new();
}

public sealed class MoldingPlan
{
    public List<WallTrimRecord>  Pieces      { get; } = new();
    public List<string>          Notes       { get; } = new();
    /// <summary>Sketch lines that produced at least one piece (deleted after placement).</summary>
    public HashSet<ElementId>    UsedLineIds { get; } = new();
    public int WallsUsed    { get; set; }
    public int LinesUsed    { get; set; }
    public int LinesSkipped { get; set; }
    public int EdgesUsed    { get; set; }
    public int EdgesSkipped { get; set; }
    public int Miters       { get; set; }
}

public static class MoldingPlanner
{
    /// <summary>Plan every piece. Read-only; any API context.</summary>
    public static MoldingPlan Plan(Document doc, Level level, MoldingInputs o)
    {
        var plan = new MoldingPlan();
        var opts = new WallPieceOptions
        {
            Mode         = o.Mode,
            Elevation    = o.Elevation,
            Loops        = o.Loops,
            ProfileName  = o.ProfileName,
            MaterialId   = o.MaterialId,
            CutOpenings  = o.CutOpenings,
            WrapOpenings = false,          // family trim does not wrap reveals
            Settings     = o.Settings,
        };

        PlanWalls(doc, level, o, opts, plan);
        PlanSketchLines(doc, level, o, opts, plan);
        PlanEdges(doc, level, o, plan);

        // Across every source: a drawn line meeting a picked wall's piece
        // end to start gets the shared corner cut too.
        plan.Miters = RoomTrimPlanner.MiterFreshEnds(plan.Pieces);
        return plan;
    }

    // ---- 1. picked walls -------------------------------------------------------

    private static void PlanWalls(Document doc, Level level, MoldingInputs o, WallPieceOptions opts, MoldingPlan plan)
    {
        foreach (var pick in o.Walls)
        {
            if (doc.GetElement(pick.WallId) is not Wall wall)
            {
                plan.Notes.Add($"wall {pick.WallId}: no longer in the model");
                continue;
            }
            try
            {
                var recs = WallPiecePlanner.PiecesForWall(doc, wall, pick.SidePoint, level, opts, out string? note);
                if (recs.Count == 0)
                {
                    plan.Notes.Add($"wall {wall.Id}: nothing to add" + (note != null ? " — " + note : ""));
                    continue;
                }
                plan.Pieces.AddRange(recs);
                plan.WallsUsed++;
            }
            catch (Exception ex)
            {
                plan.Notes.Add($"wall {wall.Id}: {ex.Message}");
            }
        }
    }

    // ---- 2. sketched lines -----------------------------------------------------

    private static void PlanSketchLines(Document doc, Level level, MoldingInputs o, WallPieceOptions opts, MoldingPlan plan)
    {
        var lines = o.SketchIds.Select(id => doc.GetElement(id)).OfType<CurveElement>()
            .Where(ce => { try { return ce.GeometryCurve is { IsBound: true }; } catch { return false; } })
            .ToList();
        if (lines.Count == 0) return;

        double z0 = level.Elevation + o.Elevation;
        var bounds = ProfileMath.BoundsOf(ProfileMath.Tessellate(o.Loops));
        double depth      = ProfileMath.DepthOf(bounds);
        double trimBottom = z0 + bounds.MinY;
        double trimTop    = z0 + bounds.MaxY;
        double minPiece   = Math.Max(o.Settings.MinPieceIn, 0.5) / 12.0;

        // Flatten every line to the trim plane, then chain by shared ends.
        var flat = new List<Curve>();
        var src  = new List<ElementId>();
        foreach (var ce in lines)
        {
            var c = Flatten(ce.GeometryCurve, z0);
            if (c == null || c.Length < minPiece)
            {
                plan.LinesSkipped++;
                plan.Notes.Add($"line {ce.Id}: too short or not a line/arc");
                continue;
            }
            flat.Add(c); src.Add(ce.Id);
        }

        foreach (var chain in CurveChainer.Chain(flat, 1.0 / 12 / 16))
        {
            // Vote per chain: + = the profile belongs on the RIGHT of travel
            // (a wall on the left, or casework on the right), − = on the left.
            double vote = 0;
            var hosts = new List<Wall?>();
            foreach (var c in chain.Curves)
            {
                var (wall, side) = NearestWall(doc, c, z0);
                hosts.Add(wall);
                if (wall != null)
                {
                    vote += side * c.Length;            // side > 0 = wall on the LEFT
                    continue;
                }
                var (cab, outward) = CrownPathBuilder.CaseworkAlong(doc, c);
                if (cab == null) continue;
                var tan  = WallTrimBuilder.TangentAt(c, true);
                var left = XYZ.BasisZ.CrossProduct(new XYZ(tan.X, tan.Y, 0)).Normalize();
                vote += (outward.DotProduct(left) >= 0 ? -1 : +1) * c.Length;
            }
            var curves = chain.Curves.ToList();
            var ids    = chain.Sources.Select(i => src[i]).ToList();
            if (vote > 0)
            {
                curves = curves.Select(c => c.CreateReversed()).Reverse().ToList();
                ids.Reverse();
                hosts.Reverse();
            }

            for (int i = 0; i < curves.Count; i++)
            {
                var run  = curves[i];
                var host = hosts[i];
                double L = run.Length;
                var gaps = o.CutOpenings && host != null
                    ? RoomTrimPlanner.GapsAlong(doc, run, new[] { host }, trimBottom, trimTop, o.Settings)
                    : new List<RoomTrimPlanner.InsertGap>();
                var template = new WallTrimRecord
                {
                    Mode           = o.Mode,
                    ProfileName    = o.ProfileName,
                    Loops          = o.Loops,
                    Path           = run,
                    LevelId        = level.Id,
                    LevelElevation = level.Elevation,
                    Elevation      = o.Elevation,
                    MaterialId     = o.MaterialId,
                    RoomId         = -1,
                    WallIds        = host != null ? new List<long> { host.Id.Value } : new List<long>(),
                    Depth          = depth,
                    SquareStart    = true,
                    SquareEnd      = true,
                };
                int before = plan.Pieces.Count;
                foreach (var (a, b) in RoomTrimPlanner.Subtract(L, gaps.Select(g => (g.a, g.b)).ToList(), minPiece))
                {
                    var piece = WallTrimBuilder.SubCurve(run, a / L, b / L, z0);
                    if (piece == null) continue;
                    var rec = template.Clone();
                    rec.Path = piece;
                    plan.Pieces.Add(rec);
                }
                if (plan.Pieces.Count > before)
                {
                    plan.UsedLineIds.Add(ids[i]);
                    plan.LinesUsed++;
                }
                else
                {
                    plan.LinesSkipped++;
                    plan.Notes.Add($"line {ids[i]}: all of it is a door or opening");
                }
            }
        }
    }

    /// <summary>
    /// The wall whose face this curve runs along (within its half width + 6"
    /// of the curve's midpoint, spanning the trim height) and which side of
    /// the curve it is on: +1 left of travel, −1 right.
    /// </summary>
    private static (Wall? wall, int side) NearestWall(Document doc, Curve c, double z)
    {
        var mid = c.Evaluate(0.5, true);
        var tan = c.ComputeDerivatives(0.5, true).BasisX;
        var left = XYZ.BasisZ.CrossProduct(new XYZ(tan.X, tan.Y, 0)).Normalize();

        var outline = new Outline(new XYZ(mid.X - 3, mid.Y - 3, z - 0.1), new XYZ(mid.X + 3, mid.Y + 3, z + 0.1));
        Wall? best = null; double bestGap = double.MaxValue; int bestSide = 0;
        foreach (var w in new FilteredElementCollector(doc).OfClass(typeof(Wall))
                     .WherePasses(new BoundingBoxIntersectsFilter(outline)).Cast<Wall>())
        {
            try
            {
                if (w.WallType?.Kind == WallKind.Curtain) continue;
                if (w.Location is not LocationCurve lc || lc.Curve == null) continue;
                var loc = lc.Curve;
                var proj = loc.Project(new XYZ(mid.X, mid.Y, loc.GetEndPoint(0).Z));
                if (proj == null) continue;
                var p = proj.XYZPoint;
                var d = new XYZ(p.X - mid.X, p.Y - mid.Y, 0);
                double half = w.Width / 2;
                double gap  = d.GetLength() - half;
                if (gap > 0.5 || gap >= bestGap) continue;
                bestGap = gap; best = w;
                bestSide = d.DotProduct(left) >= 0 ? 1 : -1;
            }
            catch { }
        }
        return (best, bestSide);
    }

    private static Curve? Flatten(Curve c, double z)
    {
        try
        {
            var a = c.GetEndPoint(0); var b = c.GetEndPoint(1);
            a = new XYZ(a.X, a.Y, z); b = new XYZ(b.X, b.Y, z);
            if (a.DistanceTo(b) < 1e-4) return null;
            if (c is Line) return Line.CreateBound(a, b);
            if (c is Arc)
            {
                var m = c.Evaluate(0.5, true);
                return Arc.Create(a, b, new XYZ(m.X, m.Y, z));
            }
            return Line.CreateBound(a, b);   // splines etc. → chord
        }
        catch { return null; }
    }

    // ---- 3. picked casework edges ---------------------------------------------

    private static void PlanEdges(Document doc, Level level, MoldingInputs o, MoldingPlan plan)
    {
        if (o.Edges.Count == 0) return;
        double z0 = level.Elevation + o.Elevation;
        var bounds = ProfileMath.BoundsOf(ProfileMath.Tessellate(o.Loops));
        double depth = ProfileMath.DepthOf(bounds);

        var crown = CrownPathBuilder.Build(doc, o.Edges, null, z0);
        plan.EdgesUsed    += crown.EdgesUsed;
        plan.EdgesSkipped += crown.EdgesSkipped;
        foreach (var w in crown.Warnings) plan.Notes.Add(w);

        foreach (var run in crown.Runs)
        {
            // The builder's Side says whether "away from the cabinet" sits on
            // the LEFT of the chained direction; the family wants it there.
            var curves = run.Path.ToList();
            if (run.Side < 0)
                curves = curves.Select(c => c.CreateReversed()).Reverse().ToList();

            foreach (var c in curves)
            {
                plan.Pieces.Add(new WallTrimRecord
                {
                    Mode           = o.Mode,
                    ProfileName    = o.ProfileName,
                    Loops          = o.Loops,
                    Path           = c,
                    LevelId        = level.Id,
                    LevelElevation = level.Elevation,
                    Elevation      = o.Elevation,
                    MaterialId     = o.MaterialId,
                    RoomId         = -1,
                    WallIds        = new List<long>(),
                    Depth          = depth,
                    SquareStart    = true,
                    SquareEnd      = true,
                });
            }
            // A closed loop of edges: close the last corner too.
            if (run.Closed && curves.Count > 1)
            {
                var last  = plan.Pieces[plan.Pieces.Count - 1];
                var first = plan.Pieces[plan.Pieces.Count - curves.Count];
                var sum = WallTrimBuilder.TangentAt(last.Path, false) + WallTrimBuilder.TangentAt(first.Path, true);
                if (sum.GetLength() >= 0.3)
                {
                    var n = sum.Normalize();
                    last.EndMiter = n;    last.SquareEnd = false;
                    first.StartMiter = n; first.SquareStart = false;
                    plan.Miters++;
                }
            }
        }
    }
}

/// <summary>Outcome of one Generate.</summary>
public sealed class MoldingResult
{
    public List<ElementId> Created  { get; } = new();
    public List<string>    Failures { get; } = new();
    public List<string>    Notes    { get; } = new();
    public double          TotalLength { get; set; }
    public bool            LinesDeleted { get; set; }
    public int             Runs     { get; set; }
    public string?         Kind     { get; set; }
}

public static class MoldingPlacer
{
    public const string TransactionName = "CT | Revit — Manual Trim";

    /// <summary>
    /// Place every planned piece as hosted sweeps (TrimSweeps) in ONE
    /// transaction; the sketch lines that produced pieces are deleted in the
    /// same transaction. Nothing is committed when no sweep could be placed.
    /// Call OUTSIDE any transaction.
    /// </summary>
    public static MoldingResult Place(Document doc, MoldingPlan plan, MoldingInputs o, ElementId profileId,
                                      TrimFamily.SweepPlacement sp, StringBuilder log)
    {
        var result = new MoldingResult();
        var r = TrimSweeps.Run(doc, new TrimSweepRequest
        {
            Pieces          = plan.Pieces,
            FinalLoops      = o.Loops,
            Placement       = sp,
            ProfileId       = profileId,
            MaterialId      = o.MaterialId,
            Mode            = o.Mode,
            TransactionName = TransactionName,
            AfterPlace      = (d, res) =>
            {
                // The drawn lines did their job (the sweeps have their own host
                // lines at the trim height); ones that produced nothing stay.
                var ids = plan.UsedLineIds.Where(id => d.GetElement(id) != null).ToList();
                if (ids.Count == 0) return;
                try { d.Delete(ids); result.LinesDeleted = true; }
                catch (Exception ex) { res.Notes.Add("the drawn lines could not be deleted: " + ex.Message); }
            },
        }, log);

        result.Created.AddRange(r.Sweeps);
        result.Failures.AddRange(r.Failures);
        result.Notes.AddRange(r.Notes);
        result.TotalLength = r.TotalLength;
        result.Runs        = r.Sweeps.Count;
        result.Kind        = r.Kind;
        if (r.Sweeps.Count == 0) result.LinesDeleted = false;
        return result;
    }
}
