// =============================================================================
// CTR.Core — Directional Container Layout
// =============================================================================
// Primary layout algorithm. Each Option carries a Location tag (F/R/G/I —
// Front/Rear/Garage/Interior). Combined with the model's orientation
// (front-faces cardinal direction + garage handing) this produces a unit
// vector for each Location:
//
//   Front   = the cardinal direction the home's front faces
//   Rear    = opposite of Front
//   Garage  = 90° CCW of Front if garage="R"; 90° CW if garage="L"
//             (architectural convention: viewing the front elevation, the
//              garage is on the viewer's R/L)
//   Interior = opposite of Garage
//
// Roots within each Location group stack along that direction's axis,
// starting DirectionalBaseOffsetFeet from the Core's edge with
// DirectionalInterGapFeet between successive container edges. Dependents
// project 90° CCW off their parent's direction axis.
//
// Collision detection: any proposed position that would overlap an existing
// rectangle (including pre-existing containers) is pushed further along the
// placement axis until clear. Better to break the ideal layout than overlap.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using CTR.Core.Common;
using CTR.Core.Containers;
using CTR.Core.Schema;

namespace CTR.Core.Layout;

internal static class DirectionalLayout
{
    public static Dictionary<string, ContainerData> Compute(LayoutInput input)
    {
        var containers = new Dictionary<string, ContainerData>();

        // placedRects: (cx, cy, w, h) in feet — used for AABB collision checks.
        // placedCenters: "OPT:VALUE" → (cx, cy) — used for parent lookup.
        var placedRects   = new List<(double Cx, double Cy, double W, double H)>();
        var placedCenters = new Dictionary<string, (double Cx, double Cy)>();

        // ---- Core container at centre ---------------------------------------
        // Preserve existing Core if present so its previously-stored position
        // (which user content may depend on) survives untouched.
        if (input.ExistingContainers.TryGetValue(ContainerNames.CoreCode, out var coreExisting))
        {
            containers[ContainerNames.CoreCode] = coreExisting;
            placedRects.Add((
                coreExisting.CenterXFeet(), coreExisting.CenterYFeet(),
                coreExisting.WidthFeet(),   coreExisting.HeightFeet()));
        }
        else
        {
            containers[ContainerNames.CoreCode] = new ContainerData
            {
                X          = Units.FeetToMm(input.CoreCenterXFeet),
                Y          = Units.FeetToMm(input.CoreCenterYFeet),
                Width      = Units.FeetToMm(input.ContainerWidthFeet),
                Height     = Units.FeetToMm(input.ContainerHeightFeet),
                Zone       = ContainerNames.CoreZone,
                OptionCode = ContainerNames.CoreCode,
                ValueName  = ContainerNames.CoreLabel
            };
            placedRects.Add((
                input.CoreCenterXFeet, input.CoreCenterYFeet,
                input.ContainerWidthFeet, input.ContainerHeightFeet));
        }

        // ---- Prime collision space + parent lookup with existing containers --
        foreach (var (vc, info) in input.ExistingContainers)
        {
            if (vc == ContainerNames.CoreCode) continue;

            double cx = info.CenterXFeet();
            double cy = info.CenterYFeet();
            double w  = info.WidthFeet();
            double h  = info.HeightFeet();
            placedRects.Add((cx, cy, w, h));

            if (!string.IsNullOrEmpty(info.OptionCode) && !string.IsNullOrEmpty(info.ValueName))
                placedCenters[info.OptionCode + ":" + info.ValueName] = (cx, cy);

            containers[vc] = info; // preserve as-is
        }

        if (input.Options.Count == 0)
            return containers;

        // ---- Group items by Location ----------------------------------------
        var byLocation = new Dictionary<string, List<LayoutOptionEntry>>();
        foreach (var item in input.Options)
        {
            string loc = LayoutConstants.LocationCodes.Contains(item.Location) ? item.Location : "F";
            if (!byLocation.TryGetValue(loc, out var list))
                byLocation[loc] = list = new List<LayoutOptionEntry>();
            list.Add(item);
        }

        // Iterate in canonical order so output is deterministic.
        foreach (var location in LayoutConstants.LocationCodes)
        {
            if (!byLocation.TryGetValue(location, out var items)) continue;

            var dirVec  = LocationDirectionVec(location, input.FrontFaces, input.GarageSide);
            var perpVec = PerpendicularCcw(dirVec);
            double extentAlong = ExtentAlongAxis(dirVec, input.ContainerWidthFeet, input.ContainerHeightFeet);
            double extentPerp  = ExtentAlongAxis(perpVec, input.ContainerWidthFeet, input.ContainerHeightFeet);

            // Skip entries that already exist; we preserve those and don't
            // re-place them (they're in `containers` from the priming pass).
            var fresh = items
                .Where(e => !input.ExistingContainers.ContainsKey(
                    ValueCodes.Make(e.OptionCode, e.ValueName)))
                .ToList();
            if (fresh.Count == 0) continue;

            var roots      = fresh.Where(e => !e.IsDependent).ToList();
            var dependents = fresh.Where(e =>  e.IsDependent).ToList();

            // ---- Place roots along the direction axis ----------------------
            roots.Sort(static (a, b) =>
            {
                int c = string.CompareOrdinal(a.OptionCode, b.OptionCode);
                return c != 0 ? c : string.CompareOrdinal(a.ValueName, b.ValueName);
            });

            // First container's centre offset from core's centre is one full
            // extent + base offset, since the core also occupies one extent.
            double firstOffset = extentAlong + LayoutConstants.DirectionalBaseOffsetFeet;
            for (int n = 0; n < roots.Count; n++)
            {
                var entry = roots[n];
                double offset = firstOffset
                    + n * (extentAlong + LayoutConstants.DirectionalInterGapFeet);
                double targetCx = input.CoreCenterXFeet + offset * dirVec.Dx;
                double targetCy = input.CoreCenterYFeet + offset * dirVec.Dy;

                var (cx, cy) = FindFreeSpot(
                    targetCx, targetCy, dirVec,
                    input.ContainerWidthFeet, input.ContainerHeightFeet,
                    placedRects);

                AddContainer(
                    containers, placedRects, placedCenters,
                    entry, location, cx, cy, input);
            }

            // ---- Place dependents in depth order --------------------------
            // depth 1 first, then 2, etc., so a depth-2 child can find its
            // depth-1 parent's position.
            var depsByDepth = new SortedDictionary<int, List<LayoutOptionEntry>>();
            foreach (var d in dependents)
            {
                int depth = d.Depth > 0 ? d.Depth : 1;
                if (!depsByDepth.TryGetValue(depth, out var list))
                    depsByDepth[depth] = list = new List<LayoutOptionEntry>();
                list.Add(d);
            }

            foreach (var (_, depsAtDepth) in depsByDepth)
            {
                var byParent = new Dictionary<string, List<LayoutOptionEntry>>();
                foreach (var d in depsAtDepth)
                {
                    string parentKey = d.ParentValue ?? string.Empty;
                    if (!byParent.TryGetValue(parentKey, out var list))
                        byParent[parentKey] = list = new List<LayoutOptionEntry>();
                    list.Add(d);
                }

                foreach (var (parentKey, deps) in byParent)
                {
                    if (!placedCenters.TryGetValue(parentKey, out var parentPos))
                        continue;   // handled by fallback pass below

                    deps.Sort(static (a, b) =>
                    {
                        int c = string.CompareOrdinal(a.OptionCode, b.OptionCode);
                        return c != 0 ? c : string.CompareOrdinal(a.ValueName, b.ValueName);
                    });

                    double firstPerpOffset = extentPerp + LayoutConstants.DirectionalInterGapFeet;
                    for (int n = 0; n < deps.Count; n++)
                    {
                        var entry = deps[n];
                        double offset = firstPerpOffset
                            + n * (extentPerp + LayoutConstants.DirectionalInterGapFeet);
                        double targetCx = parentPos.Cx + offset * perpVec.Dx;
                        double targetCy = parentPos.Cy + offset * perpVec.Dy;

                        var (cx, cy) = FindFreeSpot(
                            targetCx, targetCy, perpVec,
                            input.ContainerWidthFeet, input.ContainerHeightFeet,
                            placedRects);

                        AddContainer(
                            containers, placedRects, placedCenters,
                            entry, location, cx, cy, input);
                    }
                }
            }
        }

        // ---- Fallback pass --------------------------------------------------
        // Anything still missing (orphaned dependents whose parents weren't
        // placed) gets dropped into its own Location lane with collision
        // avoidance. Better than leaving them out entirely.
        foreach (var entry in input.Options)
        {
            string vc = ValueCodes.Make(entry.OptionCode, entry.ValueName);
            if (containers.ContainsKey(vc)) continue;

            string location = LayoutConstants.LocationCodes.Contains(entry.Location) ? entry.Location : "F";
            var dirVec = LocationDirectionVec(location, input.FrontFaces, input.GarageSide);
            double extentAlong = ExtentAlongAxis(dirVec, input.ContainerWidthFeet, input.ContainerHeightFeet);
            double offset = extentAlong + LayoutConstants.DirectionalBaseOffsetFeet;
            double targetCx = input.CoreCenterXFeet + offset * dirVec.Dx;
            double targetCy = input.CoreCenterYFeet + offset * dirVec.Dy;

            var (cx, cy) = FindFreeSpot(
                targetCx, targetCy, dirVec,
                input.ContainerWidthFeet, input.ContainerHeightFeet,
                placedRects);

            AddContainer(
                containers, placedRects, placedCenters,
                entry, location, cx, cy, input);
        }

        return containers;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Map a per-Option Location ("F"/"R"/"G"/"I") to a compass unit vector
    /// given the model's orientation.
    /// </summary>
    private static (double Dx, double Dy) LocationDirectionVec(
        string location, string frontFaces, string garageSide)
    {
        var front = LayoutConstants.CardinalVectors.GetValueOrDefault(frontFaces, (0, 1));
        var rear  = (-front.Dx, -front.Dy);

        // 90° CCW: (fx, fy) → (-fy, fx). 90° CW: (fx, fy) → (fy, -fx).
        var garage = garageSide == "R"
            ? (-front.Dy, front.Dx)
            : ( front.Dy, -front.Dx);
        var interior = (-garage.Item1, -garage.Item2);

        return location switch
        {
            "F" => front,
            "R" => rear,
            "G" => garage,
            "I" => interior,
            _   => front,
        };
    }

    /// <summary>90° counter-clockwise rotation of a 2D vector.</summary>
    private static (double Dx, double Dy) PerpendicularCcw((double Dx, double Dy) v)
        => (-v.Dy, v.Dx);

    /// <summary>
    /// Extent (feet) of a container along the given unit axis. For
    /// axis-aligned vectors (N/S/E/W) this is either width (E/W) or height
    /// (N/S).
    /// </summary>
    private static double ExtentAlongAxis(
        (double Dx, double Dy) vec, double widthFeet, double heightFeet)
        => Math.Abs(vec.Dx) > 0 ? widthFeet : heightFeet;

    /// <summary>
    /// Returns true if a rectangle centred at (cx, cy) with size (w, h)
    /// overlaps any rectangle in <paramref name="placed"/>. Strict AABB —
    /// touching edges are NOT considered overlap.
    /// </summary>
    private static bool Overlaps(
        double cx, double cy, double w, double h,
        IReadOnlyList<(double Cx, double Cy, double W, double H)> placed)
    {
        foreach (var (ox, oy, ow, oh) in placed)
        {
            if (Math.Abs(cx - ox) < (w + ow) / 2.0
             && Math.Abs(cy - oy) < (h + oh) / 2.0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Try (targetCx, targetCy). If it would overlap, step along
    /// <paramref name="pushVec"/> by (extent + GAP) until clear or until
    /// the iteration safety bound is hit.
    /// </summary>
    private static (double Cx, double Cy) FindFreeSpot(
        double targetCx, double targetCy,
        (double Dx, double Dy) pushVec,
        double widthFeet, double heightFeet,
        IReadOnlyList<(double Cx, double Cy, double W, double H)> placed)
    {
        double cx = targetCx, cy = targetCy;
        double stepExtent = ExtentAlongAxis(pushVec, widthFeet, heightFeet);
        double step = stepExtent + LayoutConstants.DirectionalInterGapFeet;

        for (int i = 0; i < 500; i++)
        {
            if (!Overlaps(cx, cy, widthFeet, heightFeet, placed))
                return (cx, cy);
            cx += step * pushVec.Dx;
            cy += step * pushVec.Dy;
        }
        return (cx, cy);
    }

    private static void AddContainer(
        Dictionary<string, ContainerData> containers,
        List<(double Cx, double Cy, double W, double H)> placedRects,
        Dictionary<string, (double Cx, double Cy)> placedCenters,
        LayoutOptionEntry entry,
        string location,
        double cxFeet,
        double cyFeet,
        LayoutInput input)
    {
        string vc = ValueCodes.Make(entry.OptionCode, entry.ValueName);
        containers[vc] = new ContainerData
        {
            X           = Units.FeetToMm(cxFeet),
            Y           = Units.FeetToMm(cyFeet),
            Width       = Units.FeetToMm(input.ContainerWidthFeet),
            Height      = Units.FeetToMm(input.ContainerHeightFeet),
            Zone        = entry.Category,
            OptionCode  = entry.OptionCode,
            ValueName   = entry.ValueName,
            Dependent   = entry.IsDependent,
            Location    = location,
            ParentValue = entry.ParentValue,
            Depth       = entry.Depth
        };

        placedRects.Add((cxFeet, cyFeet, input.ContainerWidthFeet, input.ContainerHeightFeet));
        placedCenters[entry.OptionCode + ":" + entry.ValueName] = (cxFeet, cyFeet);
    }
}
