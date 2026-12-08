// =============================================================================
// CTR.App — Room trim planner (rooms → trim pieces)
// =============================================================================
// Why rooms: a wall sweep belongs to ONE wall and knows nothing about the wall
// it runs into, which is exactly where it fails. A room's boundary
// (Room.GetBoundarySegments at the FINISH face) is already the closed, ordered
// polygon of finish faces the trim runs along — every corner, T-junction and
// wall end is resolved, room separation lines simply aren't walls.
//
// Per room, per boundary loop:
//   1. Keep segments whose element is a Wall (not curtain) or, optionally, a
//      column; everything else (separation lines, floors, links) is dropped
//      and breaks the chain there.
//   2. Orient the loop so the room is on the LEFT of every segment (probe a
//      point 3" off the longest segment with Room.IsPointInRoom; signed-area
//      fallback). The builder's sweep frame relies on that.
//   3. Merge consecutive collinear lines (a wall continued by another wall or
//      a flush column face) so one stick of trim spans them.
//   4. Cut door / window / opening gaps out of each segment: every insert of
//      the segment's walls whose bounding box overlaps the trim's height band
//      (so base ignores windows and crown ignores doors automatically) removes
//      [centre − width/2 − casing, centre + width/2 + casing]. Width = the
//      family's Width parameter (instance → type; bounding-box extent along
//      the wall as a last resort), casing = the family parameter named in
//      Settings (default "Trim Width"), else the Settings fallback width.
//   5. Pieces shorter than Settings.MinPiece are dropped. Where two pieces
//      still meet at a loop vertex, both get the miter normal
//      n = normalize(t_in + t_out); everything else ends square.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace CTR.App.Trim;

public sealed class TrimPlanOptions
{
    public TrimMode            Mode           { get; init; } = TrimMode.Base;
    public double              Elevation      { get; init; }              // ft above the room's level
    public List<CurveLoop>     Loops          { get; init; } = new();     // final 2D profile
    public string              ProfileName    { get; init; } = "";
    public ElementId           MaterialId     { get; init; } = ElementId.InvalidElementId;
    public bool                CutOpenings    { get; init; } = true;
    public bool                IncludeColumns { get; init; } = true;
    /// <summary>Run the trim THROUGH jamb-less openings (reveal pieces across the wall) instead of stopping at them.</summary>
    public bool                WrapOpenings   { get; init; } = true;
    /// <summary>Openings that already have reveal pieces (pre-seed with the model's; the planner adds its own).</summary>
    public HashSet<ElementId>  WrappedOpenings { get; init; } = new();
    /// <summary>When set, only segments on these walls are generated.</summary>
    public HashSet<ElementId>? RestrictWalls  { get; init; }
    public WallTrimSettings    Settings       { get; init; } = new();
}

public sealed class TrimPlan
{
    public List<WallTrimRecord> Pieces   { get; } = new();
    public List<string>         Warnings { get; } = new();
    public List<string>         Notes    { get; } = new();
    public int RoomsPlanned  { get; set; }
    public int RoomsSkipped  { get; set; }
    public int Segments      { get; set; }
    public int Gaps          { get; set; }
    public int Miters        { get; set; }
    public int Wraps         { get; set; }
}

public static class RoomTrimPlanner
{
    private const double JoinTol     = 1.0 / 12 / 64;   // 1/64"
    private const double CollinearCos = 0.99996;         // ~0.5°
    private const double ProbeOffset  = 0.25;            // 3" into the room

    // -------------------------------------------------------------------------
    // Room lookup
    // -------------------------------------------------------------------------

    public static List<Room> RoomsOnLevel(Document doc, ElementId levelId) =>
        new FilteredElementCollector(doc)
            .OfClass(typeof(SpatialElement))
            .OfType<Room>()
            .Where(r => r.Area > 1e-6 && r.LevelId == levelId)
            .OrderBy(r => r.Number, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Rooms on the level with at least one boundary segment on one of <paramref name="wallIds"/>.</summary>
    public static List<Room> RoomsBoundedBy(Document doc, ElementId levelId, ISet<ElementId> wallIds)
    {
        var result = new List<Room>();
        foreach (var room in RoomsOnLevel(doc, levelId))
        {
            var loops = Boundaries(room);
            if (loops == null) continue;
            if (loops.Any(l => l.Any(s => wallIds.Contains(s.ElementId))))
                result.Add(room);
        }
        return result;
    }

    /// <summary>Median "Unbounded Height" of the level's rooms (feet); 8' when there are none.</summary>
    public static double TypicalRoomHeight(Document doc, ElementId levelId)
    {
        var heights = new List<double>();
        foreach (var room in RoomsOnLevel(doc, levelId))
        {
            try
            {
                var p = room.get_Parameter(BuiltInParameter.ROOM_HEIGHT);
                if (p != null && p.HasValue && p.AsDouble() > 0.5) heights.Add(p.AsDouble());
            }
            catch { }
        }
        if (heights.Count == 0) return 8.0;
        heights.Sort();
        return heights[heights.Count / 2];
    }

    private static IList<IList<BoundarySegment>>? Boundaries(Room room)
    {
        try
        {
            return room.GetBoundarySegments(new SpatialElementBoundaryOptions
            {
                SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish,
            });
        }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Planning
    // -------------------------------------------------------------------------

    private sealed class Seg
    {
        public Curve            Curve   = null!;
        public List<Element>    Hosts   = new();
        public double           Length => Curve.Length;
        public List<(double a, double b)> Pieces = new();   // kept intervals along the curve (ft from start)
        public List<WallTrimRecord> Records = new();        // parallel to Pieces
        public XYZ Start => Curve.GetEndPoint(0);
        public XYZ End   => Curve.GetEndPoint(1);
    }

    public static TrimPlan Plan(Document doc, IEnumerable<Room> rooms, TrimPlanOptions o)
    {
        var plan = new TrimPlan();
        var polys  = ProfileMath.Tessellate(o.Loops);
        var bounds = ProfileMath.BoundsOf(polys);
        double depth = ProfileMath.DepthOf(bounds);
        double minPiece = Math.Max(o.Settings.MinPieceIn, 0.5) / 12.0;

        foreach (var room in rooms)
        {
            string roomLabel = RoomLabel(room);
            try
            {
                if (doc.GetElement(room.LevelId) is not Level level)
                {
                    plan.Warnings.Add($"{roomLabel}: no level — skipped.");
                    plan.RoomsSkipped++;
                    continue;
                }
                var loops = Boundaries(room);
                if (loops == null || loops.Count == 0)
                {
                    plan.Warnings.Add($"{roomLabel}: not enclosed — skipped.");
                    plan.RoomsSkipped++;
                    continue;
                }

                double z0 = level.Elevation + o.Elevation;
                double trimBottom = z0 + bounds.MinY;
                double trimTop    = z0 + bounds.MaxY;
                int before = plan.Pieces.Count;
                var dropped = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                for (int li = 0; li < loops.Count; li++)
                {
                    var segs = CollectSegments(doc, loops[li], o, dropped);
                    if (segs.Count == 0) continue;
                    OrientRoomLeft(room, segs, isOuter: li == 0);
                    segs = MergeCollinear(segs, out bool closed);
                    plan.Segments += segs.Count;

                    var wraps = new List<WallTrimRecord>();
                    foreach (var seg in segs)
                    {
                        var gaps = o.CutOpenings
                            ? GapsAlong(doc, seg.Curve, seg.Hosts.OfType<Wall>(), trimBottom, trimTop, o.Settings)
                            : new List<InsertGap>();
                        plan.Gaps += gaps.Count;
                        seg.Pieces = Subtract(seg.Length, gaps.Select(g => (g.a, g.b)).ToList(), minPiece);
                        var template = new WallTrimRecord
                        {
                            Mode           = o.Mode,
                            ProfileName    = o.ProfileName,
                            Loops          = o.Loops,
                            Path           = seg.Curve,
                            LevelId        = level.Id,
                            LevelElevation = level.Elevation,
                            Elevation      = o.Elevation,
                            MaterialId     = o.MaterialId,
                            RoomId         = room.Id.Value,
                            WallIds        = seg.Hosts.Select(h => h.Id.Value).Distinct().ToList(),
                            Depth          = depth,
                            SquareStart    = true,
                            SquareEnd      = true,
                        };
                        foreach (var (a, b) in seg.Pieces)
                        {
                            var curve = WallTrimBuilder.SubCurve(seg.Curve, a / seg.Length, b / seg.Length, z0);
                            if (curve == null) { seg.Records.Add(null!); continue; }
                            var rec = template.Clone();
                            rec.Path = curve;
                            seg.Records.Add(rec);
                        }
                        if (o.WrapOpenings)
                            wraps.AddRange(WrapPieces(seg.Curve, gaps, z0, template, o.WrappedOpenings));
                    }

                    plan.Miters += MiterVertices(segs, closed);

                    foreach (var seg in segs)
                        foreach (var rec in seg.Records)
                            if (rec != null) plan.Pieces.Add(rec);
                    plan.Pieces.AddRange(wraps);
                    plan.Wraps += wraps.Count / 2;
                }

                if (dropped.Count > 0)
                    plan.Notes.Add($"{roomLabel}: {dropped.Values.Sum()} boundary segment(s) without a wall to trim — "
                                 + string.Join(", ", dropped.Select(kv => $"{kv.Key} ×{kv.Value}")));

                if (plan.Pieces.Count == before)
                {
                    plan.Warnings.Add($"{roomLabel}: no wall segments to trim.");
                    plan.RoomsSkipped++;
                }
                else plan.RoomsPlanned++;
            }
            catch (Exception ex)
            {
                plan.Warnings.Add($"{roomLabel}: {ex.Message}");
                plan.RoomsSkipped++;
            }
        }

        // Reveal pieces meet the face pieces of BOTH rooms at an opening, and
        // rooms planned one after another share corners — pair every free end
        // with a free start at the same point.
        plan.Miters += MiterFreshEnds(plan.Pieces);
        return plan;
    }

    // ---- wrap through jamb-less openings -------------------------------------

    /// <summary>
    /// Reveal pieces for every wrapped gap along <paramref name="run"/> (room
    /// on its left): at the opening's first edge a piece from the face INTO
    /// the wall (travel −n, so the reveal face is on its left), at the second
    /// edge a piece from the far face back OUT to this face (travel +n). The
    /// far ends meet the other room's face pieces; <see cref="MiterFreshEnds"/>
    /// / <see cref="WallTrimBuilder.JoinToNeighbours"/> miter them. Each
    /// opening is wrapped once (<paramref name="wrapped"/>).
    /// </summary>
    public static List<WallTrimRecord> WrapPieces(Curve run, IEnumerable<InsertGap> gaps, double z0,
                                                  WallTrimRecord template, ISet<ElementId> wrapped)
    {
        var result = new List<WallTrimRecord>();
        double L = run.Length;
        foreach (var g in gaps)
        {
            if (!g.Wrap || g.WallWidth < 1.0 / 12 / 4) continue;   // no wall thickness to run across
            if (wrapped.Contains(g.Insert)) continue;
            wrapped.Add(g.Insert);

            // First edge (lower distance along the run) — skip when the gap was clipped by the run's start.
            if (g.a > JoinTol)
            {
                var p = At(run, g.a / L, z0);
                var n = XYZ.BasisZ.CrossProduct(TangentAtParam(run, g.a / L));
                var rec = template.Clone();
                rec.Path = Line.CreateBound(p, p - n * g.WallWidth);
                rec.OpeningId = g.Insert.Value;
                rec.StartMiter = null; rec.EndMiter = null; rec.SquareStart = true; rec.SquareEnd = true;
                result.Add(rec);
            }
            // Second edge — skip when clipped by the run's end.
            if (g.b < L - JoinTol)
            {
                var p = At(run, g.b / L, z0);
                var n = XYZ.BasisZ.CrossProduct(TangentAtParam(run, g.b / L));
                var rec = template.Clone();
                rec.Path = Line.CreateBound(p - n * g.WallWidth, p);
                rec.OpeningId = g.Insert.Value;
                rec.StartMiter = null; rec.EndMiter = null; rec.SquareStart = true; rec.SquareEnd = true;
                result.Add(rec);
            }
        }
        return result;
    }

    private static XYZ At(Curve c, double u, double z)
    {
        var p = c.Evaluate(Math.Clamp(u, 0, 1), true);
        return new XYZ(p.X, p.Y, z);
    }

    private static XYZ TangentAtParam(Curve c, double u)
    {
        try
        {
            var d = c.ComputeDerivatives(Math.Clamp(u, 0, 1), true).BasisX;
            var t = new XYZ(d.X, d.Y, 0);
            if (t.GetLength() > 1e-9) return t.Normalize();
        }
        catch { }
        return WallTrimBuilder.TangentAt(c, true);
    }

    /// <summary>
    /// Miter every still-free END of a fresh piece into a still-free START of
    /// another fresh piece at the same point (1/8" in plan). Returns the
    /// number of pairs made.
    /// </summary>
    public static int MiterFreshEnds(IList<WallTrimRecord> recs)
    {
        const double tol = 1.0 / 12 / 8;
        int count = 0;
        var starts = recs.Where(r => r.StartMiter == null).ToList();
        foreach (var r in recs)
        {
            if (r.EndMiter != null) continue;
            var p = r.Path.GetEndPoint(1);
            foreach (var s in starts)
            {
                if (ReferenceEquals(s, r) || s.StartMiter != null || s.Mode != r.Mode) continue;
                var q = s.Path.GetEndPoint(0);
                if (Math.Abs(p.X - q.X) > tol || Math.Abs(p.Y - q.Y) > tol || Math.Abs(p.Z - q.Z) > 0.05) continue;
                var sum = WallTrimBuilder.TangentAt(r.Path, false) + WallTrimBuilder.TangentAt(s.Path, true);
                if (sum.GetLength() < 0.3) continue;   // U-turn: leave square
                var n = sum.Normalize();
                r.EndMiter = n;   r.SquareEnd = false;
                s.StartMiter = n; s.SquareStart = false;
                count++;
                break;
            }
        }
        return count;
    }

    public static string RoomLabel(Room room)
    {
        string name = "", number = "";
        try { name = room.Name; } catch { }
        try { number = room.Number; } catch { }
        return string.IsNullOrWhiteSpace(number) ? name : $"{number} {name}".Trim();
    }

    // ---- 1. segments --------------------------------------------------------

    private static List<Seg> CollectSegments(Document doc, IList<BoundarySegment> loop, TrimPlanOptions o,
                                             IDictionary<string, int>? dropped = null)
    {
        var segs = new List<Seg>();
        foreach (var bs in loop)
        {
            Curve c;
            try { c = bs.GetCurve(); } catch { continue; }
            if (c == null || !c.IsBound || c.Length < JoinTol) continue;

            var host = doc.GetElement(bs.ElementId);
            if (!IsTrimHost(host, o.IncludeColumns))
            {
                if (dropped != null)
                {
                    string k = KindOf(host);
                    dropped[k] = dropped.TryGetValue(k, out int n) ? n + 1 : 1;
                }
                continue;
            }
            if (o.RestrictWalls != null && !o.RestrictWalls.Contains(host!.Id)) continue;

            segs.Add(new Seg { Curve = c, Hosts = new List<Element> { host! } });
        }
        return segs;
    }

    /// <summary>What a non-trimmable boundary segment belongs to, for the per-room note.</summary>
    private static string KindOf(Element? el)
    {
        if (el == null) return "open edge (no element)";
        try
        {
            if (el is Wall w && w.WallType?.Kind == WallKind.Curtain) return "curtain wall";
            if (el is RevitLinkInstance) return "linked model";
            return el.Category?.Name is string cat && cat.Length > 0 ? cat : el.GetType().Name;
        }
        catch { return "other"; }
    }

    private static bool IsTrimHost(Element? el, bool includeColumns)
    {
        switch (el)
        {
            case Wall w:
                try { return w.WallType?.Kind != WallKind.Curtain; } catch { return true; }
            case FamilyInstance fi when includeColumns:
                try
                {
                    var bic = (BuiltInCategory)(fi.Category?.Id.Value ?? 0);
                    return bic == BuiltInCategory.OST_Columns || bic == BuiltInCategory.OST_StructuralColumns;
                }
                catch { return false; }
            default:
                return false;
        }
    }

    // ---- 2. orientation ----------------------------------------------------

    private static void OrientRoomLeft(Room room, List<Seg> segs, bool isOuter)
    {
        var longest = segs.OrderByDescending(s => s.Length).First();
        var mid = longest.Curve.Evaluate(0.5, true);
        var t   = WallTrimBuilder.TangentAt(longest.Curve, atStart: true);
        if (longest.Curve is Arc)
        {
            var d = longest.Curve.ComputeDerivatives(0.5, true).BasisX;
            t = new XYZ(d.X, d.Y, 0).Normalize();
        }
        var left = XYZ.BasisZ.CrossProduct(t);
        var up   = new XYZ(0, 0, 1.0);

        bool? roomOnLeft = null;
        try
        {
            if (room.IsPointInRoom(mid + left * ProbeOffset + up)) roomOnLeft = true;
            else if (room.IsPointInRoom(mid - left * ProbeOffset + up)) roomOnLeft = false;
        }
        catch { roomOnLeft = null; }

        if (roomOnLeft == null)
        {
            // Signed area: outer loops run CCW (room on the left), inner loops
            // (islands) CW — the room is OUTSIDE them, again on the left.
            double area = 0;
            foreach (var s in segs)
            {
                var pts = s.Curve.Tessellate();
                for (int i = 0; i < pts.Count - 1; i++)
                    area += pts[i].X * pts[i + 1].Y - pts[i + 1].X * pts[i].Y;
            }
            bool ccw = area > 0;
            roomOnLeft = isOuter == ccw;
        }

        if (roomOnLeft == false)
        {
            segs.Reverse();
            foreach (var s in segs) s.Curve = s.Curve.CreateReversed();
        }
    }

    // ---- 3. collinear merge -------------------------------------------------

    private static List<Seg> MergeCollinear(List<Seg> segs, out bool closed)
    {
        var merged = new List<Seg>();
        foreach (var s in segs)
        {
            if (merged.Count > 0 && CanMerge(merged[^1], s))
                merged[^1] = Merge(merged[^1], s);
            else
                merged.Add(s);
        }
        closed = merged.Count > 1 && Near(merged[^1].End, merged[0].Start);
        if (closed && merged.Count > 1 && CanMerge(merged[^1], merged[0]))
        {
            merged[0] = Merge(merged[^1], merged[0]);
            merged.RemoveAt(merged.Count - 1);
            closed = merged.Count > 1;
        }
        return merged;
    }

    private static bool CanMerge(Seg a, Seg b)
    {
        if (a.Curve is not Line || b.Curve is not Line) return false;
        if (!Near(a.End, b.Start)) return false;
        var ta = WallTrimBuilder.TangentAt(a.Curve, false);
        var tb = WallTrimBuilder.TangentAt(b.Curve, true);
        return ta.DotProduct(tb) > CollinearCos;
    }

    private static Seg Merge(Seg a, Seg b)
    {
        var m = new Seg
        {
            Curve = Line.CreateBound(a.Start, b.End),
            Hosts = a.Hosts.Concat(b.Hosts).ToList(),
        };
        return m;
    }

    private static bool Near(XYZ a, XYZ b) =>
        Math.Abs(a.X - b.X) <= JoinTol && Math.Abs(a.Y - b.Y) <= JoinTol;

    // ---- 4. gaps ------------------------------------------------------------

    /// <summary>
    /// One insert's footprint along a run: [a, b] from the run's start.
    /// <see cref="Wrap"/> = a jamb-less opening the base runs THROUGH (reveal
    /// pieces across <see cref="WallWidth"/>) instead of stopping at.
    /// </summary>
    public sealed record InsertGap(double a, double b, ElementId Insert, bool Wrap, double WallWidth);

    /// <summary>
    /// Insert gaps along <paramref name="curve"/> (distances from its start)
    /// for every door / window / opening of <paramref name="hosts"/> whose
    /// height overlaps [trimBottom, trimTop]: width plus casing each side
    /// (no casing for a jamb-less opening). Shared with the single-wall planner.
    /// </summary>
    public static List<InsertGap> GapsAlong(Document doc, Curve curve, IEnumerable<Wall> hosts,
                                            double trimBottom, double trimTop, WallTrimSettings settings)
    {
        var gaps = new List<InsertGap>();
        double L = curve.Length;
        var seen = new HashSet<ElementId>();

        foreach (var host in hosts.DistinctBy(w => w.Id))
        {
            // A door near the end of a wall used to project its gap onto the
            // wall's END-CAP segment and wipe it — the cap runs ACROSS the
            // wall, so the "near this face" distance test let it through.
            // Inserts only ever interrupt trim that runs ALONG their wall;
            // transverse segments (wall ends the room wraps around) keep theirs.
            if (!RunsAlong(curve, host)) continue;

            IList<ElementId> inserts;
            try { inserts = host.FindInserts(true, false, false, false); }
            catch { continue; }

            double wallWidth = 0;
            try { wallWidth = host.Width; } catch { }
            double halfWall = wallWidth / 2;

            foreach (var id in inserts)
            {
                if (!seen.Add(id)) continue;
                var el = doc.GetElement(id);
                if (el == null) continue;

                BoundingBoxXYZ? bb = null;
                try { bb = el.get_BoundingBox(null); } catch { }
                if (bb == null) continue;
                if (bb.Max.Z <= trimBottom + 1e-4 || bb.Min.Z >= trimTop - 1e-4) continue;   // outside the trim's height band

                XYZ centre = (el is FamilyInstance fi && fi.Location is LocationPoint lp)
                    ? lp.Point
                    : (bb.Min + bb.Max) / 2;

                if (!AlongSegment(curve, centre, out double s, out double dist)) continue;
                if (dist > halfWall + 1.0) continue;   // on this wall but not near this face/run

                double width = WidthOf(el, curve, bb);
                if (width <= 0) continue;
                bool wrap = IsJambless(el, settings);
                double casing = wrap ? 0 : CasingOf(el, settings);
                double half = width / 2 + casing;

                double a = Math.Max(0, s - half), b = Math.Min(L, s + half);
                if (b - a > 1e-4) gaps.Add(new InsertGap(a, b, el.Id, wrap, wallWidth));
            }
        }
        return gaps;
    }

    /// <summary>
    /// Does <paramref name="seg"/> run along <paramref name="host"/>'s
    /// location curve (a face), rather than across it (an end cap)?
    /// Permissive on anything unreadable — the old behaviour.
    /// </summary>
    private static bool RunsAlong(Curve seg, Wall host)
    {
        try
        {
            if (host.Location is not LocationCurve lc || lc.Curve == null) return true;
            var mid = seg.Evaluate(0.5, true);
            var st  = TangentAtParam(seg, 0.5);
            var r   = lc.Curve.Project(mid);
            if (r == null) return true;
            double u = lc.Curve.ComputeNormalizedParameter(r.Parameter);
            var d = lc.Curve.ComputeDerivatives(Math.Clamp(u, 0, 1), true).BasisX;
            var wt = new XYZ(d.X, d.Y, 0);
            if (wt.GetLength() < 1e-9) return true;
            return Math.Abs(st.DotProduct(wt.Normalize())) >= 0.5;   // within 60° = a face
        }
        catch { return true; }
    }

    /// <summary>Unbounded projection for lines (so an insert straddling the end still counts); bounded for arcs.</summary>
    private static bool AlongSegment(Curve c, XYZ p, out double s, out double dist)
    {
        s = 0; dist = double.MaxValue;
        var q = new XYZ(p.X, p.Y, c.GetEndPoint(0).Z);
        if (c is Line)
        {
            var p0 = c.GetEndPoint(0);
            var t  = WallTrimBuilder.TangentAt(c, true);
            var v  = q - p0;
            s = v.DotProduct(t);
            dist = (v - t * s).GetLength();
            double L = c.Length;
            return s > -L && s < 2 * L;   // sanity — a far-away insert can't matter
        }
        try
        {
            var r = c.Project(q);
            if (r == null) return false;
            s = c.ComputeNormalizedParameter(r.Parameter) * c.Length;
            dist = r.Distance;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static double WidthOf(Element el, Curve along, BoundingBoxXYZ bb)
    {
        if (el is FamilyInstance fi)
        {
            foreach (var bip in new[] { BuiltInParameter.DOOR_WIDTH, BuiltInParameter.WINDOW_WIDTH,
                                        BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.FAMILY_ROUGH_WIDTH_PARAM })
            {
                double v = ReadLength(fi, bip);
                if (v <= 0) v = ReadLength(fi.Symbol, bip);
                if (v > 0) return v;
            }
        }
        // Bounding-box extent along the segment.
        var t = WallTrimBuilder.TangentAt(along, true);
        double min = double.MaxValue, max = double.MinValue;
        foreach (var x in new[] { bb.Min.X, bb.Max.X })
        foreach (var y in new[] { bb.Min.Y, bb.Max.Y })
        {
            double d = x * t.X + y * t.Y;
            if (d < min) min = d; if (d > max) max = d;
        }
        return max > min ? max - min : 0;
    }

    private static double ReadLength(Element? el, BuiltInParameter bip)
    {
        try
        {
            var p = el?.get_Parameter(bip);
            return p != null && p.HasValue && p.StorageType == StorageType.Double ? p.AsDouble() : 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// An opening with no jamb: a plain Wall Opening, or a hosted family
    /// whose name says "opening" and that carries no casing width. Base
    /// molding wraps through these instead of stopping at them.
    /// </summary>
    public static bool IsJambless(Element el, WallTrimSettings settings)
    {
        if (el is Opening) return true;
        if (el is not FamilyInstance fi) return false;
        string name = "";
        try { name = (fi.Symbol?.FamilyName ?? "") + " " + (fi.Symbol?.Name ?? ""); } catch { }
        if (name.IndexOf("opening", StringComparison.OrdinalIgnoreCase) < 0) return false;
        string prm = settings.CasingParameter?.Trim() ?? "";
        if (prm.Length == 0) return true;
        double v = ReadLengthByName(fi, prm);
        if (v <= 0) v = ReadLengthByName(fi.Symbol, prm);
        return v <= 1e-6;
    }

    private static double CasingOf(Element el, WallTrimSettings settings)
    {
        if (el is not FamilyInstance fi) return 0;   // a plain wall opening has no casing
        string name = settings.CasingParameter?.Trim() ?? "";
        if (name.Length > 0)
        {
            double v = ReadLengthByName(fi, name);
            if (v <= 0) v = ReadLengthByName(fi.Symbol, name);
            if (v > 0) return v;
        }
        return Math.Max(0, settings.CasingWidthIn) / 12.0;
    }

    private static double ReadLengthByName(Element? el, string name)
    {
        try
        {
            var p = el?.LookupParameter(name);
            return p != null && p.HasValue && p.StorageType == StorageType.Double ? p.AsDouble() : 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// [0, L] minus the gaps, dropping pieces shorter than
    /// <paramref name="minPiece"/> — except a piece spanning the WHOLE
    /// segment: a wall end cap is a legitimate short stick of trim, not a
    /// sliver left over from a gap cut.
    /// </summary>
    public static List<(double a, double b)> Subtract(double L, List<(double a, double b)> gaps, double minPiece)
    {
        var pieces = new List<(double, double)>();
        var sorted = gaps.OrderBy(g => g.a).ToList();
        double cursor = 0;
        foreach (var (a, b) in sorted)
        {
            if (a > cursor) pieces.Add((cursor, a));
            cursor = Math.Max(cursor, b);
        }
        if (cursor < L) pieces.Add((cursor, L));
        return pieces.Where(p => p.Item2 - p.Item1 >= minPiece
                              || (p.Item1 <= JoinTol && p.Item2 >= L - JoinTol)).ToList();
    }

    // ---- 5. miters ----------------------------------------------------------

    private static int MiterVertices(List<Seg> segs, bool closed)
    {
        int count = 0;
        int n = segs.Count;
        int last = closed ? n : n - 1;
        for (int i = 0; i < last; i++)
        {
            var a = segs[i];
            var b = segs[(i + 1) % n];
            if (!Near(a.End, b.Start)) continue;
            if (a.Pieces.Count == 0 || b.Pieces.Count == 0) continue;

            // The trim must reach the vertex from both sides.
            if (a.Length - a.Pieces[^1].b > JoinTol) continue;
            if (b.Pieces[0].a > JoinTol) continue;
            var ra = a.Records[^1];
            var rb = b.Records[0];
            if (ra == null || rb == null) continue;

            var t1 = WallTrimBuilder.TangentAt(a.Curve, false);
            var t2 = WallTrimBuilder.TangentAt(b.Curve, true);
            var sum = t1 + t2;
            if (sum.GetLength() < 0.3) continue;   // near U-turn: leave square
            var normal = sum.Normalize();

            ra.EndMiter = normal;   ra.SquareEnd   = false;
            rb.StartMiter = normal; rb.SquareStart = false;
            count++;
        }
        return count;
    }
}
