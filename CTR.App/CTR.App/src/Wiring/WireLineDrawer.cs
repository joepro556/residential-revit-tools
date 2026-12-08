// =============================================================================
// CTR.App — Draw from Lines (3D Wiring)
// =============================================================================
// Wiring runs drawn along lines the user sketched in plan. Each chain of
// detail / model lines (joined end to end) becomes one conduit run, in the run
// plane the 3D Wiring rules give that pair (above the ceiling, below the
// floor, between floors — WireRouter.PlaneFor), dropping at each end into the
// nearest device's box or into the top of the panel (within Snap of the line's
// end). The circuit is the one holding both ends — for a homerun, the panel's
// circuit holding the device.
//
//   * a square connector joins each drop to its line end (the first leg runs
//     square out of the device's wall); a line drawn at an angle is followed
//     as drawn, a curved line by its chord;
//   * jogs too short for two bends are straightened like automatic runs
//     (ConduitShaper);
//   * the run replaces the one between the same two ends (automatic or drawn)
//     and is marked Wire.Edited = Yes, so 3D Wiring keeps it;
//   * the lines of every run drawn are deleted; lines that couldn't be used
//     stay, with the reason in the results.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.App.Trim;

namespace CTR.App.Wiring;

internal sealed class DrawnRun
{
    public bool Ok { get; set; }
    public string Text { get; set; } = "";
    public List<ElementId> Lines   { get; } = new();
    public List<ElementId> Created { get; } = new();
    public int OpenBends { get; set; }
}

internal static class WireLineDrawer
{
    /// <summary>A line's end connects to a device's box or the panel within this (feet).</summary>
    public const double Snap = 3.0;
    private const double JoinTolerance = 0.1;

    private sealed class Chain
    {
        public List<(double X, double Y)> Points { get; } = new();
        public List<ElementId> Lines { get; } = new();
    }

    public static List<DrawnRun> Draw(Document doc, IReadOnlyList<CurveElement> lines, Wiring3DSettings settings,
                                      ConduitSpec spec)
    {
        var results = new List<DrawnRun>();
        var chains = Chains(lines, results);
        if (chains.Count == 0) return results;

        // ---- The model: devices, panels, circuits, the rules ---------------------------------------
        var (scene, _) = CircuitReportBuilder.Run(doc, new CircuitReportSummary());
        var circuits = scene.CircuitInfos.Values.Where(c => c.PanelId >= 0).ToList();
        var notes = new List<string>();
        var (plan, _) = WiringPlanReader.Read(scene, circuits, settings.PlenumClearance, notes);
        var panels = scene.PanelCircuits.Keys.ToHashSet();
        var opt = WiringRun.Options(settings, spec);
        var stories = WiringRun.Stories(plan);
        var existing = ConduitBuilder.Existing(doc);

        using var t = new Transaction(doc, "CT | Revit — Draw Wiring from Lines");
        t.Start();
        WiringRun.Failures.Attach(t, notes);
        string? bindError = WiringParameters.EnsureBindings(doc);
        if (bindError != null) notes.Add("Parameters: " + bindError);
        var drawn = new List<(List<ElementId>, WireRunRecord)>();

        foreach (var chain in chains)
        {
            var outcome = new DrawnRun();
            outcome.Lines.AddRange(chain.Lines);
            results.Add(outcome);
            var poly = chain.Points;

            // ---- Ends → device / panel → circuit ------------------------------------------------------
            var endA = Nearest(plan, poly[0]);
            var endB = Nearest(plan, poly[^1]);
            if (endA == null || endB == null || endA.Id == endB.Id)
            {
                outcome.Text = $"{Lines(chain)}: each end must be within {Feet(Snap)} of a device's box or the panel "
                             + "(two different ones).";
                continue;
            }
            if (panels.Contains(endA.Id)) { (endA, endB) = (endB, endA); poly.Reverse(); }   // device first
            bool toPanel = panels.Contains(endB.Id);
            if (panels.Contains(endA.Id))
            {
                outcome.Text = $"{Lines(chain)}: a run can't go from a panel to a panel.";
                continue;
            }

            var circuit = toPanel
                ? circuits.FirstOrDefault(c => c.PanelId == endB.Id && Members(scene, c.Id).Contains(endA.Id))
                : circuits.OrderByDescending(c => c.Topo.Links.Any(l => (l.A == endA.Id && l.B == endB.Id) || (l.A == endB.Id && l.B == endA.Id)))
                          .FirstOrDefault(c => Members(scene, c.Id).Contains(endA.Id) && Members(scene, c.Id).Contains(endB.Id));
            if (circuit == null)
            {
                outcome.Text = toPanel
                    ? $"{Lines(chain)}: {endA.Name} isn't on a circuit of that panel."
                    : $"{Lines(chain)}: {endA.Name} and {endB.Name} aren't on the same circuit.";
                continue;
            }

            // ---- The route: drop, connector, the lines, connector, drop --------------------------------
            var (z, topA, topB, _) = WireRouter.PlaneFor(plan, endA, endB, toPanel, opt);
            var (ax, ay) = WireRouter.DropPoint(plan, endA);
            var (bx, by) = WireRouter.DropPoint(plan, endB);
            var pts = new List<V3> { new(ax, ay, topA ? endA.TopZ : endA.BottomZ), new(ax, ay, z) };
            foreach (var p in Connector(plan, endA, (ax, ay), poly[0], leaving: true)) pts.Add(new V3(p.X, p.Y, z));
            foreach (var p in poly) pts.Add(new V3(p.X, p.Y, z));
            foreach (var p in Connector(plan, endB, poly[^1], (bx, by), leaving: false)) pts.Add(new V3(p.X, p.Y, z));
            pts.Add(new V3(bx, by, z));
            pts.Add(new V3(bx, by, topB ? endB.TopZ : endB.BottomZ));
            pts = WireRouter.Clean(pts);
            ConduitShaper.Straighten(pts, opt.MinLeg,
                new DropSlide(WireRouter.SlideAlong(plan, endA.Id), opt.MaxDropShift),
                toPanel ? DropSlide.None : new DropSlide(WireRouter.SlideAlong(plan, endB.Id), opt.MaxDropShift));

            var record = new WireRunRecord
            {
                CircuitId = circuit.Id,
                Circuit   = circuit.Label,
                Panel     = circuit.PanelName ?? "",
                Kind      = toPanel ? "Homerun" : "Device",
                From      = endA.Id,
                To        = endB.Id,
                FromName  = endA.Name,
                ToName    = endB.Name,
                Route     = "Drawn",
                Manual    = true,
            };

            // ---- Replace the run between the same two ends, draw, use up the lines -----------------------
            var same = existing.Where(e => e.Rec.SameRun(circuit.Id, record.Kind, endA.Id, endB.Id)).ToList();
            foreach (var e in same)
            {
                ConduitBuilder.Delete(doc, e.Ids);
                existing.Remove(e);
            }

            var run = WiringRun.DrawOne(doc, spec, pts, record, stories, out string? error);
            if (run == null)
            {
                outcome.Text = $"{circuit.Label}: {endA.Name} → {endB.Name} could not be drawn ({error ?? "unknown reason"}).";
                continue;
            }
            ConduitBuilder.Delete(doc, chain.Lines);
            drawn.Add((run.Conduits, record));
            outcome.Ok = true;
            outcome.OpenBends = run.OpenBends;
            outcome.Created.AddRange(run.Ids);
            outcome.Text = $"{circuit.Label}: {endA.Name} → {endB.Name} ({(toPanel ? "homerun" : "device to device")}), "
                         + LengthText.Format(doc, run.Length)
                         + (same.Count > 0 ? ", replacing the run drawn before" : "")
                         + (run.OpenBends > 0 ? $" — {run.OpenBends} bend(s) left open (too tight)" : "")
                         + ".";
        }

        try
        {
            doc.Regenerate();
            ConduitBuilder.StampRuns(doc, drawn);
        }
        catch { /* the Conduit Runs just don't carry the Wire.* values */ }
        t.Commit();

        foreach (var n in notes.Where(n => n.StartsWith("Parameters") || n.StartsWith("Revit")))
            results.Add(new DrawnRun { Text = n });
        return results;
    }

    // =========================================================================
    // Lines → chains
    // =========================================================================

    /// <summary>
    /// The lines as chains joined end to end (curves by their chords). Lines that branch or close on
    /// themselves are reported in <paramref name="problems"/> instead.
    /// </summary>
    private static List<Chain> Chains(IReadOnlyList<CurveElement> lines, List<DrawnRun> problems)
    {
        var pieces = new List<(ElementId Id, (double X, double Y) A, (double X, double Y) B)>();
        foreach (var l in lines)
        {
            var c = l.GeometryCurve;
            if (c == null || !c.IsBound) continue;
            var a = c.GetEndPoint(0);
            var b = c.GetEndPoint(1);
            if (Dist((a.X, a.Y), (b.X, b.Y)) < 1e-3) continue;
            pieces.Add((l.Id, (a.X, a.Y), (b.X, b.Y)));
        }

        // Groups of pieces touching end to end.
        int n = pieces.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        bool Touch((double X, double Y) p, (double X, double Y) q) => Dist(p, q) <= JoinTolerance;
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
                if (Touch(pieces[i].A, pieces[j].A) || Touch(pieces[i].A, pieces[j].B)
                    || Touch(pieces[i].B, pieces[j].A) || Touch(pieces[i].B, pieces[j].B))
                    parent[Find(i)] = Find(j);

        var chains = new List<Chain>();
        foreach (var group in Enumerable.Range(0, n).GroupBy(Find).Select(g => g.ToList()))
        {
            // Every end touches at most one other piece; exactly two ends are free (an open chain).
            int Degree(int self, (double X, double Y) p)
                => group.Count(k => k != self && (Touch(pieces[k].A, p) || Touch(pieces[k].B, p)));
            bool branch = group.Any(i => Degree(i, pieces[i].A) > 1 || Degree(i, pieces[i].B) > 1);
            var free = group.SelectMany(i => new[] { (i, AtA: true), (i, AtA: false) })
                            .Where(e => Degree(e.i, e.AtA ? pieces[e.i].A : pieces[e.i].B) == 0).ToList();
            if (branch || free.Count != 2)
            {
                var bad = new DrawnRun
                {
                    Text = $"{group.Count} line(s) {(branch ? "branch" : "close on themselves")} — draw one chain of lines per run.",
                };
                bad.Lines.AddRange(group.Select(i => pieces[i].Id));
                problems.Add(bad);
                continue;
            }

            var chain = new Chain();
            var used = new HashSet<int>();
            int cur = free[0].i;
            var at = free[0].AtA ? pieces[cur].A : pieces[cur].B;   // the free end we start from
            chain.Points.Add(at);
            while (true)
            {
                used.Add(cur);
                chain.Lines.Add(pieces[cur].Id);
                var far = Touch(pieces[cur].A, at) ? pieces[cur].B : pieces[cur].A;
                chain.Points.Add(far);
                int next = group.FirstOrDefault(k => !used.Contains(k) && (Touch(pieces[k].A, far) || Touch(pieces[k].B, far)), -1);
                if (next < 0) break;
                cur = next;
                at = far;
            }
            chains.Add(chain);
        }
        return chains;
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static HashSet<long> Members(CircuitReportBuilder.Ctx scene, long circuitId)
        => scene.CircuitMembers.TryGetValue(circuitId, out var m) ? m : new HashSet<long>();

    /// <summary>The device or panel whose drop is nearest (x, y), within <see cref="Snap"/>.</summary>
    private static RouteDevice? Nearest(RoutePlan plan, (double X, double Y) p)
    {
        RouteDevice? best = null;
        double bestD = Snap;
        foreach (var d in plan.Devices.Values)
        {
            double dist = Dist(WireRouter.DropPoint(plan, d), p);
            if (dist <= bestD) { bestD = dist; best = d; }
        }
        return best;
    }

    /// <summary>
    /// Square link between a device's drop and a line end: one leg when they line up, else an L whose
    /// leg at the device runs square out of its wall.
    /// </summary>
    private static List<(double X, double Y)> Connector(RoutePlan plan, RouteDevice d, (double X, double Y) from,
                                                        (double X, double Y) to, bool leaving)
    {
        var list = new List<(double X, double Y)>();
        if (Math.Abs(from.X - to.X) < 0.05 || Math.Abs(from.Y - to.Y) < 0.05) { list.Add(to); return list; }

        bool outAlongX = true;
        if (d.WallId is long w && plan.Walls.TryGetValue(w, out var wall))
            outAlongX = Math.Abs(wall.DirY) > Math.Abs(wall.DirX);   // square out of the wall
        // Leaving the device: first leg along its out-direction. Arriving: last leg along it.
        bool firstAlongX = leaving ? outAlongX : !outAlongX;
        list.Add(firstAlongX ? (to.X, from.Y) : (from.X, to.Y));
        list.Add(to);
        return list;
    }

    private static string Lines(Chain c) => c.Lines.Count == 1 ? "1 line" : $"{c.Lines.Count} lines";

    private static string Feet(double feet) => feet == Math.Floor(feet) ? $"{feet:0} ft" : $"{feet:0.#} ft";

    private static double Dist((double X, double Y) a, (double X, double Y) b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
