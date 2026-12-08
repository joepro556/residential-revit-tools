// =============================================================================
// CTR.App — Wire router (3D Wiring, phase 2)
// =============================================================================
// Turns each circuit's wire links into 3D cable paths following residential
// means and methods. PURE C# (no Revit types) so the rules can be tested
// offline; WiringPlanReader fills the plan from the model and ConduitBuilder
// draws each cable as a conduit run.
//
// RULES
//   1. IN THE WALL — two devices in the SAME wall, or in two walls joined to
//      each other, are cabled inside the wall: up from the box top to
//      InWallRise above the higher box, across (around the corner where the
//      walls meet), down into the other box — or, when that run would pass
//      another box in the wall whose own cable rises through it, down from
//      the box bottoms and across under the boxes (when a box's cable drops
//      through that too, the pair is cabled through the space above / below).
//      A door or window in the way (an opening spanning that height between
//      the devices) rules a height out, and so does a wall too short for it.
//   2. ABOVE / BELOW — any other pair on the same floor: up the device's wall
//      into the space above the ceiling (attic or floor joists), across and
//      down into the other box — or the same through the floor cavity below,
//      on floors that have one (not a slab). Auto picks whichever needs less
//      vertical cable. A pair on adjacent floors meets in the joist space
//      between them. In the plane the run is square to the panel and follows
//      cables already laid wherever it can (LinkRouter.cs).
//   3. HOMERUN — from the homerun device into the space above the panel's
//      ceiling (down through the floor from the story above), then gathered
//      per QUADRANT of the house at a collection point (a hallway, else the
//      quadrant's middle), run as a bundle parallel to the panel's wall until
//      level with the panel, turned 90° straight to it and down into its top —
//      square to the building, WallOffset clear of walls it runs beside
//      (HomerunBundler.cs). Without walls a homerun runs straight across.
//   Cables sharing a box are spread along the wall (SlotSpacing), ordered by
//   where they head (a cable staying in the wall takes the outermost slot on
//   its side, so it never runs past another drop); cables sharing a line in a
//   plane are spread side by side (LaneSeparator.cs).
//   CONDUIT (ConduitShaper.cs, when MinLeg / TierStep are set): jogs too short
//   for two bends are straightened out, and cables crossing in a plane are
//   stacked at different heights.
//
// Coordinates: feet, Revit internal. A device's vertical legs run on its
// wall's CENTRELINE at the device's position along the wall (its stud bay);
// a device with no wall (a ceiling light) rises straight from its box.
// =============================================================================

namespace CTR.App.Wiring;

public readonly record struct V3(double X, double Y, double Z)
{
    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public V3 WithZ(double z) => new(X, Y, z);
}

/// <summary>A door / window / opening in a wall: along-wall range and height range (feet).</summary>
public readonly record struct RouteOpening(double U0, double U1, double Z0, double Z1);

/// <summary>A straight wall: centreline A→B, width, vertical extent, joined walls, openings.</summary>
public sealed class RouteWall
{
    public RouteWall(long id, double ax, double ay, double bx, double by, double width, double zMin, double zMax)
    {
        Id = id; Ax = ax; Ay = ay; Bx = bx; By = by;
        Width = width; ZMin = zMin; ZMax = zMax;
        Length = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        DirX = Length > 1e-9 ? (bx - ax) / Length : 1.0;
        DirY = Length > 1e-9 ? (by - ay) / Length : 0.0;
    }

    public long   Id     { get; }
    public double Ax     { get; }
    public double Ay     { get; }
    public double Bx     { get; }
    public double By     { get; }
    public double Width  { get; }
    public double ZMin   { get; }
    public double ZMax   { get; }
    public double Length { get; }
    public double DirX   { get; }
    public double DirY   { get; }

    public HashSet<long>      Adjacent { get; } = new();
    public List<RouteOpening> Openings { get; } = new();
    /// <summary>The story the wall belongs to (by the middle of its height), -1 = unknown.</summary>
    public int Story { get; set; } = -1;
    /// <summary>Unit plan normal toward the OUTSIDE for an exterior wall; (0, 0) for an interior wall.</summary>
    public double OutsideX { get; set; }
    public double OutsideY { get; set; }

    public (double X, double Y) PointAt(double u) => (Ax + DirX * u, Ay + DirY * u);
    public double UOf(double x, double y) => (x - Ax) * DirX + (y - Ay) * DirY;
}

/// <summary>A device or panel: plan point, box top / bottom (world Z), wall + position along it, story.</summary>
public sealed class RouteDevice
{
    public RouteDevice(long id, string name, double x, double y, double topZ, double bottomZ, int story)
    {
        Id = id; Name = name; X = x; Y = y; TopZ = topZ; BottomZ = bottomZ; Story = story;
    }

    public long   Id      { get; }
    public string Name    { get; }
    public double X       { get; }
    public double Y       { get; }
    public double TopZ    { get; }
    public double BottomZ { get; }
    public int    Story   { get; }

    /// <summary>The wall the box is in (null = none, e.g. a ceiling light).</summary>
    public long?  WallId { get; set; }
    /// <summary>Position along <see cref="WallId"/> from its start (feet).</summary>
    public double U      { get; set; }
}

/// <summary>
/// One floor: its level, the top of its ceiling, the run plane above the
/// ceiling (attic / floor joists) and — when there is a floor cavity below
/// (not a slab) — the run plane below, which is the story below's AboveZ.
/// </summary>
public sealed class RouteStory
{
    public RouteStory(string name, double floorZ, double ceilingZ, double aboveZ)
    {
        Name = name; FloorZ = floorZ; CeilingZ = ceilingZ; AboveZ = aboveZ;
    }

    public string  Name     { get; }
    public double  FloorZ   { get; }
    public double  CeilingZ { get; }
    public double  AboveZ   { get; }
    public double? BelowZ   { get; set; }
    /// <summary>The Revit level of the story (-1 when unknown) — conduit is hosted on it.</summary>
    public long    LevelId  { get; set; } = -1;
}

public sealed class RouteCircuit
{
    public RouteCircuit(long id, string label, long panelId)
    {
        Id = id; Label = label; PanelId = panelId;
    }

    public long   Id      { get; }
    public string Label   { get; }
    public long   PanelId { get; }
    /// <summary>Device-to-device cables (one per drawn wire link).</summary>
    public List<(long A, long B)> Links { get; } = new();
    /// <summary>Devices a homerun leaves from (normally one).</summary>
    public List<long> Homeruns { get; } = new();
}

/// <summary>A room: name, story, boundary loops (plan). Used to keep collection points out of closets and baths.</summary>
public sealed class RouteRoom
{
    public RouteRoom(string name, int story) { Name = name; Story = story; }
    public string Name  { get; }
    public int    Story { get; }
    public List<List<(double X, double Y)>> Loops { get; } = new();

    /// <summary>Even-odd point-in-polygon over the boundary loops.</summary>
    public bool Contains(double x, double y)
    {
        bool inside = false;
        foreach (var loop in Loops)
            for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
            {
                var (xi, yi) = loop[i];
                var (xj, yj) = loop[j];
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
            }
        return inside;
    }
}

public sealed class RoutePlan
{
    public Dictionary<long, RouteWall>   Walls   { get; } = new();
    public Dictionary<long, RouteDevice> Devices { get; } = new();
    public List<RouteStory>              Stories { get; } = new();
    public List<RouteRoom>               Rooms   { get; } = new();
}

/// <summary>How devices on floors with a cavity below (not a slab) are reached.</summary>
public enum FeedMode { Auto, Above, Below }

public sealed class RouteOptions
{
    public FeedMode UpperFloors { get; set; } = FeedMode.Auto;
    /// <summary>In-wall runs sit this far above the higher of the two box tops.</summary>
    public double InWallRise { get; set; } = 6.0 / 12.0;
    /// <summary>Cables entering the same box are this far apart along the wall.</summary>
    public double SlotSpacing { get; set; } = 1.0 / 12.0;
    /// <summary>An in-wall run must stay this far below the top of the wall.</summary>
    public double WallTopClearance { get; set; } = 0.5;
    /// <summary>An in-wall run passing closer than this to a door / window counts as blocked.</summary>
    public double OpeningClearance { get; set; } = 1.0 / 12.0;
    /// <summary>
    /// Square, combined runs in the ceiling / floor planes: homerun bundles and device-to-device runs
    /// parallel / perpendicular to the panel (false = straight point to point).
    /// </summary>
    public bool BundleHomeruns { get; set; } = true;
    /// <summary>Homeruns run beside walls, never on top: the nearest cable stays this far from the wall face.</summary>
    public double WallOffset { get; set; } = 1.5;
    /// <summary>Diagnostics: the homerun bundler reports its quadrants / collection points in the notes.</summary>
    public bool Explain { get; set; }
    /// <summary>Spread cables sharing a line into side-by-side lanes (off = diagnostics only).</summary>
    public bool Lanes { get; set; } = true;
    /// <summary>
    /// Conduit: the shortest straight piece between two square bends (two bend radii and an inch);
    /// shorter jogs are straightened out or bent as kicks (ConduitShaper). 0 = leave the routes as they are.
    /// </summary>
    public double MinLeg { get; set; }
    /// <summary>Conduit: a drop may slide along its wall this far to straighten a jog at its top.</summary>
    public double MaxDropShift { get; set; } = 3.0 / 12.0;
    /// <summary>Conduit: cables crossing in a plane are stacked this far apart in height. 0 = all at the plane.</summary>
    public double TierStep { get; set; }
}

public enum CableKind  { Device, Homerun }
public enum CableRoute { InWall, Corner, Above, Below, BetweenFloors }

public sealed class RouteCable
{
    public RouteCable(long circuitId, CableKind kind, long from, long to, CableRoute route, List<V3> points)
    {
        CircuitId = circuitId; Kind = kind; From = from; To = to; Route = route; Points = points;
    }

    public long       CircuitId { get; }
    public CableKind  Kind      { get; }
    public long       From      { get; }
    /// <summary>The other device, or the panel for a homerun.</summary>
    public long       To        { get; }
    public CableRoute Route     { get; }
    public List<V3>   Points    { get; }

    public double Length
    {
        get
        {
            double len = 0;
            for (int i = 1; i < Points.Count; i++) len += (Points[i] - Points[i - 1]).Length;
            return len;
        }
    }
}

public sealed class RouteResult
{
    public List<RouteCable> Cables { get; } = new();
    public List<string>     Notes  { get; } = new();
    /// <summary>Jogs taken out so the runs can bend (ConduitShaper).</summary>
    public int Straightened { get; set; }
    /// <summary>Legs still too short for two bends after straightening.</summary>
    public int ShortLegs    { get; set; }
    /// <summary>Cables lifted above the plane because they cross others, and the highest level used.</summary>
    public int Raised       { get; set; }
    public int MaxTier      { get; set; }
}

public static class WireRouter
{
    private enum Entry { Top, Bottom }

    private sealed class Draft
    {
        public Draft(RouteCircuit circuit, CableKind kind, RouteDevice a, RouteDevice b, CableRoute route,
                     double z, Entry entryA, Entry entryB)
        {
            Circuit = circuit; Kind = kind; A = a; B = b; Route = route; Z = z; EntryA = entryA; EntryB = entryB;
        }

        public RouteCircuit Circuit { get; }
        public CableKind    Kind    { get; }
        public RouteDevice  A       { get; }
        public RouteDevice  B       { get; }
        public CableRoute   Route   { get; }
        /// <summary>In-wall height, or the run plane above / below.</summary>
        public double       Z       { get; }
        public Entry        EntryA  { get; }
        public Entry        EntryB  { get; }
        public (double X, double Y)? Corner { get; set; }
        public double SlotA { get; set; }
        public double SlotB { get; set; }
    }

    // =========================================================================
    // Entry point
    // =========================================================================

    public static RouteResult Route(RoutePlan plan, IEnumerable<RouteCircuit> circuits, RouteOptions opt)
    {
        var result = new RouteResult();
        var drafts = new List<Draft>();

        foreach (var c in circuits)
        {
            foreach (var (a, b) in c.Links)
            {
                var d = PlanLink(plan, c, a, b, opt, result.Notes, AssumeRising, null);
                if (d != null) drafts.Add(d);
            }
            foreach (long h in c.Homeruns)
            {
                var d = PlanHomerun(plan, c, h, result.Notes);
                if (d != null) drafts.Add(d);
            }
        }

        // A second look at the in-wall runs, longest first, now that it's known which boxes have a cable
        // leaving from the top (rising into the ceiling space) or the bottom, and where the in-wall runs
        // already settled pass: a run may not pass a box with a cable leaving on its side, nor leave its
        // own box through a run already passing it.
        bool InWall(Draft d) => d.Route is CableRoute.InWall or CableRoute.Corner;
        var busy = drafts.Where(d => !InWall(d))
                         .SelectMany(d => new[] { (d.A.Id, d.EntryA), (d.B.Id, d.EntryB) })
                         .ToHashSet();
        var spans = new List<WallSpan>();
        var quiet = new List<string>();
        foreach (int i in Enumerable.Range(0, drafts.Count).Where(i => InWall(drafts[i]))
                                    .OrderByDescending(i => SpansOf(plan, drafts[i]).Sum(s => s.Hi - s.Lo)).ToList())
        {
            var d = drafts[i];
            var nd = PlanLink(plan, d.Circuit, d.A.Id, d.B.Id, opt, quiet, (dev, e) => busy.Contains((dev.Id, e)), spans) ?? d;
            drafts[i] = nd;
            busy.Add((nd.A.Id, nd.EntryA));
            busy.Add((nd.B.Id, nd.EntryB));
            if (InWall(nd)) spans.AddRange(SpansOf(plan, nd));
        }

        AssignSlots(plan, drafts, opt);
        var bundled = opt.BundleHomeruns ? RouteInPlanes(plan, drafts, opt, result.Notes) : new();

        foreach (var d in drafts)
        {
            var pts = bundled.TryGetValue(d, out var b) ? b : Points(plan, d);
            result.Cables.Add(new RouteCable(d.Circuit.Id, d.Kind, d.A.Id, d.B.Id, d.Route, pts));
        }
        Shape(plan, result, opt);
        return result;
    }

    /// <summary>
    /// Conduit shaping (ConduitShaper): straighten jogs too short for two bends, then stack the
    /// cables that cross in a plane at different heights.
    /// </summary>
    private static void Shape(RoutePlan plan, RouteResult result, RouteOptions opt)
    {
        if (opt.MinLeg > 0)
        {
            // Every cable end at each box, so a drop that slides keeps clear of the others there.
            var atBox = new Dictionary<long, List<(RouteCable C, bool Start)>>();
            foreach (var c in result.Cables)
                foreach (var (id, start) in new[] { (c.From, true), (c.To, false) })
                {
                    if (!atBox.TryGetValue(id, out var l)) atBox[id] = l = new();
                    l.Add((c, start));
                }
            List<(double X, double Y)> Others(RouteCable c, long box)
                => atBox[box].Where(e => e.C != c)
                             .Select(e => e.Start ? e.C.Points[0] : e.C.Points[^1])
                             .Select(p => (p.X, p.Y)).ToList();

            foreach (var c in result.Cables)
            {
                // A drop into the panel never slides: its slot sits between the other homeruns'.
                var start = new DropSlide(SlideAlong(plan, c.From), opt.MaxDropShift, Others(c, c.From), opt.SlotSpacing);
                var end   = c.Kind == CableKind.Homerun
                    ? DropSlide.None
                    : new DropSlide(SlideAlong(plan, c.To), opt.MaxDropShift, Others(c, c.To), opt.SlotSpacing);
                result.Straightened += ConduitShaper.Straighten(c.Points, opt.MinLeg, start, end);
                result.ShortLegs += ConduitShaper.CountShortLegs(c.Points, opt.MinLeg);
            }
        }
        if (opt.TierStep > 0)
        {
            // The run planes, and the heights of in-wall runs (two in one wall mustn't overlap either).
            var heights = plan.Stories.Select(s => s.AboveZ).ToList();
            foreach (var c in result.Cables.Where(c => c.Route is CableRoute.InWall or CableRoute.Corner))
                for (int i = 1; i < c.Points.Count; i++)
                    if (Math.Abs(c.Points[i].Z - c.Points[i - 1].Z) < 1e-6 && !heights.Any(h => Math.Abs(h - c.Points[i].Z) < 1e-6))
                        heights.Add(c.Points[i].Z);

            var (raised, top) = ConduitShaper.Stack(
                result.Cables.Select(c => c.Points).ToList(),
                result.Cables.Select(c => c.Kind == CableKind.Homerun).ToList(),
                heights, opt.TierStep, opt.SlotSpacing);
            result.Raised = raised;
            result.MaxTier = top;
        }
    }

    /// <summary>The direction a device's drop may slide: along its wall (null = no wall, any way).</summary>
    public static (double X, double Y)? SlideAlong(RoutePlan plan, long deviceId)
        => plan.Devices.TryGetValue(deviceId, out var d) && d.WallId is long w && plan.Walls.TryGetValue(w, out var wall)
            ? (wall.DirX, wall.DirY)
            : null;

    /// <summary>
    /// Everything that runs through a ceiling / floor plane, per panel: the homerun bundles first
    /// (HomerunBundler), then the device-to-device runs, longest first, square to the panel and
    /// following the cables already laid (LinkRouter), then shared lines spread into lanes
    /// (LaneSeparator).
    /// </summary>
    private static Dictionary<object, List<V3>> RouteInPlanes(RoutePlan plan, List<Draft> drafts, RouteOptions opt,
                                                            List<string> notes)
    {
        var result = new Dictionary<object, List<V3>>();
        foreach (var byPanel in drafts.GroupBy(d => d.Circuit.PanelId))
        {
            if (!plan.Devices.TryGetValue(byPanel.Key, out var panel)) continue;
            var tracks = new PlaneTracks();
            var mine = new List<Draft>();

            // ---- Homeruns into the top of the panel ----------------------------------------------------
            var homeruns = byPanel.Where(d => d.Kind == CableKind.Homerun && d.EntryB == Entry.Top).ToList();
            if (homeruns.Count > 0)
            {
                var requests = homeruns.Select(d =>
                {
                    var (lx, ly) = LegPoint(plan, d.A, d.SlotA);
                    return new HomerunBundler.Request(d, d.A, lx, ly, EntryZ(d.A, d.EntryA));
                }).ToList();
                foreach (var kv in HomerunBundler.Route(plan, panel, homeruns[0].Z, requests, opt, notes, tracks))
                {
                    result[kv.Key] = kv.Value;
                    mine.Add((Draft)kv.Key);
                }
            }

            // ---- Device-to-device runs through a plane ------------------------------------------------------
            var frame = PlaneKit.FrameFor(plan, panel);
            var links = byPanel
                .Where(d => d.Kind == CableKind.Device
                            && d.Route is CableRoute.Above or CableRoute.Below or CableRoute.BetweenFloors)
                .OrderByDescending(d => Math.Abs(d.A.X - d.B.X) + Math.Abs(d.A.Y - d.B.Y))
                .ToList();
            var wallsByPlane = new Dictionary<long, List<LWall>>();
            foreach (var d in links)
            {
                long key = (long)Math.Round(d.Z * 100);
                if (!wallsByPlane.TryGetValue(key, out var walls))
                    wallsByPlane[key] = walls = PlaneKit.LocalWalls(WallsUnder(plan, d.Z, d.A.Story), frame);
                var (ax, ay) = LegPoint(plan, d.A, d.SlotA);
                var (bx, by) = LegPoint(plan, d.B, d.SlotB);
                result[d] = LinkRouter.Route(plan, frame, walls, tracks,
                                             d.A, (ax, ay), EntryZ(d.A, d.EntryA),
                                             d.B, (bx, by), EntryZ(d.B, d.EntryB),
                                             d.Z, opt.WallOffset);
                mine.Add(d);
            }

            // ---- Shared lines → side-by-side lanes, per plane ----------------------------------------------------
            foreach (var inPlane in mine.GroupBy(d => Math.Round(d.Z, 3)).Where(_ => opt.Lanes))
            {
                var list = inPlane.ToList();
                var cables = list.Select(d => result[d]).ToList();
                LaneSeparator.Apply(cables, list.Select(d => d.Kind == CableKind.Homerun).ToList(),
                                    frame, list[0].Z, opt.SlotSpacing);
            }
        }
        return result;
    }

    /// <summary>The walls under a run plane: those of the story whose ceiling space it is.</summary>
    private static IEnumerable<RouteWall> WallsUnder(RoutePlan plan, double z, int fallbackStory)
    {
        int story = fallbackStory;
        for (int i = 0; i < plan.Stories.Count; i++)
            if (Math.Abs(plan.Stories[i].AboveZ - z) < 0.01) { story = i; break; }
        return plan.Walls.Values.Where(w => w.Story == story);
    }

    private static double EntryZ(RouteDevice d, Entry e) => e == Entry.Top ? d.TopZ : d.BottomZ;

    // =========================================================================
    // Choosing the route
    // =========================================================================

    // First pass: every box is taken to have a cable rising from its top.
    private static bool AssumeRising(RouteDevice d, Entry e) => e == Entry.Top;

    /// <summary>An in-wall run settled on one wall: along-wall range, height, and which side of the boxes it runs.</summary>
    private readonly record struct WallSpan(long Wall, double Lo, double Hi, double H, Entry Entry);

    private static IEnumerable<WallSpan> SpansOf(RoutePlan plan, Draft d)
    {
        if (d.A.WallId is not long wa || !plan.Walls.TryGetValue(wa, out var wallA)) yield break;
        if (d.Route == CableRoute.InWall)
        {
            yield return new WallSpan(wa, Math.Min(d.A.U, d.B.U), Math.Max(d.A.U, d.B.U), d.Z, d.EntryA);
        }
        else if (d.Route == CableRoute.Corner && d.Corner is { } k
                 && d.B.WallId is long wb && plan.Walls.TryGetValue(wb, out var wallB))
        {
            double ka = wallA.UOf(k.X, k.Y), kb = wallB.UOf(k.X, k.Y);
            yield return new WallSpan(wa, Math.Min(d.A.U, ka), Math.Max(d.A.U, ka), d.Z, d.EntryA);
            yield return new WallSpan(wb, Math.Min(kb, d.B.U), Math.Max(kb, d.B.U), d.Z, d.EntryB);
        }
    }

    /// <summary>
    /// True when a settled in-wall run passes <paramref name="dev"/>'s box on the <paramref name="entry"/>
    /// side (over it for Top, under it for Bottom) — a cable leaving that box on that side would cross it.
    /// </summary>
    private static bool EndCrossed(IReadOnlyList<WallSpan>? spans, RouteDevice dev, Entry entry)
    {
        if (spans == null || dev.WallId is not long w) return false;
        const double tol = 1.0 / 12.0;
        foreach (var s in spans)
        {
            if (s.Wall != w || s.Entry != entry || dev.U <= s.Lo + tol || dev.U >= s.Hi - tol) continue;
            if (entry == Entry.Top ? s.H > dev.TopZ : s.H < dev.BottomZ) return true;
        }
        return false;
    }

    private static Draft? PlanLink(RoutePlan plan, RouteCircuit c, long aId, long bId, RouteOptions opt,
                                   List<string> notes, Func<RouteDevice, Entry, bool> busy,
                                   IReadOnlyList<WallSpan>? spans)
    {
        if (!plan.Devices.TryGetValue(aId, out var a) || !plan.Devices.TryGetValue(bId, out var b))
        {
            notes.Add($"{c.Label}: a wire connects device {(plan.Devices.ContainsKey(aId) ? bId : aId)}, "
                    + "which could not be placed — that cable was skipped.");
            return null;
        }

        // ---- 1. In the wall: same wall, or two joined walls ------------------------
        //      Over the boxes (InWallRise above the higher top) — or under them when another box in the
        //      wall has a cable rising through that height; neither → through the space above / below.
        if (a.Story == b.Story
            && a.WallId is long wa && b.WallId is long wb
            && plan.Walls.TryGetValue(wa, out var wallA) && plan.Walls.TryGetValue(wb, out var wallB))
        {
            var heights = new[]
            {
                (H: Math.Max(a.TopZ, b.TopZ) + opt.InWallRise, Entry: Entry.Top),
                (H: Math.Min(a.BottomZ, b.BottomZ) - opt.InWallRise, Entry: Entry.Bottom),
            };
            if (wa == wb)
            {
                foreach (var (h, entry) in heights)
                    if (FitsInWall(wallA, h, opt) && !Blocked(wallA, a.U, b.U, h, opt)
                        && !BoxInTheWay(plan, wallA, a.U, b.U, h, entry, a, b, busy)
                        && !EndCrossed(spans, a, entry) && !EndCrossed(spans, b, entry))
                        return new Draft(c, CableKind.Device, a, b, CableRoute.InWall, h, entry, entry);
            }
            else if (wallA.Adjacent.Contains(wb) || wallB.Adjacent.Contains(wa))
            {
                var k = CornerPoint(wallA, wallB);
                if (k != null)
                {
                    double ka = wallA.UOf(k.Value.X, k.Value.Y), kb = wallB.UOf(k.Value.X, k.Value.Y);
                    foreach (var (h, entry) in heights)
                        if (FitsInWall(wallA, h, opt) && FitsInWall(wallB, h, opt)
                            && !Blocked(wallA, a.U, ka, h, opt) && !Blocked(wallB, kb, b.U, h, opt)
                            && !BoxInTheWay(plan, wallA, a.U, ka, h, entry, a, b, busy)
                            && !BoxInTheWay(plan, wallB, kb, b.U, h, entry, a, b, busy)
                            && !EndCrossed(spans, a, entry) && !EndCrossed(spans, b, entry))
                            return new Draft(c, CableKind.Device, a, b, CableRoute.Corner, h, entry, entry) { Corner = k };
                }
            }
        }

        // ---- 2. Through the space above / below -----------------------------------
        if (a.Story == b.Story)
        {
            var s = plan.Stories[a.Story];
            WarnNoWall(c, a, s, notes);
            WarnNoWall(c, b, s, notes);
            return UseBelow(s, a, b, opt)
                ? new Draft(c, CableKind.Device, a, b, CableRoute.Below, s.BelowZ!.Value, Entry.Bottom, Entry.Bottom)
                : new Draft(c, CableKind.Device, a, b, CableRoute.Above, s.AboveZ, Entry.Top, Entry.Top);
        }

        // Different floors: meet in the space just under the upper device's floor.
        var lo = a.Story < b.Story ? a : b;
        var hi = lo == a ? b : a;
        if (hi.Story - lo.Story > 1)
            notes.Add($"{c.Label}: {lo.Name} and {hi.Name} are more than one floor apart; the cable rises straight through.");
        double z = plan.Stories[hi.Story - 1].AboveZ;
        return lo == a
            ? new Draft(c, CableKind.Device, a, b, CableRoute.BetweenFloors, z, Entry.Top, Entry.Bottom)
            : new Draft(c, CableKind.Device, a, b, CableRoute.BetweenFloors, z, Entry.Bottom, Entry.Top);
    }

    private static Draft? PlanHomerun(RoutePlan plan, RouteCircuit c, long hId, List<string> notes)
    {
        if (!plan.Devices.TryGetValue(c.PanelId, out var panel))
        {
            notes.Add($"{c.Label}: the panel could not be placed — the homerun was skipped.");
            return null;
        }
        if (!plan.Devices.TryGetValue(hId, out var h))
        {
            notes.Add($"{c.Label}: the homerun device {hId} could not be placed — the homerun was skipped.");
            return null;
        }

        int ps = panel.Story;
        if (h.Story == ps)
        {
            WarnNoWall(c, h, plan.Stories[ps], notes);
            return new Draft(c, CableKind.Homerun, h, panel, CableRoute.Above, plan.Stories[ps].AboveZ,
                             Entry.Top, Entry.Top);
        }

        if (h.Story > ps)
        {
            // Down through the floor(s) into the space above the panel's ceiling.
            if (h.Story - ps > 1)
                notes.Add($"{c.Label}: the homerun from {h.Name} drops more than one floor to the panel.");
            return new Draft(c, CableKind.Homerun, h, panel, CableRoute.BetweenFloors, plan.Stories[ps].AboveZ,
                             Entry.Bottom, Entry.Top);
        }

        // A device below the panel's floor: up into its own ceiling space, into the panel from below.
        notes.Add($"{c.Label}: the homerun device {h.Name} is below the panel's floor; the cable enters the panel from below.");
        return new Draft(c, CableKind.Homerun, h, panel, CableRoute.BetweenFloors, plan.Stories[h.Story].AboveZ,
                         Entry.Top, Entry.Bottom);
    }

    /// <summary>
    /// For a run drawn by hand between <paramref name="a"/> and <paramref name="b"/> (a device, or the
    /// panel when <paramref name="bIsPanel"/>): the plane it runs in and whether each end enters its box
    /// from the top — the same rules as the automatic routes.
    /// </summary>
    public static (double Z, bool TopA, bool TopB, CableRoute Route) PlaneFor(
        RoutePlan plan, RouteDevice a, RouteDevice b, bool bIsPanel, RouteOptions opt)
    {
        if (bIsPanel)
        {
            int ps = b.Story;
            if (a.Story == ps) return (plan.Stories[ps].AboveZ, true, true, CableRoute.Above);
            if (a.Story > ps) return (plan.Stories[ps].AboveZ, false, true, CableRoute.BetweenFloors);
            return (plan.Stories[a.Story].AboveZ, true, false, CableRoute.BetweenFloors);
        }
        if (a.Story == b.Story)
        {
            var s = plan.Stories[a.Story];
            return UseBelow(s, a, b, opt)
                ? (s.BelowZ!.Value, false, false, CableRoute.Below)
                : (s.AboveZ, true, true, CableRoute.Above);
        }
        var lo = a.Story < b.Story ? a : b;
        var hi = lo == a ? b : a;
        double z = plan.Stories[hi.Story - 1].AboveZ;
        return lo == a ? (z, true, false, CableRoute.BetweenFloors) : (z, false, true, CableRoute.BetweenFloors);
    }

    /// <summary>Where a device's vertical leg runs (its wall's centreline at the device), no slot.</summary>
    public static (double X, double Y) DropPoint(RoutePlan plan, RouteDevice d) => LegPoint(plan, d, 0);

    private static bool UseBelow(RouteStory s, RouteDevice a, RouteDevice b, RouteOptions opt)
    {
        if (!s.BelowZ.HasValue) return false;
        switch (opt.UpperFloors)
        {
            case FeedMode.Above: return false;
            case FeedMode.Below: return true;
            default:
                double up   = (s.AboveZ - a.TopZ) + (s.AboveZ - b.TopZ);
                double down = (a.BottomZ - s.BelowZ.Value) + (b.BottomZ - s.BelowZ.Value);
                return down < up;
        }
    }

    private static void WarnNoWall(RouteCircuit c, RouteDevice d, RouteStory s, List<string> notes)
    {
        // A wall-less box well below the ceiling (a kitchen island, a floor box) has
        // nothing to hide the cable in on the way up.
        if (d.WallId == null && d.TopZ < s.CeilingZ - 2.0)
            notes.Add($"{c.Label}: {d.Name} is not in a wall; its cable rises straight to the ceiling space.");
    }

    private static bool FitsInWall(RouteWall w, double z, RouteOptions opt)
        => z >= w.ZMin + BottomPlateClearance && z <= w.ZMax - opt.WallTopClearance;

    // An in-wall run under the boxes stays this far above the bottom of the wall (plate + a little).
    private const double BottomPlateClearance = 0.25;

    /// <summary>
    /// True when another box in <paramref name="w"/> between u0 and u1 has a cable crossing an in-wall
    /// run at height <paramref name="h"/>: rising from its top through a run over the boxes, or dropping
    /// from its bottom through a run under them (<paramref name="busy"/> says which boxes do).
    /// </summary>
    private static bool BoxInTheWay(RoutePlan plan, RouteWall w, double u0, double u1, double h, Entry entry,
                                    RouteDevice a, RouteDevice b, Func<RouteDevice, Entry, bool> busy)
    {
        const double tol = 1.0 / 12.0;
        double lo = Math.Min(u0, u1) + tol, hi = Math.Max(u0, u1) - tol;
        foreach (var d in plan.Devices.Values)
        {
            if (d == a || d == b || d.WallId != w.Id || d.Story != a.Story || d.U <= lo || d.U >= hi) continue;
            if (entry == Entry.Top ? d.TopZ < h && busy(d, Entry.Top) : d.BottomZ > h && busy(d, Entry.Bottom))
                return true;
        }
        return false;
    }

    /// <summary>True when an opening in <paramref name="w"/> spans height <paramref name="z"/> anywhere between u0 and u1.</summary>
    private static bool Blocked(RouteWall w, double u0, double u1, double z, RouteOptions opt)
    {
        double lo = Math.Min(u0, u1), hi = Math.Max(u0, u1);
        double clr = opt.OpeningClearance;
        foreach (var o in w.Openings)
        {
            if (o.U1 + clr <= lo || o.U0 - clr >= hi) continue;       // not between the devices
            if (z < o.Z0 - clr || z > o.Z1 + clr) continue;             // passes under / over it
            return true;
        }
        return false;
    }

    /// <summary>
    /// Where two joined walls' centrelines meet: their intersection, or — for
    /// walls continuing in line — the meeting ends. Null when they don't meet
    /// near their ends.
    /// </summary>
    internal static (double X, double Y)? CornerPoint(RouteWall a, RouteWall b)
    {
        double tol = Math.Max(a.Width, b.Width) + 0.5;
        double cross = a.DirX * b.DirY - a.DirY * b.DirX;

        if (Math.Abs(cross) < 0.02)
        {
            // In line: the closest pair of ends.
            var ea = new[] { (a.Ax, a.Ay), (a.Bx, a.By) };
            var eb = new[] { (b.Ax, b.Ay), (b.Bx, b.By) };
            double best = double.MaxValue;
            (double X, double Y) k = default;
            foreach (var p in ea)
                foreach (var q in eb)
                {
                    double d = Math.Sqrt((p.Item1 - q.Item1) * (p.Item1 - q.Item1) + (p.Item2 - q.Item2) * (p.Item2 - q.Item2));
                    if (d < best) { best = d; k = ((p.Item1 + q.Item1) / 2, (p.Item2 + q.Item2) / 2); }
                }
            return best <= tol ? k : null;
        }

        double t = ((b.Ax - a.Ax) * b.DirY - (b.Ay - a.Ay) * b.DirX) / cross;
        var (kx, ky) = a.PointAt(t);
        double s = b.UOf(kx, ky);
        bool nearA = t >= -tol && t <= a.Length + tol;
        bool nearB = s >= -tol && s <= b.Length + tol;
        return nearA && nearB ? (kx, ky) : null;
    }

    // =========================================================================
    // Slots: cables sharing a box are spread along the wall
    // =========================================================================

    private static void AssignSlots(RoutePlan plan, List<Draft> drafts, RouteOptions opt)
    {
        var ends = new Dictionary<(long Device, Entry Entry), List<(Draft D, bool IsA)>>();
        foreach (var d in drafts)
        {
            Add((d.A.Id, d.EntryA), (d, true));
            Add((d.B.Id, d.EntryB), (d, false));
        }

        foreach (var ((deviceId, _), list) in ends)
        {
            var dev = plan.Devices[deviceId];
            var (dx, dy) = AlongDir(plan, dev);

            // Order by where each cable heads, so neighbours don't cross. A cable that stays in the wall
            // takes the outermost slot on its side: its run along the wall never passes another drop.
            var ordered = list
                .OrderBy(e =>
                {
                    var (tx, ty) = Heading(e.D, e.IsA);
                    double along = (tx - dev.X) * dx + (ty - dev.Y) * dy;
                    if (e.D.Route is CableRoute.InWall or CableRoute.Corner) along += Math.Sign(along) * 1e6;
                    return along;
                })
                .ThenBy(e => e.D.Circuit.Id)
                .ThenBy(e => (e.IsA ? e.D.B : e.D.A).Id)
                .ToList();

            int n = ordered.Count;
            for (int k = 0; k < n; k++)
            {
                double slot = (k - (n - 1) / 2.0) * opt.SlotSpacing;
                if (ordered[k].IsA) ordered[k].D.SlotA = slot;
                else                ordered[k].D.SlotB = slot;
            }
        }

        void Add((long, Entry) key, (Draft, bool) end)
        {
            if (!ends.TryGetValue(key, out var l)) ends[key] = l = new List<(Draft, bool)>();
            l.Add(end);
        }
    }

    /// <summary>The first point a cable heads for after leaving the given end.</summary>
    private static (double X, double Y) Heading(Draft d, bool fromA)
    {
        if (d.Corner is { } k) return k;
        var other = fromA ? d.B : d.A;
        return (other.X, other.Y);
    }

    private static (double X, double Y) AlongDir(RoutePlan plan, RouteDevice d)
        => d.WallId is long w && plan.Walls.TryGetValue(w, out var wall) ? (wall.DirX, wall.DirY) : (1.0, 0.0);

    // =========================================================================
    // Points
    // =========================================================================

    private static List<V3> Points(RoutePlan plan, Draft d)
    {
        var (ax, ay) = LegPoint(plan, d.A, d.SlotA);
        var (bx, by) = LegPoint(plan, d.B, d.SlotB);
        double za = d.EntryA == Entry.Top ? d.A.TopZ : d.A.BottomZ;
        double zb = d.EntryB == Entry.Top ? d.B.TopZ : d.B.BottomZ;

        var pts = new List<V3> { new(ax, ay, za), new(ax, ay, d.Z) };
        if (d.Corner is { } k) pts.Add(new V3(k.X, k.Y, d.Z));
        pts.Add(new V3(bx, by, d.Z));
        pts.Add(new V3(bx, by, zb));
        return Clean(pts);
    }

    /// <summary>Where a device's vertical leg runs: on its wall's centreline (plus the slot), else at the box.</summary>
    private static (double X, double Y) LegPoint(RoutePlan plan, RouteDevice d, double slot)
    {
        if (d.WallId is long w && plan.Walls.TryGetValue(w, out var wall))
            return wall.PointAt(d.U + slot);
        return (d.X + slot, d.Y);
    }

    /// <summary>Drops repeated points, the middle of straight runs and spikes (a run doubling back on its line).</summary>
    internal static List<V3> Clean(List<V3> pts)
    {
        var dedup = new List<V3>();
        foreach (var p in pts)
            if (dedup.Count == 0 || (p - dedup[^1]).Length > 1e-4) dedup.Add(p);

        var result = new List<V3>();
        for (int i = 0; i < dedup.Count; i++)
        {
            if (i > 0 && i < dedup.Count - 1)
            {
                var u = dedup[i] - dedup[i - 1];
                var v = dedup[i + 1] - dedup[i];
                double lu = u.Length, lv = v.Length;
                double cos = (u.X * v.X + u.Y * v.Y + u.Z * v.Z) / (lu * lv);
                if (Math.Abs(cos) > 1 - 1e-9) continue;   // straight through, or back along the same line
            }
            result.Add(dedup[i]);
        }
        return result;
    }
}
