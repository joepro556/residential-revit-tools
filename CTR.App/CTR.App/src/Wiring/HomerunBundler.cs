// =============================================================================
// CTR.App — Homerun bundles (3D Wiring, phase 3)
// =============================================================================
// The way an electrician brings homeruns back (the user's method), in the run
// plane above the panel floor's ceiling. PURE C# (testable offline). Works in
// the PANEL'S FRAME (PlaneKit): u along the panel's wall, n square to it,
// origin = the panel on its wall — every leg is parallel or perpendicular to
// the panel.
//
//   1. QUADRANTS  the house (the framed walls of the panel's floor that hang
//                 together with the panel's wall or a homerun device's — stray
//                 walls elsewhere in the model don't count) is split into four
//                 quadrants around its centre; every homerun belongs to the
//                 quadrant its drop is in (a device upstairs drops through the
//                 floor where it is).
//   2. COLLECTION the quadrant's homerun FARTHEST from the panel sets where the
//                 quadrant gathers: the middle of a hallway or other corridor
//                 (two parallel walls 3–7 ft apart, at least 6 ft long, nothing
//                 between them, not a closet / bath / pantry / laundry), else the
//                 middle of the quadrant's homeruns — always somewhere closer to
//                 the panel than that farthest device, and inside the house. A
//                 homerun on the other side of the panel's wall from its
//                 quadrant's run joins a run on its own side instead.
//   3. GATHER     the quadrant's homeruns run there: a step straight out of the
//                 device's wall (WallOffset clear of its face), then an L or a Z
//                 — the cheapest, where running beside a wall costs extra and
//                 running along another cable costs less (cables combine). A
//                 homerun already closer to the panel than the collection point
//                 joins the bundle along its run instead.
//   4. TO PANEL   the bundle runs parallel to the panel's wall until it is
//                 level with the panel, turns 90° and goes straight to it, then
//                 down into the top of the panel. Its lane is picked so the
//                 whole bundle stays WallOffset clear of walls it runs beside
//                 and of the other quadrants' bundles.
//   LANES         cables lie side by side, SlotSpacing apart, ordered so none
//                 cross: cables coming from the panel-wall side take the inner
//                 lanes (the last to reach the run innermost), those from the
//                 far side the outer ones (the last outermost); the inner cable
//                 turns to the panel first.
//                 Every homerun gets its own slot along the panel. (Feeders that
//                 end up sharing a line are spread by LaneSeparator.)
// =============================================================================

namespace CTR.App.Wiring;

internal static class HomerunBundler
{
    /// <summary>A homerun to route: its device drop and where it enters the panel wall.</summary>
    internal sealed class Request
    {
        public Request(object key, RouteDevice device, double legX, double legY, double deviceZ)
        {
            Key = key; Device = device; LegX = legX; LegY = legY; DeviceZ = deviceZ;
        }
        public object      Key     { get; }
        public RouteDevice Device  { get; }
        /// <summary>Plan position of the device's vertical leg (slot included).</summary>
        public double LegX { get; }
        public double LegY { get; }
        /// <summary>Box top / bottom the cable leaves from.</summary>
        public double DeviceZ { get; }
    }

    private const double CorridorMinGap = 3.0;   // face to face (feet)
    private const double CorridorMaxGap = 7.0;
    private const double CorridorMinLen = 6.0;

    private sealed class Corridor
    {
        public Corridor(bool alongU, double fixedAt, double lo, double hi)
        {
            AlongU = alongU; Fixed = fixedAt; Lo = lo; Hi = hi;
        }
        public bool   AlongU { get; }
        public double Fixed  { get; }
        public double Lo     { get; }
        public double Hi     { get; }
    }

    private sealed class Cable
    {
        public Cable(Request r) { Request = r; }
        public Request Request { get; }
        public (double U, double N) Drop { get; set; }
        /// <summary>Step-out candidates square out of the device's wall (empty = none).</summary>
        public List<(double U, double N)> StepOuts { get; set; } = new();
        public (double U, double N) Start { get; set; }   // after the step-out
        public double Reach { get; set; }                 // Manhattan distance to the panel
        public double JoinU { get; set; }                 // where it joins the parallel run
        public double EntryU { get; set; }                // where its feeder first reaches the run's line
        public int    JoinSide { get; set; }              // -1 panel-wall side, 0 at the start, +1 far side
        public double LaneN { get; set; }
        public double Slot { get; set; }
    }

    private sealed class Bundle
    {
        public List<Cable> Cables { get; } = new();
        public double StartU { get; set; }     // collection point
        public double StartN { get; set; }
        public double TrunkN { get; set; }     // inner lane of the parallel run
        public int    Sigma  { get; set; }     // side of the panel wall the run is on (+1 / −1)
    }

    // =========================================================================
    // Entry point
    // =========================================================================

    /// <summary>
    /// Route every homerun of <paramref name="requests"/> to <paramref name="panel"/> in the plane
    /// <paramref name="z"/>. Returns the 3D points per request key (device box → panel top) and adds
    /// every leg to <paramref name="tracks"/> so later cables can combine with them.
    /// </summary>
    public static Dictionary<object, List<V3>> Route(RoutePlan plan, RouteDevice panel, double z,
                                                     IReadOnlyList<Request> requests, RouteOptions opt,
                                                     List<string> notes, PlaneTracks tracks)
    {
        var result = new Dictionary<object, List<V3>>();
        if (requests.Count == 0) return result;

        var storyWalls = plan.Walls.Values
            .Where(w => w.Story == panel.Story && w.Width > 0.2 && w.Length > 0.3)
            .ToList();
        if (storyWalls.Count == 0)
        {
            notes.Add("Homeruns were drawn straight to the panel: the panel's floor has no walls.");
            return result;
        }

        RouteWall? pw = panel.WallId is long pwId && plan.Walls.TryGetValue(pwId, out var pwall) ? pwall : null;
        var frame = PlaneKit.FrameFor(plan, panel);
        var walls = PlaneKit.LocalWalls(storyWalls, frame);
        var laid = tracks.In(z);
        double face = opt.WallOffset;
        double s = opt.SlotSpacing;

        // ---- House, quadrants ------------------------------------------------------------------
        var house = House(storyWalls, pw, panel, requests.Select(r => (r.LegX, r.LegY)).ToList());
        var corners = house.SelectMany(w => new[] { frame.Local(w.Ax, w.Ay), frame.Local(w.Bx, w.By) }).ToList();
        double u0 = corners.Min(c => c.U), u1 = corners.Max(c => c.U);
        double n0 = corners.Min(c => c.N), n1 = corners.Max(c => c.N);
        double cu = (u0 + u1) / 2, cn = (n0 + n1) / 2;
        var service = plan.Rooms.Where(r => r.Story == panel.Story && PlaneKit.IsService(r.Name)).ToList();
        bool InService(double u, double n)
        {
            var (x, y) = frame.World(u, n);
            return service.Any(r => r.Contains(x, y));
        }
        var corridors = Corridors(walls)
            .Where(k =>
            {
                double mid = (k.Lo + k.Hi) / 2;
                return k.AlongU ? !InService(mid, k.Fixed) : !InService(k.Fixed, mid);
            })
            .ToList();
        // Bundle runs stay inside the house, clear of its outer walls (unless the house is too small for that).
        double inU0 = u0 + face + 0.5, inU1 = u1 - face - 0.5, inN0 = n0 + face + 0.5, inN1 = n1 - face - 0.5;
        if (inU0 > inU1) { inU0 = u0; inU1 = u1; }
        if (inN0 > inN1) { inN0 = n0; inN1 = n1; }

        // ---- Cables: drop + step-out ---------------------------------------------------------------
        var cables = new List<Cable>();
        foreach (var r in requests)
        {
            var c = new Cable(r) { Drop = frame.Local(r.LegX, r.LegY) };
            c.StepOuts = PlaneKit.StepOuts(plan, r.Device, c.Drop, frame, face);
            c.Reach = Math.Abs(c.Drop.U) + Math.Abs(c.Drop.N);
            cables.Add(c);
        }

        // ---- Bundles per quadrant ---------------------------------------------------------------
        var bundles = new List<Bundle>();
        foreach (var quad in cables.GroupBy(c => (c.Drop.U >= cu ? 1 : 0) + (c.Drop.N >= cn ? 2 : 0)))
        {
            var group = quad.ToList();
            var far = group.OrderByDescending(c => c.Reach).First();
            double qu0 = (quad.Key & 1) == 1 ? cu : u0, qu1 = (quad.Key & 1) == 1 ? u1 : cu;
            double qn0 = (quad.Key & 2) == 2 ? cn : n0, qn1 = (quad.Key & 2) == 2 ? n1 : cn;
            var (su, sn) = Collection(group, far, corridors,
                                      (Math.Max(qu0, inU0), Math.Min(qu1, inU1), Math.Max(qn0, inN0), Math.Min(qn1, inN1)),
                                      InService);
            var b = new Bundle { StartU = su, StartN = sn };
            b.Cables.AddRange(group);
            bundles.Add(b);
        }

        // ---- The parallel run of each bundle: a lane clear of walls and of the other bundles ------------
        var reserved = new List<(int Sigma, double ULo, double UHi, double NLo, double NHi)>();
        foreach (var b in bundles.OrderByDescending(b => b.Cables.Count))
        {
            int m = b.Cables.Count;
            double width = (m - 1) * s;
            double uLo = Math.Min(b.StartU, 0), uHi = Math.Max(b.StartU, 0);
            double best = b.StartN, bestBad = double.MaxValue;
            int bestSigma = b.StartN >= 0 ? 1 : -1;
            // Try the collection point's own line first, then step away from it both ways.
            for (int k = 0; k <= 60; k++)
            {
                foreach (int dir in k == 0 ? new[] { 1 } : new[] { 1, -1 })
                {
                    double n = b.StartN + dir * k * 0.25;
                    int sigma = n >= 0 ? 1 : -1;
                    double nOut = n + sigma * width;
                    if (Math.Min(n, nOut) < inN0 || Math.Max(n, nOut) > inN1) continue;   // inside the house
                    double bad = 0;
                    for (int l = 0; l < m; l++)
                        bad += PlaneKit.Along(walls, alongU: true, n + sigma * l * s, uLo, uHi, face);
                    // Keep clear of the panel's own wall and of other bundles' runs.
                    if (Math.Abs(n) < (pw?.Width ?? 0) / 2 + face) bad += 100;
                    foreach (var rsv in reserved)
                    {
                        if (rsv.Sigma != sigma || rsv.UHi < uLo || rsv.ULo > uHi) continue;
                        double lo = Math.Min(n, nOut) - 0.5, hi = Math.Max(n, nOut) + 0.5;
                        if (hi > rsv.NLo && lo < rsv.NHi) bad += 50;
                    }
                    bad += k * 0.01;   // prefer staying close to the collection point
                    if (bad < bestBad) { bestBad = bad; best = n; bestSigma = sigma; }
                }
                if (bestBad < 0.5) break;
            }
            b.TrunkN = best;
            b.Sigma = bestSigma;
            double far0 = best + b.Sigma * width;
            reserved.Add((b.Sigma, uLo, uHi, Math.Min(best, far0), Math.Max(best, far0)));
        }

        // A homerun on the other side of the panel's wall from its quadrant's run would cross the wall
        // line — and every cable coming into the panel — to join it: it joins the nearest run on its own
        // side instead (when there is one).
        double wallFace = (pw?.Width ?? 0) / 2;
        foreach (var b in bundles.ToList())
            foreach (var c in b.Cables.ToList())
            {
                int side = Math.Sign(c.Drop.N);
                if (side == 0 || side == b.Sigma || Math.Abs(c.Drop.N) <= wallFace + 0.01) continue;
                var home = bundles.Where(o => o != b && o.Sigma == side)
                                  .OrderBy(o => Math.Abs(o.StartU - c.Drop.U) + Math.Abs(o.TrunkN - c.Drop.N))
                                  .FirstOrDefault();
                if (home == null) continue;
                b.Cables.Remove(c);
                home.Cables.Add(c);
            }
        bundles.RemoveAll(b => b.Cables.Count == 0);

        if (opt.Explain)
        {
            notes.Add($"frame origin ({frame.Ox:0.##}, {frame.Oy:0.##}) u-dir ({frame.Ux:0.##}, {frame.Uy:0.##}); "
                    + $"house u {u0:0.#}..{u1:0.#} n {n0:0.#}..{n1:0.#}; corridors "
                    + string.Join(" ", corridors.Select(k => $"[{(k.AlongU ? "u" : "n")} @{k.Fixed:0.#} {k.Lo:0.#}..{k.Hi:0.#}]")));
            foreach (var b in bundles)
                notes.Add($"bundle of {b.Cables.Count}: start ({b.StartU:0.#}, {b.StartN:0.#}) trunk n {b.TrunkN:0.#} "
                        + $"sigma {b.Sigma}; drops " + string.Join(" ", b.Cables.Select(c => $"({c.Drop.U:0.#},{c.Drop.N:0.#})")));
        }

        // ---- Where each cable joins, then lanes --------------------------------------------------------
        foreach (var b in bundles)
        {
            double startReach = Math.Abs(b.StartU) + Math.Abs(b.TrunkN);
            double uLo = Math.Min(b.StartU, 0), uHi = Math.Max(b.StartU, 0);
            double midLane = b.TrunkN + b.Sigma * (b.Cables.Count - 1) * s / 2;
            foreach (var c in b.Cables)
            {
                c.Start = PickStepOut(c, b);
                // Gathered at the collection point — unless the run passes it anyway on the way to the
                // panel (it already lies between the collection point and the panel along the run).
                bool pastStart = uHi - uLo >= 0.01 && c.Start.U > uLo + 0.01 && c.Start.U < uHi - 0.01;
                if ((c.Reach > startReach + 0.5 && !pastStart) || uHi - uLo < 0.01)
                {
                    c.JoinU = b.StartU;          // gathered at the collection point
                    c.JoinSide = 0;
                }
                else
                {
                    // Joins the run where its path there is cheapest.
                    c.JoinU = BestFeeder(c.Start, midLane, uLo, uHi, null, walls, laid, face).JoinU;
                    c.JoinSide = b.Sigma * (c.Start.N - b.TrunkN) < 0 ? -1 : 1;
                }
                // Where its feeder first meets the run's line — what decides which lanes it would cross.
                var probe = BestFeeder(c.Start, midLane, c.JoinU, c.JoinU, c.JoinU, walls, laid, face).Path;
                c.EntryU = probe.Where(p => Math.Abs(p.N - midLane) < 1e-6).Select(p => (double?)p.U).FirstOrDefault() ?? c.JoinU;
            }

            // Inner → outer: cables coming from the panel-wall side of the run, the one reaching the run's
            // line last innermost; then those from the far side, the one reaching it last outermost — so
            // no cable crosses another's lane on its way in (gathered or joining on the way).
            // (the side its box is on: a step out of the wall may overshoot the run's line)
            bool WallSide(Cable c) => b.Sigma * (c.Drop.N - b.TrunkN) < 0;
            var ordered = b.Cables.Where(WallSide).OrderBy(c => Math.Abs(c.EntryU))
                .Concat(b.Cables.Where(c => !WallSide(c)).OrderByDescending(c => Math.Abs(c.EntryU)))
                .ToList();
            for (int k = 0; k < ordered.Count; k++)
                ordered[k].LaneN = b.TrunkN + b.Sigma * k * s;
            b.Cables.Clear();
            b.Cables.AddRange(ordered);
        }

        // ---- Slots along the panel: one block per bundle, no crossings -----------------------------------
        var blocks = bundles
            .OrderBy(b => b.StartU > 0.01 ? 0 : b.StartU < -0.01 ? 2 : 1)
            .ThenBy(b => b.StartU > 0.01 ? b.Sigma * b.TrunkN : -b.Sigma * b.TrunkN)
            .ToList();
        double top = (cables.Count - 1) / 2.0 * s;
        foreach (var b in blocks)
        {
            int m = b.Cables.Count;
            double blockTop = top, blockBottom = top - (m - 1) * s;
            for (int k = 0; k < m; k++)
            {
                // The inner cable turns to the panel first.
                b.Cables[k].Slot = b.StartU >= 0 ? blockTop - k * s : blockBottom + k * s;
            }
            top -= m * s;
        }

        // ---- Points ------------------------------------------------------------------------------------------
        // The bundle runs are laid first, so feeders can follow them (and each other).
        foreach (var b in bundles)
            foreach (var c in b.Cables)
                tracks.Add(z, new List<(double U, double N)> { (c.JoinU, c.LaneN), (c.Slot, c.LaneN), (c.Slot, 0) });

        foreach (var b in bundles)
            foreach (var c in b.Cables.OrderByDescending(c => c.Reach))
            {
                var local = new List<(double U, double N)> { c.Drop };
                if (c.Start != c.Drop) local.Add(c.Start);
                var feeder = BestFeeder(c.Start, c.LaneN, c.JoinU, c.JoinU, c.JoinU, walls, laid, face).Path;
                var laidPath = new List<(double U, double N)> { c.Start };
                laidPath.AddRange(feeder);
                tracks.Add(z, laidPath);

                local.AddRange(feeder);
                local.Add((c.Slot, c.LaneN));
                local.Add((c.Slot, 0));

                var pts = new List<V3> { new(c.Request.LegX, c.Request.LegY, c.Request.DeviceZ) };
                foreach (var (u, n) in local)
                {
                    var (x, y) = frame.World(u, n);
                    pts.Add(new V3(x, y, z));
                }
                var (px, py) = frame.World(c.Slot, 0);
                pts.Add(new V3(px, py, panel.TopZ));
                result[c.Request.Key] = WireRouter.Clean(pts);
            }

        return result;
    }

    // =========================================================================
    // Collection point
    // =========================================================================

    /// <summary>
    /// Where a quadrant gathers, inside the quadrant: on a hallway / corridor centre line, else at
    /// the middle of its homeruns or of the quadrant — always closer to the panel than the farthest
    /// device. Scored by the cable it takes to bring every homerun there (a slight pull toward the
    /// panel; corridors preferred, closets / baths avoided).
    /// </summary>
    private static (double U, double N) Collection(List<Cable> group, Cable far, List<Corridor> corridors,
                                                   (double U0, double U1, double N0, double N1) quad,
                                                   Func<double, double, bool> inService)
    {
        var median = (U: PlaneKit.Median(group.Select(c => c.Drop.U)), N: PlaneKit.Median(group.Select(c => c.Drop.N)));
        var middle = ((quad.U0 + quad.U1) / 2, (quad.N0 + quad.N1) / 2);

        // Weight: < 1 favours the candidate. A corridor running parallel to the panel's wall is the
        // best spot — the bundle's run to the panel then follows it.
        var candidates = new List<(double U, double N, double Weight)>
        {
            (PlaneKit.Clamp(median.U, quad.U0, quad.U1), PlaneKit.Clamp(median.N, quad.N0, quad.N1), 1.0),
            (middle.Item1, middle.Item2, 1.0),
        };
        foreach (var k in corridors)
        {
            // The corridor's centre line, where it passes through the quadrant.
            double fixedAt = k.Fixed;
            if (k.AlongU ? fixedAt < quad.N0 || fixedAt > quad.N1 : fixedAt < quad.U0 || fixedAt > quad.U1) continue;
            double lo = Math.Max(k.Lo, k.AlongU ? quad.U0 : quad.N0);
            double hi = Math.Min(k.Hi, k.AlongU ? quad.U1 : quad.N1);
            if (hi < lo) continue;
            foreach (var target in new[] { median, (U: far.Drop.U, N: far.Drop.N) })
            {
                double along = PlaneKit.Clamp(k.AlongU ? target.U : target.N, lo, hi);
                candidates.Add(k.AlongU ? (along, fixedAt, 0.7) : (fixedAt, along, 0.9));
            }
        }

        double limit = far.Reach - 1.0;
        (double U, double N)? best = null;
        double bestScore = double.MaxValue;
        foreach (var (u, n, weight) in candidates)
        {
            double reach = Math.Abs(u) + Math.Abs(n);
            if (reach > limit) continue;
            double score = (group.Sum(c => Math.Abs(c.Drop.U - u) + Math.Abs(c.Drop.N - n)) + 0.25 * group.Count * reach)
                         * weight * (inService(u, n) ? 1.5 : 1.0);
            if (score < bestScore) { bestScore = score; best = (u, n); }
        }
        if (best != null) return best.Value;

        // Nothing inside the quadrant is closer to the panel: the middle of the homeruns pulled into
        // the box between the farthest device and the panel.
        double bu = PlaneKit.Clamp(median.U, Math.Min(far.Drop.U, 0), Math.Max(far.Drop.U, 0));
        double bn = PlaneKit.Clamp(median.N, Math.Min(far.Drop.N, 0), Math.Max(far.Drop.N, 0));
        return (bu, bn);
    }

    /// <summary>Hallways and other corridors: two parallel walls 3–7 ft apart, at least 6 ft long, nothing between.</summary>
    private static List<Corridor> Corridors(List<LWall> walls)
    {
        var list = new List<Corridor>();
        for (int i = 0; i < walls.Count; i++)
            for (int j = i + 1; j < walls.Count; j++)
            {
                var a = walls[i];
                var b = walls[j];
                if (a.AlongU != b.AlongU) continue;
                double gap = Math.Abs(a.Fixed - b.Fixed) - a.Half - b.Half;
                if (gap < CorridorMinGap || gap > CorridorMaxGap) continue;
                double lo = Math.Max(a.Lo, b.Lo), hi = Math.Min(a.Hi, b.Hi);
                if (hi - lo < CorridorMinLen) continue;

                double f0 = Math.Min(a.Fixed, b.Fixed), f1 = Math.Max(a.Fixed, b.Fixed);
                bool between = walls.Any(w => w != a && w != b && w.AlongU == a.AlongU
                                              && w.Fixed > f0 + 0.3 && w.Fixed < f1 - 0.3
                                              && Math.Min(w.Hi, hi) - Math.Max(w.Lo, lo) > 1.0);
                if (between) continue;
                list.Add(new Corridor(a.AlongU, (a.Fixed + b.Fixed) / 2, lo, hi));
            }
        return list;
    }

    // =========================================================================
    // Feeders
    // =========================================================================

    /// <summary>The step out of the device's wall toward its bundle (the drop itself when it has no wall).</summary>
    private static (double U, double N) PickStepOut(Cable c, Bundle b)
    {
        if (c.StepOuts.Count == 0) return c.Drop;
        return c.StepOuts
            .OrderBy(p => Math.Abs(p.U - b.StartU) + Math.Abs(p.N - b.TrunkN))
            .First();
    }

    /// <summary>
    /// Square path from <paramref name="from"/> onto the lane line n = <paramref name="lane"/>, meeting
    /// it at u = <paramref name="fixedU"/> when given, else anywhere in [uLo, uHi]. Tries the two Ls and
    /// Zs with the middle leg moved in half-foot steps or onto a line another cable uses; keeps the
    /// cheapest (PlaneKit.Cost: beside walls costs extra, along other cables costs less).
    /// </summary>
    private static (List<(double U, double N)> Path, double JoinU) BestFeeder(
        (double U, double N) from, double lane, double uLo, double uHi, double? fixedU,
        List<LWall> walls, List<LWall> laid, double face)
    {
        var joins = fixedU.HasValue ? new List<double> { fixedU.Value } : PlaneKit.Samples(uLo, uHi, from.U, 24);
        List<(double U, double N)>? best = null;
        double bestScore = double.MaxValue, bestJoin = joins[0];

        foreach (double ju in joins)
        {
            var to = (U: ju, N: lane);
            var paths = new List<List<(double U, double N)>>
            {
                new() { (from.U, lane), to },          // n first
                new() { (ju, from.N), to },            // u first
            };
            double nLo = Math.Min(from.N, lane), nHi = Math.Max(from.N, lane);
            double mLo = Math.Min(from.U, ju) - 3, mHi = Math.Max(from.U, ju) + 3;
            var ks = PlaneKit.Samples(nLo, nHi, null, 16);
            var ms = PlaneKit.Samples(mLo, mHi, null, 20);
            foreach (var t in laid)
            {
                if (t.AlongU && t.Fixed > nLo && t.Fixed < nHi) ks.Add(t.Fixed);
                if (!t.AlongU && t.Fixed > mLo && t.Fixed < mHi) ms.Add(t.Fixed);
            }
            foreach (double k in ks.Distinct()) paths.Add(new() { (from.U, k), (ju, k), to });
            foreach (double m in ms.Distinct()) paths.Add(new() { (m, from.N), (m, lane), to });

            foreach (var p in paths)
            {
                double score = PlaneKit.Cost(from, p, walls, laid, face) + 0.005 * Math.Abs(ju - from.U);
                if (score < bestScore) { bestScore = score; best = p; bestJoin = ju; }
            }
        }

        var path = PlaneKit.Compact(from, best!);
        return (path, bestJoin);
    }

    // =========================================================================
    // The house
    // =========================================================================

    /// <summary>
    /// The walls that make up the house: every group of walls (within 3 ft of each other) that holds
    /// the panel's wall — or the wall nearest the panel — or a wall within 3 ft of a homerun's drop.
    /// </summary>
    private static List<RouteWall> House(List<RouteWall> walls, RouteWall? panelWall, RouteDevice panel,
                                         List<(double X, double Y)> drops)
    {
        int n = walls.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }

        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
                if (SegGap(walls[i], walls[j]) <= 3.0)
                {
                    int a = Find(i), b = Find(j);
                    if (a != b) parent[a] = b;
                }

        int Nearest(double x, double y, double within)
        {
            int best = -1;
            double bestD = within;
            for (int i = 0; i < n; i++)
            {
                double d = PointGap(walls[i], x, y);
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }

        var roots = new HashSet<int>();
        int seed = panelWall != null ? walls.IndexOf(panelWall) : Nearest(panel.X, panel.Y, double.MaxValue);
        if (seed >= 0) roots.Add(Find(seed));
        foreach (var (x, y) in drops)
        {
            int i = Nearest(x, y, 3.0);
            if (i >= 0) roots.Add(Find(i));
        }
        if (roots.Count == 0) return walls;
        return walls.Where((w, i) => roots.Contains(Find(i))).ToList();
    }

    private static double PointGap(RouteWall w, double x, double y)
    {
        double t = Math.Max(0, Math.Min(w.Length, w.UOf(x, y)));
        var (px, py) = w.PointAt(t);
        return Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
    }

    /// <summary>Smallest distance between two wall centre lines (0 when they cross).</summary>
    private static double SegGap(RouteWall a, RouteWall b)
    {
        double cross = a.DirX * b.DirY - a.DirY * b.DirX;
        if (Math.Abs(cross) > 1e-9)
        {
            double t = ((b.Ax - a.Ax) * b.DirY - (b.Ay - a.Ay) * b.DirX) / cross;
            var (kx, ky) = a.PointAt(t);
            double s = b.UOf(kx, ky);
            if (t >= 0 && t <= a.Length && s >= 0 && s <= b.Length) return 0;
        }
        return Math.Min(Math.Min(PointGap(a, b.Ax, b.Ay), PointGap(a, b.Bx, b.By)),
                        Math.Min(PointGap(b, a.Ax, a.Ay), PointGap(b, a.Bx, a.By)));
    }
}
