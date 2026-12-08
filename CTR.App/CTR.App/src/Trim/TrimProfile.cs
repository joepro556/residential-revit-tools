// =============================================================================
// CTR.App — Wall Trim profile placement (2D math shared by UI + builder)
// =============================================================================
// A profile family is read in its own XY plane (ProfileReader, see
// Casework/CrownMoldingBuilder.cs). Before it is swept the user can flip,
// rotate, anchor and offset it; everything here is that 2D placement, done
// ONCE as an affine map so the WPF preview and the Revit sweep are guaranteed
// to show the same thing:
//
//   final = Offset ∘ Anchor ∘ Rotate(θ) ∘ Flip · raw
//
// Convention of the FINAL profile (what the preview shows, what the sweep
// consumes): X = out of the wall face into the room, Y = up; (0,0) sits on
// the wall face at the trim elevation. Depth (max X) is what the miter logic
// needs to know how far a piece must overshoot an outside corner.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.Trim;

public enum TrimMode { Base, Crown }

/// <summary>Which point of the profile lands on the wall face (X = 0).</summary>
public enum ProfileAnchorX { Back, Origin, Front }

/// <summary>Which point of the profile lands on the trim elevation (Y = 0).</summary>
public enum ProfileAnchorY { Bottom, Origin, Top }

/// <summary>User-adjustable placement of the raw profile.</summary>
public sealed class ProfilePlacement
{
    public double         RotationDeg { get; set; }
    public bool           FlipH       { get; set; }
    public bool           FlipV       { get; set; }
    public double         OffsetX     { get; set; }   // feet, + = into the room
    public double         OffsetY     { get; set; }   // feet, + = up
    public ProfileAnchorX AnchorX     { get; set; } = ProfileAnchorX.Back;
    public ProfileAnchorY AnchorY     { get; set; } = ProfileAnchorY.Bottom;

    public ProfilePlacement Clone() => (ProfilePlacement)MemberwiseClone();
}

/// <summary>2D affine map p' = M·p + t with M = [A B; C D].</summary>
public readonly record struct Affine2(double A, double B, double C, double D, double Tx, double Ty)
{
    public static readonly Affine2 Identity = new(1, 0, 0, 1, 0, 0);

    public (double x, double y) Apply(double x, double y) =>
        (A * x + B * y + Tx, C * x + D * y + Ty);

    public double Det => A * D - B * C;

    /// <summary>
    /// The same map as a Revit Transform acting in the XY plane. BasisZ is
    /// flipped along with a reflection so the 3D transform stays a proper
    /// rigid motion (curves lie at Z = 0, so it changes nothing visible).
    /// </summary>
    public Transform ToRevit()
    {
        var t = Transform.Identity;
        t.BasisX = new XYZ(A, C, 0);
        t.BasisY = new XYZ(B, D, 0);
        t.BasisZ = new XYZ(0, 0, Det < 0 ? -1 : 1);
        t.Origin = new XYZ(Tx, Ty, 0);
        return t;
    }
}

public readonly record struct Bounds2(double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width  => MaxX - MinX;
    public double Height => MaxY - MinY;
}

public static class ProfileMath
{
    /// <summary>Every loop as a closed 2D polyline (arcs tessellated) — for bounds and the preview.</summary>
    public static List<List<(double x, double y)>> Tessellate(IEnumerable<CurveLoop> loops)
    {
        var result = new List<List<(double, double)>>();
        foreach (var loop in loops)
        {
            var pts = new List<(double, double)>();
            foreach (var c in loop)
            {
                IList<XYZ> tess;
                try { tess = c.Tessellate(); } catch { tess = new[] { c.GetEndPoint(0), c.GetEndPoint(1) }; }
                for (int i = 0; i < tess.Count - 1; i++)
                    pts.Add((tess[i].X, tess[i].Y));
            }
            if (pts.Count >= 3) result.Add(pts);
        }
        return result;
    }

    public static Bounds2 BoundsOf(IEnumerable<IEnumerable<(double x, double y)>> polylines)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var pl in polylines)
        {
            foreach (var (x, y) in pl)
            {
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
            }
        }
        if (minX == double.MaxValue) return new Bounds2(0, 0, 0, 0);
        return new Bounds2(minX, minY, maxX, maxY);
    }

    /// <summary>
    /// The affine map for <paramref name="placement"/> over the raw profile
    /// <paramref name="rawPolylines"/> (needed for the anchor, which depends
    /// on the rotated/flipped extents).
    /// </summary>
    public static Affine2 Build(ProfilePlacement placement, IEnumerable<IEnumerable<(double x, double y)>> rawPolylines)
    {
        double fx = placement.FlipH ? -1 : 1;
        double fy = placement.FlipV ? -1 : 1;
        double rad = placement.RotationDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        // M = R(θ) · diag(fx, fy)
        double a = cos * fx, b = -sin * fy, c = sin * fx, d = cos * fy;
        var linear = new Affine2(a, b, c, d, 0, 0);

        var rotated = rawPolylines.Select(pl => pl.Select(p => linear.Apply(p.x, p.y)).ToList()).ToList();
        var bb = BoundsOf(rotated);

        double ax = placement.AnchorX switch
        {
            ProfileAnchorX.Back  => -bb.MinX,
            ProfileAnchorX.Front => -bb.MaxX,
            _                    => 0,
        };
        double ay = placement.AnchorY switch
        {
            ProfileAnchorY.Bottom => -bb.MinY,
            ProfileAnchorY.Top    => -bb.MaxY,
            _                     => 0,
        };
        return new Affine2(a, b, c, d, ax + placement.OffsetX, ay + placement.OffsetY);
    }

    /// <summary>Apply the map to real CurveLoops (arcs stay arcs).</summary>
    public static List<CurveLoop> TransformLoops(IEnumerable<CurveLoop> loops, Affine2 map)
    {
        var t = map.ToRevit();
        var result = new List<CurveLoop>();
        foreach (var loop in loops)
        {
            var curves = loop.Select(c => c.CreateTransformed(t)).ToList();
            // A reflection reverses the winding; Revit's CurveLoop.Create only
            // cares that the curves chain end to end, which they still do.
            result.Add(CurveLoop.Create(curves));
        }
        return result;
    }

    public static List<List<(double x, double y)>> TransformPolylines(
        IEnumerable<IEnumerable<(double x, double y)>> polylines, Affine2 map)
        => polylines.Select(pl => pl.Select(p => map.Apply(p.x, p.y)).ToList()).ToList();

    /// <summary>Extent of the final profile into the room (feet, ≥ 0).</summary>
    public static double DepthOf(Bounds2 finalBounds) => Math.Max(0, finalBounds.MaxX);
}
