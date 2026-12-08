// =============================================================================
// CTR.App — Facade Wall Pair Finder
// =============================================================================
// Geometry-only detection of "facade pairs": a finish/veneer wall placed
// face-to-face against the structural wall it skins. A pair qualifies when:
//
//   • both walls are Basic walls with a location curve (curtain / stacked
//     walls are skipped — they can't be joined meaningfully);
//   • their location curves are parallel lines (or concentric arcs) in plan;
//   • their nearest faces touch: centerline distance ≈ half-width sum, with a
//     small air-gap tolerance and a bounded overlap allowance;
//   • they actually run side-by-side (longitudinal overlap ≥ MinRunOverlap,
//     so walls that merely meet at a corner don't pair);
//   • they overlap vertically (bounding-box Z ranges intersect).
//
// The pair is returned host-first: the wall carrying more hosted inserts
// (doors/windows) is treated as the host, falling back to the thicker wall.
// Join order matters only for which wall wins the overlap cut — inserts cut
// through both walls regardless — but host-first keeps the geometry sane
// when the walls interpenetrate slightly.
//
// This is deliberately UI-free so future facade-cleanup stages (opening
// fallbacks, sweep trimming, …) can reuse the same pairing.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.Facade;

public static class FacadeWallPairFinder
{
    // ---- Tolerances (feet) --------------------------------------------------

    /// <summary>Max air gap between the facing wall faces. Walls modelled
    /// "right next to" each other land at 0; this absorbs small imprecision.
    /// Note Revit itself won't cut openings across a real air gap — join
    /// succeeds but the void may not reach — so this stays tight.</summary>
    private const double MaxFaceGap = 1.0 / 24.0;            // 1/2"

    /// <summary>Walls must run side-by-side at least this far to pair —
    /// filters out collinear/parallel walls that only meet end-to-end at a
    /// corner.</summary>
    private const double MinRunOverlap = 0.5;

    /// <summary>Minimum vertical (Z) bounding-box overlap.</summary>
    private const double MinVertOverlap = 0.1;

    /// <summary>Parallelism tolerance — |cross product| of unit directions,
    /// ≈ sin of the allowed angle (~1°).</summary>
    private const double ParallelTol = 0.017;

    /// <summary>Concentricity tolerance for arc walls' centers.</summary>
    private const double ArcCenterTol = 0.01;

    /// <summary>A candidate this tool can pair: a Basic wall driven by a
    /// location curve.</summary>
    public static bool IsJoinableWall(Wall w) =>
        w.WallType?.Kind == WallKind.Basic && w.Location is LocationCurve;

    /// <summary>Wall type function is Exterior (the auto-scan filter).</summary>
    public static bool IsExteriorFunction(Wall w)
    {
        var p = w.WallType?.get_Parameter(BuiltInParameter.FUNCTION_PARAM);
        return p != null && (WallFunction)p.AsInteger() == WallFunction.Exterior;
    }

    /// <summary>
    /// Find all face-adjacent pairs between <paramref name="candidates"/> and
    /// <paramref name="allWalls"/>. With <paramref name="requireExterior"/>
    /// (the whole-model auto-scan) at least one wall of a pair must have an
    /// Exterior-function type, so interior double walls are left alone; a
    /// user-selected candidate set skips that filter. Each pair is returned
    /// once, host wall first.
    /// </summary>
    public static List<(Wall Host, Wall Finish)> FindPairs(
        IReadOnlyList<Wall> candidates,
        IReadOnlyList<Wall> allWalls,
        bool requireExterior)
    {
        var pairs = new List<(Wall, Wall)>();
        var seen  = new HashSet<(long, long)>();

        foreach (var a in candidates)
        {
            foreach (var b in allWalls)
            {
                if (b.Id == a.Id) continue;

                var key = a.Id.Value < b.Id.Value
                    ? (a.Id.Value, b.Id.Value)
                    : (b.Id.Value, a.Id.Value);
                if (seen.Contains(key)) continue;

                if (requireExterior && !IsExteriorFunction(a) && !IsExteriorFunction(b))
                    continue;

                if (!AreFaceAdjacent(a, b)) continue;

                seen.Add(key);
                pairs.Add(OrderHostFirst(a, b));
            }
        }
        return pairs;
    }

    // -------------------------------------------------------------------------
    // Adjacency tests
    // -------------------------------------------------------------------------

    /// <summary>
    /// True when the two walls sit face-to-face (parallel lines or concentric
    /// arcs in plan, nearest faces touching, running side-by-side with
    /// overlapping heights) — the geometric condition under which inserts in
    /// one cut the other once joined. Public so Bake Openings can restrict a
    /// wall's joined partners to the ones whose inserts can actually cut it.
    /// </summary>
    public static bool AreFaceAdjacent(Wall a, Wall b)
    {
        if (!VerticalRangesOverlap(a, b)) return false;

        var ca = (a.Location as LocationCurve)?.Curve;
        var cb = (b.Location as LocationCurve)?.Curve;

        return (ca, cb) switch
        {
            (Line la, Line lb) => LinesFaceAdjacent(a, la, b, lb),
            (Arc  aa, Arc  ab) => ArcsFaceAdjacent(a, aa, b, ab),
            _                  => false,
        };
    }

    private static bool LinesFaceAdjacent(Wall wa, Line la, Wall wb, Line lb)
    {
        var da = FlatUnit(la.Direction);
        var db = FlatUnit(lb.Direction);
        if (da == null || db == null) return false;
        if (da.CrossProduct(db).GetLength() > ParallelTol) return false;

        // Perpendicular centerline-to-centerline distance in plan.
        var origin = la.GetEndPoint(0);
        var v      = Flat(lb.GetEndPoint(0) - origin);
        double along = v.DotProduct(da);
        double dist  = (v - along * da).GetLength();

        if (!FaceGapOk(dist, wa, wb)) return false;

        // Longitudinal overlap: both segments projected onto da from origin.
        double a0 = 0;
        double a1 = Flat(la.GetEndPoint(1) - origin).DotProduct(da);
        double b0 = along;
        double b1 = Flat(lb.GetEndPoint(1) - origin).DotProduct(da);

        double overlap = Math.Min(Math.Max(a0, a1), Math.Max(b0, b1))
                       - Math.Max(Math.Min(a0, a1), Math.Min(b0, b1));
        return overlap >= MinRunOverlap;
    }

    private static bool ArcsFaceAdjacent(Wall wa, Arc aa, Wall wb, Arc ab)
    {
        // Concentric in plan?
        if (Flat(aa.Center - ab.Center).GetLength() > ArcCenterTol) return false;

        // Radial face gap.
        if (!FaceGapOk(Math.Abs(aa.Radius - ab.Radius), wa, wb)) return false;

        // Angular overlap — approximated by plan bounding-box intersection,
        // which is safe once concentricity + radius have matched.
        var ba = wa.get_BoundingBox(null);
        var bb = wb.get_BoundingBox(null);
        if (ba == null || bb == null) return false;
        return ba.Min.X <= bb.Max.X + MinRunOverlap && bb.Min.X <= ba.Max.X + MinRunOverlap
            && ba.Min.Y <= bb.Max.Y + MinRunOverlap && bb.Min.Y <= ba.Max.Y + MinRunOverlap;
    }

    /// <summary>Face gap from centerline distance: touching faces give ~0.
    /// Accepts up to MaxFaceGap of air, and up to 90% of the thinner wall of
    /// interpenetration — beyond that the walls are effectively concentric
    /// (drawn on the same line), which is not a facade pair.</summary>
    private static bool FaceGapOk(double centerDist, Wall a, Wall b)
    {
        double faceGap = centerDist - (a.Width + b.Width) / 2.0;
        return faceGap <= MaxFaceGap
            && faceGap >= -0.9 * Math.Min(a.Width, b.Width);
    }

    private static bool VerticalRangesOverlap(Wall a, Wall b)
    {
        var ba = a.get_BoundingBox(null);
        var bb = b.get_BoundingBox(null);
        if (ba == null || bb == null) return false;
        return Math.Min(ba.Max.Z, bb.Max.Z) - Math.Max(ba.Min.Z, bb.Min.Z) >= MinVertOverlap;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static (Wall, Wall) OrderHostFirst(Wall a, Wall b)
    {
        int ia = InsertCount(a);
        int ib = InsertCount(b);
        if (ia != ib) return ia > ib ? (a, b) : (b, a);
        return a.Width >= b.Width ? (a, b) : (b, a);
    }

    private static int InsertCount(Wall w)
    {
        try { return w.FindInserts(true, false, false, false).Count; }
        catch { return 0; }
    }

    /// <summary>Project to the XY plane.</summary>
    private static XYZ Flat(XYZ v) => new(v.X, v.Y, 0);

    /// <summary>Project to the XY plane and normalize; null for (near-)vertical.</summary>
    private static XYZ? FlatUnit(XYZ v)
    {
        var f = Flat(v);
        double len = f.GetLength();
        return len < 1e-9 ? null : f / len;
    }
}
