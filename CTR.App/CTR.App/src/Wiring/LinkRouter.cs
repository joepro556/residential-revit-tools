// =============================================================================
// CTR.App — Device-to-device runs through a run plane (3D Wiring)
// =============================================================================
// A cable between two devices that can't stay inside the walls goes up (or
// down) each device's wall into the ceiling space / floor joists and — like
// everything in the plane — runs parallel or perpendicular to the panel: a step
// straight out of the device's wall (WallOffset clear of its face), the
// cheapest L or Z to the other device's step-out (running along cables already
// laid costs less, so runs combine wherever they can, even briefly), a step
// back into the other device's wall and down into its box. PURE C#.
// =============================================================================

namespace CTR.App.Wiring;

internal static class LinkRouter
{
    /// <summary>
    /// The cable from <paramref name="a"/> (leg at <paramref name="legA"/>, leaving its box at
    /// <paramref name="zA"/>) to <paramref name="b"/> through the plane <paramref name="z"/>; its plane
    /// legs are added to <paramref name="tracks"/>.
    /// </summary>
    public static List<V3> Route(RoutePlan plan, PlaneFrame frame, List<LWall> walls, PlaneTracks tracks,
                                 RouteDevice a, (double X, double Y) legA, double zA,
                                 RouteDevice b, (double X, double Y) legB, double zB,
                                 double z, double face)
    {
        var da = frame.Local(legA.X, legA.Y);
        var db = frame.Local(legB.X, legB.Y);

        var outA = PlaneKit.StepOuts(plan, a, da, frame, face);
        var outB = PlaneKit.StepOuts(plan, b, db, frame, face);
        if (outA.Count == 0) outA.Add(da);
        if (outB.Count == 0) outB.Add(db);

        // The step-outs that face each other (closest pair).
        var (sa, sb) = (outA[0], outB[0]);
        double best = double.MaxValue;
        foreach (var p in outA)
            foreach (var q in outB)
            {
                double d = Math.Abs(p.U - q.U) + Math.Abs(p.N - q.N);
                if (d < best - 1e-9) { best = d; sa = p; sb = q; }
            }

        var laid = tracks.In(z);
        var middle = PlaneKit.BestPath(sa, sb, walls, laid, face);

        var plane = new List<(double U, double N)> { sa };
        plane.AddRange(middle);
        tracks.Add(z, plane);

        var local = new List<(double U, double N)> { da };
        local.AddRange(plane);
        local.Add(db);

        var pts = new List<V3> { new(legA.X, legA.Y, zA) };
        foreach (var (u, n) in local)
        {
            var (x, y) = frame.World(u, n);
            pts.Add(new V3(x, y, z));
        }
        pts.Add(new V3(legB.X, legB.Y, zB));
        return WireRouter.Clean(pts);
    }
}
