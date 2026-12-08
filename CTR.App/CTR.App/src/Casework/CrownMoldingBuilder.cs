// =============================================================================
// CTR.App — Crown Molding builder
// =============================================================================
// Turns picked casework edges + a loaded Profile family into DirectShape
// crown-molding runs in the Casework category. Read-only measurement is
// separated from the transaction so the command can report and confirm.
//
// Pipeline
//   1. ProfileReader.Read      — opens the profile family read-only (EditFamily,
//      never inside a transaction), switches to the chosen type, collects the
//      sketch curves (profile families draw in their own XY plane: X = out
//      from the host, Y = up) and chains them into closed loops.
//   2. CrownPathBuilder.Build — every picked edge becomes a plan segment
//      projected to the cabinet's crown elevation: base Z of the instance
//      (location point, else bounding-box bottom) + its Cab.Height parameter
//      (instance, then type). Contiguous segments (shared endpoints within
//      JoinTolerance) chain into one path so corners are mitered by the sweep;
//      each segment votes on which side of the path is "outside" (away from
//      the cabinet centre) and the majority wins for the chain.
//   3. CrownMoldingBuilder.Create — sweeps the profile along each chain with
//      GeometryCreationUtilities.CreateSweptGeometry (profile placed at the
//      path start in the plane perpendicular to it: X → outward normal,
//      Y → world Z) and writes ONE DirectShape per chain (OST_Casework,
//      ApplicationId/ApplicationDataId tagged, Comments "CTR.CrownMolding").
//      A chain the kernel refuses as one sweep (unexpected corner geometry)
//      falls back to one solid per segment inside the same DirectShape, with a
//      warning that those corners are butt-jointed.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.Casework;

// -----------------------------------------------------------------------------
// Profile
// -----------------------------------------------------------------------------

/// <summary>Closed loops of a profile family in the family's own XY plane.</summary>
public sealed class CrownProfile
{
    public string           Name     { get; }
    public IList<CurveLoop> Loops    { get; }
    public IList<string>    Warnings { get; }

    public CrownProfile(string name, IList<CurveLoop> loops, IList<string> warnings)
    {
        Name     = name;
        Loops    = loops;
        Warnings = warnings;
    }
}

public static class ProfileReader
{
    private const double JoinTolerance = 1.0 / 12 / 64;   // 1/64" — sketch endpoints coincide exactly

    /// <summary>
    /// Read the sketch curves of <paramref name="symbol"/>'s family as closed
    /// loops. MUST run outside any open transaction (EditFamily rule).
    /// Returns null with <paramref name="error"/> when nothing usable was found.
    /// </summary>
    public static CrownProfile? Read(Document doc, FamilySymbol symbol, out string? error)
    {
        error = null;
        var warnings = new List<string>();
        Document? famDoc = null;
        try
        {
            famDoc = doc.EditFamily(symbol.Family);
            if (famDoc == null)
            {
                error = "Revit could not open the profile family for reading.";
                return null;
            }

            var curves = new List<Curve>();
            using (var t = new Transaction(famDoc, "Read profile"))
            {
                t.Start();
                // Parametric profiles: make sure the geometry we read is the
                // chosen TYPE's, not whatever type the family was saved on.
                try
                {
                    var fm = famDoc.FamilyManager;
                    var type = fm.Types.Cast<FamilyType>()
                        .FirstOrDefault(ft => string.Equals(ft.Name, symbol.Name, StringComparison.Ordinal));
                    if (type != null && fm.CurrentType?.Name != type.Name)
                    {
                        fm.CurrentType = type;
                        famDoc.Regenerate();
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"Could not switch the profile family to type \"{symbol.Name}\" — "
                               + $"its current type was used instead ({ex.Message}).");
                }

                foreach (var ce in new FilteredElementCollector(famDoc).OfClass(typeof(CurveElement)).Cast<CurveElement>())
                {
                    Curve? c = null;
                    try { c = ce.GeometryCurve; } catch { /* unreadable */ }
                    if (c == null || !c.IsBound) continue;
                    if (c.Length < JoinTolerance) continue;
                    curves.Add(c);
                }
                t.RollBack();
            }

            if (curves.Count == 0)
            {
                error = $"\"{symbol.FamilyName} : {symbol.Name}\" has no sketch lines — is it a Profile family?";
                return null;
            }

            var loops = ChainLoops(curves, JoinTolerance, out int openChains);
            // Everything a profile sweep needs lives in the family's XY plane —
            // flatten stray Z (a line drawn on a different reference plane).
            bool flattened = false;
            for (int i = 0; i < loops.Count; i++)
            {
                if (loops[i].Any(c => Math.Abs(c.GetEndPoint(0).Z) > JoinTolerance
                                   || Math.Abs(c.GetEndPoint(1).Z) > JoinTolerance))
                {
                    flattened = true;
                    loops[i] = CurveLoop.Create(loops[i].Select(FlattenZ).ToList());
                }
            }
            if (flattened)
                warnings.Add("Some profile lines are not in the profile's sketch plane; they were flattened.");
            if (openChains > 0)
                warnings.Add($"{openChains} run(s) of profile lines do not close and were ignored.");
            if (loops.Count == 0)
            {
                error = $"\"{symbol.FamilyName} : {symbol.Name}\" does not form a closed loop — a sweep needs a closed profile.";
                return null;
            }
            return new CrownProfile($"{symbol.FamilyName} : {symbol.Name}", loops, warnings);
        }
        catch (Exception ex)
        {
            error = $"Could not read the profile: {ex.Message}";
            return null;
        }
        finally
        {
            try { famDoc?.Close(false); } catch { /* already closed */ }
        }
    }

    private static Curve FlattenZ(Curve c)
    {
        var p0 = c.GetEndPoint(0); var p1 = c.GetEndPoint(1);
        if (c is Line)
            return Line.CreateBound(new XYZ(p0.X, p0.Y, 0), new XYZ(p1.X, p1.Y, 0));
        var mid = c.Evaluate(0.5, true);
        return Arc.Create(new XYZ(p0.X, p0.Y, 0), new XYZ(p1.X, p1.Y, 0), new XYZ(mid.X, mid.Y, 0));
    }

    /// <summary>
    /// Chain unordered curves into loops by shared endpoints. Closed chains
    /// come back as CurveLoops; open ones are counted and dropped.
    /// </summary>
    internal static List<CurveLoop> ChainLoops(IList<Curve> curves, double tol, out int openChains)
    {
        var chains = CurveChainer.Chain(curves, tol);
        var loops  = new List<CurveLoop>();
        openChains = 0;
        foreach (var ch in chains)
        {
            if (!ch.Closed || ch.Curves.Count < 2) { openChains++; continue; }
            try { loops.Add(CurveLoop.Create(ch.Curves)); }
            catch { openChains++; }
        }
        return loops;
    }
}

// -----------------------------------------------------------------------------
// Curve chaining (shared by profile loops and crown paths)
// -----------------------------------------------------------------------------

internal sealed class CurveChain
{
    public List<Curve> Curves  { get; } = new();
    /// <summary>Index into the caller's input list, parallel to Curves.</summary>
    public List<int>   Sources { get; } = new();
    public bool        Closed  { get; set; }

    public XYZ Start => Curves[0].GetEndPoint(0);
    public XYZ End   => Curves[Curves.Count - 1].GetEndPoint(1);
}

internal static class CurveChainer
{
    /// <summary>
    /// Greedy end-to-end chaining: each curve is appended (reversed when
    /// needed) to whichever chain end it touches within <paramref name="tol"/>;
    /// a chain whose two ends meet is marked Closed.
    /// </summary>
    public static List<CurveChain> Chain(IList<Curve> curves, double tol)
    {
        var chains  = new List<CurveChain>();
        var pending = curves.Select((c, i) => (c, i)).ToList();

        while (pending.Count > 0)
        {
            var chain = new CurveChain();
            var (first, fi) = pending[0];
            pending.RemoveAt(0);
            chain.Curves.Add(first); chain.Sources.Add(fi);

            bool grew = true;
            while (grew && pending.Count > 0)
            {
                grew = false;
                for (int k = 0; k < pending.Count; k++)
                {
                    var (c, idx) = pending[k];
                    var a = c.GetEndPoint(0); var b = c.GetEndPoint(1);
                    if      (Near(a, chain.End,   tol)) { chain.Curves.Add(c);                        chain.Sources.Add(idx); }
                    else if (Near(b, chain.End,   tol)) { chain.Curves.Add(c.CreateReversed());       chain.Sources.Add(idx); }
                    else if (Near(b, chain.Start, tol)) { chain.Curves.Insert(0, c);                  chain.Sources.Insert(0, idx); }
                    else if (Near(a, chain.Start, tol)) { chain.Curves.Insert(0, c.CreateReversed()); chain.Sources.Insert(0, idx); }
                    else continue;
                    pending.RemoveAt(k);
                    grew = true;
                    break;
                }
            }
            chain.Closed = chain.Curves.Count > 1 && Near(chain.Start, chain.End, tol);
            chains.Add(chain);
        }
        return chains;
    }

    public static bool Near(XYZ a, XYZ b, double tol) => a.DistanceTo(b) <= tol;
}

// -----------------------------------------------------------------------------
// Path
// -----------------------------------------------------------------------------

/// <summary>One picked edge, projected to its cabinet's crown elevation.</summary>
public sealed class CrownSegment
{
    public ElementId Host      { get; init; } = ElementId.InvalidElementId;
    public string    HostLabel { get; init; } = "";
    public Curve     Curve     { get; init; } = null!;
    /// <summary>Unit XY vector pointing away from the cabinet, perpendicular to the segment.</summary>
    public XYZ       Outward   { get; init; } = XYZ.BasisX;
    public double    TopZ      { get; init; }
}

/// <summary>A contiguous run of segments: one sweep, one DirectShape.</summary>
public sealed class CrownRun
{
    public List<CrownSegment> Segments { get; } = new();
    public List<Curve>        Path     { get; } = new();
    public bool               Closed   { get; set; }
    /// <summary>+1 = profile on the LEFT of the path direction (Z × tangent), −1 = right.</summary>
    public int                Side     { get; set; } = 1;
}

public sealed class CrownPathPlan
{
    public List<CrownRun>     Runs         { get; } = new();
    public List<string>       Warnings     { get; } = new();
    /// <summary>One line per cabinet: the parameters and geometry behind its crown elevation.</summary>
    public List<string>       ElevationDetails { get; } = new();
    public HashSet<ElementId> Hosts        { get; } = new();
    public int                EdgesUsed    { get; set; }
    public int                EdgesSkipped { get; set; }
    public int                SketchLinesUsed { get; set; }
}

public static class CrownPathBuilder
{
    public const string HeightParameter    = "Cab.Height";
    /// <summary>Height of the cabinet bottom above its level (office families).</summary>
    public const string ElevationParameter = "Cab.Elev";
    /// <summary>Endpoints closer than this (3D) are joined into one run (1/4").</summary>
    public const double JoinTolerance = 0.25 / 12;
    private const double MinSegment   = 0.5 / 12;   // ignore edges shorter than 1/2" in plan
    private const double VerticalDrop = 0.1;        // Z spread that marks an edge as sloped (ft)

    /// <summary>
    /// Build the crown path from picked casework edges and/or sketched
    /// model/detail lines. Sketched lines find their cabinet by plan
    /// footprint (<see cref="FindHostForCurve"/>); picked edges know it.
    /// </summary>
    public static CrownPathPlan Build(
        Document doc, IEnumerable<Reference> edgeRefs, IEnumerable<ElementId>? sketchIds = null,
        double? fixedTopZ = null)
    {
        var plan     = new CrownPathPlan();
        var segments = new List<CrownSegment>();
        var topCache = new Dictionary<ElementId, (double top, string? warn)>();
        List<(FamilyInstance inst, BoundingBoxXYZ bb)>? casework = null;

        // ---- Picked edges ------------------------------------------------------
        foreach (var r in edgeRefs)
        {
            var el = doc.GetElement(r);
            if (el == null) { plan.EdgesSkipped++; continue; }

            Curve? curve = null;
            try
            {
                if (el.GetGeometryObjectFromReference(r) is Edge edge)
                    curve = edge.AsCurve();
            }
            catch { /* stale reference */ }
            if (curve == null || !curve.IsBound)
            {
                plan.EdgesSkipped++;
                plan.Warnings.Add($"{Label(el)}: a picked reference was not an edge and was skipped.");
                continue;
            }
            AddSegment(plan, segments, topCache, el, curve, "edge", fixedTopZ);
        }

        // ---- Sketched lines ----------------------------------------------------
        foreach (var id in sketchIds ?? Enumerable.Empty<ElementId>())
        {
            if (doc.GetElement(id) is not CurveElement ce) continue;
            Curve? curve = null;
            try { curve = ce.GeometryCurve; } catch { /* unreadable */ }
            if (curve == null)
            {
                plan.EdgesSkipped++;
                continue;
            }
            if (!curve.IsBound)
            {
                plan.EdgesSkipped++;
                plan.Warnings.Add($"Sketch line {id}: a full circle/ellipse can't be a crown path — draw it as arcs.");
                continue;
            }

            casework ??= CollectCasework(doc);
            var host = FindHostForCurve(casework, curve);
            if (host == null && fixedTopZ == null)
            {
                plan.EdgesSkipped++;
                plan.Warnings.Add($"Sketch line {id}: no casework found under it (within {FtIn(HostSearchRadius)}) — skipped. "
                                + "Draw the line along the cabinet's plan outline.");
                continue;
            }
            plan.SketchLinesUsed++;
            if (host != null)
            {
                AddSegment(plan, segments, topCache, host, curve, "sketch line", fixedTopZ);
            }
            else
            {
                // Fixed elevation, no cabinet nearby: place it anyway, profile
                // on the LEFT of the drawing direction (Z × tangent).
                var projected = ProjectToZ(curve, fixedTopZ!.Value);
                if (projected == null) { plan.EdgesSkipped++; continue; }
                var d = projected.GetEndPoint(1) - projected.GetEndPoint(0);
                var tan = new XYZ(d.X, d.Y, 0).Normalize();
                segments.Add(new CrownSegment
                {
                    Host = ElementId.InvalidElementId, HostLabel = $"sketch line {id}",
                    Curve = projected, Outward = XYZ.BasisZ.CrossProduct(tan), TopZ = fixedTopZ.Value,
                });
                plan.EdgesUsed++;
                plan.Warnings.Add($"Sketch line {id}: no casework within {FtIn(HostSearchRadius)} — the profile faces "
                                + "the left of the drawing direction.");
            }
        }

        // Chain into runs. Chain() compares 3D endpoints, so edges of cabinets
        // at different crown heights never join — they land in separate runs.
        var chains = CurveChainer.Chain(segments.Select(s => s.Curve).ToList(), JoinTolerance);
        foreach (var ch in chains)
        {
            var run = new CrownRun { Closed = ch.Closed };
            run.Path.AddRange(ch.Curves);
            foreach (int idx in ch.Sources) run.Segments.Add(segments[idx]);

            // Majority vote (length-weighted): does "outward" sit on the left
            // (Z × tangent) of the chained direction?
            double vote = 0;
            for (int i = 0; i < run.Path.Count; i++)
            {
                var c = run.Path[i];
                var d = c.GetEndPoint(1) - c.GetEndPoint(0);
                var tangent = new XYZ(d.X, d.Y, 0);
                if (tangent.GetLength() < 1e-9) continue;
                var left = XYZ.BasisZ.CrossProduct(tangent.Normalize());
                vote += left.DotProduct(run.Segments[i].Outward) * c.Length;
            }
            run.Side = vote >= 0 ? 1 : -1;
            plan.Runs.Add(run);
        }
        return plan;
    }

    /// <summary>One curve (picked edge or sketched line) → a segment at its cabinet's crown elevation.</summary>
    private static void AddSegment(
        CrownPathPlan plan, List<CrownSegment> segments,
        Dictionary<ElementId, (double top, string? warn)> topCache,
        Element el, Curve curve, string kind, double? fixedTopZ)
    {
        // Vertical edges (cabinet corners) have no plan length — skip.
        var p0 = curve.GetEndPoint(0); var p1 = curve.GetEndPoint(1);
        var flat0 = new XYZ(p0.X, p0.Y, 0); var flat1 = new XYZ(p1.X, p1.Y, 0);
        if (curve is Line && flat0.DistanceTo(flat1) < MinSegment)
        {
            plan.EdgesSkipped++;
            plan.Warnings.Add($"{Label(el)}: a vertical {kind} was skipped (crown runs along horizontal edges).");
            return;
        }
        if (kind == "edge" && Math.Abs(p0.Z - p1.Z) > VerticalDrop)
            plan.Warnings.Add($"{Label(el)}: a sloped edge was flattened to the crown elevation.");

        if (!topCache.TryGetValue(el.Id, out var top))
        {
            if (fixedTopZ != null)
            {
                top = (fixedTopZ.Value, null);
            }
            else
            {
                top = CrownElevation(el, curve, out string detail);
                plan.ElevationDetails.Add(detail);
                if (top.warn != null) plan.Warnings.Add(top.warn);
            }
            topCache[el.Id] = top;
        }

        var projected = ProjectToZ(curve, top.top);
        if (projected == null)
        {
            plan.EdgesSkipped++;
            plan.Warnings.Add($"{Label(el)}: a {kind} of an unsupported curve type was skipped.");
            return;
        }

        segments.Add(new CrownSegment
        {
            Host      = el.Id,
            HostLabel = Label(el),
            Curve     = projected,
            Outward   = OutwardOf(el, projected),
            TopZ      = top.top,
        });
        plan.Hosts.Add(el.Id);
        plan.EdgesUsed++;
    }

    /// <summary>How far outside a cabinet's plan footprint a sketched line may sit and still count (6").</summary>
    public const double HostSearchRadius = 0.5;

    /// <summary>
    /// Suggested crown elevation for a curve: the geometry top of the
    /// cabinet under it (topmost where they stack), or null when none.
    /// Used to prefill the dialog's elevation box.
    /// </summary>
    public static double? SuggestTopZ(Document doc, Curve curve)
    {
        var host = FindHostForCurve(CollectCasework(doc), curve);
        return host?.get_BoundingBox(null)?.Max.Z;
    }

    /// <summary>Suggested crown elevation for a picked element: its geometry top.</summary>
    public static double? SuggestTopZ(Element el) => el.get_BoundingBox(null)?.Max.Z;

    /// <summary>
    /// The casework a sketched curve runs along (same rule as the sketch
    /// path: footprint within <see cref="HostSearchRadius"/> of the curve's
    /// midpoint, nearest then highest) and the unit XY direction AWAY from it,
    /// perpendicular to the curve. Null host when no casework is near. Used by
    /// the Manual Trim tool for lines drawn along cabinets instead of walls.
    /// </summary>
    public static (FamilyInstance? host, XYZ outward) CaseworkAlong(Document doc, Curve curve)
    {
        var host = FindHostForCurve(CollectCasework(doc), curve);
        if (host == null) return (null, XYZ.BasisX);
        return (host, OutwardOf(host, curve));
    }

    private static List<(FamilyInstance inst, BoundingBoxXYZ bb)> CollectCasework(Document doc)
    {
        var list = new List<(FamilyInstance, BoundingBoxXYZ)>();
        foreach (var fi in new FilteredElementCollector(doc)
                     .OfCategory(BuiltInCategory.OST_Casework)
                     .OfClass(typeof(FamilyInstance))
                     .Cast<FamilyInstance>())
        {
            var bb = fi.get_BoundingBox(null);
            if (bb != null) list.Add((fi, bb));
        }
        return list;
    }

    /// <summary>
    /// The cabinet a sketched line belongs to: candidates are casework whose
    /// plan footprint is within <see cref="HostSearchRadius"/> of the line's
    /// midpoint; the nearest wins, and among cabinets sharing a footprint
    /// (uppers over bases) the one with the HIGHEST top — crown goes on the
    /// top cabinet of a stack.
    /// </summary>
    private static FamilyInstance? FindHostForCurve(List<(FamilyInstance inst, BoundingBoxXYZ bb)> casework, Curve curve)
    {
        var mid = curve.Evaluate(0.5, true);
        FamilyInstance? best = null;
        double bestDist = double.MaxValue, bestTop = double.MinValue;
        foreach (var (inst, bb) in casework)
        {
            double dx = Math.Max(Math.Max(bb.Min.X - mid.X, mid.X - bb.Max.X), 0);
            double dy = Math.Max(Math.Max(bb.Min.Y - mid.Y, mid.Y - bb.Max.Y), 0);
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist > HostSearchRadius) continue;

            // Inside/near several footprints: closest first, then highest.
            bool better = dist < bestDist - 1e-6
                       || (Math.Abs(dist - bestDist) <= 1e-6 && bb.Max.Z > bestTop);
            if (!better) continue;
            best = inst; bestDist = dist; bestTop = bb.Max.Z;
        }
        return best;
    }

    /// <summary>
    /// Crown top = cabinet bottom + Cab.Height, cross-checked against the
    /// cabinet's geometry. Two candidates for the bottom: level elevation +
    /// Cab.Elev (office parameter) and the geometry's bounding-box Min.Z;
    /// the first whose resulting top agrees with the geometry top (within
    /// 1") wins, else the parameter formula with a note. Field tests
    /// 2026-09-15: LocationPoint.Z sat at the level for wall cabinets
    /// (crown at counter height), and level + Cab.Elev + Cab.Height landed at
    /// the cabinet BOTTOM — hence the geometry check. Every cabinet's numbers
    /// go into <paramref name="detail"/> for the results dialog.
    /// </summary>
    private static (double top, string? warn) CrownElevation(Element el, Curve pickedEdge, out string detail)
    {
        const double Agree = 1.0 / 12;   // 1"

        double? height = ReadHeight(el);
        double? elev   = ReadLength(el, ElevationParameter);
        var bb = el.get_BoundingBox(null);
        double? geoBot = bb?.Min.Z, geoTop = bb?.Max.Z;

        Level? level = el.Document.GetElement(el.LevelId) as Level;
        if (level == null && el is FamilyInstance fi && fi.Host != null)
            level = el.Document.GetElement(fi.Host.LevelId) as Level;
        double? locZ = (el.Location as LocationPoint)?.Point.Z;

        double? viaParams = level != null && elev != null && height is > 0 ? level.Elevation + elev + height : null;
        double? viaGeo    = geoBot != null && height is > 0 ? geoBot + height : null;

        detail = $"{Label(el)}: level {(level != null ? $"{level.Name} @ {FtIn(level.Elevation)}" : "—")}, "
               + $"{ElevationParameter} {(elev != null ? FtIn(elev.Value) : "—")}, "
               + $"{HeightParameter} {(height != null ? FtIn(height.Value) : "—")}, "
               + $"location Z {(locZ != null ? FtIn(locZ.Value) : "—")}, "
               + $"geometry {(geoBot != null ? FtIn(geoBot.Value) : "—")} to {(geoTop != null ? FtIn(geoTop.Value) : "—")}";

        bool AgreesWithGeometry(double? z) => z != null && geoTop != null && Math.Abs(z.Value - geoTop.Value) <= Agree;

        if (AgreesWithGeometry(viaParams))
        {
            detail += $" → top {FtIn(viaParams!.Value)} (level + {ElevationParameter} + {HeightParameter})";
            return (viaParams.Value, null);
        }
        if (AgreesWithGeometry(viaGeo))
        {
            detail += $" → top {FtIn(viaGeo!.Value)} (geometry bottom + {HeightParameter})";
            return (viaGeo.Value, viaParams != null
                ? $"{Label(el)}: level + {ElevationParameter} + {HeightParameter} = {FtIn(viaParams.Value)} disagrees with the "
                + $"cabinet's geometry top {FtIn(geoTop!.Value)}; used geometry bottom + {HeightParameter} instead."
                : null);
        }
        if (viaParams != null)
        {
            detail += $" → top {FtIn(viaParams.Value)} (level + {ElevationParameter} + {HeightParameter}, unverified)";
            return (viaParams.Value, geoTop != null
                ? $"{Label(el)}: crown top {FtIn(viaParams.Value)} from level + {ElevationParameter} + {HeightParameter} "
                + $"does not match the cabinet's geometry top {FtIn(geoTop.Value)} — check those parameters."
                : null);
        }
        if (viaGeo != null)
        {
            detail += $" → top {FtIn(viaGeo.Value)} (geometry bottom + {HeightParameter}, unverified)";
            return (viaGeo.Value, $"{Label(el)}: crown top {FtIn(viaGeo.Value)} from geometry bottom + {HeightParameter} "
                                + $"does not match the cabinet's geometry top {FtIn(geoTop!.Value)} — check {HeightParameter}.");
        }

        double fallback = geoTop ?? Math.Max(pickedEdge.GetEndPoint(0).Z, pickedEdge.GetEndPoint(1).Z);
        string why = height == null
            ? $"no \"{HeightParameter}\" parameter"
            : height <= 0 ? $"\"{HeightParameter}\" is zero" : "no base elevation";
        detail += $" → top {FtIn(fallback)} (geometry top)";
        return (fallback, $"{Label(el)}: {why} — crown placed at the top of its geometry instead.");
    }

    /// <summary>Feet → feet-inches (nearest 1/16") for the report.</summary>
    internal static string FtIn(double feet)
    {
        bool neg = feet < 0;
        int sixteenths = (int)Math.Round(Math.Abs(feet) * 12 * 16);
        int ft = sixteenths / (12 * 16);
        int rem = sixteenths - ft * 12 * 16;
        int inch = rem / 16;
        int frac = rem % 16;
        string f = frac == 0 ? "" : $" {frac / Gcd(frac, 16)}/{16 / Gcd(frac, 16)}";
        return $"{(neg ? "-" : "")}{ft}'-{inch}{f}\"";
    }

    private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);

    private static double? ReadHeight(Element el) => ReadLength(el, HeightParameter);

    /// <summary>Length parameter in feet, instance first then type; null when absent.</summary>
    private static double? ReadLength(Element el, string name)
    {
        var p = el.LookupParameter(name);
        if ((p == null || !p.HasValue) && el is FamilyInstance fi)
            p = fi.Symbol?.LookupParameter(name);
        if (p == null || !p.HasValue || p.StorageType != StorageType.Double) return null;
        try { return p.AsDouble(); } catch { return null; }
    }

    private static Curve? ProjectToZ(Curve c, double z)
    {
        var p0 = c.GetEndPoint(0); var p1 = c.GetEndPoint(1);
        var a = new XYZ(p0.X, p0.Y, z); var b = new XYZ(p1.X, p1.Y, z);
        bool tooShort = a.DistanceTo(b) < MinSegment;
        switch (c)
        {
            case Line:
                return tooShort ? null : Line.CreateBound(a, b);
            case Arc:
            {
                var m  = c.Evaluate(0.5, true);
                var mp = new XYZ(m.X, m.Y, z);
                // An arc seen edge-on in plan degenerates to a line.
                if (tooShort || Line.CreateBound(a, b).Distance(mp) < JoinTolerance / 4)
                    return tooShort ? null : Line.CreateBound(a, b);
                try { return Arc.Create(a, b, mp); } catch { return null; }
            }
            default:
                // Splines / ellipses are not casework edges in practice — take
                // the chord rather than refuse the pick.
                return tooShort ? null : Line.CreateBound(a, b);
        }
    }

    /// <summary>
    /// Direction from the cabinet's plan centre to the segment's midpoint,
    /// made perpendicular to the segment. Falls back to the left normal when
    /// the segment runs through the centre.
    /// </summary>
    private static XYZ OutwardOf(Element el, Curve seg)
    {
        var mid = seg.Evaluate(0.5, true);
        var d   = seg.GetEndPoint(1) - seg.GetEndPoint(0);
        var tan = new XYZ(d.X, d.Y, 0);
        if (tan.GetLength() < 1e-9) return XYZ.BasisX;
        tan = tan.Normalize();
        var left = XYZ.BasisZ.CrossProduct(tan);

        var bb = el.get_BoundingBox(null);
        if (bb == null) return left;
        var centre = (bb.Min + bb.Max) * 0.5;
        var toMid  = new XYZ(mid.X - centre.X, mid.Y - centre.Y, 0);
        double dot = toMid.DotProduct(left);
        return Math.Abs(dot) < 1e-6 ? left : (dot > 0 ? left : -left);
    }

    internal static string Label(Element el)
    {
        string type = el is FamilyInstance fi ? $"{fi.Symbol?.FamilyName} : {fi.Symbol?.Name}" : el.Name;
        return $"{type} (id {el.Id})";
    }
}

// -----------------------------------------------------------------------------
// Solid + DirectShape creation
// -----------------------------------------------------------------------------

public sealed class CrownBuildResult
{
    public List<ElementId> Created         { get; } = new();
    public List<string>    Warnings        { get; } = new();
    public List<string>    Failures        { get; } = new();
    /// <summary>One line per run: segments, cabinets, and how it was built.</summary>
    public List<string>    RunSummary      { get; } = new();
    public int             ButtJointedRuns { get; set; }
}

public static class CrownMoldingBuilder
{
    public const string CommentsTag     = "CTR.CrownMolding";
    public const string ApplicationId   = "CTR";
    public const string ApplicationData = "CrownMolding";

    /// <summary>
    /// Create one DirectShape per run, stamped with Crown.Elevation /
    /// Crown.Material (bound by <see cref="CrownMoldingParameters.EnsureBindings"/>
    /// beforehand) and the generation record the updater rebuilds from.
    /// Call inside an open transaction.
    /// </summary>
    public static CrownBuildResult Create(
        Document doc, CrownProfile profile, CrownPathPlan plan,
        ElementId levelId, double levelElevation, ElementId? materialId = null)
    {
        var result = new CrownBuildResult();
        var mat = materialId ?? ElementId.InvalidElementId;
        int n = 0;
        foreach (var run in plan.Runs)
        {
            n++;
            string where = run.Segments.Count > 0 ? run.Segments[0].HostLabel : "?";
            int hosts = run.Segments.Select(s => s.Host).Distinct().Count();
            double topZ = run.Segments.Count > 0 ? run.Segments[0].TopZ : 0;
            string summary = $"Run {n}: {run.Path.Count} segment(s) on {hosts} cabinet(s), "
                           + $"top {CrownPathBuilder.FtIn(topZ)}, "
                           + $"{(run.Closed ? "closed loop" : "open")}";

            var solids = SweepSolids(run.Path, run.Side, profile.Loops, mat, out var sweepNote);
            string how = sweepNote == null ? "one mitered sweep" : $"{solids.Count} of {run.Path.Count} segment(s) swept individually";
            if (solids.Count == 0)
            {
                result.Failures.Add($"Run {n} ({where}): {sweepNote}");
                result.RunSummary.Add(summary + " — FAILED");
                continue;
            }
            if (sweepNote != null && run.Path.Count > 1)
            {
                result.ButtJointedRuns++;
                result.Warnings.Add($"Run {n} ({where}): corners could not be mitered as one sweep "
                                  + $"and were built segment by segment ({sweepNote}).");
            }
            if (solids.Count < run.Path.Count && sweepNote != null)
                result.Warnings.Add($"Run {n} ({where}): {run.Path.Count - solids.Count} segment(s) could not be swept ({sweepNote}).");

            try
            {
                var ds = DirectShape.CreateElement(doc, new ElementId(BuiltInCategory.OST_Casework));
                ds.ApplicationId     = ApplicationId;
                ds.ApplicationDataId = ApplicationData;
                ds.SetShape(solids);
                try { ds.SetName($"Crown Molding - {profile.Name}"); } catch { /* optional */ }
                try { ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(CommentsTag); } catch { /* optional */ }

                double elevation = topZ - levelElevation;
                try { CrownMoldingParameters.Elevation(ds)?.Set(elevation); } catch { /* unbound */ }
                try { if (mat != ElementId.InvalidElementId) CrownMoldingParameters.Material(ds)?.Set(mat); } catch { /* unbound */ }

                var bb = ds.get_BoundingBox(null);
                CrownMoldingStorage.Save(ds, new CrownRecord
                {
                    ProfileName    = profile.Name,
                    ProfileLoops   = profile.Loops.ToList(),
                    Path           = run.Path.ToList(),
                    Side           = run.Side,
                    LevelId        = levelId,
                    LevelElevation = levelElevation,
                    Elevation      = elevation,
                    RefX           = bb?.Min.X ?? 0,
                    RefY           = bb?.Min.Y ?? 0,
                    MaterialId     = mat,
                });

                result.Created.Add(ds.Id);
                result.RunSummary.Add($"{summary} — {how} (id {ds.Id})");
            }
            catch (Exception ex)
            {
                result.Failures.Add($"Run {n} ({where}): {ex.Message}");
                result.RunSummary.Add(summary + " — FAILED to create the element");
            }
        }
        return result;
    }

    /// <summary>
    /// Sweep the profile loops along the whole path as one mitered solid; if
    /// Revit refuses, one solid per segment (butt-jointed corners) and
    /// <paramref name="note"/> carries the reason. Empty list = nothing swept.
    /// </summary>
    public static List<GeometryObject> SweepSolids(
        IList<Curve> path, int side, IList<CurveLoop> profileLoops, ElementId materialId, out string? note)
    {
        note = null;
        var solids = new List<GeometryObject>();
        var options = new SolidOptions(materialId, ElementId.InvalidElementId);
        try
        {
            solids.Add(Sweep(path, side, profileLoops, options));
            return solids;
        }
        catch (Exception exWhole)
        {
            note = exWhole.Message;
        }

        string? firstSegError = null;
        foreach (var seg in path)
        {
            try { solids.Add(Sweep(new List<Curve> { seg }, side, profileLoops, options)); }
            catch (Exception exSeg) { firstSegError ??= exSeg.Message; }
        }
        if (firstSegError != null) note += $" / {firstSegError}";
        return solids;
    }

    /// <summary>
    /// Sweep the profile along <paramref name="path"/>. The profile's local X
    /// maps to the run's outward normal at the path start, local Y to world Z,
    /// so a profile drawn like a wall-sweep profile (origin at the back-bottom
    /// corner, molding growing +X out and +Y up) sits on the cabinet's top edge
    /// and projects outward.
    /// </summary>
    private static Solid Sweep(IList<Curve> path, int side, IList<CurveLoop> loops, SolidOptions options)
    {
        var first  = path[0];
        var origin = first.GetEndPoint(0);
        var d      = first.ComputeDerivatives(first.GetEndParameter(0), false).BasisX;
        var tangent = new XYZ(d.X, d.Y, 0);
        if (tangent.GetLength() < 1e-9)
        {
            var chord = first.GetEndPoint(1) - first.GetEndPoint(0);
            tangent = new XYZ(chord.X, chord.Y, 0);
        }
        tangent = tangent.Normalize();
        var outward = XYZ.BasisZ.CrossProduct(tangent) * side;

        var frame = Transform.Identity;
        frame.Origin = origin;
        frame.BasisX = outward;
        frame.BasisY = XYZ.BasisZ;
        frame.BasisZ = outward.CrossProduct(XYZ.BasisZ);   // = ∓tangent → profile plane ⟂ path

        var profileLoops = new List<CurveLoop>();
        foreach (var loop in loops)
            profileLoops.Add(CurveLoop.Create(loop.Select(c => c.CreateTransformed(frame)).ToList()));

        var pathLoop = CurveLoop.Create(path.ToList());
        return GeometryCreationUtilities.CreateSweptGeometry(
            pathLoop, 0, first.GetEndParameter(0), profileLoops, options);
    }
}
