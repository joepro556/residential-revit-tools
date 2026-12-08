// =============================================================================
// CTR.App — Join Opening Baker
// =============================================================================
// Turns the holes a geometry join punches through a wall into real, hosted
// Wall Openings (the Architecture > Opening > Wall element), so the holes
// survive anything that breaks the join: grouping the wall without its
// partner, Assign Option re-placing the group in a container, Assign All
// copying it, the Solver moving it back into Core.
//
// Measurement is geometric, not parametric. While the pair is joined the
// finish wall's own solid already contains the cut, so for every insert
// hosted in a face-adjacent joined partner (doors, windows, the partner's
// own rectangular openings) we PROBE the finish wall's solid with
// Solid.IntersectWithCurve along its mid-thickness: a horizontal probe at
// the insert's height finds the gap in the material around the insert (the
// hole's width), a vertical probe through that gap's centre finds its
// height, and a refinement pass of parallel probes widens both to the hole's
// bounding rectangle (arched heads, mulled units sharing one hole). That
// reports whatever the family's opening cut actually removed — rough-opening
// allowances, frames narrower than the cut, notches open at the base or the
// wall top — without trusting Width/Height parameters, and works the same on
// straight and arc walls (u = developed length along the location curve).
//
// Limits: NewOpening is rectangular, so an arched head becomes its bounding
// rectangle — the same limit the manual Wall Opening tool has. Baked
// openings are a snapshot: move a window in the partner wall later and the
// baked hole doesn't follow; re-run instead (safe — a candidate matching an
// existing rectangular opening on the wall is reported as already baked and
// skipped).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.Facade;

public static class JoinOpeningBaker
{
    /// <summary>Best-effort Comments tag written on every baked opening.
    /// Rectangular wall openings expose very few parameters, so the tag is
    /// simply skipped when the parameter isn't there.</summary>
    public const string OpeningTag = "CTR.BakedOpening";

    // ---- Tolerances (feet) --------------------------------------------------

    /// <summary>"Same rectangle" / "touches" tolerance: 1/8".</summary>
    private const double Tol = 1.0 / 96.0;

    /// <summary>Anything thinner than 1/2" in either direction is noise, not a hole.</summary>
    private const double MinHoleSize = 1.0 / 24.0;

    /// <summary>Probes overshoot the wall by this much so notches open at an
    /// edge still read as a gap.</summary>
    private const double ProbeReach = 1.0;

    /// <summary>Parallel probes per direction in the refinement pass.</summary>
    private const int RefineSteps = 5;

    // -------------------------------------------------------------------------
    // Result types
    // -------------------------------------------------------------------------

    /// <summary>A hole in wall-local coordinates: U = developed length along
    /// the wall's location curve from its start (feet), Z absolute (feet).</summary>
    public sealed record CutRect(double U0, double U1, double Z0, double Z1)
    {
        public double Width  => U1 - U0;
        public double Height => Z1 - Z0;

        public bool Overlaps(CutRect o, double tol) =>
            U0 <= o.U1 + tol && o.U0 <= U1 + tol &&
            Z0 <= o.Z1 + tol && o.Z0 <= Z1 + tol;

        public bool SameAs(CutRect o, double tol) =>
            Math.Abs(U0 - o.U0) <= tol && Math.Abs(U1 - o.U1) <= tol &&
            Math.Abs(Z0 - o.Z0) <= tol && Math.Abs(Z1 - o.Z1) <= tol;

        public CutRect Union(CutRect o) => new(
            Math.Min(U0, o.U0), Math.Max(U1, o.U1),
            Math.Min(Z0, o.Z0), Math.Max(Z1, o.Z1));
    }

    /// <summary>One rectangle to bake plus the insert(s) that produced it.</summary>
    public sealed record BakeCandidate(CutRect Rect, IReadOnlyList<string> Sources, bool AlreadyBaked);

    /// <summary>Everything <see cref="Measure"/> learned about one wall.</summary>
    public sealed class WallBakePlan
    {
        public Wall Wall { get; }
        public List<BakeCandidate> Candidates { get; } = new();

        /// <summary>Inserts that produced no cut, geometry oddities — for the report.</summary>
        public List<string> Notes { get; } = new();

        /// <summary>Face-adjacent joined walls whose inserts were considered.</summary>
        public int PartnerCount { get; internal set; }

        /// <summary>Inserts examined across all partners.</summary>
        public int InsertCount { get; internal set; }

        internal WallFrame? Frame { get; set; }

        public WallBakePlan(Wall wall) => Wall = wall;

        public IEnumerable<BakeCandidate> ToBake => Candidates.Where(c => !c.AlreadyBaked);
    }

    // -------------------------------------------------------------------------
    // Measure
    // -------------------------------------------------------------------------

    /// <summary>
    /// Measure every hole that inserts hosted in face-adjacent joined walls cut
    /// through <paramref name="wall"/>. Read-only — no transaction needed.
    /// Holes cut by the wall's OWN inserts are ignored (they travel with the
    /// wall already), as are joined walls that aren't face-to-face with it
    /// (their inserts can't cut this wall).
    /// </summary>
    public static WallBakePlan Measure(Wall wall)
    {
        var doc  = wall.Document;
        var plan = new WallBakePlan(wall);

        List<Wall> partners;
        try
        {
            partners = JoinGeometryUtils.GetJoinedElements(doc, wall)
                .Select(doc.GetElement)
                .OfType<Wall>()
                .Where(p => FacadeWallPairFinder.IsJoinableWall(p)
                         && FacadeWallPairFinder.AreFaceAdjacent(wall, p))
                .ToList();
        }
        catch (Exception ex)
        {
            plan.Notes.Add("Could not read the wall's joins: " + ex.Message);
            return plan;
        }

        plan.PartnerCount = partners.Count;
        if (partners.Count == 0) return plan;

        var frame = WallFrame.From(wall);
        if (frame == null)
        {
            plan.Notes.Add("Wall is not driven by a straight or arc location curve.");
            return plan;
        }
        plan.Frame = frame;

        var solids = CollectSolids(wall);
        if (solids.Count == 0)
        {
            plan.Notes.Add("Wall has no solid geometry to measure.");
            return plan;
        }

        var prober   = new Prober(frame, solids);
        var existing = ExistingRectOpenings(wall, frame);
        var found    = new List<(CutRect Rect, string Source)>();

        foreach (var partner in partners)
        {
            IList<ElementId> insertIds;
            try
            {
                insertIds = partner.FindInserts(
                    addRectOpenings:              true,
                    includeShadows:               false,
                    includeEmbeddedWalls:         false,
                    includeSharedEmbeddedInserts: false);
            }
            catch { continue; }

            foreach (var id in insertIds)
            {
                var insert = doc.GetElement(id);
                if (insert == null) continue;
                plan.InsertCount++;

                string label = InsertLabel(insert, partner);
                var seed = SeedExtent(insert, frame);
                if (seed == null)
                {
                    plan.Notes.Add($"{label}: no geometry to locate it — skipped.");
                    continue;
                }

                CutRect? rect;
                try { rect = prober.FindHole(seed.Value); }
                catch (Exception ex)
                {
                    plan.Notes.Add($"{label}: probe failed — {ex.Message}");
                    continue;
                }

                if (rect == null)
                {
                    plan.Notes.Add($"{label}: no cut found in this wall (it doesn't reach the wall, or the join isn't cutting).");
                    continue;
                }
                found.Add((rect, label));
            }
        }

        foreach (var (rect, sources) in MergeOverlapping(found))
        {
            bool baked = existing.Any(e => e.SameAs(rect, Tol));
            plan.Candidates.Add(new BakeCandidate(rect, sources, baked));
        }
        return plan;
    }

    // -------------------------------------------------------------------------
    // Create
    // -------------------------------------------------------------------------

    /// <summary>
    /// Create the rectangular Wall Opening for one measured hole. The two
    /// corner points sit on the wall's location curve at the hole's extents —
    /// NewOpening projects them onto the wall. Caller owns the transaction.
    /// </summary>
    public static Opening Create(Document doc, WallBakePlan plan, CutRect rect)
    {
        var frame = plan.Frame
            ?? throw new InvalidOperationException("The plan carries no wall frame — Measure found nothing to bake.");

        var p1 = frame.PointAt(rect.U0, rect.Z0);
        var p2 = frame.PointAt(rect.U1, rect.Z1);
        var opening = doc.Create.NewOpening(plan.Wall, p1, p2)
            ?? throw new InvalidOperationException("Revit returned no opening.");

        TryTag(opening);
        return opening;
    }

    private static void TryTag(Element opening)
    {
        try
        {
            var p = opening.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
            if (p != null && !p.IsReadOnly && p.StorageType == StorageType.String)
                p.Set(OpeningTag);
        }
        catch
        {
            // Purely informational — never fail a bake over a tag.
        }
    }

    // -------------------------------------------------------------------------
    // Seeds, existing openings, merging
    // -------------------------------------------------------------------------

    /// <summary>The insert's footprint in the target wall's (u, z) frame, from
    /// its geometry (rect openings: their corner points), falling back to
    /// the model bounding box. Null when neither is available.</summary>
    private static (double U0, double U1, double Z0, double Z1)? SeedExtent(Element insert, WallFrame frame)
    {
        var pts = new List<XYZ>();

        if (insert is Opening op)
        {
            try
            {
                if (op.IsRectBoundary)
                {
                    pts.AddRange(op.BoundaryRect);
                }
                else
                {
                    foreach (Curve c in op.BoundaryCurves)
                        pts.AddRange(c.Tessellate());
                }
            }
            catch { pts.Clear(); }
        }
        else
        {
            CollectPoints(insert, pts);
        }

        if (pts.Count == 0)
        {
            var bb = insert.get_BoundingBox(null);
            if (bb == null) return null;
            foreach (double x in new[] { bb.Min.X, bb.Max.X })
            foreach (double y in new[] { bb.Min.Y, bb.Max.Y })
            foreach (double z in new[] { bb.Min.Z, bb.Max.Z })
                pts.Add(new XYZ(x, y, z));
        }

        double u0 = double.PositiveInfinity, u1 = double.NegativeInfinity;
        double z0 = double.PositiveInfinity, z1 = double.NegativeInfinity;
        foreach (var p in pts)
        {
            double u = frame.U(p);
            if (u < u0) u0 = u;
            if (u > u1) u1 = u;
            if (p.Z < z0) z0 = p.Z;
            if (p.Z > z1) z1 = p.Z;
        }
        if (double.IsInfinity(u0) || double.IsInfinity(z0)) return null;
        return (u0, u1, z0, z1);
    }

    /// <summary>Rectangular openings already hosted by the wall, in (u, z).</summary>
    private static List<CutRect> ExistingRectOpenings(Wall wall, WallFrame frame)
    {
        var list = new List<CutRect>();
        IList<ElementId> ids;
        try { ids = wall.FindInserts(true, false, false, false); }
        catch { return list; }

        foreach (var id in ids)
        {
            if (wall.Document.GetElement(id) is not Opening op) continue;
            try
            {
                if (!op.IsRectBoundary) continue;
                var corners = op.BoundaryRect;
                if (corners == null || corners.Count < 2) continue;
                double ua = frame.U(corners[0]), ub = frame.U(corners[1]);
                list.Add(new CutRect(
                    Math.Min(ua, ub), Math.Max(ua, ub),
                    Math.Min(corners[0].Z, corners[1].Z), Math.Max(corners[0].Z, corners[1].Z)));
            }
            catch { /* skip unreadable opening */ }
        }
        return list;
    }

    /// <summary>Union rectangles that overlap or touch (a mulled unit seeded
    /// once per window, a door and its sidelight, …) so one hole becomes one
    /// opening. Sources are concatenated for the report.</summary>
    private static List<(CutRect Rect, List<string> Sources)> MergeOverlapping(
        List<(CutRect Rect, string Source)> found)
    {
        var merged = found.Select(f => (f.Rect, Sources: new List<string> { f.Source })).ToList();

        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < merged.Count && !changed; i++)
            {
                for (int j = i + 1; j < merged.Count; j++)
                {
                    if (!merged[i].Rect.Overlaps(merged[j].Rect, Tol)) continue;
                    var sources = merged[i].Sources.Concat(merged[j].Sources).ToList();
                    merged[i] = (merged[i].Rect.Union(merged[j].Rect), sources);
                    merged.RemoveAt(j);
                    changed = true;
                    break;
                }
            }
        }
        return merged;
    }

    private static string InsertLabel(Element insert, Wall partner)
    {
        string cat  = insert.Category?.Name ?? "Insert";
        string name = insert is Opening ? "opening" : insert.Name;
        return $"{cat} '{name}' (id {insert.Id}) in {partner.Name} (id {partner.Id})";
    }

    // -------------------------------------------------------------------------
    // Geometry helpers
    // -------------------------------------------------------------------------

    private static Options FineOptions() => new()
    {
        DetailLevel              = ViewDetailLevel.Fine,
        IncludeNonVisibleObjects = false,
        ComputeReferences        = false
    };

    private static List<Solid> CollectSolids(Element e)
    {
        var list = new List<Solid>();
        GeometryElement? ge = null;
        try { ge = e.get_Geometry(FineOptions()); } catch { }
        if (ge != null) WalkSolids(ge, list);
        return list;
    }

    private static void WalkSolids(GeometryElement ge, List<Solid> list)
    {
        foreach (var go in ge)
        {
            switch (go)
            {
                case Solid s when s.Volume > 1e-9:
                    list.Add(s);
                    break;
                case GeometryInstance gi:
                    try { WalkSolids(gi.GetInstanceGeometry(), list); } catch { }
                    break;
            }
        }
    }

    /// <summary>Every solid edge vertex and mesh vertex of an element's
    /// geometry (nested family instances included).</summary>
    private static void CollectPoints(Element e, List<XYZ> pts)
    {
        GeometryElement? ge = null;
        try { ge = e.get_Geometry(FineOptions()); } catch { }
        if (ge != null) WalkPoints(ge, pts);
    }

    private static void WalkPoints(GeometryElement ge, List<XYZ> pts)
    {
        foreach (var go in ge)
        {
            switch (go)
            {
                case Solid s when s.Volume > 1e-9:
                    foreach (Edge ed in s.Edges)
                    {
                        try { pts.AddRange(ed.Tessellate()); } catch { }
                    }
                    break;
                case Mesh m:
                    pts.AddRange(m.Vertices);
                    break;
                case GeometryInstance gi:
                    try { WalkPoints(gi.GetInstanceGeometry(), pts); } catch { }
                    break;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Wall frame: (u, z) ↔ model coordinates for straight and arc walls
    // -------------------------------------------------------------------------

    /// <summary>
    /// Wall-local coordinates. u is the developed length along the location
    /// curve measured from its start (negative before it, beyond Length after
    /// it — wall ends extended by corner joins land there); z is absolute.
    /// Offsets are measured sideways along the plan normal (Z × tangent).
    /// </summary>
    internal sealed class WallFrame
    {
        private readonly bool _isArc;
        private readonly XYZ  _origin;   // line: flattened start
        private readonly XYZ  _dir;      // line: flattened unit direction
        private readonly XYZ  _center;   // arc: flattened centre
        private readonly XYZ  _x0;       // arc: unit centre → start
        private readonly XYZ  _y0;       // arc: unit travel direction at the start
        private readonly double _radius;
        private readonly double _wrapBelow;

        public double Length { get; }
        public bool   IsArc  => _isArc;

        /// <summary>Arc only: how much of the full circle the wall does NOT
        /// cover (developed length). Bounds how far probes may overshoot.</summary>
        public double ArcSlack => _isArc ? 2 * Math.PI * _radius - Length : double.PositiveInfinity;

        public static WallFrame? From(Wall wall)
        {
            if (wall.Location is not LocationCurve lc || lc.Curve == null) return null;
            return lc.Curve switch
            {
                Line line => new WallFrame(line),
                Arc  arc  => new WallFrame(arc),
                _         => null
            };
        }

        private WallFrame(Line line)
        {
            _isArc  = false;
            _origin = Flat(line.GetEndPoint(0));
            var d   = Flat(line.GetEndPoint(1)) - _origin;
            Length  = d.GetLength();
            _dir    = Length > 1e-9 ? d / Length : XYZ.BasisX;
            _center = _x0 = _y0 = XYZ.Zero;
        }

        private WallFrame(Arc arc)
        {
            _isArc   = true;
            _center  = Flat(arc.Center);
            _radius  = arc.Radius;
            Length   = arc.Length;
            _x0      = (Flat(arc.GetEndPoint(0)) - _center).Normalize();
            var t    = Flat(arc.ComputeDerivatives(0, true).BasisX);
            t        = t - _x0 * t.DotProduct(_x0);          // strictly tangential
            _y0      = t.GetLength() > 1e-9 ? t.Normalize() : XYZ.BasisZ.CrossProduct(_x0);
            // Angles are measured from the start; the seam of the (-π, π]
            // range is moved to the far side of the circle, opposite the arc's
            // midpoint, so points slightly before the start stay negative.
            double sweep = Length / _radius;
            _wrapBelow   = -(2 * Math.PI - sweep) / 2;
            _origin = _dir = XYZ.Zero;
        }

        public double U(XYZ p)
        {
            var q = Flat(p);
            if (!_isArc) return (q - _origin).DotProduct(_dir);

            var v = q - _center;
            double ang = Math.Atan2(v.DotProduct(_y0), v.DotProduct(_x0));
            if (ang < _wrapBelow) ang += 2 * Math.PI;
            return ang * _radius;
        }

        public XYZ Tangent(double u)
        {
            if (!_isArc) return _dir;
            double ang = u / _radius;
            return _x0 * -Math.Sin(ang) + _y0 * Math.Cos(ang);
        }

        /// <summary>Plan normal (Z × tangent) — the sideways direction.</summary>
        public XYZ Normal(double u) => XYZ.BasisZ.CrossProduct(Tangent(u));

        public XYZ PointAt(double u, double z, double offset = 0)
        {
            XYZ p;
            if (!_isArc)
            {
                p = _origin + _dir * u;
            }
            else
            {
                double ang = u / _radius;
                p = _center + (_x0 * Math.Cos(ang) + _y0 * Math.Sin(ang)) * _radius;
            }
            if (offset != 0) p += Normal(u) * offset;
            return new XYZ(p.X, p.Y, z);
        }

        /// <summary>A probe running parallel to the location curve from u0 to
        /// u1 at height z, offset sideways (concentric arc for arc walls).</summary>
        public Curve ProbeAlong(double u0, double u1, double z, double offset)
        {
            var a = PointAt(u0, z, offset);
            var b = PointAt(u1, z, offset);
            if (!_isArc) return Line.CreateBound(a, b);
            var m = PointAt((u0 + u1) / 2, z, offset);
            return Arc.Create(a, b, m);
        }

        public Curve ProbeVertical(double u, double z0, double z1, double offset) =>
            Line.CreateBound(PointAt(u, z0, offset), PointAt(u, z1, offset));

        public static XYZ Flat(XYZ v) => new(v.X, v.Y, 0);
    }

    // -------------------------------------------------------------------------
    // Prober: find a hole's bounding rectangle by probing the solid
    // -------------------------------------------------------------------------

    private sealed class Prober
    {
        private readonly WallFrame   _f;
        private readonly List<Solid> _solids;
        private readonly double _uMin, _uMax, _zMin, _zMax;
        private readonly double _offset;     // sideways offset of the mid-thickness line
        private readonly double _reachU;     // how far probes overshoot the wall ends

        public Prober(WallFrame frame, List<Solid> solids)
        {
            _f      = frame;
            _solids = solids;

            // Extent of the material in (u, z), from every solid edge.
            _uMin = _zMin = double.PositiveInfinity;
            _uMax = _zMax = double.NegativeInfinity;
            double volume = 0;
            var weighted = XYZ.Zero;
            foreach (var s in solids)
            {
                foreach (Edge ed in s.Edges)
                {
                    IList<XYZ> pts;
                    try { pts = ed.Tessellate(); } catch { continue; }
                    foreach (var p in pts)
                    {
                        double u = frame.U(p);
                        if (u < _uMin) _uMin = u;
                        if (u > _uMax) _uMax = u;
                        if (p.Z < _zMin) _zMin = p.Z;
                        if (p.Z > _zMax) _zMax = p.Z;
                    }
                }
                try
                {
                    weighted += s.ComputeCentroid() * s.Volume;
                    volume   += s.Volume;
                }
                catch { /* centroid unavailable — offset falls back to 0 */ }
            }

            // Probes run through the material's centre of thickness (through-
            // cuts leave the centroid mid-thickness), never along a face.
            if (volume > 0)
            {
                var c  = weighted / volume;
                double uc = frame.U(c);
                _offset = (WallFrame.Flat(c) - WallFrame.Flat(frame.PointAt(uc, 0))).DotProduct(frame.Normal(uc));
            }

            _reachU = frame.IsArc
                ? Math.Max(0, Math.Min(ProbeReach, frame.ArcSlack / 2 - 0.01))
                : ProbeReach;
        }

        public bool HasExtent => !double.IsInfinity(_uMin) && !double.IsInfinity(_zMin);

        /// <summary>
        /// Bounding rectangle of the material-free region around the seed, or
        /// null when the material is intact there.
        /// </summary>
        public CutRect? FindHole((double U0, double U1, double Z0, double Z1) seed)
        {
            if (!HasExtent) return null;

            // Clip the seed to this wall — an insert that doesn't reach the
            // wall can't have cut it.
            double su0 = Math.Max(seed.U0, _uMin), su1 = Math.Min(seed.U1, _uMax);
            double sz0 = Math.Max(seed.Z0, _zMin), sz1 = Math.Min(seed.Z1, _zMax);
            if (su1 - su0 < MinHoleSize || sz1 - sz0 < MinHoleSize) return null;

            // 1. Horizontal probe at the seed's mid height (then quarter
            //    heights, for shapes that pinch at the middle) → width.
            (double A, double B)? gapU = null;
            foreach (double frac in new[] { 0.5, 0.25, 0.75 })
            {
                double z = sz0 + frac * (sz1 - sz0);
                gapU = PickGap(AlongGaps(z), su0, su1);
                if (gapU != null) break;
            }
            if (gapU == null) return null;
            double u0 = gapU.Value.A, u1 = gapU.Value.B;

            // 2. Vertical probe through the gap's centre → height.
            var gapZ = PickGap(VerticalGaps((u0 + u1) / 2), sz0, sz1);
            if (gapZ == null) return null;
            double z0 = gapZ.Value.A, z1 = gapZ.Value.B;

            // A notch open at an edge reads as a gap running off the probe;
            // the opening only needs to reach the wall's edge.
            Clamp(ref u0, ref u1, ref z0, ref z1);
            if (u1 - u0 < MinHoleSize || z1 - z0 < MinHoleSize) return null;

            // 3. Refine: parallel probes across the hole widen both extents to
            //    its bounding rectangle (arched heads, mulled units). Only
            //    gaps overlapping the hole found so far are taken, so a
            //    neighbouring hole never merges in through a refinement probe.
            for (int k = 1; k <= RefineSteps; k++)
            {
                double z = z0 + k * (z1 - z0) / (RefineSteps + 1);
                var g = PickGap(AlongGaps(z), u0, u1);
                if (g == null) continue;
                u0 = Math.Min(u0, g.Value.A);
                u1 = Math.Max(u1, g.Value.B);
            }
            for (int k = 1; k <= RefineSteps; k++)
            {
                double u = u0 + k * (u1 - u0) / (RefineSteps + 1);
                var g = PickGap(VerticalGaps(u), z0, z1);
                if (g == null) continue;
                z0 = Math.Min(z0, g.Value.A);
                z1 = Math.Max(z1, g.Value.B);
            }
            Clamp(ref u0, ref u1, ref z0, ref z1);

            if (u1 - u0 < MinHoleSize || z1 - z0 < MinHoleSize) return null;

            // Material-free across the whole wall in both directions means
            // the probes missed the wall, not that it's one giant hole.
            if (u1 - u0 >= (_uMax - _uMin) - Tol && z1 - z0 >= (_zMax - _zMin) - Tol) return null;

            return new CutRect(u0, u1, z0, z1);
        }

        private void Clamp(ref double u0, ref double u1, ref double z0, ref double z1)
        {
            u0 = Math.Max(u0, _uMin); u1 = Math.Min(u1, _uMax);
            z0 = Math.Max(z0, _zMin); z1 = Math.Min(z1, _zMax);
        }

        private List<(double A, double B)>? AlongGaps(double z)
        {
            double start = _uMin - _reachU, end = _uMax + _reachU;
            var probe = _f.ProbeAlong(start, end, z, _offset);
            return Gaps(probe, p => _f.U(p), start, end);
        }

        private List<(double A, double B)>? VerticalGaps(double u)
        {
            double start = _zMin - ProbeReach, end = _zMax + ProbeReach;
            var probe = _f.ProbeVertical(u, start, end, _offset);
            return Gaps(probe, p => p.Z, start, end);
        }

        /// <summary>
        /// Material-free intervals along a probe, in the probe's own
        /// coordinate: the complement of the curve segments inside the solids
        /// over [start, end]. Null when the probe met no material at all
        /// (it missed the wall — nothing can be concluded from it).
        /// </summary>
        private List<(double A, double B)>? Gaps(Curve probe, Func<XYZ, double> coord, double start, double end)
        {
            var inside = new List<(double A, double B)>();
            var opts   = new SolidCurveIntersectionOptions
            {
                ResultType = SolidCurveIntersectionMode.CurveSegmentsInside
            };

            foreach (var s in _solids)
            {
                SolidCurveIntersection? hit;
                try { hit = s.IntersectWithCurve(probe, opts); }
                catch { continue; }
                if (hit == null) continue;

                for (int i = 0; i < hit.SegmentCount; i++)
                {
                    var seg = hit.GetCurveSegment(i);
                    double a = coord(seg.GetEndPoint(0));
                    double b = coord(seg.GetEndPoint(1));
                    inside.Add((Math.Min(a, b), Math.Max(a, b)));
                }
            }
            if (inside.Count == 0) return null;

            inside.Sort((x, y) => x.A.CompareTo(y.A));
            var merged = new List<(double A, double B)>();
            foreach (var iv in inside)
            {
                if (merged.Count > 0 && iv.A <= merged[^1].B + Tol)
                    merged[^1] = (merged[^1].A, Math.Max(merged[^1].B, iv.B));
                else
                    merged.Add(iv);
            }

            var gaps = new List<(double A, double B)>();
            double cursor = start;
            foreach (var iv in merged)
            {
                if (iv.A > cursor + Tol) gaps.Add((cursor, iv.A));
                cursor = Math.Max(cursor, iv.B);
            }
            if (end > cursor + Tol) gaps.Add((cursor, end));
            return gaps;
        }

        /// <summary>The gap overlapping [lo, hi] the most; null when none does.</summary>
        private static (double A, double B)? PickGap(List<(double A, double B)>? gaps, double lo, double hi)
        {
            if (gaps == null) return null;
            (double A, double B)? best = null;
            double bestOverlap = 0;
            foreach (var g in gaps)
            {
                double overlap = Math.Min(g.B, hi + Tol) - Math.Max(g.A, lo - Tol);
                if (overlap > bestOverlap)
                {
                    bestOverlap = overlap;
                    best = g;
                }
            }
            return best;
        }
    }
}
