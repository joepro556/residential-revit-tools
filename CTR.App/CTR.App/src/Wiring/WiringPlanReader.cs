// =============================================================================
// CTR.App — 3D Wiring: model → route plan
// =============================================================================
// Builds the router's plan (WireRouter.cs) from the Circuit Report's resolved
// scene — the same devices, box heights, walls and topology the report shows.
//
//   STORIES  levels that host rooms (a ceiling datum level such as "L1-Clng"
//            is not a story); a device belongs to the highest story at or
//            below its insertion point.
//   CEILING  per story, the median top of the ceilings on its level (else of
//            the ceilings between it and the next story); the run plane
//            ABOVE = that + the clearance, kept under the next floor. The
//            plane BELOW a story is the plane above the story beneath it (the
//            shared joist space); the lowest story has none (slab).
//   WALLS    every wall (homeruns follow the walls of the panel's floor):
//            straight location lines (a curved wall is replaced by its chord),
//            the story by the middle of its height, joins from the report, and
//            OPENINGS = doors, windows, wall openings and embedded walls from
//            Wall.FindInserts, as along-wall and height ranges.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.Wiring;

internal static class WiringPlanReader
{
    private const double DefaultBoxHeight = 4.0 / 12.0;

    public static (RoutePlan Plan, List<RouteCircuit> Circuits) Read(
        CircuitReportBuilder.Ctx scene,
        IEnumerable<CircuitReportBuilder.CircuitInfo> circuits,
        double plenumClearance,
        List<string> notes)
    {
        var doc  = scene.Doc;
        var plan = new RoutePlan();
        var routeCircuits = new List<RouteCircuit>();
        var needed = new HashSet<long>();

        // ---- Circuits --------------------------------------------------------------
        foreach (var ci in circuits)
        {
            var rc = new RouteCircuit(ci.Id, ci.Label, ci.PanelId);
            foreach (var l in ci.Topo.Links)
            {
                rc.Links.Add((l.A, l.B));
                needed.Add(l.A);
                needed.Add(l.B);
            }
            foreach (var h in ci.Topo.Homeruns)
            {
                rc.Homeruns.Add(h.Device);
                needed.Add(h.Device);
            }
            if (ci.PanelId >= 0) needed.Add(ci.PanelId);
            routeCircuits.Add(rc);
        }

        // ---- Stories -----------------------------------------------------------------
        var storyLevels = StoryLevels(scene, needed);
        var ceilings = CeilingTops(doc);
        for (int i = 0; i < storyLevels.Count; i++)
        {
            double z = storyLevels[i].Z;
            double? next = i + 1 < storyLevels.Count ? storyLevels[i + 1].Z : null;

            var tops = ceilings.Where(c => c.LevelId == storyLevels[i].Level.Id.Value).Select(c => c.Top).ToList();
            if (tops.Count == 0)
                tops = ceilings.Where(c => c.Top > z + 6.0 && (next == null || c.Top < next.Value)).Select(c => c.Top).ToList();
            double ceiling = tops.Count > 0 ? Median(tops) : next.HasValue ? next.Value - 1.0 : z + 9.0;

            double above = ceiling + plenumClearance;
            if (next.HasValue) above = Math.Min(above, next.Value - 0.25);

            var story = new RouteStory(storyLevels[i].Level.Name, z, ceiling, above) { LevelId = storyLevels[i].Level.Id.Value };
            if (i > 0) story.BelowZ = plan.Stories[i - 1].AboveZ;
            plan.Stories.Add(story);
        }

        // ---- Rooms (names + boundaries) ---------------------------------------------------------
        foreach (var ri in scene.Rooms)
        {
            if (!scene.LevelById.TryGetValue(ri.LevelId, out var li)) continue;
            var room = new RouteRoom(CircuitReportBuilder.RoomName(ri.Room) ?? "", StoryOf(storyLevels, li.Z));
            foreach (var loop in ri.Loops) room.Loops.Add(loop.ToList());
            plan.Rooms.Add(room);
        }

        // ---- Walls --------------------------------------------------------------------------
        bool curvedNoted = false;
        foreach (var wi in scene.Walls.Values)
        {
            var rw = WallFor(plan, wi, ref curvedNoted, notes);
            if (rw != null) rw.Story = StoryOf(storyLevels, (wi.ZMin + wi.ZMax) / 2);
        }

        // ---- Devices -------------------------------------------------------------------------
        foreach (long id in needed)
        {
            if (!scene.DeviceInfos.TryGetValue(id, out var di) || di.Point == null)
            {
                notes.Add($"Device {id} has no location and was left out.");
                continue;
            }

            var p = di.Point;
            double top = di.TopZ ?? p.Z + 1.0;
            double bottom = di.BottomZ ?? top - DefaultBoxHeight;
            if (bottom >= top) bottom = top - DefaultBoxHeight;

            var rd = new RouteDevice(id, $"{di.Name} ({di.Where ?? "?"})", p.X, p.Y, top, bottom,
                                     StoryOf(storyLevels, p.Z));
            if (di.Wall != null)
            {
                var rw = WallFor(plan, di.Wall, ref curvedNoted, notes);
                if (rw != null)
                {
                    rd.WallId = rw.Id;
                    rd.U = rw.UOf(p.X, p.Y);
                }
            }
            plan.Devices[id] = rd;
        }

        return (plan, routeCircuits);
    }

    // =========================================================================
    // Stories
    // =========================================================================

    private static List<CircuitReportBuilder.LevelInfo> StoryLevels(CircuitReportBuilder.Ctx scene, HashSet<long> devices)
    {
        var levels = scene.Rooms
            .Select(r => scene.LevelById.TryGetValue(r.LevelId, out var li) ? li : null)
            .Where(li => li != null)
            .Select(li => li!)
            .Distinct()
            .OrderBy(li => li.Z)
            .ToList();
        if (levels.Count > 0) return levels;

        // No rooms: every level a routed device sits on is a story.
        return devices
            .Select(id => scene.DeviceInfos.TryGetValue(id, out var di) ? di.Level : null)
            .Where(li => li != null)
            .Select(li => li!)
            .Distinct()
            .OrderBy(li => li.Z)
            .ToList() is { Count: > 0 } fromDevices
            ? fromDevices
            : scene.Levels.Take(1).ToList();
    }

    /// <summary>The highest story at or below <paramref name="z"/> (the lowest when below them all).</summary>
    private static int StoryOf(List<CircuitReportBuilder.LevelInfo> stories, double z)
    {
        int best = 0;
        for (int i = 0; i < stories.Count; i++)
            if (stories[i].Z <= z + 0.01) best = i;
        return best;
    }

    private static List<(long LevelId, double Top)> CeilingTops(Document doc)
    {
        var list = new List<(long, double)>();
        foreach (var c in new FilteredElementCollector(doc).OfClass(typeof(Ceiling)))
        {
            try
            {
                var bb = c.get_BoundingBox(null);
                if (bb != null) list.Add((c.LevelId.Value, bb.Max.Z));
            }
            catch { }
        }
        return list;
    }

    private static double Median(List<double> values)
    {
        var s = values.OrderBy(v => v).ToList();
        int n = s.Count;
        return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
    }

    // =========================================================================
    // Walls
    // =========================================================================

    private static RouteWall? WallFor(RoutePlan plan, CircuitReportBuilder.WallInfo wi, ref bool curvedNoted,
                                      List<string> notes)
    {
        long id = wi.Wall.Id.Value;
        if (plan.Walls.TryGetValue(id, out var existing)) return existing;

        try
        {
            var a = wi.Curve.GetEndPoint(0);
            var b = wi.Curve.GetEndPoint(1);
            if (wi.Curve is not Line && !curvedNoted)
            {
                notes.Add("Curved walls are treated as straight (their chord).");
                curvedNoted = true;
            }

            var rw = new RouteWall(id, a.X, a.Y, b.X, b.Y, wi.Width, wi.ZMin, wi.ZMax);
            foreach (long j in wi.Adjacent) rw.Adjacent.Add(j);
            if (IsExterior(wi.Wall))
            {
                // Wall.Orientation points to the exterior side.
                double ox = wi.Orientation.X, oy = wi.Orientation.Y, ol = Math.Sqrt(ox * ox + oy * oy);
                if (ol > 1e-9) { rw.OutsideX = ox / ol; rw.OutsideY = oy / ol; }
            }
            AddOpenings(rw, wi.Wall);
            plan.Walls[id] = rw;
            return rw;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsExterior(Wall wall)
    {
        try { return wall.WallType.Function == WallFunction.Exterior; }
        catch { return false; }
    }

    /// <summary>Doors, windows, wall openings and embedded walls as along-wall × height ranges.</summary>
    private static void AddOpenings(RouteWall rw, Wall wall)
    {
        IList<ElementId> ids;
        try { ids = wall.FindInserts(true, false, true, true); }
        catch { return; }

        var doc = wall.Document;
        foreach (var id in ids)
        {
            try
            {
                var el = doc.GetElement(id);
                if (el == null || !IsOpening(el)) continue;
                var bb = el.get_BoundingBox(null);
                if (bb == null) continue;

                double u0 = double.MaxValue, u1 = double.MinValue;
                foreach (double x in new[] { bb.Min.X, bb.Max.X })
                    foreach (double y in new[] { bb.Min.Y, bb.Max.Y })
                    {
                        double u = rw.UOf(x, y);
                        u0 = Math.Min(u0, u);
                        u1 = Math.Max(u1, u);
                    }
                rw.Openings.Add(new RouteOpening(u0, u1, bb.Min.Z, bb.Max.Z));
            }
            catch { /* an insert we can't measure doesn't block */ }
        }
    }

    private static bool IsOpening(Element el)
    {
        if (el is Opening || el is Wall) return true;
        long cat = el.Category?.Id.Value ?? 0;
        return cat == (long)BuiltInCategory.OST_Doors
            || cat == (long)BuiltInCategory.OST_Windows
            || cat == (long)BuiltInCategory.OST_SWallRectOpening;
    }
}
