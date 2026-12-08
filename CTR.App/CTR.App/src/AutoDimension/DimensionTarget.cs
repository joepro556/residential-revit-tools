// =============================================================================
// CTR.App — Auto Dimensions: DimensionTarget + factory
// =============================================================================
// A DimensionTarget is one ELEMENT reduced to what the engine needs to place a
// witness line for it: a representative center point (Anchor), the element's
// plan run-direction (RunDir — zero for orientation-less point families), and
// the set of candidate dimensionable References, each tagged with the in-plane
// "across" direction it varies along (its effective Normal). The engine, once
// it knows the axis a string runs along, picks the single candidate whose
// Normal is most parallel to that axis (PickRef) — so a wall never appears
// twice in one string even though it offers two side faces.
//
// Reference gathering per category (decision: walls → core/side faces with a
// centerline fallback; grids → the grid reference; point families → the
// built-in Center Left/Right + Front/Back reference planes, face fallback):
//
//   Walls   HostObjectUtils.GetSideFaces(wall, Exterior|Interior)  → 2 refs
//   Grids   new Reference(grid)                                     → 1 ref
//   Family  fi.GetReferences(CenterLeftRight | CenterFrontBack)     → 2 refs
//
// The wall RunDir / WallNormal math is reused from the Framing extractor; the
// generic plan math is reused from CTR.Core.Common.PlanGeometry.
// =============================================================================

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CTR.App.Common;

namespace CTR.App.AutoDimension;

/// <summary>One dimensionable reference plus the in-plane direction it varies
/// along (its effective normal — what a string running along that direction
/// reads).</summary>
public sealed record RefCandidate(Reference Reference, XYZ Normal);

/// <summary>One element reduced to its witness candidates + placement metadata.</summary>
public sealed record DimensionTarget(
    ElementId                  SourceId,
    BuiltInCategory            Category,
    XYZ                        Anchor,      // plan center point of the element
    XYZ                        RunDir,      // unit plan run-direction, or XYZ.Zero (point families)
    IReadOnlyList<RefCandidate> Candidates)
{
    public bool HasRun => RunDir.GetLength() > 1e-9;

    /// <summary>
    /// The candidate whose Normal is most parallel to <paramref name="axis"/>,
    /// or null when none clears <see cref="PlanGeometry.ParallelThreshold"/>
    /// (the element can't be cleanly dimensioned by a string running along that
    /// axis).
    /// </summary>
    public RefCandidate? PickRef(XYZ axis)
    {
        RefCandidate? best = null;
        double bestDot = PlanGeometry.ParallelThreshold;
        foreach (var c in Candidates)
        {
            double dot = System.Math.Abs(c.Normal.DotProduct(axis));
            if (dot >= bestDot)
            {
                bestDot = dot;
                best    = c;
            }
        }
        return best;
    }
}

public static class DimensionTargetFactory
{
    /// <summary>
    /// Build the dimension target for one element, or null when no dimensionable
    /// reference can be extracted. <paramref name="geoOpts"/> is a shared,
    /// view-scoped Options with ComputeReferences = true.
    /// </summary>
    public static DimensionTarget? Gather(Element e, View view, Options geoOpts)
    {
        var bic = AutoDimensionCategories.CategoryOf(e);
        if (bic == null) return null;

        return bic switch
        {
            BuiltInCategory.OST_Walls when e is Wall w  => GatherWall(w, geoOpts),
            BuiltInCategory.OST_Grids when e is Grid g  => GatherGrid(g),
            _ when e is FamilyInstance fi               => GatherFamily(fi, bic.Value, geoOpts),
            _                                            => null,
        };
    }

    // -------------------------------------------------------------------------
    // Walls — side faces, geometry-face fallback
    // -------------------------------------------------------------------------

    private static DimensionTarget? GatherWall(Wall wall, Options geoOpts)
    {
        if (wall.Location is not LocationCurve loc) return null;
        var curve  = loc.Curve;
        var runDir = PlanGeometry.FlattenDir(curve.GetEndPoint(1) - curve.GetEndPoint(0));
        if (runDir == null) return null;

        var anchor     = curve.Evaluate(0.5, true);
        var candidates = new List<RefCandidate>();

        // The two side faces vary across the wall — their effective normal is
        // the wall normal (≈ Z × runDir, sign-corrected by WallFramingData).
        var acrossDir = PlanGeometry.WallNormal(wall)
                        ?? PlanGeometry.AcrossDir(runDir);
        if (acrossDir != null)
        {
            acrossDir = PlanGeometry.Flatten(acrossDir).Normalize();
            foreach (var shell in new[] { ShellLayerType.Exterior, ShellLayerType.Interior })
            {
                IList<Reference> faces;
                try { faces = HostObjectUtils.GetSideFaces(wall, shell); }
                catch { continue; }
                foreach (var r in faces.Where(r => r != null))
                    candidates.Add(new RefCandidate(r, acrossDir));
            }
        }

        // Fallback for walls GetSideFaces can't serve (e.g. some curtain /
        // stacked walls): vertical planar faces straight from geometry, kept
        // only when their normal runs across the wall (so they read on a string
        // perpendicular to the wall).
        if (candidates.Count == 0)
        {
            AddPlanarFaceRefs(wall, geoOpts, candidates);
            if (acrossDir != null)
            {
                var keepDir = acrossDir;
                candidates = candidates
                    .Where(c => PlanGeometry.IsParallel(c.Normal, keepDir, 0.26)) // ~15°
                    .ToList();
            }
        }

        return candidates.Count == 0
            ? null
            : new DimensionTarget(wall.Id, BuiltInCategory.OST_Walls, anchor, runDir, candidates);
    }

    // -------------------------------------------------------------------------
    // Grids
    // -------------------------------------------------------------------------

    private static DimensionTarget? GatherGrid(Grid grid)
    {
        var curve  = grid.Curve;
        if (curve == null) return null;
        var runDir = PlanGeometry.FlattenDir(curve.GetEndPoint(1) - curve.GetEndPoint(0));
        if (runDir == null) return null;

        var across = PlanGeometry.AcrossDir(runDir);
        if (across == null) return null;

        Reference gridRef;
        try { gridRef = new Reference(grid); }
        catch { return null; }

        var anchor = curve.Evaluate(0.5, true);
        return new DimensionTarget(
            grid.Id, BuiltInCategory.OST_Grids, anchor, runDir,
            new[] { new RefCandidate(gridRef, across) });
    }

    // -------------------------------------------------------------------------
    // Point families — columns, doors, windows, casework, light fixtures
    // -------------------------------------------------------------------------

    private static DimensionTarget? GatherFamily(
        FamilyInstance fi, BuiltInCategory bic, Options geoOpts)
    {
        var loc    = fi.Location as LocationPoint;
        var anchor = loc?.Point ?? (fi.get_BoundingBox(null) is { } bb
                        ? (bb.Min + bb.Max) * 0.5
                        : null);
        if (anchor == null) return null;

        // RunDir: doors/windows follow their host wall; other point families
        // have no meaningful run (XYZ.Zero), so the engine treats them as
        // orientation-less and lets them join strings on either axis.
        XYZ runDir = XYZ.Zero;
        if ((bic == BuiltInCategory.OST_Doors || bic == BuiltInCategory.OST_Windows)
            && fi.Host is Wall hw && hw.Location is LocationCurve hloc)
        {
            runDir = PlanGeometry.FlattenDir(
                         hloc.Curve.GetEndPoint(1) - hloc.Curve.GetEndPoint(0))
                     ?? XYZ.Zero;
        }

        var transform = fi.GetTransform();
        var basisX    = PlanGeometry.FlattenDir(transform.BasisX);   // family local X (Left/Right)
        var basisY    = PlanGeometry.FlattenDir(transform.BasisY);   // family local Y (Front/Back)

        var candidates = new List<RefCandidate>();

        // Center reference planes — dimensionable on virtually every loadable
        // family. CenterLeftRight's plane is perpendicular to local X (so it
        // varies along X); CenterFrontBack varies along Y.
        AddCenterRefs(fi, FamilyInstanceReferenceType.CenterLeftRight, basisX, candidates);
        AddCenterRefs(fi, FamilyInstanceReferenceType.CenterFrontBack, basisY, candidates);

        // Fallback: vertical planar faces from geometry (their FaceNormal IS
        // the across direction they vary along).
        if (candidates.Count == 0)
            AddPlanarFaceRefs(fi, geoOpts, candidates);

        return candidates.Count == 0
            ? null
            : new DimensionTarget(fi.Id, bic, anchor, runDir, candidates);
    }

    private static void AddCenterRefs(
        FamilyInstance fi, FamilyInstanceReferenceType type, XYZ? variesAlong,
        List<RefCandidate> sink)
    {
        if (variesAlong == null) return;
        IList<Reference> refs;
        try { refs = fi.GetReferences(type); }
        catch { return; }
        foreach (var r in refs.Where(r => r != null))
            sink.Add(new RefCandidate(r, variesAlong));
    }

    private static void AddPlanarFaceRefs(
        Element host, Options geoOpts, List<RefCandidate> sink)
    {
        var geo = host.get_Geometry(geoOpts);
        if (geo == null) return;
        foreach (var solid in EnumerateSolids(geo))
        {
            foreach (Face f in solid.Faces)
            {
                if (f is PlanarFace pf
                    && System.Math.Abs(pf.FaceNormal.Z) < 1e-6   // vertical face
                    && pf.Reference != null)
                {
                    var across = PlanGeometry.FlattenDir(pf.FaceNormal);
                    if (across != null)
                        sink.Add(new RefCandidate(pf.Reference, across));
                }
            }
        }
    }

    /// <summary>Flatten a GeometryElement to its Solids, recursing instances.</summary>
    private static IEnumerable<Solid> EnumerateSolids(GeometryElement geo)
    {
        foreach (var obj in geo)
        {
            switch (obj)
            {
                case Solid s when s.Faces.Size > 0:
                    yield return s;
                    break;
                case GeometryInstance gi:
                    foreach (var inner in EnumerateSolids(gi.GetInstanceGeometry()))
                        yield return inner;
                    break;
            }
        }
    }
}
