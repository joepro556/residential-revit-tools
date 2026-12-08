// =============================================================================
// CTR.App — Plane routing kit (3D Wiring)
// =============================================================================
// Shared geometry for cables in a run plane (the ceiling space / floor joists):
// the PANEL'S FRAME (u along the panel's wall, n square to it — every run is
// parallel or perpendicular to the panel), walls in that frame, how much of a
// leg runs beside a wall (too close to it) or along another cable (combined),
// and a square path search between two points that prefers sharing. PURE C#.
// =============================================================================

namespace CTR.App.Wiring;

/// <summary>u along the panel's wall, n square to it; origin = the panel on its wall's centreline.</summary>
internal sealed class PlaneFrame
{
    public PlaneFrame(double ox, double oy, double ux, double uy) { Ox = ox; Oy = oy; Ux = ux; Uy = uy; }
    public double Ox { get; }
    public double Oy { get; }
    public double Ux { get; }
    public double Uy { get; }
    public (double U, double N) Local(double x, double y)
        => ((x - Ox) * Ux + (y - Oy) * Uy, (x - Ox) * -Uy + (y - Oy) * Ux);
    public (double X, double Y) World(double u, double n)
        => (Ox + u * Ux - n * Uy, Oy + u * Uy + n * Ux);
    public (double U, double N) Dir(double dx, double dy) => (dx * Ux + dy * Uy, -dx * Uy + dy * Ux);
}

/// <summary>
/// A straight run square to the frame — a wall (Half = half its width) or a cable leg (Half = 0):
/// along u at n = Fixed, or along n at u = Fixed, from Lo to Hi.
/// </summary>
internal sealed class LWall
{
    public LWall(bool alongU, double fixedAt, double lo, double hi, double half)
    {
        AlongU = alongU; Fixed = fixedAt; Lo = lo; Hi = hi; Half = half;
    }
    public bool   AlongU { get; }
    public double Fixed  { get; }
    public double Lo     { get; }
    public double Hi     { get; }
    public double Half   { get; }
}

/// <summary>Cable legs already laid in one plane — later cables follow them to combine.</summary>
internal sealed class PlaneTracks
{
    private readonly Dictionary<long, List<LWall>> _byPlane = new();

    public List<LWall> In(double z)
    {
        long key = (long)Math.Round(z * 100);
        if (!_byPlane.TryGetValue(key, out var list)) _byPlane[key] = list = new List<LWall>();
        return list;
    }

    /// <summary>Register the square legs of a local path (from its first point).</summary>
    public void Add(double z, IList<(double U, double N)> path)
    {
        var list = In(z);
        for (int i = 1; i < path.Count; i++)
        {
            var a = path[i - 1];
            var b = path[i];
            if (Math.Abs(a.N - b.N) < 1e-6 && Math.Abs(a.U - b.U) > 1e-6)
                list.Add(new LWall(true, a.N, Math.Min(a.U, b.U), Math.Max(a.U, b.U), 0));
            else if (Math.Abs(a.U - b.U) < 1e-6 && Math.Abs(a.N - b.N) > 1e-6)
                list.Add(new LWall(false, a.U, Math.Min(a.N, b.N), Math.Max(a.N, b.N), 0));
        }
    }
}

internal static class PlaneKit
{
    // Cost per foot of cable, alone and alongside another cable (sharing is cheap: combine).
    private const double CostAlone  = 0.10;
    private const double CostShared = 0.035;
    private const double CostTurn   = 0.3;
    private const double CostBeside = 0.4;   // per foot running too close beside a wall

    public static PlaneFrame FrameFor(RoutePlan plan, RouteDevice panel)
    {
        if (panel.WallId is long pwId && plan.Walls.TryGetValue(pwId, out var pw))
        {
            var (ox, oy) = pw.PointAt(panel.U);
            return new PlaneFrame(ox, oy, pw.DirX, pw.DirY);
        }
        var (ax, ay) = Axes(plan.Walls.Values.Where(w => w.Story == panel.Story).ToList());
        return new PlaneFrame(panel.X, panel.Y, ax, ay);
    }

    /// <summary>Framed walls (skins excluded) of a story, in the frame; walls not square to it are skipped.</summary>
    public static List<LWall> LocalWalls(IEnumerable<RouteWall> walls, PlaneFrame frame)
    {
        var list = new List<LWall>();
        foreach (var w in walls)
        {
            if (w.Width <= 0.2 || w.Length <= 0.3) continue;
            var a = frame.Local(w.Ax, w.Ay);
            var b = frame.Local(w.Bx, w.By);
            double du = Math.Abs(b.U - a.U), dn = Math.Abs(b.N - a.N);
            if (dn < 0.05 * Math.Max(du, 1e-9))
                list.Add(new LWall(true, (a.N + b.N) / 2, Math.Min(a.U, b.U), Math.Max(a.U, b.U), w.Width / 2));
            else if (du < 0.05 * Math.Max(dn, 1e-9))
                list.Add(new LWall(false, (a.U + b.U) / 2, Math.Min(a.N, b.N), Math.Max(a.N, b.N), w.Width / 2));
        }
        return list;
    }

    /// <summary>
    /// How much of a straight leg (along u at n = <paramref name="at"/> from a to b, or along n at
    /// u = at) runs beside a wall closer than <paramref name="face"/> to its face.
    /// </summary>
    public static double Along(List<LWall> walls, bool alongU, double at, double a, double b, double face)
    {
        double lo = Math.Min(a, b), hi = Math.Max(a, b);
        if (hi - lo < 1e-6) return 0;
        double bad = 0;
        foreach (var w in walls)
        {
            if (w.AlongU != alongU) continue;
            if (Math.Abs(at - w.Fixed) >= w.Half + face - 0.01) continue;
            double lap = Math.Min(hi, w.Hi) - Math.Max(lo, w.Lo);
            if (lap > 0) bad += lap;
        }
        return bad;
    }

    /// <summary>How much of a straight leg lies along a cable already laid on the same line.</summary>
    public static double Shared(List<LWall> tracks, bool alongU, double at, double a, double b)
    {
        double lo = Math.Min(a, b), hi = Math.Max(a, b);
        if (hi - lo < 1e-6) return 0;
        // Union of the overlaps (several cables on one line count once).
        var laps = new List<(double Lo, double Hi)>();
        foreach (var t in tracks)
        {
            if (t.AlongU != alongU || Math.Abs(t.Fixed - at) > 0.05) continue;
            double l0 = Math.Max(lo, t.Lo), l1 = Math.Min(hi, t.Hi);
            if (l1 > l0) laps.Add((l0, l1));
        }
        if (laps.Count == 0) return 0;
        laps.Sort((x, y) => x.Lo.CompareTo(y.Lo));
        double total = 0, curLo = laps[0].Lo, curHi = laps[0].Hi;
        foreach (var (l0, l1) in laps.Skip(1))
        {
            if (l0 <= curHi) { curHi = Math.Max(curHi, l1); continue; }
            total += curHi - curLo;
            curLo = l0; curHi = l1;
        }
        return total + curHi - curLo;
    }

    /// <summary>Cost of a square path: cable length (cheaper where it runs with other cables), turns, and running beside walls.</summary>
    public static double Cost((double U, double N) from, IList<(double U, double N)> path,
                              List<LWall> walls, List<LWall> tracks, double face)
    {
        double cost = 0;
        var prev = from;
        bool? lastAlongU = null;
        foreach (var p in path)
        {
            double du = Math.Abs(p.U - prev.U), dn = Math.Abs(p.N - prev.N);
            if (du + dn < 1e-6) continue;
            bool alongU = dn < 1e-6;
            double len, beside, shared;
            if (alongU)
            {
                len = du;
                beside = Along(walls, true, p.N, prev.U, p.U, face);
                shared = Shared(tracks, true, p.N, prev.U, p.U);
            }
            else
            {
                len = dn;
                beside = Along(walls, false, p.U, prev.N, p.N, face);
                shared = Shared(tracks, false, p.U, prev.N, p.N);
            }
            cost += shared * CostShared + (len - shared) * CostAlone + beside * CostBeside;
            if (lastAlongU.HasValue && lastAlongU.Value != alongU) cost += CostTurn;
            lastAlongU = alongU;
            prev = p;
        }
        return cost;
    }

    /// <summary>
    /// Best square path between two fixed points: both Ls, and Zs whose middle leg is moved in
    /// half-foot steps or onto a line another cable already uses (to combine with it).
    /// </summary>
    public static List<(double U, double N)> BestPath((double U, double N) from, (double U, double N) to,
                                                      List<LWall> walls, List<LWall> tracks, double face)
    {
        var paths = new List<List<(double U, double N)>>
        {
            new() { (from.U, to.N), to },     // n first
            new() { (to.U, from.N), to },     // u first
        };

        double nLo = Math.Min(from.N, to.N) - 4, nHi = Math.Max(from.N, to.N) + 4;
        double uLo = Math.Min(from.U, to.U) - 4, uHi = Math.Max(from.U, to.U) + 4;
        var ks = Samples(nLo, nHi, null, 24);
        var ms = Samples(uLo, uHi, null, 24);
        foreach (var t in tracks)
        {
            if (t.AlongU && t.Fixed >= nLo && t.Fixed <= nHi && t.Hi > uLo && t.Lo < uHi) ks.Add(t.Fixed);
            if (!t.AlongU && t.Fixed >= uLo && t.Fixed <= uHi && t.Hi > nLo && t.Lo < nHi) ms.Add(t.Fixed);
        }
        foreach (double k in ks.Distinct()) paths.Add(new() { (from.U, k), (to.U, k), to });
        foreach (double m in ms.Distinct()) paths.Add(new() { (m, from.N), (m, to.N), to });

        List<(double U, double N)>? best = null;
        double bestCost = double.MaxValue;
        foreach (var p in paths)
        {
            double c = Cost(from, p, walls, tracks, face);
            if (c < bestCost - 1e-9) { bestCost = c; best = p; }
        }
        return Compact(from, best!);
    }

    /// <summary>Drops zero-length legs (keeps at least the end point).</summary>
    public static List<(double U, double N)> Compact((double U, double N) from, IList<(double U, double N)> path)
    {
        var list = new List<(double U, double N)>();
        var prev = from;
        foreach (var p in path)
        {
            if (Math.Abs(p.U - prev.U) + Math.Abs(p.N - prev.N) < 1e-6) continue;
            list.Add(p);
            prev = p;
        }
        if (list.Count == 0 && path.Count > 0) list.Add(path[^1]);
        return list;
    }

    /// <summary>Up to <paramref name="max"/> evenly spaced values across [lo, hi] (about every half foot), plus <paramref name="prefer"/> clamped in.</summary>
    public static List<double> Samples(double lo, double hi, double? prefer, int max)
    {
        var list = new List<double>();
        if (hi - lo < 1e-6) { list.Add(lo); return list; }
        int n = Math.Min(max, Math.Max(2, (int)Math.Ceiling((hi - lo) / 0.5) + 1));
        for (int i = 0; i < n; i++) list.Add(lo + (hi - lo) * i / (n - 1));
        if (prefer.HasValue) list.Insert(0, Math.Max(lo, Math.Min(hi, prefer.Value)));
        return list;
    }

    /// <summary>Step-out points square out of a device's wall on each side (not to the outside of an exterior wall).</summary>
    public static List<(double U, double N)> StepOuts(RoutePlan plan, RouteDevice d, (double U, double N) drop,
                                                      PlaneFrame frame, double face)
    {
        var list = new List<(double U, double N)>();
        if (d.WallId is not long w || !plan.Walls.TryGetValue(w, out var wall)) return list;
        double step = wall.Width / 2 + face;
        foreach (int side in new[] { 1, -1 })
        {
            double nx = -wall.DirY * side, ny = wall.DirX * side;
            if (nx * wall.OutsideX + ny * wall.OutsideY > 0.5) continue;
            var (du, dn) = frame.Dir(nx, ny);
            list.Add((drop.U + du * step, drop.N + dn * step));
        }
        return list;
    }

    public static (double X, double Y) Axes(List<RouteWall> walls)
    {
        // Dominant wall direction modulo 90°, length-weighted (on the circle of 4θ).
        double sx = 0, sy = 0;
        foreach (var w in walls)
        {
            double a = Math.Atan2(w.DirY, w.DirX) * 4;
            sx += Math.Cos(a) * w.Length;
            sy += Math.Sin(a) * w.Length;
        }
        if (Math.Abs(sx) + Math.Abs(sy) < 1e-9) return (1, 0);
        double theta = Math.Atan2(sy, sx) / 4;
        return (Math.Cos(theta), Math.Sin(theta));
    }

    public static double Clamp(double v, double lo, double hi)
        => lo > hi ? (lo + hi) / 2 : Math.Max(lo, Math.Min(hi, v));

    public static double Median(IEnumerable<double> values)
    {
        var s = values.OrderBy(v => v).ToList();
        int n = s.Count;
        return n == 0 ? 0 : n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
    }

    /// <summary>Closets, baths, pantries, laundries… — not where cables gather.</summary>
    public static bool IsService(string name)
    {
        string s = " " + name.ToLowerInvariant() + " ";
        foreach (var k in new[] { "wic", "closet", "clos", "pantry", "bath", " wc ", "powder", "laundry", "linen",
                                  "mech", "storage", "stor.", "utility", "shower", "toilet", "wash" })
            if (s.Contains(k)) return true;
        return false;
    }
}
