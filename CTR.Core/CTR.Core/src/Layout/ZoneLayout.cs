// =============================================================================
// CTR.Core — Zone-Based Container Layout
// =============================================================================
// Radial placement: a Core container sits at the centre and category zones
// (STR/CAB/PLB/...) radiate outward according to LayoutConstants.ZonePositions.
// Within each zone, containers arrange in a compact grid sorted by depth so
// children follow their parents.
//
// Two modes:
//   - Fresh:       no existing containers — place every option from scratch.
//   - Incremental: existing containers preserved; new options drop in below
//                  any existing ones in their zone (or at the zone anchor
//                  if their zone is empty).
//
// Used as the fallback when no graph layout data is available.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using CTR.Core.Common;
using CTR.Core.Containers;
using CTR.Core.Schema;

namespace CTR.Core.Layout;

internal static class ZoneLayout
{
    public static Dictionary<string, ContainerData> Compute(LayoutInput input)
    {
        return input.ExistingContainers.Count == 0
            ? ComputeFresh(input)
            : ComputeIncremental(input);
    }

    // -------------------------------------------------------------------------
    // Fresh layout — all containers placed from scratch
    // -------------------------------------------------------------------------

    private static Dictionary<string, ContainerData> ComputeFresh(LayoutInput input)
    {
        double zoneDistance = ComputeZoneDistance(
            input.Options, input.ContainerWidthFeet, input.ContainerHeightFeet);

        var result = new Dictionary<string, ContainerData>();
        AddCore(result, input);

        double spacingX = input.ContainerWidthFeet  * LayoutConstants.ContainerSpacingFactor;
        double spacingY = input.ContainerHeightFeet * LayoutConstants.ContainerSpacingFactor;

        foreach (var (category, items) in GroupByCategoryOrdered(input.Options))
        {
            var (dx, dy) = LayoutConstants.ZonePositions.GetValueOrDefault(category, (0, 2));
            double anchorX = input.CoreCenterXFeet + dx * zoneDistance;
            double anchorY = input.CoreCenterYFeet + dy * zoneDistance;

            var sorted = SortForLayout(items);
            int n = sorted.Count;
            int cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(n)));
            int rows = (int)Math.Ceiling(n / (double)cols);

            for (int idx = 0; idx < n; idx++)
            {
                int col = idx % cols;
                int row = idx / cols;

                double x = anchorX + (col - (cols - 1) / 2.0) * spacingX;
                double y = anchorY + ((rows - 1) / 2.0 - row) * spacingY;

                result[Common.ValueCodes.Make(sorted[idx].OptionCode, sorted[idx].ValueName)]
                    = MakeContainer(sorted[idx], x, y, input);
            }
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Incremental layout — preserve existing, drop new below them per-zone
    // -------------------------------------------------------------------------

    private static Dictionary<string, ContainerData> ComputeIncremental(LayoutInput input)
    {
        var result = new Dictionary<string, ContainerData>();

        // Preserve every existing container.
        foreach (var (code, ci) in input.ExistingContainers)
            result[code] = ci;

        // Add Core if missing.
        if (!result.ContainsKey(ContainerNames.CoreCode))
            AddCore(result, input);

        // Filter to options that don't already have containers.
        var newOptions = input.Options
            .Where(o => !input.ExistingContainers.ContainsKey(
                Common.ValueCodes.Make(o.OptionCode, o.ValueName)))
            .ToList();
        if (newOptions.Count == 0)
            return result;

        double spacingX = input.ContainerWidthFeet  * LayoutConstants.ContainerSpacingFactor;
        double spacingY = input.ContainerHeightFeet * LayoutConstants.ContainerSpacingFactor;

        // Use the same zone distance the fresh path would compute, so the
        // first incremental run after a fresh layout drops new items at
        // approximately the right radius.
        double zoneDistance = ComputeZoneDistance(
            input.Options, input.ContainerWidthFeet, input.ContainerHeightFeet);

        // Index existing containers by zone (excluding Core) so we can find
        // the bottommost edge per zone for stacking new items below.
        var existingByZone = new Dictionary<string, List<ContainerData>>();
        foreach (var ci in input.ExistingContainers.Values)
        {
            if (ci.Zone == ContainerNames.CoreZone) continue;
            if (!existingByZone.TryGetValue(ci.Zone, out var list))
                existingByZone[ci.Zone] = list = new List<ContainerData>();
            list.Add(ci);
        }

        foreach (var (category, items) in GroupByCategoryOrdered(newOptions))
        {
            var (dx, dy) = LayoutConstants.ZonePositions.GetValueOrDefault(category, (0, 2));
            double anchorX = input.CoreCenterXFeet + dx * zoneDistance;
            double anchorY = input.CoreCenterYFeet + dy * zoneDistance;

            double startY;
            double anchorXForGrid;

            if (existingByZone.TryGetValue(category, out var zoneExisting) && zoneExisting.Count > 0)
            {
                // Zone already populated — find the bottom edge and average X.
                double minBottom = double.PositiveInfinity;
                double avgX      = 0.0;
                foreach (var ci in zoneExisting)
                {
                    double cy = ci.CenterYFeet();
                    double bottom = cy - ci.HalfHeightFeet();
                    if (bottom < minBottom) minBottom = bottom;
                    avgX += ci.CenterXFeet();
                }
                avgX /= zoneExisting.Count;

                startY         = minBottom - spacingY;
                anchorXForGrid = avgX;
            }
            else
            {
                // Zone is empty — place new items at the zone anchor.
                startY         = anchorY;
                anchorXForGrid = anchorX;
            }

            var sorted = SortForLayout(items);
            int n = sorted.Count;
            int cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(n)));
            int rows = (int)Math.Ceiling(n / (double)cols);

            for (int idx = 0; idx < n; idx++)
            {
                int col = idx % cols;
                int row = idx / cols;

                double x = anchorXForGrid + (col - (cols - 1) / 2.0) * spacingX;
                double y = (existingByZone.ContainsKey(category) && existingByZone[category].Count > 0)
                    ? startY - row * spacingY                      // extend downward
                    : startY + ((rows - 1) / 2.0 - row) * spacingY; // centre on anchor

                result[Common.ValueCodes.Make(sorted[idx].OptionCode, sorted[idx].ValueName)]
                    = MakeContainer(sorted[idx], x, y, input);
            }
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Compute a zone distance large enough to keep no zone-grid overlapping
    /// the core or any neighbour. Considers the largest grid extent across
    /// all categories and adds a buffer.
    /// </summary>
    private static double ComputeZoneDistance(
        IReadOnlyList<LayoutOptionEntry> options,
        double containerWidthFeet,
        double containerHeightFeet)
    {
        double spacingX = containerWidthFeet  * LayoutConstants.ContainerSpacingFactor;
        double spacingY = containerHeightFeet * LayoutConstants.ContainerSpacingFactor;

        // Group counts by category.
        var counts = new Dictionary<string, int>();
        foreach (var o in options)
            counts[o.Category] = counts.GetValueOrDefault(o.Category, 0) + 1;

        double maxGridHalf = Math.Max(containerWidthFeet, containerHeightFeet) / 2.0;

        foreach (var n in counts.Values)
        {
            int cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(n)));
            int rows = (int)Math.Ceiling(n / (double)cols);

            double gridW = (cols - 1) * spacingX + containerWidthFeet;
            double gridH = (rows - 1) * spacingY + containerHeightFeet;

            maxGridHalf = Math.Max(maxGridHalf, Math.Max(gridW / 2.0, gridH / 2.0));
        }

        double coreHalf = Math.Max(containerWidthFeet, containerHeightFeet) / 2.0;

        // Constraints:
        //   - core ↔ zone:      zone_dist > core_half + grid_half + buffer
        //   - zone ↔ neighbour: zone_dist > 2 * grid_half + buffer
        return Math.Max(
            Math.Max(
                coreHalf + maxGridHalf + LayoutConstants.CoreClearanceBuffer,
                2.0 * maxGridHalf + LayoutConstants.CoreClearanceBuffer),
            LayoutConstants.MinimumZoneDistance);
    }

    /// <summary>Sort children after parents within a zone: (depth, parent_value, opt_code).</summary>
    private static List<LayoutOptionEntry> SortForLayout(IEnumerable<LayoutOptionEntry> items)
        => items
            .OrderBy(o => o.Depth)
            .ThenBy (o => o.ParentValue ?? string.Empty, StringComparer.Ordinal)
            .ThenBy (o => o.OptionCode, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Group options by category, preserving the canonical category order
    /// (OptionCategories.Order) plus any unknown categories at the end in
    /// first-seen order.
    /// </summary>
    private static IEnumerable<(string Category, List<LayoutOptionEntry> Items)>
        GroupByCategoryOrdered(IEnumerable<LayoutOptionEntry> options)
    {
        var byCategory = new Dictionary<string, List<LayoutOptionEntry>>();
        var encounterOrder = new List<string>();
        foreach (var o in options)
        {
            if (!byCategory.TryGetValue(o.Category, out var list))
            {
                byCategory[o.Category] = list = new List<LayoutOptionEntry>();
                encounterOrder.Add(o.Category);
            }
            list.Add(o);
        }

        foreach (var c in OptionCategories.Order)
            if (byCategory.TryGetValue(c, out var items))
                yield return (c, items);

        foreach (var c in encounterOrder)
            if (!OptionCategories.Order.Contains(c) && byCategory.TryGetValue(c, out var items))
                yield return (c, items);
    }

    private static void AddCore(Dictionary<string, ContainerData> result, LayoutInput input)
    {
        result[ContainerNames.CoreCode] = new ContainerData
        {
            X          = Units.FeetToMm(input.CoreCenterXFeet),
            Y          = Units.FeetToMm(input.CoreCenterYFeet),
            Width      = Units.FeetToMm(input.ContainerWidthFeet),
            Height     = Units.FeetToMm(input.ContainerHeightFeet),
            Zone       = ContainerNames.CoreZone,
            OptionCode = ContainerNames.CoreCode,
            ValueName  = ContainerNames.CoreLabel
        };
    }

    private static ContainerData MakeContainer(
        LayoutOptionEntry entry, double xFeet, double yFeet, LayoutInput input)
    {
        return new ContainerData
        {
            X          = Units.FeetToMm(xFeet),
            Y          = Units.FeetToMm(yFeet),
            Width      = Units.FeetToMm(input.ContainerWidthFeet),
            Height     = Units.FeetToMm(input.ContainerHeightFeet),
            Zone       = entry.Category,
            OptionCode = entry.OptionCode,
            ValueName  = entry.ValueName,
            Dependent  = entry.IsDependent
        };
    }
}
