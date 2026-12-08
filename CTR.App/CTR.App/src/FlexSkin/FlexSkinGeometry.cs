// =============================================================================
// CTR.App — Flex duct skin geometry (pure math, no Revit types)
// =============================================================================
// Builds the pleated skin that wraps a flex duct, and the plan plate that
// stands in for it in plan views, from a dense polyline of the duct's
// centreline:
//
//   STATIONS  the centreline resampled at a fixed spacing (a fraction of the
//             pleat pitch), inset a hair from both ends; every station carries
//             a tangent and a parallel-transported frame (no twist).
//   RADIUS    trough radius in the smooth collars at both ends, else
//             trough + height · (1 − cos(2π u / pitch)) / 2 — the pitch is
//             stretched so a whole number of pleats fits between the collars.
//   MESH      one ring of `Around` vertices per station, two triangles per
//             quad between rings, a fan cap at each end: a closed, consistently
//             outward-oriented triangle mesh (TessellatedShapeBuilder food).
//   PLATE     the plan representation. For every station the two points
//             ±(r − margin) along the HORIZONTAL perpendicular of the tangent,
//             1/4" below the centreline (within the ring plane) — inside the
//             ring, so the plate hides inside the skin in 3D and the duct's own
//             centre line draws over it in plan. Consecutive stations are grouped into
//             PLANAR pieces (greedy, tolerance) and each piece becomes one
//             planar polygon: in plan it draws only its outline, and as a solid
//             it hides whatever is under the duct. A horizontal run (any plan
//             curvature) is one piece; a straight sloped run is one piece; a
//             curved drop becomes a few. Offsets that fold back at a tight bend
//             are dropped on the inner side.
//
// Everything is in feet. Harness-tested outside Revit (no Revit types here).
// =============================================================================

using System;
using System.Collections.Generic;

namespace CTR.App.FlexSkin;

/// <summary>A small immutable vector so the geometry needs no RevitAPI.dll.</summary>
internal readonly struct V3
{
    public readonly double X, Y, Z;
    public V3(double x, double y, double z) { X = x; Y = y; Z = z; }

    public static readonly V3 Zero  = new(0, 0, 0);
    public static readonly V3 UnitX = new(1, 0, 0);
    public static readonly V3 UnitZ = new(0, 0, 1);

    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static V3 operator -(V3 a) => new(-a.X, -a.Y, -a.Z);
    public static V3 operator *(V3 a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    public static V3 operator *(double k, V3 a) => a * k;

    public double Dot(V3 b) => X * b.X + Y * b.Y + Z * b.Z;
    public V3 Cross(V3 b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public V3 Horizontal => new(X, Y, 0);

    /// <summary>Unit vector; a (near) zero vector comes back unchanged.</summary>
    public V3 Normalized()
    {
        double l = Length;
        return l < 1e-12 ? this : this * (1.0 / l);
    }

    public override string ToString() => $"({X:0.####}, {Y:0.####}, {Z:0.####})";
}

/// <summary>What a skin looks like, in feet.</summary>
internal sealed class FlexSkinSpec
{
    /// <summary>The flex duct's own radius (the skin wraps it).</summary>
    public double InnerRadius    { get; set; }
    /// <summary>Trough radius above the duct surface, so the duct is strictly inside.</summary>
    public double Clearance      { get; set; } = 1.0 / 32 / 12;
    /// <summary>Crest above trough.</summary>
    public double PleatHeight    { get; set; } = 3.0 / 8 / 12;
    /// <summary>Crest to crest.</summary>
    public double Pitch          { get; set; } = 1.0 / 12;
    /// <summary>Smooth length at each end (0 = pleats all the way).</summary>
    public double Collar         { get; set; } = 2.0 / 12;
    /// <summary>The skin stops this short of each duct end so caps never sit on a fitting face.</summary>
    public double EndInset       { get; set; } = 1.0 / 16 / 12;
    /// <summary>Facets around the duct.</summary>
    public int    Around         { get; set; } = 24;
    /// <summary>Rings per pleat along the duct.</summary>
    public int    PerPitch       { get; set; } = 6;
    public double PlateThickness { get; set; } = 1.0 / 32 / 12;
    /// <summary>How far a station may sit off its piece's plane before a new piece starts.</summary>
    public double PlateTolerance { get; set; } = 1.0 / 32 / 12;
    /// <summary>Pieces smaller than this (square feet) are dropped — a vertical drop seen in plan.</summary>
    public double PlateMinArea   { get; set; } = 0.25 / 144;
    /// <summary>Least distance from the plate edge to the skin surface.</summary>
    public double PlateMinMargin { get; set; } = 1.0 / 16 / 12;
    /// <summary>The plate sits this far below the centreline (in the ring plane), so the duct's own centre line draws over it.</summary>
    public double PlateDrop      { get; set; } = 1.0 / 4 / 12;

    public double TroughRadius => InnerRadius + Clearance;
}

internal sealed class FlexSkinStation
{
    public double S;
    public V3 Point, Tangent, Normal, Binormal;
    public double Radius;
}

internal sealed class FlexSkinMesh
{
    public List<V3>  Vertices  { get; } = new();
    /// <summary>Three indices per triangle, outward-facing.</summary>
    public List<int> Triangles { get; } = new();
    public int Stations { get; set; }
    public int TriangleCount => Triangles.Count / 3;
}

internal sealed class FlexSkinPlatePiece
{
    /// <summary>Planar closed polygon (no repeated closing point), in the piece's plane.</summary>
    public List<V3> Loop { get; set; } = new();
    /// <summary>Unit normal of that plane, Z up.</summary>
    public V3 Normal { get; set; }
    public int FirstStation { get; set; }
    public int LastStation  { get; set; }
}

internal static class FlexSkinGeometry
{
    private const double MinEdge = 1.0 / 16 / 12;

    // -------------------------------------------------------------------------
    // Stations
    // -------------------------------------------------------------------------

    /// <summary>
    /// Resample the centreline into stations: collar stations at both ends, then
    /// <c>pleats × PerPitch</c> evenly spaced stations through the pleated zone,
    /// each with its radius, tangent and a twist-free frame.
    /// </summary>
    public static List<FlexSkinStation> Stations(IReadOnlyList<V3> dense, FlexSkinSpec spec,
                                                 out int pleats, out double length)
    {
        pleats = 0; length = 0;
        var result = new List<FlexSkinStation>();

        var pts = new List<V3>(dense.Count);
        foreach (var p in dense)
            if (pts.Count == 0 || (p - pts[pts.Count - 1]).Length > 1e-9) pts.Add(p);
        if (pts.Count < 2) return result;

        var cum = new double[pts.Count];
        var dir = new V3[pts.Count - 1];
        for (int i = 1; i < pts.Count; i++)
        {
            var d = pts[i] - pts[i - 1];
            cum[i] = cum[i - 1] + d.Length;
            dir[i - 1] = d.Normalized();
        }
        length = cum[pts.Count - 1];
        if (length < 1e-6) return result;

        double inset   = Math.Max(0, Math.Min(spec.EndInset, length / 4));
        double usable  = length - 2 * inset;
        double collar  = Math.Max(0, Math.Min(spec.Collar, usable / 2));
        double pleated = usable - 2 * collar;
        double pitch   = Math.Max(spec.Pitch, 1.0 / 64 / 12);
        int perPitch   = Math.Max(3, spec.PerPitch);

        if (pleated >= pitch * 0.75)
        {
            pleats = Math.Max(1, (int)Math.Round(pleated / pitch));
            pitch  = pleated / pleats;
        }
        else
        {
            pleats = 0;
            collar = usable / 2;
            pleated = 0;
        }

        double ds = pitch / perPitch;
        double p0 = inset + collar;      // pleats start
        double p1 = p0 + pleated;        // pleats end

        var ss = new List<double>();
        int nc = collar > 1e-9 ? Math.Max(1, (int)Math.Ceiling(collar / ds)) : 0;
        for (int k = 0; k < nc; k++) ss.Add(inset + collar * k / nc);
        if (pleats > 0)
            for (int k = 0; k <= pleats * perPitch; k++) ss.Add(p0 + k * ds);
        else
            ss.Add(p0);
        for (int k = 1; k <= nc; k++) ss.Add(p1 + collar * k / nc);
        if (ss.Count < 2) { ss.Clear(); ss.Add(inset); ss.Add(length - inset); }

        double rt  = spec.TroughRadius;
        double amp = Math.Max(0, spec.PleatHeight);
        double lastS = double.NegativeInfinity;
        foreach (double s0 in ss)
        {
            double s = Math.Min(Math.Max(s0, 0), length);
            if (s - lastS < 1e-7) continue;
            lastS = s;
            var (p, t) = Sample(pts, cum, dir, s);
            double r = rt;
            if (pleats > 0 && s >= p0 - 1e-9 && s <= p1 + 1e-9)
                r = rt + amp * (1 - Math.Cos(2 * Math.PI * (s - p0) / pitch)) / 2;
            result.Add(new FlexSkinStation { S = s, Point = p, Tangent = t, Radius = r });
        }
        if (result.Count < 2) { result.Clear(); return result; }

        Frames(result);
        return result;
    }

    /// <summary>Point and (lightly smoothed) tangent at arc length <paramref name="s"/>.</summary>
    private static (V3 p, V3 t) Sample(List<V3> pts, double[] cum, V3[] dir, double s)
    {
        int lo = 0, hi = cum.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (cum[mid] <= s) lo = mid; else hi = mid;
        }
        double seg = cum[hi] - cum[lo];
        double f = seg > 1e-12 ? (s - cum[lo]) / seg : 0;
        f = Math.Min(Math.Max(f, 0), 1);
        var p = pts[lo] + (pts[hi] - pts[lo]) * f;

        var t = dir[lo] * 2;
        if (lo > 0) t += dir[lo - 1];
        if (lo + 1 < dir.Length) t += dir[lo + 1];
        t = t.Normalized();
        if (t.Length < 0.5) t = dir[lo];
        return (p, t);
    }

    /// <summary>Parallel transport: each normal is the previous one made perpendicular to the new tangent.</summary>
    private static void Frames(List<FlexSkinStation> st)
    {
        V3 n = V3.Zero;
        for (int i = 0; i < st.Count; i++)
        {
            var t = st[i].Tangent;
            if (i == 0 || n.Length < 1e-6)
            {
                n = Seed(t);
            }
            else
            {
                n -= t * n.Dot(t);
                n = n.Length < 1e-6 ? Seed(t) : n.Normalized();
            }
            st[i].Normal   = n;
            st[i].Binormal = t.Cross(n).Normalized();
        }
    }

    private static V3 Seed(V3 t)
    {
        var r = Math.Abs(t.Dot(V3.UnitZ)) < 0.9 ? V3.UnitZ : V3.UnitX;
        return (r - t * r.Dot(t)).Normalized();
    }

    // -------------------------------------------------------------------------
    // Mesh
    // -------------------------------------------------------------------------

    /// <summary>Closed outward-oriented triangle mesh: rings, quads as two triangles, fan caps.</summary>
    public static FlexSkinMesh BuildMesh(IReadOnlyList<FlexSkinStation> st, FlexSkinSpec spec)
    {
        var m = new FlexSkinMesh { Stations = st.Count };
        int a = Math.Max(6, spec.Around);
        int s = st.Count;
        if (s < 2) return m;

        for (int i = 0; i < s; i++)
        {
            var o = st[i];
            for (int k = 0; k < a; k++)
            {
                double th = 2 * Math.PI * k / a;
                m.Vertices.Add(o.Point + (o.Normal * Math.Cos(th) + o.Binormal * Math.Sin(th)) * o.Radius);
            }
        }

        int Idx(int i, int k) => i * a + (k % a);

        // Ring i → ring i+1. Vertex order around a ring is counter-clockwise
        // about the tangent (N → B), so (θ, s) order faces outward.
        for (int i = 0; i + 1 < s; i++)
        {
            for (int k = 0; k < a; k++)
            {
                int v00 = Idx(i, k), v01 = Idx(i, k + 1), v10 = Idx(i + 1, k), v11 = Idx(i + 1, k + 1);
                m.Triangles.Add(v00); m.Triangles.Add(v01); m.Triangles.Add(v11);
                m.Triangles.Add(v00); m.Triangles.Add(v11); m.Triangles.Add(v10);
            }
        }

        // Caps: the start cap faces −T, the end cap +T.
        int c0 = m.Vertices.Count; m.Vertices.Add(st[0].Point);
        int c1 = m.Vertices.Count; m.Vertices.Add(st[s - 1].Point);
        for (int k = 0; k < a; k++)
        {
            m.Triangles.Add(c0); m.Triangles.Add(Idx(0, k + 1)); m.Triangles.Add(Idx(0, k));
            m.Triangles.Add(c1); m.Triangles.Add(Idx(s - 1, k)); m.Triangles.Add(Idx(s - 1, k + 1));
        }
        return m;
    }

    // -------------------------------------------------------------------------
    // Plan plate
    // -------------------------------------------------------------------------

    /// <summary>
    /// Planar pieces of the plan plate. <paramref name="dropped"/> counts edge
    /// points thrown away because they folded back at a tight bend (or landed
    /// on top of their neighbour).
    /// </summary>
    public static List<FlexSkinPlatePiece> BuildPlate(IReadOnlyList<FlexSkinStation> st, FlexSkinSpec spec,
                                                      out int dropped)
    {
        dropped = 0;
        var pieces = new List<FlexSkinPlatePiece>();
        int n = st.Count;
        if (n < 2) return pieces;

        // Horizontal perpendicular at every station; a vertical stretch borrows
        // its neighbours' so the plate stays continuous through a drop.
        var h = new V3[n];
        var has = new bool[n];
        for (int i = 0; i < n; i++)
        {
            var t = st[i].Tangent;
            var hx = new V3(-t.Y, t.X, 0);
            if (hx.Length > 1e-6) { h[i] = hx.Normalized(); has[i] = true; }
        }
        bool any = false;
        foreach (bool b in has) any |= b;
        if (!any) return pieces;                           // a vertical duct has no plan plate
        for (int i = 1; i < n; i++) if (!has[i] && has[i - 1]) { h[i] = h[i - 1]; has[i] = true; }
        for (int i = n - 2; i >= 0; i--) if (!has[i] && has[i + 1]) { h[i] = h[i + 1]; has[i] = true; }
        for (int i = 1; i < n; i++) if (h[i].Dot(h[i - 1]) < 0) h[i] = -h[i];

        int around = Math.Max(6, spec.Around);
        double inscribed = 1 - Math.Cos(Math.PI / around);
        double drop = Math.Max(0, spec.PlateDrop);
        var left  = new V3?[n];
        var right = new V3?[n];
        for (int i = 0; i < n; i++)
        {
            double r = st[i].Radius;
            if (r <= drop) continue;
            // "Down" within the ring plane (perpendicular to the tangent and to h),
            // so the dropped centre keeps this station's radius; the half-width is
            // the chord of the ring at that depth.
            var d = h[i].Cross(st[i].Tangent).Normalized();
            if (d.Z > 0) d = -d;
            double half = Math.Sqrt(r * r - drop * drop);
            double m = Math.Max(spec.PlateMinMargin, r * inscribed + 1.0 / 64 / 12);
            double w = half - m;
            if (w <= 1e-6) continue;
            var c = st[i].Point + d * drop;
            left[i]  = c + h[i] * w;
            right[i] = c - h[i] * w;
        }
        dropped += CleanFolds(st, left);
        dropped += CleanFolds(st, right);

        int start = NextStation(left, right, 0);
        while (start >= 0 && start < n - 1)
        {
            int best = -1;
            V3 bestN = V3.UnitZ;
            var anchor = Anchor(st, left, right, start);
            for (int j = start + 1; j < n; j++)
            {
                if (left[j] == null && right[j] == null) continue;
                var nrm = PlaneNormal(st, left, right, start, j);
                if (best >= 0 && !Planar(left, right, start, j, anchor, nrm, spec.PlateTolerance)) break;
                best = j;
                bestN = nrm;
            }
            if (best < 0) break;

            var loop = BuildLoop(left, right, start, best, anchor, bestN);
            if (loop.Count >= 3 && Area(loop) >= spec.PlateMinArea)
                pieces.Add(new FlexSkinPlatePiece { Loop = loop, Normal = bestN, FirstStation = start, LastStation = best });
            start = best;
        }
        return pieces;
    }

    private static int CleanFolds(IReadOnlyList<FlexSkinStation> st, V3?[] side)
    {
        int dropped = 0;
        V3? last = null;
        for (int i = 0; i < side.Length; i++)
        {
            if (side[i] is not V3 p) continue;
            if (last is V3 q)
            {
                var d = p - q;
                var txy = st[i].Tangent.Horizontal;
                if (d.Length < MinEdge || (txy.Length > 1e-6 && d.Dot(txy) <= 0))
                {
                    side[i] = null;
                    dropped++;
                    continue;
                }
            }
            last = p;
        }
        return dropped;
    }

    private static int NextStation(V3?[] left, V3?[] right, int from)
    {
        for (int i = from; i < left.Length; i++)
            if (left[i] != null || right[i] != null) return i;
        return -1;
    }

    private static V3 Anchor(IReadOnlyList<FlexSkinStation> st, V3?[] left, V3?[] right, int i)
        => left[i] ?? right[i] ?? st[i].Point;

    /// <summary>Plane through the first station's edge points and the last station's middle, Z up.</summary>
    private static V3 PlaneNormal(IReadOnlyList<FlexSkinStation> st, V3?[] left, V3?[] right, int s, int j)
    {
        var a = left[s]  ?? st[s].Point;
        var b = right[s] ?? st[s].Point;
        V3 c = left[j] != null && right[j] != null
            ? (left[j]!.Value + right[j]!.Value) * 0.5
            : left[j] ?? right[j] ?? st[j].Point;

        var ab = b - a;
        if (ab.Length < 1e-9) ab = (right[j] ?? st[j].Point) - (left[j] ?? st[j].Point);
        var nrm = ab.Cross(c - a);
        if (nrm.Length < 1e-9) nrm = ab.Cross(st[j].Tangent);
        if (nrm.Length < 1e-9) nrm = V3.UnitZ;
        nrm = nrm.Normalized();
        return nrm.Z < 0 ? -nrm : nrm;
    }

    private static bool Planar(V3?[] left, V3?[] right, int s, int j, V3 anchor, V3 nrm, double tol)
    {
        for (int k = s; k <= j; k++)
        {
            if (left[k]  is V3 l && Math.Abs((l - anchor).Dot(nrm)) > tol) return false;
            if (right[k] is V3 r && Math.Abs((r - anchor).Dot(nrm)) > tol) return false;
        }
        return true;
    }

    private static List<V3> BuildLoop(V3?[] left, V3?[] right, int s, int j, V3 anchor, V3 nrm)
    {
        var loop = new List<V3>();
        for (int k = s; k <= j; k++) if (left[k]  is V3 l) Push(loop, Project(l, anchor, nrm));
        for (int k = j; k >= s; k--) if (right[k] is V3 r) Push(loop, Project(r, anchor, nrm));
        while (loop.Count > 1 && (loop[loop.Count - 1] - loop[0]).Length < MinEdge) loop.RemoveAt(loop.Count - 1);
        return loop;
    }

    private static void Push(List<V3> loop, V3 p)
    {
        if (loop.Count == 0 || (p - loop[loop.Count - 1]).Length >= MinEdge) loop.Add(p);
    }

    private static V3 Project(V3 p, V3 anchor, V3 nrm) => p - nrm * (p - anchor).Dot(nrm);

    /// <summary>Area of a planar polygon (fan of cross products — right for concave outlines too).</summary>
    public static double Area(IReadOnlyList<V3> loop)
    {
        if (loop.Count < 3) return 0;
        var o = loop[0];
        var sum = V3.Zero;
        for (int i = 1; i + 1 < loop.Count; i++)
            sum += (loop[i] - o).Cross(loop[i + 1] - o);
        return 0.5 * sum.Length;
    }
}
