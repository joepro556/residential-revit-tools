// =============================================================================
// CTR.App — Plan Geometry Helpers (Common Library)
// =============================================================================
// Reusable, feature-agnostic geometry math for plan-view tools: flatten a
// vector to the plan plane, the in-plane perpendicular ("across") direction,
// parallel / perpendicular tests with an angular tolerance, projection of a
// point onto an axis, and a bounding-box union over elements in a view.
//
// Pulled out of the Auto Dimensions engine so the math has one home and can be
// reused by any other plan-oriented tool (the dimension engine is the first
// caller). All distances are Revit internal units (feet).
// =============================================================================

using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace CTR.App.Common;

public static class PlanGeometry
{
    /// <summary>
    /// Exterior-pointing normal of a wall (chord-based for arcs), or null for
    /// a wall without a location curve. Moved from the retired Framing
    /// extractor (2026-09-27) — Auto Dimensions is the remaining caller.
    /// </summary>
    public static XYZ? WallNormal(Wall wall)
    {
        if (wall.Location is not LocationCurve loc) return null;
        bool flipped = wall.Flipped;

        if (loc.Curve is Line)
            return flipped ? -wall.Orientation : wall.Orientation;

        var chordDir = (loc.Curve.GetEndPoint(1) - loc.Curve.GetEndPoint(0)).Normalize();
        var perp     = XYZ.BasisZ.CrossProduct(chordDir);
        return flipped ? -perp : perp;
    }

    /// <summary>sin of the default angular tolerance (2°) — used for parallel
    /// / perpendicular tests on nearly-orthogonal building geometry.</summary>
    public const double AngularTolSin = 0.0349; // sin(2°)

    /// <summary>cos(45°). A reference whose normal·axis exceeds this reads
    /// acceptably on a dimension line running along <c>axis</c>.</summary>
    public const double ParallelThreshold = 0.7071;

    /// <summary>Project a vector onto the plan (XY) plane — drops Z.</summary>
    public static XYZ Flatten(XYZ v) => new XYZ(v.X, v.Y, 0.0);

    /// <summary>
    /// Plan-projected unit direction of <paramref name="v"/>, or null when its
    /// XY part is degenerate (e.g. a vertical vector).
    /// </summary>
    public static XYZ? FlattenDir(XYZ v)
    {
        var flat = Flatten(v);
        return flat.GetLength() < 1e-9 ? null : flat.Normalize();
    }

    /// <summary>
    /// The in-plane "across" direction for a run direction: Z × dir, normalized.
    /// For a wall/grid this is the direction its position varies along — the
    /// effective normal of its dimension witness.
    /// </summary>
    public static XYZ? AcrossDir(XYZ runDir)
    {
        var d = FlattenDir(runDir);
        if (d == null) return null;
        var across = XYZ.BasisZ.CrossProduct(d);
        return across.GetLength() < 1e-9 ? null : across.Normalize();
    }

    /// <summary>Signed coordinate of a point projected onto a unit axis.</summary>
    public static double Coord(XYZ pt, XYZ unitAxis) => pt.DotProduct(unitAxis);

    /// <summary>True when two (not necessarily unit) vectors are parallel within
    /// <paramref name="sinTol"/> (compares the normalized cross-product length).</summary>
    public static bool IsParallel(XYZ a, XYZ b, double sinTol = AngularTolSin)
    {
        double la = a.GetLength(), lb = b.GetLength();
        if (la < 1e-9 || lb < 1e-9) return false;
        return a.CrossProduct(b).GetLength() / (la * lb) < sinTol;
    }

    /// <summary>True when two vectors are perpendicular within
    /// <paramref name="sinTol"/> (compares the normalized dot-product).</summary>
    public static bool IsPerpendicular(XYZ a, XYZ b, double sinTol = AngularTolSin)
    {
        double la = a.GetLength(), lb = b.GetLength();
        if (la < 1e-9 || lb < 1e-9) return false;
        return System.Math.Abs(a.DotProduct(b)) / (la * lb) < sinTol;
    }

    /// <summary>
    /// Component-wise union of two axis-aligned bounding boxes (identity
    /// transform assumed — corners already in world).
    /// </summary>
    public static BoundingBoxXYZ Union(BoundingBoxXYZ a, BoundingBoxXYZ b)
    {
        var min = new XYZ(
            System.Math.Min(a.Min.X, b.Min.X),
            System.Math.Min(a.Min.Y, b.Min.Y),
            System.Math.Min(a.Min.Z, b.Min.Z));
        var max = new XYZ(
            System.Math.Max(a.Max.X, b.Max.X),
            System.Math.Max(a.Max.Y, b.Max.Y),
            System.Math.Max(a.Max.Z, b.Max.Z));
        return new BoundingBoxXYZ { Min = min, Max = max };
    }

    /// <summary>
    /// Union of the view-specific bounding boxes of <paramref name="elements"/>,
    /// with each box's transform applied so corners are in world coordinates.
    /// Returns null when no element yields a box.
    /// </summary>
    public static BoundingBoxXYZ? UnionBoundingBox(IEnumerable<Element> elements, View view)
    {
        BoundingBoxXYZ? acc = null;
        foreach (var e in elements)
        {
            var bb = e.get_BoundingBox(view) ?? e.get_BoundingBox(null);
            if (bb == null) continue;

            var world = ToWorldAabb(bb);
            acc = acc == null ? world : Union(acc, world);
        }
        return acc;
    }

    /// <summary>
    /// Convert a (possibly transformed) bounding box into a world-axis-aligned
    /// box by transforming its 8 corners and taking the min/max.
    /// </summary>
    private static BoundingBoxXYZ ToWorldAabb(BoundingBoxXYZ bb)
    {
        var t = bb.Transform;
        if (t == null || t.IsIdentity)
            return new BoundingBoxXYZ { Min = bb.Min, Max = bb.Max };

        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        for (int i = 0; i < 8; i++)
        {
            var local = new XYZ(
                (i & 1) == 0 ? bb.Min.X : bb.Max.X,
                (i & 2) == 0 ? bb.Min.Y : bb.Max.Y,
                (i & 4) == 0 ? bb.Min.Z : bb.Max.Z);
            var w = t.OfPoint(local);
            minX = System.Math.Min(minX, w.X); maxX = System.Math.Max(maxX, w.X);
            minY = System.Math.Min(minY, w.Y); maxY = System.Math.Max(maxY, w.Y);
            minZ = System.Math.Min(minZ, w.Z); maxZ = System.Math.Max(maxZ, w.Z);
        }
        return new BoundingBoxXYZ
        {
            Min = new XYZ(minX, minY, minZ),
            Max = new XYZ(maxX, maxY, maxZ),
        };
    }
}
