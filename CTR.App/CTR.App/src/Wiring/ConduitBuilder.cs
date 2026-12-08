// =============================================================================
// CTR.App — Conduit runs (3D Wiring)
// =============================================================================
// Draws a routed cable as a real conduit run: one Conduit per straight leg, of
// the chosen type and trade size, joined at every corner by the type's bend
// (Document.NewElbowFitting). The pieces are CONNECTED, so Revit's own tools
// edit the run like any conduit — move a piece and the bends and the pieces
// either side follow; change a piece's offset to raise it. A bend Revit can't
// fit (legs too short for its radius, a turn too sharp) is left open and
// counted — the two pieces meet at the corner unconnected.
//
// Each piece sits on the story level at or below its lower end (Conduit.Create
// picks the nearest level when there is none). Identity: every piece carries
// the run's record (WireRunStorage) and the Wire.* parameters; StampRuns gives
// the Conduit Run elements Revit forms from them the Wire.* values too.
//
// Earlier builds drew each cable as a DirectShape tagged ApplicationDataId
// "Wiring3D|<circuit id>" (Legacy): those are replaced like any other run.
// =============================================================================

using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;

namespace CTR.App.Wiring;

internal sealed class ConduitRunResult
{
    /// <summary>Every piece and bend created.</summary>
    public List<ElementId> Ids      { get; } = new();
    public List<ElementId> Conduits { get; } = new();
    public int    Bends     { get; set; }
    public int    OpenBends { get; set; }
    public double Length    { get; set; }
}

/// <summary>A run already in the model: its record, pieces, and whether a re-run keeps it.</summary>
internal sealed class ExistingRun
{
    public ExistingRun(WireRunRecord rec) { Rec = rec; }
    public WireRunRecord   Rec  { get; }
    public List<ElementId> Ids  { get; } = new();
    public bool            Kept { get; set; }
}

internal static class ConduitBuilder
{
    private const string LegacyPrefix = "Wiring3D|";
    // Points closer than this are merged before drawing (feet): Revit can't make a shorter piece.
    private const double MergeDistance = 0.01;

    /// <summary>Draw one run (inside a transaction). Throws when a piece can't be created at all.</summary>
    public static ConduitRunResult Draw(Document doc, ConduitSpec spec, IReadOnlyList<V3> route, WireRunRecord rec,
                                        IReadOnlyList<(double FloorZ, long LevelId)> stories)
    {
        var res = new ConduitRunResult();
        var pts = Merge(route);
        if (pts.Count < 2) throw new InvalidOperationException("the run is too short to draw");

        var conduits = new List<Conduit>();
        for (int i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            var c = Conduit.Create(doc, spec.TypeId, a, b, LevelFor(stories, Math.Min(a.Z, b.Z)));
            try { c.get_Parameter(BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM)?.Set(spec.Nominal); }
            catch { /* the type's default size */ }
            conduits.Add(c);
            res.Length += a.DistanceTo(b);
        }

        var bends = new List<FamilyInstance>();
        for (int i = 0; i + 1 < conduits.Count; i++)
        {
            var at = pts[i + 1];
            var c1 = EndAt(conduits[i], at);
            var c2 = EndAt(conduits[i + 1], at);
            if (c1 == null || c2 == null) { res.OpenBends++; continue; }
            try
            {
                var bend = doc.Create.NewElbowFitting(c1, c2);
                if (bend != null) { bends.Add(bend); res.Bends++; }
                else res.OpenBends++;
            }
            catch
            {
                res.OpenBends++;   // too tight for the bend (or too sharp): the corner stays open
            }
        }

        var meta = Meta(rec);
        foreach (Element el in conduits.Cast<Element>().Concat(bends))
        {
            WiringParameters.Write(el, meta, rec.Manual);
            WireRunStorage.Save(el, rec);
            res.Ids.Add(el.Id);
        }
        res.Conduits.AddRange(conduits.Select(c => c.Id));
        return res;
    }

    /// <summary>
    /// After a regeneration, write the Wire.* values onto the Conduit Run(s) each drawn run formed
    /// (best effort — when Conduit Runs can't carry the parameters nothing happens).
    /// </summary>
    public static void StampRuns(Document doc, IEnumerable<(List<ElementId> Conduits, WireRunRecord Rec)> runs)
    {
        foreach (var (ids, rec) in runs)
        {
            var meta = Meta(rec);
            var done = new HashSet<ElementId>();
            foreach (var id in ids)
            {
                try
                {
                    if (doc.GetElement(id) is not Conduit c) continue;
                    var runId = c.RunId;
                    if (runId == null || runId == ElementId.InvalidElementId || !done.Add(runId)) continue;
                    if (doc.GetElement(runId) is { } run) WiringParameters.Write(run, meta, null);
                }
                catch { /* the pieces are right either way */ }
            }
        }
    }

    // =========================================================================
    // Runs already in the model
    // =========================================================================

    /// <summary>
    /// The runs 3D Wiring drew (optionally only those of <paramref name="circuits"/>). A run is KEPT when
    /// Wire.Edited is Yes on any of its pieces — or, where no piece has the parameter, when it was drawn
    /// from lines.
    /// </summary>
    public static List<ExistingRun> Existing(Document doc, ISet<long>? circuits = null)
    {
        var runs = new Dictionary<(long, string, long, long), ExistingRun>();
        var readable = new HashSet<(long, string, long, long)>();
        if (!WireRunStorage.AnySchemaLoaded) return new();

        var filter = new LogicalOrFilter(new ElementCategoryFilter(BuiltInCategory.OST_Conduit),
                                         new ElementCategoryFilter(BuiltInCategory.OST_ConduitFitting));
        foreach (var el in new FilteredElementCollector(doc).WherePasses(filter).WhereElementIsNotElementType())
        {
            if (el is DirectShape) continue;   // an earlier build's cable (Conduits category too): see Legacy
            var rec = WireRunStorage.Load(el);
            if (rec == null || (circuits != null && !circuits.Contains(rec.CircuitId))) continue;
            if (!runs.TryGetValue(rec.Key, out var run))
            {
                runs[rec.Key] = run = new ExistingRun(rec) { Kept = false };
            }
            run.Ids.Add(el.Id);
            if (WiringParameters.Edited(el) is bool edited)
            {
                readable.Add(rec.Key);
                if (edited) run.Kept = true;
            }
        }
        foreach (var (key, run) in runs)
            if (!readable.Contains(key)) run.Kept = run.Rec.Manual;
        return runs.Values.ToList();
    }

    /// <summary>Cables drawn as DirectShapes by earlier builds (optionally only those of <paramref name="circuits"/>).</summary>
    public static List<ElementId> Legacy(Document doc, ISet<long>? circuits = null)
    {
        var ids = new List<ElementId>();
        foreach (var el in new FilteredElementCollector(doc).OfClass(typeof(DirectShape)))
        {
            string? data = ((DirectShape)el).ApplicationDataId;
            if (data == null || !data.StartsWith(LegacyPrefix, StringComparison.Ordinal)) continue;
            if (!long.TryParse(data.Substring(LegacyPrefix.Length), out long c)) continue;
            if (circuits == null || circuits.Contains(c)) ids.Add(el.Id);
        }
        return ids;
    }

    /// <summary>Delete elements one by one (a piece inside a group, say, stays). Returns how many went.</summary>
    public static int Delete(Document doc, IEnumerable<ElementId> ids)
    {
        int n = 0;
        foreach (var id in ids.ToList())
        {
            try
            {
                if (doc.GetElement(id) == null) continue;   // went with something deleted before it
                doc.Delete(id);
                n++;
            }
            catch { /* left in place */ }
        }
        return n;
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static CableMeta Meta(WireRunRecord r)
        => new(r.Circuit, r.Panel, r.Kind, r.Route, r.FromName, r.ToName);

    /// <summary>The route as model points, legs shorter than Revit can draw merged (both ends kept).</summary>
    private static List<XYZ> Merge(IReadOnlyList<V3> route)
    {
        var kept = new List<XYZ>();
        foreach (var v in route)
        {
            var p = new XYZ(v.X, v.Y, v.Z);
            if (kept.Count == 0 || p.DistanceTo(kept[^1]) > MergeDistance) kept.Add(p);
        }
        if (kept.Count >= 2 && route.Count > 0)
        {
            var last = route[^1];
            kept[^1] = new XYZ(last.X, last.Y, last.Z);   // the run ends exactly at the box
        }
        return kept;
    }

    /// <summary>The story level at or below <paramref name="z"/> (invalid = let Revit pick the nearest).</summary>
    private static ElementId LevelFor(IReadOnlyList<(double FloorZ, long LevelId)> stories, double z)
    {
        long best = -1;
        double bestZ = double.MinValue;
        foreach (var (floor, id) in stories)
            if (id >= 0 && floor <= z + 0.01 && floor > bestZ) { bestZ = floor; best = id; }
        if (best < 0 && stories.Count > 0)
        {
            var lowest = stories.Where(s => s.LevelId >= 0).OrderBy(s => s.FloorZ).FirstOrDefault();
            best = lowest.LevelId > 0 ? lowest.LevelId : -1;
        }
        return best >= 0 ? new ElementId(best) : ElementId.InvalidElementId;
    }

    /// <summary>The end connector of <paramref name="c"/> nearest <paramref name="p"/>.</summary>
    private static Connector? EndAt(MEPCurve c, XYZ p)
    {
        Connector? best = null;
        double bestD = double.MaxValue;
        foreach (Connector k in c.ConnectorManager.Connectors)
        {
            if (k.ConnectorType != ConnectorType.End) continue;
            double d = k.Origin.DistanceTo(p);
            if (d < bestD) { bestD = d; best = k; }
        }
        return best;
    }
}
