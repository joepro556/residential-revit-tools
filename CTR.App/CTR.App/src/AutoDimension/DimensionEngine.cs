// =============================================================================
// CTR.App — Auto Dimensions: Engine (by-side architectural layout)
// =============================================================================
// Places dimension strings so that NOTHING crosses the building: every element
// is dimensioned from the side it is nearest to, and a witness never reaches
// past the building mid-line to the far half. Each side carries a tiered stack:
//
//   #1 Overall  — exterior CORE face to opposite exterior core face (one per dir)
//   #2 Exterior doors/windows in that side's exterior wall (insertion center)
//   #3 Interior walls — one core face of each, bracketed by the inside core faces
//      of the bounding exterior walls (room widths); placed on the overall's side
//   #4 Interior doors — nearest building edge, dimensioned to both jamb references
//      (locates the door within the wall cavity)
//
// ALL wall references are to the structural CORE faces, never the finish face.
// Core faces are found the way the Revit API actually allows: compute the offset
// from the exterior finish face to each core boundary (CompoundStructure +
// GetCoreBoundaryIndex), then match a geometry face at that offset and use its
// Reference. Faces come from the wall geometry directly (ComputeReferences) — not
// HostObjectUtils.GetSideFaces, which returns empty for many walls in 2025.
//
// Exterior vs interior walls is decided by perimeter geometry (a wall sitting on
// the building's outer boundary), not WallType.Function.
//
// Geometry math is the shared CTR.App.Common.PlanGeometry library; the wall
// exterior-normal helper is reused from the Framing extractor.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using CTR.App.Common;

namespace CTR.App.AutoDimension;

public static class DimensionEngine
{
    /// <summary>Comments-parameter marker stamped on every dimension this tool
    /// creates, so Erase All can find and remove only its own work. Dimensions
    /// made before the CTR rename carry Compat.LegacyNames.AutoDimMarker, which
    /// Erase All matches too.</summary>
    public const string CreatedByMarker = "CTR AutoDim";

    private const double EndPadFeet   = 1.0;     // overrun past the outermost witness
    private const double ParallelDot  = 0.7071;  // |a·b| above this ⇒ "same axis"
    private const double Tol          = 1e-6;
    private const double FaceMatchTol = 0.02;    // ft — geometry face vs computed core offset
    private const double PerimeterTol = 1.0;     // ft — wall center to bbox edge ⇒ exterior
    private const double MinWallSpanFrac = 0.70; // interior wall must span ≥ this of the perp extent

    // Tier ranks — smaller = further from the building (placed outermost).
    private const int RankOverall     = 1;
    private const int RankExtOpenings = 2;
    private const int RankIntWalls    = 3;
    private const int RankIntDoors    = 4;

    /// <summary>
    /// Place the by-side dimension layout for <paramref name="elements"/>
    /// (walls / doors / windows, already filtered to the checked categories) in
    /// <paramref name="view"/>. Must be called inside an open transaction.
    /// </summary>
    public static List<DimensionResult> Run(
        Document doc,
        View view,
        IReadOnlyList<Element> elements,
        DimensionType dimType,
        AutoDimensionOptions opts)
    {
        var results = new List<DimensionResult>();
        var openingGeo = new Options { ComputeReferences = true, View = view };
        var wallGeo    = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };

        var right = PlanGeometry.FlattenDir(view.RightDirection) ?? XYZ.BasisX; // +X / East
        var up    = PlanGeometry.FlattenDir(view.UpDirection)    ?? XYZ.BasisY; // +Y / North

        var walls = elements.OfType<Wall>()
            .Select(w => WallInfo.From(w, wallGeo))
            .Where(w => w != null).Select(w => w!).ToList();

        var openings = elements
            .Where(e => e is FamilyInstance fi && fi.Host is Wall)
            .Cast<FamilyInstance>().ToList();

        var bbox = PlanGeometry.UnionBoundingBox(walls.Select(w => w.Wall).Cast<Element>(), view);
        if (bbox == null)
        {
            results.Add(DimensionResult.Skipped("layout", 0, "no wall geometry — nothing to anchor to"));
            return results;
        }
        double zLevel = (bbox.Min.Z + bbox.Max.Z) * 0.5;
        var (minX, maxX) = ProjectBoxExtents(bbox, right);
        var (minY, maxY) = ProjectBoxExtents(bbox, up);

        // Exterior = sits on the building's outer boundary.
        foreach (var w in walls)
            w.IsExterior = IsPerimeter(w, right, up, minX, maxX, minY, maxY);

        var brX = ComputeBrackets(walls.Where(w => w.IsExterior && Para(w.RunDir, up)).ToList(), right);
        var brY = ComputeBrackets(walls.Where(w => w.IsExterior && Para(w.RunDir, right)).ToList(), up);

        var plans = new List<StringPlan>();
        // X pass — horizontal strings on North (high Y) / South (low Y); overall on North.
        plans.AddRange(PlanPass(walls, openings, openingGeo, right, up, overallOnHigh: true, brX, bbox, results));
        // Y pass — vertical strings on East (high X) / West (low X); overall on West.
        plans.AddRange(PlanPass(walls, openings, openingGeo, up, right, overallOnHigh: false, brY, bbox, results));
        // Interior doors — assigned to nearest edge, dimensioned to both jambs.
        plans.AddRange(PlanInteriorDoors(walls, openings, openingGeo, right, up, brX, brY, bbox));

        foreach (var sideGroup in plans.GroupBy(p => p.SideKey))
        {
            var ordered = sideGroup.OrderByDescending(p => p.Rank).ToList();   // inner tier first
            for (int i = 0; i < ordered.Count; i++)
                results.Add(Place(doc, view, dimType, ordered[i], bbox, opts, i, zLevel));
        }

        if (results.Count == 0)
            results.Add(DimensionResult.Skipped("layout", 0, "no dimensionable groups in the selection"));
        return results;
    }

    // -------------------------------------------------------------------------
    // One measurement pass: overall (#1), exterior openings (#2), interior walls (#3)
    // -------------------------------------------------------------------------

    private static IEnumerable<StringPlan> PlanPass(
        List<WallInfo> walls, List<FamilyInstance> openings, Options openingGeo,
        XYZ measureAxis, XYZ placeAxis, bool overallOnHigh, Brackets br,
        BoundingBoxXYZ bbox, List<DimensionResult> results)
    {
        var plans = new List<StringPlan>();
        var (perpMin, perpMax) = ProjectBoxExtents(bbox, placeAxis);
        double perpSpan = perpMax - perpMin;
        double mid = (perpMin + perpMax) * 0.5;

        var measuredWalls = walls.Where(w => Para(w.RunDir, placeAxis)).ToList();

        // ---- #1 Overall — exterior side of core --------------------------
        if (br.OuterLo != null && br.OuterHi != null)
        {
            plans.Add(new StringPlan(RankOverall, placeAxis, measureAxis, overallOnHigh,
                $"Overall {(overallOnHigh ? "N/E" : "S/W")}", new()
                {
                    Wit(br.OuterLo, measureAxis, placeAxis),
                    Wit(br.OuterHi, measureAxis, placeAxis),
                }));
        }

        // ---- #3 Interior walls (room widths) — same side as the overall ---
        var intWalls = measuredWalls.Where(w => !w.IsExterior).ToList();
        bool wallsHigh = overallOnHigh;
        var w3 = new List<Witness>();
        if (br.InnerLo != null) w3.Add(Wit(br.InnerLo, measureAxis, placeAxis));
        foreach (var iw in intWalls)
        {
            double span = Math.Abs(Coord(iw.End1, placeAxis) - Coord(iw.End0, placeAxis));
            if (perpSpan > Tol && span < MinWallSpanFrac * perpSpan)
            {
                results.Add(DimensionResult.Skipped("Interior walls", 0,
                    $"wall {iw.Wall.Id.Value} doesn't reach a building side"));
                continue;
            }
            var f = iw.PickSingleSideFace(measureAxis);
            if (f != null) w3.Add(Wit(f, measureAxis, placeAxis));
        }
        if (br.InnerHi != null) w3.Add(Wit(br.InnerHi, measureAxis, placeAxis));
        if (w3.Count >= 2)
            plans.Add(new StringPlan(RankIntWalls, placeAxis, measureAxis, wallsHigh, "Interior walls", w3));

        // ---- #2 Exterior openings — opposite the overall, split by host side
        var extOpenings = openings
            .Select(o => (op: o, host: HostOf(walls, o)))
            .Where(x => x.host != null && x.host.IsExterior && Para(x.host.RunDir, measureAxis))
            .ToList();

        foreach (var grp in extOpenings.GroupBy(x => Coord(Center(x.op), placeAxis) >= mid))
        {
            bool high = grp.Key;
            var ws = new List<Witness>();
            if (br.OuterLo != null) ws.Add(Wit(br.OuterLo, measureAxis, placeAxis));
            foreach (var x in grp)
            {
                var w = OpeningWitness(x.op, openingGeo, measureAxis, placeAxis);
                if (w != null) ws.Add(w);
            }
            if (br.OuterHi != null) ws.Add(Wit(br.OuterHi, measureAxis, placeAxis));
            if (ws.Count >= 2)
                plans.Add(new StringPlan(RankExtOpenings, placeAxis, measureAxis, high, "Exterior openings", ws));
        }

        return plans;
    }

    // -------------------------------------------------------------------------
    // Interior doors (#4) — nearest-edge assignment, jamb references
    // -------------------------------------------------------------------------

    private static IEnumerable<StringPlan> PlanInteriorDoors(
        List<WallInfo> walls, List<FamilyInstance> openings, Options openingGeo,
        XYZ right, XYZ up, Brackets brX, Brackets brY, BoundingBoxXYZ bbox)
    {
        var plans = new List<StringPlan>();

        var intDoors = openings
            .Where(o => HostOf(walls, o) is { IsExterior: false })
            .ToList();
        if (intDoors.Count == 0) return plans;

        var (minX, maxX) = ProjectBoxExtents(bbox, right);
        var (minY, maxY) = ProjectBoxExtents(bbox, up);

        foreach (var grp in intDoors.GroupBy(d => NearestEdge(Center(d), right, up, minX, maxX, minY, maxY)))
        {
            int edge = grp.Key;
            bool ns   = edge < 2;                        // North/South ⇒ horizontal string
            var measureAxis = ns ? right : up;
            var placeAxis   = ns ? up : right;
            bool high       = edge == 0 || edge == 2;    // North or East
            var br          = ns ? brX : brY;

            var ws = new List<Witness>();
            if (br.InnerLo != null) ws.Add(Wit(br.InnerLo, measureAxis, placeAxis));
            foreach (var d in grp)
            {
                var w = OpeningWitness(d, openingGeo, measureAxis, placeAxis);
                if (w != null) ws.Add(w);
            }
            if (br.InnerHi != null) ws.Add(Wit(br.InnerHi, measureAxis, placeAxis));

            if (ws.Count >= 2)
                plans.Add(new StringPlan(RankIntDoors, placeAxis, measureAxis, high, "Interior doors", ws));
        }

        return plans;
    }

    private static int NearestEdge(XYZ c, XYZ right, XYZ up,
        double minX, double maxX, double minY, double maxY)
    {
        double x = Coord(c, right), y = Coord(c, up);
        double dN = maxY - y, dS = y - minY, dE = maxX - x, dW = x - minX;
        double m = Math.Min(Math.Min(dN, dS), Math.Min(dE, dW));
        if (m == dN) return 0;
        if (m == dS) return 1;
        if (m == dE) return 2;
        return 3;
    }

    // -------------------------------------------------------------------------
    // Placement
    // -------------------------------------------------------------------------

    private static DimensionResult Place(
        Document doc, View view, DimensionType dimType, StringPlan plan,
        BoundingBoxXYZ bbox, AutoDimensionOptions opts, int tierIndex, double zLevel)
    {
        var measure = plan.MeasureAxis;
        var place   = plan.PlaceAxis;
        var (perpMin, perpMax) = ProjectBoxExtents(bbox, place);
        double mid = (perpMin + perpMax) * 0.5;

        var usable = plan.Witnesses.Where(IsReachable(plan.High, mid)).ToList();

        var ordered = usable.OrderBy(w => w.Coord).ToList();
        var refArray = new ReferenceArray();
        double? last = null;
        int kept = 0;
        double aMin = double.MaxValue, aMax = double.MinValue;
        foreach (var w in ordered)
        {
            if (last.HasValue && Math.Abs(w.Coord - last.Value) < Tol) continue;
            refArray.Append(w.Reference);
            last = w.Coord;
            kept++;
            aMin = Math.Min(aMin, w.Coord);
            aMax = Math.Max(aMax, w.Coord);
        }
        if (kept < 2)
            return DimensionResult.Skipped(plan.Label, kept, "fewer than 2 references after cross guard");

        double offset = opts.MarginFeet + tierIndex * opts.TierStepFeet;
        double perpCoord = plan.High ? perpMax + offset : perpMin - offset;

        var basePt = place.Multiply(perpCoord) + XYZ.BasisZ.Multiply(zLevel);
        var p0 = basePt + measure.Multiply(aMin - EndPadFeet);
        var p1 = basePt + measure.Multiply(aMax + EndPadFeet);

        Line line;
        try { line = Line.CreateBound(p0, p1); }
        catch { return DimensionResult.Skipped(plan.Label, kept, "degenerate placement line"); }

        try
        {
            var dim = doc.Create.NewDimension(view, line, refArray, dimType);
            TagCreated(dim);
            return DimensionResult.PlacedOk(plan.Label, kept, dim.Id);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            return DimensionResult.Skipped(plan.Label, kept, "references not projectable onto the line");
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return DimensionResult.Skipped(plan.Label, kept, "Revit rejected the dimension");
        }
    }

    /// <summary>A witness is reachable from a side unless it sits past the
    /// building mid-line on the far side. Wall faces span the perpendicular
    /// extent, so they're always reachable; only point elements are guarded.</summary>
    private static Func<Witness, bool> IsReachable(bool high, double mid)
        => w => w.AlwaysReach || (high ? w.PerpReach >= mid - Tol : w.PerpReach <= mid + Tol);

    // -------------------------------------------------------------------------
    // Reference / geometry helpers
    // -------------------------------------------------------------------------

    private static Witness Wit(WallFace f, XYZ measureAxis, XYZ placeAxis)
        => new(f.Ref, Coord(f.Point, measureAxis), Coord(f.Point, placeAxis), AlwaysReach: true);

    private sealed record Brackets(WallFace? OuterLo, WallFace? OuterHi, WallFace? InnerLo, WallFace? InnerHi);

    private static Brackets ComputeBrackets(List<WallInfo> extEndWalls, XYZ measureAxis)
    {
        var (oLo, oHi) = ExtremeFaces(extEndWalls, measureAxis, exteriorCore: true);
        var (iLo, iHi) = ExtremeFaces(extEndWalls, measureAxis, exteriorCore: false);
        return new Brackets(oLo, oHi, iLo, iHi);
    }

    private static (WallFace? lo, WallFace? hi) ExtremeFaces(
        List<WallInfo> walls, XYZ measureAxis, bool exteriorCore)
    {
        WallFace? lo = null, hi = null;
        double loV = double.MaxValue, hiV = double.MinValue;
        foreach (var w in walls)
        foreach (var f in w.Faces)
        {
            if (f.ExteriorCore != exteriorCore) continue;
            if (Math.Abs(f.Normal.DotProduct(measureAxis)) < ParallelDot) continue;
            double v = Coord(f.Point, measureAxis);
            if (v < loV) { loV = v; lo = f; }
            if (v > hiV) { hiV = v; hi = f; }
        }
        return (lo, hi);
    }

    private static Witness? OpeningWitness(FamilyInstance op, Options geoOpts, XYZ measureAxis, XYZ placeAxis)
    {
        var t = DimensionTargetFactory.Gather(op, null!, geoOpts);
        var refc = t?.PickRef(measureAxis);
        if (t == null || refc == null) return null;
        return new Witness(refc.Reference, Coord(t.Anchor, measureAxis),
            Coord(t.Anchor, placeAxis), AlwaysReach: false);
    }

    private static WallInfo? HostOf(List<WallInfo> walls, FamilyInstance op)
        => op.Host is Wall hw ? walls.FirstOrDefault(w => w.Wall.Id == hw.Id) : null;

    private static XYZ Center(FamilyInstance fi)
        => (fi.Location as LocationPoint)?.Point
           ?? ((fi.get_BoundingBox(null) is { } bb) ? (bb.Min + bb.Max) * 0.5 : XYZ.Zero);

    private static bool IsPerimeter(WallInfo w, XYZ right, XYZ up,
        double minX, double maxX, double minY, double maxY)
    {
        var c = (w.End0 + w.End1) * 0.5;
        if (Para(w.RunDir, up))   // N/S wall — exterior if its X is at a building edge
        {
            double x = Coord(c, right);
            return Math.Abs(x - minX) < PerimeterTol || Math.Abs(x - maxX) < PerimeterTol;
        }
        double y = Coord(c, up);  // E/W wall — exterior if its Y is at a building edge
        return Math.Abs(y - minY) < PerimeterTol || Math.Abs(y - maxY) < PerimeterTol;
    }

    private static bool Para(XYZ a, XYZ b) => Math.Abs(a.DotProduct(b)) >= ParallelDot;
    private static double Coord(XYZ p, XYZ axis) => p.DotProduct(axis);

    private static (double min, double max) ProjectBoxExtents(BoundingBoxXYZ bbox, XYZ dir)
    {
        double min = double.MaxValue, max = double.MinValue;
        for (int i = 0; i < 8; i++)
        {
            var c = new XYZ(
                (i & 1) == 0 ? bbox.Min.X : bbox.Max.X,
                (i & 2) == 0 ? bbox.Min.Y : bbox.Max.Y,
                (i & 4) == 0 ? bbox.Min.Z : bbox.Max.Z);
            double v = c.DotProduct(dir);
            min = Math.Min(min, v); max = Math.Max(max, v);
        }
        return (min, max);
    }

    private static IEnumerable<Solid> EnumerateSolids(GeometryElement geo)
    {
        foreach (var obj in geo)
        {
            switch (obj)
            {
                case Solid s when s.Faces.Size > 0: yield return s; break;
                case GeometryInstance gi:
                    foreach (var inner in EnumerateSolids(gi.GetInstanceGeometry())) yield return inner;
                    break;
            }
        }
    }

    private static void TagCreated(Dimension dim)
    {
        try
        {
            var p = dim.LookupParameter("Comments");
            if (p != null && !p.IsReadOnly && p.StorageType == StorageType.String)
                p.Set(CreatedByMarker);
        }
        catch { /* best-effort */ }
    }

    // -------------------------------------------------------------------------
    // Erase All
    // -------------------------------------------------------------------------

    /// <summary>Delete every dimension this tool created in the view (Comments
    /// marker); falls back to all dimensions in the view. Inside a transaction.</summary>
    public static int EraseCreated(Document doc, View view)
    {
        var dims = new FilteredElementCollector(doc, view.Id)
            .OfClass(typeof(Dimension)).Cast<Dimension>().ToList();
        var marked = dims.Where(IsMarked).ToList();
        var toDelete = marked.Count > 0 ? marked : dims;

        int n = 0;
        foreach (var d in toDelete)
        {
            try { doc.Delete(d.Id); n++; }
            catch { /* skip pinned / already-removed */ }
        }
        return n;
    }

    private static bool IsMarked(Dimension d)
    {
        try
        {
            var p = d.LookupParameter("Comments");
            if (p == null || p.StorageType != StorageType.String) return false;
            string? v = p.AsString();
            return v == CreatedByMarker || v == CTR.Core.Compat.LegacyNames.AutoDimMarker;
        }
        catch { return false; }
    }

    // -------------------------------------------------------------------------
    // Internal types
    // -------------------------------------------------------------------------

    private sealed record Witness(Reference Reference, double Coord, double PerpReach, bool AlwaysReach);

    private sealed record StringPlan(
        int Rank, XYZ PlaceAxis, XYZ MeasureAxis, bool High, string Label, List<Witness> Witnesses)
    {
        public string SideKey => $"{PlaceAxis.X:F2},{PlaceAxis.Y:F2}|{(High ? 'H' : 'L')}";
    }

    /// <summary>A wall core face: its reference, a point on it, its outward normal,
    /// and whether it's the exterior-core boundary (vs the interior-core).</summary>
    private sealed record WallFace(Reference Ref, XYZ Point, XYZ Normal, bool ExteriorCore);

    private sealed class WallInfo
    {
        public Wall Wall = null!;
        public XYZ RunDir = XYZ.BasisX;
        public bool IsExterior;
        public XYZ End0 = XYZ.Zero;
        public XYZ End1 = XYZ.Zero;
        public List<WallFace> Faces = new();

        public static WallInfo? From(Wall wall, Options wallGeo)
        {
            if (wall.Location is not LocationCurve lc) return null;
            var run = PlanGeometry.FlattenDir(lc.Curve.GetEndPoint(1) - lc.Curve.GetEndPoint(0));
            if (run == null) return null;

            var faces = CoreFaces(wall, wallGeo);
            if (faces.Count == 0) return null;

            return new WallInfo
            {
                Wall   = wall,
                RunDir = run,
                End0   = lc.Curve.GetEndPoint(0),
                End1   = lc.Curve.GetEndPoint(1),
                Faces  = faces,
            };
        }

        /// <summary>
        /// The two core faces (exterior-core + interior-core) as dimensionable
        /// references. Computes the offset from the exterior face to each core
        /// boundary (CompoundStructure) and matches a geometry face at that
        /// offset; falls back to the outer shell face when no finish layer makes
        /// the two differ.
        /// </summary>
        private static List<WallFace> CoreFaces(Wall wall, Options wallGeo)
        {
            var wn = PlanGeometry.WallNormal(wall);   // exterior-pointing
            var refN = wn == null ? null : PlanGeometry.FlattenDir(wn);
            if (refN == null) return new();

            // All vertical planar faces parallel to the wall normal, with refs.
            var geo = wall.get_Geometry(wallGeo);
            if (geo == null) return new();
            var par = new List<(Reference r, XYZ pt, XYZ n, double proj)>();
            foreach (var solid in EnumerateSolids(geo))
            foreach (Face f in solid.Faces)
            {
                if (f is not PlanarFace pf || pf.Reference == null) continue;
                if (Math.Abs(pf.FaceNormal.Z) > 1e-6) continue;
                var n = PlanGeometry.FlattenDir(pf.FaceNormal);
                if (n == null || !Para(n, refN)) continue;
                par.Add((pf.Reference, pf.Origin, n, pf.Origin.DotProduct(refN)));
            }
            if (par.Count == 0) return new();

            double extProj = par.Max(p => p.proj);   // exterior finish face (furthest along +normal)
            double intProj = par.Min(p => p.proj);

            // Offsets from the exterior face to each core boundary.
            double distExt = 0, distInt = extProj - intProj;
            var cs = wall.WallType.GetCompoundStructure();
            if (cs != null)
            {
                // Layers before the first core layer are exterior finish; layers
                // through the last core layer end at the interior core face.
                distExt = LayerSum(cs, cs.GetFirstCoreLayerIndex());
                distInt = LayerSum(cs, cs.GetLastCoreLayerIndex() + 1);
            }

            var extFace = NearestFace(par, extProj - distExt) ?? FaceAt(par, extProj);
            var intFace = NearestFace(par, extProj - distInt) ?? FaceAt(par, intProj);

            var result = new List<WallFace>();
            if (extFace is { } ef) result.Add(new WallFace(ef.r, ef.pt, ef.n, ExteriorCore: true));
            if (intFace is { } inf && !ReferenceEquals(inf.r, extFace?.r))
                result.Add(new WallFace(inf.r, inf.pt, inf.n, ExteriorCore: false));
            return result;
        }

        private static double LayerSum(CompoundStructure cs, int upToIndex)
        {
            double d = 0;
            for (int i = 0; i < upToIndex && i < cs.LayerCount; i++)
                d += cs.GetLayerWidth(i);
            return d;
        }

        private static (Reference r, XYZ pt, XYZ n, double proj)? NearestFace(
            List<(Reference r, XYZ pt, XYZ n, double proj)> par, double target)
        {
            (Reference r, XYZ pt, XYZ n, double proj)? best = null;
            double bestD = FaceMatchTol;
            foreach (var p in par)
            {
                double d = Math.Abs(p.proj - target);
                if (d < bestD) { bestD = d; best = p; }
            }
            return best;
        }

        private static (Reference r, XYZ pt, XYZ n, double proj)? FaceAt(
            List<(Reference r, XYZ pt, XYZ n, double proj)> par, double proj)
        {
            foreach (var p in par)
                if (Math.Abs(p.proj - proj) < Tol) return p;
            return par.Count > 0 ? par[0] : null;
        }

        /// <summary>The single core face whose normal points toward −measureAxis,
        /// so every interior wall is witnessed on a consistent side of its core.</summary>
        public WallFace? PickSingleSideFace(XYZ measureAxis)
            => Faces
                .Where(f => Math.Abs(f.Normal.DotProduct(measureAxis)) >= ParallelDot)
                .OrderBy(f => f.Normal.DotProduct(measureAxis))
                .FirstOrDefault();
    }
}
