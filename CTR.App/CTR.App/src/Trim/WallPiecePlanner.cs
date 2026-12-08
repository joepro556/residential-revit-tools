// =============================================================================
// CTR.App — Single-wall trim planner (Manual Trim: Pick Walls)
// =============================================================================
// The room-less path: one wall, one side, no room needed — for the piece the
// room pass missed (an unbounded closet, a wall with no room, a piece that
// was deleted). The run is the wall's location curve offset to the chosen
// side by half its width, oriented so that side is on the LEFT (the
// builder's convention), clipped to the extent of the wall's side face on
// that side when Revit serves one (HostObjectUtils.GetSideFaces — so a wall
// joined into a perpendicular wall stops at that wall's face, not at its own
// location-line end), with the same door / opening gaps as the room planner.
// Ends come out square; WallTrimBuilder.JoinToNeighbours then miters them
// into any existing trim they meet.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.Trim;

public sealed class WallPieceOptions
{
    public TrimMode         Mode        { get; init; } = TrimMode.Base;
    public double           Elevation   { get; init; }
    public List<CurveLoop>  Loops       { get; init; } = new();
    public string           ProfileName { get; init; } = "";
    public ElementId        MaterialId  { get; init; } = ElementId.InvalidElementId;
    public bool             CutOpenings { get; init; } = true;
    /// <summary>Run through jamb-less openings (reveal pieces) instead of stopping at them.</summary>
    public bool             WrapOpenings { get; init; } = true;
    /// <summary>Openings that already have reveal pieces in the model (pre-seed; the planner adds its own).</summary>
    public HashSet<ElementId> WrappedOpenings { get; init; } = new();
    public WallTrimSettings Settings    { get; init; } = new();
}

public static class WallPiecePlanner
{
    /// <summary>
    /// Trim records for <paramref name="wall"/> on the side of
    /// <paramref name="sidePoint"/>, at <paramref name="level"/> +
    /// options.Elevation. Empty with a note when nothing can be planned.
    /// </summary>
    public static List<WallTrimRecord> PiecesForWall(Document doc, Wall wall, XYZ sidePoint, Level level,
                                                     WallPieceOptions o, out string? note)
    {
        note = null;
        var result = new List<WallTrimRecord>();

        if (wall.Location is not LocationCurve lc || lc.Curve == null)
        {
            note = "the wall has no location curve";
            return result;
        }
        var loc = lc.Curve;

        double halfW = 0;
        try { halfW = wall.Width / 2; } catch { }

        // Which side: the side point relative to the location curve.
        XYZ toSide;
        try
        {
            var proj = loc.Project(new XYZ(sidePoint.X, sidePoint.Y, loc.GetEndPoint(0).Z));
            toSide = proj == null ? XYZ.Zero
                   : new XYZ(sidePoint.X - proj.XYZPoint.X, sidePoint.Y - proj.XYZPoint.Y, 0);
        }
        catch { toSide = XYZ.Zero; }
        if (toSide.GetLength() < 1e-6)
        {
            try { toSide = new XYZ(wall.Orientation.X, wall.Orientation.Y, 0); } catch { }
        }
        if (toSide.GetLength() < 1e-6)
        {
            note = "could not tell which side of the wall was meant";
            return result;
        }
        toSide = toSide.Normalize();

        // The face line on that side, room (side) on the LEFT of travel.
        var face = OffsetToward(loc, halfW, toSide);
        if (face == null)
        {
            note = "could not offset the wall's location line to its face";
            return result;
        }
        var tMid = MidTangent(face);
        if (XYZ.BasisZ.CrossProduct(tMid).DotProduct(toSide) < 0)
            face = face.CreateReversed();

        // Clip to the side face's real extent (join clean-ups) — straight walls only.
        double L = face.Length;
        double s0 = 0, s1 = L;
        if (face is Line)
        {
            var ext = SideFaceExtent(wall, face, toSide);
            if (ext != null)
            {
                s0 = Math.Max(0, ext.Value.min);
                s1 = Math.Min(L, ext.Value.max);
            }
        }
        double minPiece = Math.Max(o.Settings.MinPieceIn, 0.5) / 12.0;
        if (s1 - s0 < minPiece)
        {
            note = "the wall face on that side is too short to trim";
            return result;
        }

        double z0 = level.Elevation + o.Elevation;
        var run = WallTrimBuilder.SubCurve(face, s0 / L, s1 / L, z0);
        if (run == null)
        {
            note = "the wall face on that side is too short to trim";
            return result;
        }

        var bounds = ProfileMath.BoundsOf(ProfileMath.Tessellate(o.Loops));
        double depth = ProfileMath.DepthOf(bounds);
        double trimBottom = z0 + bounds.MinY;
        double trimTop    = z0 + bounds.MaxY;

        var gaps = o.CutOpenings
            ? RoomTrimPlanner.GapsAlong(doc, run, new[] { wall }, trimBottom, trimTop, o.Settings)
            : new List<RoomTrimPlanner.InsertGap>();
        double runLen = run.Length;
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
            WallIds        = new List<long> { wall.Id.Value },
            Depth          = depth,
            SquareStart    = true,
            SquareEnd      = true,
        };
        foreach (var (a, b) in RoomTrimPlanner.Subtract(runLen, gaps.Select(g => (g.a, g.b)).ToList(), minPiece))
        {
            var piece = WallTrimBuilder.SubCurve(run, a / runLen, b / runLen, z0);
            if (piece == null) continue;
            var rec = template.Clone();
            rec.Path = piece;
            result.Add(rec);
        }
        if (o.WrapOpenings)
            result.AddRange(RoomTrimPlanner.WrapPieces(run, gaps, z0, template, o.WrappedOpenings));
        RoomTrimPlanner.MiterFreshEnds(result);

        if (result.Count == 0) note = "every part of that wall face is an opening";
        return result;
    }

    private static XYZ MidTangent(Curve c)
    {
        try
        {
            var d = c.ComputeDerivatives(0.5, true).BasisX;
            var t = new XYZ(d.X, d.Y, 0);
            if (t.GetLength() > 1e-9) return t.Normalize();
        }
        catch { }
        return WallTrimBuilder.TangentAt(c, true);
    }

    /// <summary>Offset the curve by <paramref name="dist"/> onto the side <paramref name="toSide"/> points to.</summary>
    private static Curve? OffsetToward(Curve loc, double dist, XYZ toSide)
    {
        if (dist < 1e-6) return loc;
        try
        {
            var a = loc.CreateOffset(dist, XYZ.BasisZ);
            var b = loc.CreateOffset(-dist, XYZ.BasisZ);
            var mid = loc.Evaluate(0.5, true);
            var want = mid + toSide * dist;
            double da = a.Evaluate(0.5, true).DistanceTo(want);
            double db = b.Evaluate(0.5, true).DistanceTo(want);
            return da <= db ? a : b;
        }
        catch
        {
            if (loc is not Line) return null;
            // Manual offset for a line.
            var p0 = loc.GetEndPoint(0); var p1 = loc.GetEndPoint(1);
            var t  = (p1 - p0).Normalize();
            var n  = XYZ.BasisZ.CrossProduct(t);
            if (n.DotProduct(toSide) < 0) n = -n;
            return Line.CreateBound(p0 + n * dist, p1 + n * dist);
        }
    }

    /// <summary>
    /// Extent of the wall's side face on the given side, as distances along
    /// <paramref name="face"/> from its start. Null when Revit serves no side
    /// face for this wall (GetSideFaces is empty for some walls).
    /// </summary>
    private static (double min, double max)? SideFaceExtent(Wall wall, Curve face, XYZ toSide)
    {
        var t  = WallTrimBuilder.TangentAt(face, atStart: true);
        var p0 = face.GetEndPoint(0);

        bool exterior = true;
        try { exterior = wall.Orientation.DotProduct(toSide) > 0; } catch { }

        IList<Reference> refs;
        try { refs = HostObjectUtils.GetSideFaces(wall, exterior ? ShellLayerType.Exterior : ShellLayerType.Interior); }
        catch { return null; }
        if (refs == null || refs.Count == 0) return null;

        double min = double.MaxValue, max = double.MinValue;
        foreach (var r in refs)
        {
            Face? f = null;
            try { f = wall.GetGeometryObjectFromReference(r) as Face; } catch { }
            if (f == null) continue;
            try
            {
                foreach (EdgeArray loop in f.EdgeLoops)
                {
                    foreach (Edge e in loop)
                    {
                        foreach (var p in e.Tessellate())
                        {
                            double s = (p.X - p0.X) * t.X + (p.Y - p0.Y) * t.Y;
                            if (s < min) min = s;
                            if (s > max) max = s;
                        }
                    }
                }
            }
            catch { }
        }
        return min == double.MaxValue ? null : (min, max);
    }
}
