// =============================================================================
// CTR.App — Conduit shaping (3D Wiring)
// =============================================================================
// Two passes over the routed cables so each one can be drawn as a real conduit
// run (straight pieces joined by bends). PURE C# (testable offline).
//
//   STRAIGHTEN  A bend needs straight conduit either side of it (its bend
//               radius, less for a shallower bend), so a leg too short for the
//               bends at its ends — the little jogs where a cable steps sideways
//               onto another line — is taken out, the first of these that works:
//                 1. the leg just before or just after it slides sideways by the
//                    jog (the cheaper: the shorter leg; the leg beyond it simply
//                    gets longer or shorter). A drop at the cable's end may
//                    slide ALONG its wall by a little (never a panel's drop:
//                    those slots are tight) — so a jog at its top disappears;
//                 2. both sides slide half the jog (a jog between two drops);
//                 3. the jog becomes a KICK, an offset bent at 45° (30°, 22½°)
//                    the way an electrician bends one, taking the length it
//                    needs from the legs either side.
//               A jog none of these fit stays (the builder leaves that bend
//               open and says so).
//   STACK       Cables at one height (a run plane in the ceiling space / floor
//               joists, or in-wall runs at the same height) that cross, or come
//               closer than the lane spacing, get different heights TierStep
//               apart — each one level along its whole run there, on the first
//               height that's free (homeruns first, so bundles stay together),
//               stepping away from the boxes: up, or down for runs under the
//               boxes. A cable passing over another cable's drop goes above
//               that drop's bend (below it when the drop comes down from above).
// =============================================================================

namespace CTR.App.Wiring;

/// <summary>
/// How far a cable's end drop may slide to straighten a jog: along <see cref="Dir"/> (its wall; null =
/// any way), at most <see cref="Max"/>, and never within <see cref="Clear"/> of <see cref="Keep"/> (the
/// other cables' drops at the same box).
/// </summary>
internal readonly record struct DropSlide((double X, double Y)? Dir, double Max,
                                          IReadOnlyList<(double X, double Y)>? Keep = null, double Clear = 0)
{
    public static readonly DropSlide None = new(null, 0);
}

internal static class ConduitShaper
{
    private const double Eps = 1e-6;
    private const int    MaxTiers = 16;
    // Straight conduit wanted beyond the bends' own tangents on a leg (feet).
    private const double Spare = 1.0 / 12.0;

    // =========================================================================
    // Straighten
    // =========================================================================

    /// <summary>
    /// Take the short jogs out of one cable, in place. <paramref name="minLeg"/> = the shortest leg
    /// between two square bends (two bend radii + <see cref="Spare"/>). Returns how many were fixed.
    /// </summary>
    public static int Straighten(List<V3> pts, double minLeg, DropSlide start, DropSlide end)
    {
        if (minLeg <= Spare || pts.Count < 4) return 0;
        double r = (minLeg - Spare) / 2;
        int fixedJogs = 0;
        var stuck = new HashSet<(long, long, long, long)>();

        for (int guard = 4 * pts.Count + 16; guard > 0; guard--)
        {
            Replace(pts, WireRouter.Clean(pts));
            int leg = ShortestJog(pts, r, stuck);
            if (leg < 0) break;

            var s = pts[leg + 1] - pts[leg];
            // Drops only slide to take out a Z (the legs either side run the same way) — never to fold
            // an up-across-down hop between two boxes onto itself.
            bool z = Dot(Unit(pts[leg] - pts[leg - 1]), Unit(pts[leg + 2] - pts[leg + 1])) > 0.5;
            var st = z ? start : DropSlide.None;
            var en = z ? end : DropSlide.None;
            var options = new List<(List<V3> Points, double Cost)>();
            if (Slide(pts, leg - 1, s, before: true, minLeg, st, en) is { } a) options.Add(a);
            if (Slide(pts, leg + 1, Neg(s), before: false, minLeg, st, en) is { } b) options.Add(b);
            if (options.Count == 0 && z
                && Slide(pts, leg - 1, Scale(s, 0.5), before: true, minLeg, st, en) is { } h1
                && Slide(h1.Points, leg + 1, Scale(s, -0.5), before: false, minLeg, st, en) is { } h2)
                options.Add((h2.Points, h1.Cost + h2.Cost));
            if (options.Count == 0 && Kick(pts, leg, r) is { } k) options.Add((k, 0));

            if (options.Count == 0)
            {
                stuck.Add(Key(pts[leg], pts[leg + 1]));
                continue;
            }
            Replace(pts, options.OrderBy(o => o.Cost).First().Points);
            fixedJogs++;
        }
        Replace(pts, WireRouter.Clean(pts));
        return fixedJogs;
    }

    /// <summary>Horizontal legs too short for the bends at their ends (see <see cref="Straighten"/>).</summary>
    public static int CountShortLegs(IReadOnlyList<V3> pts, double minLeg)
    {
        if (minLeg <= Spare) return 0;
        double r = (minLeg - Spare) / 2;
        int n = 0;
        for (int i = 1; i + 2 < pts.Count; i++)
            if (Math.Abs(pts[i].Z - pts[i + 1].Z) < Eps && Plan(pts[i + 1] - pts[i]) < Need(pts, i, r) - Eps) n++;
        return n;
    }

    /// <summary>The shortest horizontal leg with a bend at both ends that is too short for them, or -1.</summary>
    private static int ShortestJog(List<V3> pts, double r, HashSet<(long, long, long, long)> stuck)
    {
        int best = -1;
        double bestLen = double.MaxValue;
        for (int i = 1; i + 2 < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            if (Math.Abs(a.Z - b.Z) > Eps) continue;
            double len = Plan(b - a);
            if (len >= Need(pts, i, r) - Eps || len >= bestLen || stuck.Contains(Key(a, b))) continue;
            best = i;
            bestLen = len;
        }
        return best;
    }

    /// <summary>
    /// The straight length leg <paramref name="i"/> (points i → i+1) needs: each bend at its ends takes
    /// r·tan(turn / 2) of it (r for a square bend), plus <see cref="Spare"/>.
    /// </summary>
    private static double Need(IReadOnlyList<V3> pts, int i, double r)
    {
        double need = Spare;
        if (i >= 1) need += r * Math.Tan(Turn(pts[i - 1], pts[i], pts[i + 1]) / 2);
        if (i + 2 < pts.Count) need += r * Math.Tan(Turn(pts[i], pts[i + 1], pts[i + 2]) / 2);
        return need;
    }

    /// <summary>The angle the path turns through at <paramref name="b"/> (0 = straight on), capped short of a U-turn.</summary>
    private static double Turn(V3 a, V3 b, V3 c)
    {
        var u = b - a;
        var v = c - b;
        double lu = u.Length, lv = v.Length;
        if (lu < Eps || lv < Eps) return 0;
        double cos = Math.Max(-1, Math.Min(1, (u.X * v.X + u.Y * v.Y + u.Z * v.Z) / (lu * lv)));
        return Math.Min(Math.Acos(cos), Math.PI * 0.95);
    }

    /// <summary>
    /// Move leg <paramref name="j"/> (points j, j+1) sideways by <paramref name="delta"/>. The leg
    /// beyond it (before: j-1 → j; after: j+1 → j+2) must run along <paramref name="delta"/> — it
    /// just changes length — or be the cable's end drop, which then slides with it. Null when not allowed.
    /// </summary>
    private static (List<V3> Points, double Cost)? Slide(List<V3> pts, int j, V3 delta, bool before,
                                                         double minLeg, DropSlide start, DropSlide end)
    {
        int n = pts.Count;
        if (j < 0 || j + 1 >= n) return null;
        double shift = Plan(delta);
        var drop = before ? start : end;
        var p = pts.ToList();
        p[j] += delta;
        p[j + 1] += delta;

        double cost = Plan(pts[j + 1] - pts[j]);
        int beyond = before ? j - 1 : j + 2;     // the next point out
        int near   = before ? j : j + 1;         // the moved leg's end next to it

        if (beyond < 0 || beyond >= n)
        {
            // The moved leg IS the cable's end: only a drop may slide.
            if (!IsVertical(pts[j], pts[j + 1]) || !DropMayMove(pts[j], delta, drop)) return null;
            return (p, DropCost(shift));
        }

        if (IsVertical(pts[beyond], pts[near]))
        {
            // A drop beyond: it slides too — only the cable's own end drop.
            bool atEnd = before ? beyond == 0 : beyond == n - 1;
            if (!atEnd || !DropMayMove(pts[beyond], delta, drop)) return null;
            p[beyond] += delta;
            return (p, cost + DropCost(shift));
        }

        // A horizontal leg beyond must run along the jog (it only changes length).
        var beyondDir = pts[near] - pts[beyond];
        if (Math.Abs(beyondDir.Z) > Eps) return null;
        double lb = Plan(beyondDir);
        if (lb > Eps && Math.Abs(beyondDir.X * delta.Y - beyondDir.Y * delta.X) > 1e-4 * lb * Math.Max(shift, 1e-9) + 1e-9)
            return null;

        // Penalise making the leg beyond too short (a new jog) when it sits between two bends.
        double newLen = Plan(p[near] - p[beyond]);
        bool interior = before ? beyond >= 1 : beyond <= n - 2;
        if (interior && newLen > 1e-3 && newLen < minLeg - Eps) cost += 100;
        return (p, cost);
    }

    /// <summary>
    /// Turn the square jog at leg <paramref name="leg"/> — between two legs running the same way — into
    /// an offset bent at 45°, 30° or 22½° (the first whose legs all still fit their bends). Null when
    /// none fits.
    /// </summary>
    private static List<V3>? Kick(List<V3> pts, int leg, double r)
    {
        int n = pts.Count;
        if (leg < 1 || leg + 2 >= n) return null;
        V3 a = pts[leg - 1], p = pts[leg], q = pts[leg + 1], b = pts[leg + 2];
        if (!Flat(a, p) || !Flat(p, q) || !Flat(q, b)) return null;

        var u = Unit(p - a);
        var jog = q - p;
        double d = Plan(jog);
        if (d < Eps || Dot(Unit(b - q), u) < 1 - 1e-6 || Math.Abs(Dot(Unit(jog), u)) > 1e-6) return null;

        foreach (double deg in new[] { 45.0, 30.0, 22.5 })
        {
            double along = d / Math.Tan(deg * Math.PI / 180);
            var cand = pts.ToList();
            cand[leg]     = p - Scale(u, along / 2);
            cand[leg + 1] = q + Scale(u, along / 2);
            if (Dot(cand[leg] - a, u) <= Eps || Dot(b - cand[leg + 1], u) <= Eps) continue;   // a leg used up

            bool fits = true;
            for (int i = Math.Max(1, leg - 1); i <= Math.Min(n - 3, leg + 1) && fits; i++)
                if (Flat(cand[i], cand[i + 1]) && Plan(cand[i + 1] - cand[i]) < Need(cand, i, r) - Eps) fits = false;
            if (fits) return cand;
        }
        return null;
    }

    /// <summary>
    /// A drop at <paramref name="at"/> slides along its wall (a quarter inch of play across it), at most
    /// its allowance, and not onto another cable's drop at the same box.
    /// </summary>
    private static bool DropMayMove(V3 at, V3 delta, DropSlide drop)
    {
        if (Plan(delta) > drop.Max + Eps) return false;
        if (drop.Dir is { } d && Math.Abs(delta.X * d.Y - delta.Y * d.X) > 0.25 / 12 + Eps) return false;
        if (drop.Keep == null) return true;
        double x = at.X + delta.X, y = at.Y + delta.Y;
        return drop.Keep.All(k => Math.Sqrt((k.X - x) * (k.X - x) + (k.Y - y) * (k.Y - y)) >= drop.Clear - 1e-6);
    }

    // A drop sliding off the middle of its box costs about as much as moving two feet of run per inch.
    private static double DropCost(double shift) => 24 * shift;

    // =========================================================================
    // Stack
    // =========================================================================

    private sealed class Member
    {
        public Member(int cable, bool first, double length) { Cable = cable; First = first; Length = length; }
        public int    Cable  { get; }
        public bool   First  { get; }
        public double Length { get; }
        public List<(double Ax, double Ay, double Bx, double By)> Legs { get; } = new();
        public List<(double X, double Y, bool FromBelow)> Drops { get; } = new();
        public HashSet<int> Crossing { get; } = new();   // members that must be at another height
        public HashSet<int> Above    { get; } = new();   // members this one must be higher than
        public HashSet<int> Below    { get; } = new();   // members this one must be lower than
        public int Tier { get; set; } = -1;
    }

    /// <summary>
    /// Give crossing cables in each run plane their own heights, in place. <paramref name="first"/>
    /// marks the cables placed first (homeruns). Returns how many cables were raised and the highest
    /// level used (0 = everything at the plane).
    /// </summary>
    public static (int Raised, int MaxTier) Stack(IReadOnlyList<List<V3>> cables, IReadOnlyList<bool> first,
                                                  IEnumerable<double> planeZs, double step, double clear)
    {
        int raised = 0, maxTier = 0;
        if (step <= 0) return (0, 0);

        foreach (double z in planeZs.Distinct().ToList())
        {
            var members = new List<Member>();
            for (int c = 0; c < cables.Count; c++)
            {
                var pts = cables[c];
                Member? m = null;
                for (int i = 0; i + 1 < pts.Count; i++)
                {
                    var a = pts[i];
                    var b = pts[i + 1];
                    bool aIn = Math.Abs(a.Z - z) < Eps, bIn = Math.Abs(b.Z - z) < Eps;
                    if (aIn && bIn)
                    {
                        if (Plan(b - a) < Eps) continue;
                        m ??= new Member(c, first[c], Length(pts));
                        m.Legs.Add((a.X, a.Y, b.X, b.Y));
                    }
                    else if ((aIn || bIn) && IsVertical(a, b))
                    {
                        m ??= new Member(c, first[c], Length(pts));
                        double other = aIn ? b.Z : a.Z;
                        m.Drops.Add((a.X, a.Y, other < z));
                    }
                }
                if (m != null && m.Legs.Count > 0) members.Add(m);
            }
            if (members.Count < 2) continue;

            // ---- Who can't share a height -------------------------------------------------------
            double tol = clear - 1e-4;
            for (int i = 0; i < members.Count; i++)
                for (int k = 0; k < members.Count; k++)
                {
                    if (i == k) continue;
                    var mi = members[i];
                    var mk = members[k];
                    if (k > i && mi.Legs.Any(x => mk.Legs.Any(y => SegDist(x, y) < tol)))
                    {
                        mi.Crossing.Add(k);
                        mk.Crossing.Add(i);
                    }
                    // mi's run passes over mk's drop: it goes above the drop's bend (below, for a drop from above).
                    foreach (var d in mk.Drops)
                    {
                        if (!mi.Legs.Any(x => PointSegDist(d.X, d.Y, x) < tol)) continue;
                        if (d.FromBelow) { mi.Above.Add(k); mk.Below.Add(i); }
                        else             { mi.Below.Add(k); mk.Above.Add(i); }
                    }
                }

            // Step away from the boxes: down only when every cable here comes down from boxes above
            // (in-wall runs under the boxes).
            int sign = members.All(m => m.Drops.Count > 0 && m.Drops.All(d => !d.FromBelow)) ? -1 : 1;

            // ---- First free level. A cable that must sit farther out than another is placed after it;
            //      otherwise homeruns first, then the busiest, then the longest. -------------------------
            var ranked = Enumerable.Range(0, members.Count)
                .OrderByDescending(i => members[i].First)
                .ThenByDescending(i => members[i].Crossing.Count)
                .ThenByDescending(i => members[i].Length)
                .ToList();
            for (int placed = 0; placed < members.Count; placed++)
            {
                int pick = ranked.FirstOrDefault(i => members[i].Tier < 0
                                                      && (sign > 0 ? members[i].Above : members[i].Below).All(k => members[k].Tier >= 0), -1);
                if (pick < 0) pick = ranked.First(i => members[i].Tier < 0);   // a loop of constraints: best left
                var m = members[pick];
                int t = FreeTier(members, m, sign, strict: true);
                if (t < 0) t = FreeTier(members, m, sign, strict: false);
                m.Tier = Math.Max(0, t);
            }

            // ---- Move ------------------------------------------------------------------------------------
            foreach (var m in members.Where(m => m.Tier > 0))
            {
                var pts = cables[m.Cable];
                for (int i = 0; i < pts.Count; i++)
                    if (Math.Abs(pts[i].Z - z) < Eps) pts[i] = pts[i].WithZ(z + sign * m.Tier * step);
                raised++;
                maxTier = Math.Max(maxTier, m.Tier);
            }
        }
        return (raised, maxTier);
    }

    /// <summary>
    /// The first level free for <paramref name="m"/> (level t sits at z + sign·t·step; strict: also above /
    /// below the drops it passes).
    /// </summary>
    private static int FreeTier(List<Member> members, Member m, int sign, bool strict)
    {
        for (int t = 0; t <= MaxTiers; t++)
        {
            bool ok = true;
            foreach (int k in m.Crossing)
                if (members[k].Tier == t) { ok = false; break; }
            if (ok && strict)
            {
                foreach (int k in m.Above)
                    if (members[k].Tier >= 0 && sign * t <= sign * members[k].Tier) { ok = false; break; }
                foreach (int k in m.Below)
                    if (ok && members[k].Tier >= 0 && sign * t >= sign * members[k].Tier) { ok = false; break; }
            }
            if (ok) return t;
        }
        return -1;
    }

    // =========================================================================
    // Geometry
    // =========================================================================

    private static void Replace(List<V3> pts, List<V3> with)
    {
        if (ReferenceEquals(pts, with)) return;
        pts.Clear();
        pts.AddRange(with);
    }

    private static V3 Neg(V3 v) => new(-v.X, -v.Y, -v.Z);

    private static V3 Scale(V3 v, double k) => new(v.X * k, v.Y * k, v.Z * k);

    private static double Dot(V3 a, V3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    private static V3 Unit(V3 v)
    {
        double l = v.Length;
        return l < Eps ? new V3(0, 0, 0) : Scale(v, 1 / l);
    }

    private static bool Flat(V3 a, V3 b) => Math.Abs(a.Z - b.Z) < Eps;

    private static double Plan(V3 v) => Math.Sqrt(v.X * v.X + v.Y * v.Y);

    private static bool IsVertical(V3 a, V3 b)
        => Math.Abs(a.X - b.X) < Eps && Math.Abs(a.Y - b.Y) < Eps && Math.Abs(a.Z - b.Z) > Eps;

    private static double Length(IReadOnlyList<V3> pts)
    {
        double len = 0;
        for (int i = 1; i < pts.Count; i++) len += (pts[i] - pts[i - 1]).Length;
        return len;
    }

    private static (long, long, long, long) Key(V3 a, V3 b)
        => ((long)Math.Round(a.X * 1e4), (long)Math.Round(a.Y * 1e4), (long)Math.Round(b.X * 1e4), (long)Math.Round(b.Y * 1e4));

    private static double PointSegDist(double px, double py, (double Ax, double Ay, double Bx, double By) s)
    {
        double vx = s.Bx - s.Ax, vy = s.By - s.Ay;
        double l2 = vx * vx + vy * vy;
        double t = l2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((px - s.Ax) * vx + (py - s.Ay) * vy) / l2));
        double dx = px - s.Ax - t * vx, dy = py - s.Ay - t * vy;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Plan distance between two segments (0 when they cross).</summary>
    private static double SegDist((double Ax, double Ay, double Bx, double By) p, (double Ax, double Ay, double Bx, double By) q)
    {
        double d1 = Cross(q.Ax, q.Ay, q.Bx, q.By, p.Ax, p.Ay);
        double d2 = Cross(q.Ax, q.Ay, q.Bx, q.By, p.Bx, p.By);
        double d3 = Cross(p.Ax, p.Ay, p.Bx, p.By, q.Ax, q.Ay);
        double d4 = Cross(p.Ax, p.Ay, p.Bx, p.By, q.Bx, q.By);
        if (d1 * d2 < 0 && d3 * d4 < 0) return 0;
        return Math.Min(Math.Min(PointSegDist(p.Ax, p.Ay, q), PointSegDist(p.Bx, p.By, q)),
                        Math.Min(PointSegDist(q.Ax, q.Ay, p), PointSegDist(q.Bx, q.By, p)));
    }

    private static double Cross(double ox, double oy, double ax, double ay, double bx, double by)
        => (ax - ox) * (by - oy) - (ay - oy) * (bx - ox);
}
