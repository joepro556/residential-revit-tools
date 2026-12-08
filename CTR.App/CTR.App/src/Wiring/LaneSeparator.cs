// =============================================================================
// CTR.App — Lanes for combined runs (3D Wiring)
// =============================================================================
// After every cable in a run plane is laid, cables that share a line — the
// point of combining them — are spread side by side, SlotSpacing apart, so
// they run together instead of on top of each other. PURE C#.
//
//   Legs square to the panel's frame that run along the same line (within
//   0.3 ft) over an overlapping stretch form one group. In a group each leg
//   keeps its own line if nobody overlapping is on it, else takes the nearest
//   free lane (homerun legs first, so bundle lanes stay put). Moving a leg
//   sideways only lengthens / shortens its neighbours, so every run stays
//   square; a vertical leg at either end moves with it.
// =============================================================================

namespace CTR.App.Wiring;

internal static class LaneSeparator
{
    private const double ClusterTol = 0.3;
    private const double MinLeg     = 0.05;

    private sealed class Leg
    {
        public Leg(int cable, int index, bool alongU, double at, double lo, double hi, bool homerun)
        {
            Cable = cable; Index = index; AlongU = alongU; Fixed = at; Lo = lo; Hi = hi; Homerun = homerun;
            NewFixed = at;
        }
        public int    Cable    { get; }
        public int    Index    { get; }   // the leg runs from point Index to Index + 1
        public bool   AlongU   { get; }
        public double Fixed    { get; }
        public double Lo       { get; }
        public double Hi       { get; }
        public bool   Homerun  { get; }
        public double NewFixed { get; set; }
    }

    /// <summary>Spread the plane legs (at <paramref name="z"/>) of <paramref name="cables"/> into lanes, in place.</summary>
    public static void Apply(List<List<V3>> cables, IList<bool> homerun, PlaneFrame frame, double z, double spacing)
    {
        var local = cables.Select(c => c.Select(p =>
        {
            var (u, n) = frame.Local(p.X, p.Y);
            return (U: u, N: n, Z: p.Z);
        }).ToList()).ToList();

        // ---- Legs in the plane ----------------------------------------------------------------
        var legs = new List<Leg>();
        for (int c = 0; c < local.Count; c++)
        {
            var pts = local[c];
            for (int j = 0; j + 1 < pts.Count; j++)
            {
                var a = pts[j];
                var b = pts[j + 1];
                if (Math.Abs(a.Z - z) > 1e-4 || Math.Abs(b.Z - z) > 1e-4) continue;
                double du = Math.Abs(a.U - b.U), dn = Math.Abs(a.N - b.N);
                if (dn < 1e-4 && du > MinLeg)
                    legs.Add(new Leg(c, j, true, a.N, Math.Min(a.U, b.U), Math.Max(a.U, b.U), homerun[c]));
                else if (du < 1e-4 && dn > MinLeg)
                    legs.Add(new Leg(c, j, false, a.U, Math.Min(a.N, b.N), Math.Max(a.N, b.N), homerun[c]));
            }
        }

        // ---- Groups of legs on (almost) the same line ---------------------------------------------
        var parent = Enumerable.Range(0, legs.Count).ToArray();
        int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        for (int i = 0; i < legs.Count; i++)
            for (int k = i + 1; k < legs.Count; k++)
            {
                var p = legs[i];
                var q = legs[k];
                if (p.AlongU != q.AlongU || Math.Abs(p.Fixed - q.Fixed) > ClusterTol) continue;
                if (Math.Min(p.Hi, q.Hi) - Math.Max(p.Lo, q.Lo) <= MinLeg) continue;
                int ri = Find(i), rk = Find(k);
                if (ri != rk) parent[ri] = rk;
            }

        foreach (var group in legs.Select((l, i) => (l, i)).GroupBy(x => Find(x.i)).Select(g => g.Select(x => x.l).ToList()))
        {
            if (group.Select(l => l.Cable).Distinct().Count() < 2) continue;

            double baseAt = group.Min(l => l.Fixed);
            var lanes = new Dictionary<int, List<(double Lo, double Hi)>>();
            bool Free(int lane, Leg l)
                => !lanes.TryGetValue(lane, out var used) || used.All(r => Math.Min(r.Hi, l.Hi) - Math.Max(r.Lo, l.Lo) <= MinLeg);

            foreach (var l in group.OrderBy(l => l.Homerun ? 0 : 1).ThenBy(l => Math.Round(l.Fixed, 3)).ThenBy(l => l.Cable))
            {
                int own = (int)Math.Round((l.Fixed - baseAt) / spacing);
                int lane = own;
                for (int step = 0; step < 200 && !Free(lane, l); step++)
                    lane = own + (step % 2 == 0 ? step / 2 + 1 : -(step / 2 + 1));
                if (!lanes.TryGetValue(lane, out var list)) lanes[lane] = list = new List<(double, double)>();
                list.Add((l.Lo, l.Hi));
                l.NewFixed = baseAt + lane * spacing;
            }
        }

        // ---- Move the legs (and a vertical leg at either end with them) --------------------------------
        var original = local.Select(c => c.ToList()).ToList();
        foreach (var l in legs.Where(l => Math.Abs(l.NewFixed - l.Fixed) > 1e-6))
        {
            var pts = local[l.Cable];
            var orig = original[l.Cable];
            foreach (int j in new[] { l.Index, l.Index + 1 })
            {
                Move(pts, j, l.AlongU, l.NewFixed);
                // A vertical leg above / below this point moves with it.
                foreach (int k in new[] { j - 1, j + 1 })
                {
                    if (k < 0 || k >= pts.Count || k == l.Index || k == l.Index + 1) continue;
                    if (Math.Abs(orig[k].U - orig[j].U) < 1e-6 && Math.Abs(orig[k].N - orig[j].N) < 1e-6)
                        Move(pts, k, l.AlongU, l.NewFixed);
                }
            }
        }

        for (int c = 0; c < cables.Count; c++)
        {
            var moved = local[c].Select(p =>
            {
                var (x, y) = frame.World(p.U, p.N);
                return new V3(x, y, p.Z);
            }).ToList();
            cables[c].Clear();
            cables[c].AddRange(WireRouter.Clean(moved));
        }
    }

    private static void Move(List<(double U, double N, double Z)> pts, int j, bool alongU, double at)
    {
        var p = pts[j];
        pts[j] = alongU ? (p.U, at, p.Z) : (at, p.N, p.Z);
    }
}
