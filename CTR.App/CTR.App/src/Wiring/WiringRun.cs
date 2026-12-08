// =============================================================================
// CTR.App — 3D Wiring: route and draw a set of circuits
// =============================================================================
// The core of the 3D Wiring command: route the chosen circuits
// (WiringPlanReader → WireRouter, conduit-shaped: jogs straightened, crossings
// stacked) and draw every cable as a conduit run (ConduitBuilder) in ONE
// transaction, replacing the circuits' runs drawn before. Runs KEPT by
// Wire.Edited (drawn from lines, or ticked by hand) aren't deleted and the
// homerun / run they stand for isn't routed again.
//
// Each run is drawn in its own sub-transaction: one that can't be drawn at all
// is rolled back and reported, the others stand. Warnings are swallowed;
// errors Revit can resolve itself (its default resolution) are resolved and
// reported, so one bad piece never loses the whole run of the command.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.Wiring;

internal sealed class WiringRunResult
{
    public List<ElementId> Created { get; } = new();
    public int    Runs      { get; set; }
    public int    Homeruns  { get; set; }
    public int    Removed   { get; set; }
    public int    Failed    { get; set; }
    public int    Kept      { get; set; }
    public int    Bends     { get; set; }
    public int    OpenBends { get; set; }
    public double Total     { get; set; }
    public int    Straightened { get; set; }
    public int    Raised    { get; set; }
    public int    MaxTier   { get; set; }
    public double TierStep  { get; set; }
    public ConduitSpec? Conduit { get; set; }
    public Dictionary<long, (int Count, double Length)> PerCircuit { get; } = new();
    public Dictionary<CableRoute, int> ByRoute { get; } = new();
    public List<string> Notes { get; } = new();
}

internal static class WiringRun
{
    public static WiringRunResult Draw(Document doc, CircuitReportBuilder.Ctx scene,
                                       IReadOnlyList<CircuitReportBuilder.CircuitInfo> chosen,
                                       Wiring3DSettings settings, ConduitSpec spec, bool replace)
    {
        var res = new WiringRunResult { Conduit = spec };
        var ids = chosen.Select(c => c.Id).ToHashSet();

        // ---- Plan, minus the runs that are kept ---------------------------------------------------
        var (plan, routeCircuits) = WiringPlanReader.Read(scene, chosen, settings.PlenumClearance, res.Notes);
        var existing = ConduitBuilder.Existing(doc, ids);
        var kept = existing.Where(e => e.Kept).ToList();
        foreach (var rc in routeCircuits)
        {
            rc.Links.RemoveAll(l => kept.Any(k => k.Rec.SameRun(rc.Id, "Device", l.A, l.B)));
            rc.Homeruns.RemoveAll(h => kept.Any(k => k.Rec.SameRun(rc.Id, "Homerun", h, rc.PanelId)));
        }
        res.Kept = kept.Count;

        var opt = Options(settings, spec);
        var route = WireRouter.Route(plan, routeCircuits, opt);
        res.Notes.AddRange(route.Notes);
        res.Straightened = route.Straightened;
        res.Raised = route.Raised;
        res.MaxTier = route.MaxTier;
        res.TierStep = opt.TierStep;

        // ---- Draw ---------------------------------------------------------------------------------------
        var labels = chosen.ToDictionary(c => c.Id);
        var stories = Stories(plan);
        using var t = new Transaction(doc, "CT | Revit — 3D Wiring");
        t.Start();
        Failures.Attach(t, res.Notes);

        string? bindError = WiringParameters.EnsureBindings(doc);
        if (bindError != null) res.Notes.Add("Parameters: " + bindError);

        if (replace)
        {
            var old = existing.Where(e => !e.Kept).ToList();
            ConduitBuilder.Delete(doc, old.SelectMany(e => e.Ids));
            var legacy = ConduitBuilder.Legacy(doc, ids);
            ConduitBuilder.Delete(doc, legacy);
            res.Removed = old.Count + legacy.Count;
        }

        var drawn = new List<(List<ElementId>, WireRunRecord)>();
        foreach (var cable in route.Cables)
        {
            var ci = labels[cable.CircuitId];
            var record = new WireRunRecord
            {
                CircuitId = cable.CircuitId,
                Circuit   = ci.Label,
                Panel     = ci.PanelName ?? "",
                Kind      = cable.Kind == CableKind.Homerun ? "Homerun" : "Device",
                From      = cable.From,
                To        = cable.To,
                FromName  = plan.Devices.TryGetValue(cable.From, out var f) ? f.Name : cable.From.ToString(),
                ToName    = plan.Devices.TryGetValue(cable.To, out var to) ? to.Name : cable.To.ToString(),
                Route     = RouteText(cable.Route),
            };

            var run = DrawOne(doc, spec, cable.Points, record, stories, out string? error);
            if (run == null)
            {
                res.Failed++;
                res.Notes.Add($"{ci.Label}: {record.FromName} → {record.ToName} could not be drawn ({error ?? "unknown reason"}).");
                continue;
            }
            if (run.OpenBends > 0)
                res.Notes.Add($"{ci.Label}: {record.FromName} → {record.ToName}: {run.OpenBends} bend(s) left open (too tight).");

            res.Created.AddRange(run.Ids);
            drawn.Add((run.Conduits, record));
            res.Runs++;
            res.Bends += run.Bends;
            res.OpenBends += run.OpenBends;
            res.Total += run.Length;
            if (cable.Kind == CableKind.Homerun) res.Homeruns++;
            res.PerCircuit[cable.CircuitId] = res.PerCircuit.TryGetValue(cable.CircuitId, out var pc)
                ? (pc.Count + 1, pc.Length + run.Length)
                : (1, run.Length);
            res.ByRoute[cable.Route] = res.ByRoute.TryGetValue(cable.Route, out int n) ? n + 1 : 1;
        }

        try
        {
            doc.Regenerate();
            ConduitBuilder.StampRuns(doc, drawn);
        }
        catch { /* the Conduit Runs just don't carry the Wire.* values */ }

        t.Commit();
        return res;
    }

    /// <summary>One run in its own sub-transaction (rolled back when it can't be drawn at all).</summary>
    public static ConduitRunResult? DrawOne(Document doc, ConduitSpec spec, IReadOnlyList<V3> points, WireRunRecord record,
                                            IReadOnlyList<(double FloorZ, long LevelId)> stories, out string? error)
    {
        error = null;
        using var st = new SubTransaction(doc);
        st.Start();
        try
        {
            var run = ConduitBuilder.Draw(doc, spec, points, record, stories);
            st.Commit();
            return run;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            st.RollBack();
            return null;
        }
    }

    /// <summary>
    /// The router's options for the chosen conduit: cables at a box and lanes of a bundle side by side,
    /// an outside diameter plus a quarter inch apart (half an inch with fittings, whose bodies are
    /// fatter; at least 1") — same-radius bends on side-by-side lanes stay that far apart too; runs
    /// that cross stacked an outside diameter plus an inch apart (at least 2"); a leg between two bends
    /// at least two bend radii plus an inch (a fitting's body wants a little more); in-wall runs high
    /// enough over the box for the bend.
    /// </summary>
    public static RouteOptions Options(Wiring3DSettings settings, ConduitSpec spec)
    {
        double r = (spec.BendRadius > 0 ? spec.BendRadius : 6 * spec.Nominal) + (spec.WithFittings ? 1.0 / 12 : 0);
        double spacing = Math.Max(1.0 / 12, spec.Outer + (spec.WithFittings ? 0.5 : 0.25) / 12);
        return new RouteOptions
        {
            UpperFloors = settings.UpperFloors,
            InWallRise  = Math.Max(settings.InWallRise, r + 1.0 / 12),
            SlotSpacing = spacing,
            WallOffset  = settings.HomerunOffset,
            MinLeg      = 2 * r + 1.0 / 12,
            TierStep    = Math.Max(2.0 / 12, spec.Outer + 1.0 / 12),
        };
    }

    /// <summary>Story floor heights and levels, for hosting each piece.</summary>
    public static List<(double FloorZ, long LevelId)> Stories(RoutePlan plan)
        => plan.Stories.Select(s => (s.FloorZ, s.LevelId)).ToList();

    public static string RouteText(CableRoute r) => r switch
    {
        CableRoute.InWall        => "In wall",
        CableRoute.Corner        => "Around corner",
        CableRoute.Above         => "Above ceiling",
        CableRoute.Below         => "Below floor",
        CableRoute.BetweenFloors => "Between floors",
        _                        => r.ToString(),
    };

    /// <summary>
    /// Warnings are deleted (a bubble per piece helps nobody); errors Revit can resolve itself are
    /// resolved with its default and reported, so the transaction still commits.
    /// </summary>
    internal sealed class Failures : IFailuresPreprocessor
    {
        private readonly List<string> _notes;
        private Failures(List<string> notes) { _notes = notes; }

        public static void Attach(Transaction t, List<string> notes)
        {
            var fho = t.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(new Failures(notes));
            t.SetFailureHandlingOptions(fho);
        }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            bool resolved = false;
            foreach (var f in accessor.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning)
                {
                    accessor.DeleteWarning(f);
                    continue;
                }
                if (!f.HasResolutions()) continue;
                try
                {
                    _notes.Add("Revit: " + f.GetDescriptionText() + " (resolved)");
                    accessor.ResolveFailure(f);
                    resolved = true;
                }
                catch { /* left for Revit to show */ }
            }
            return resolved ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
        }
    }
}
