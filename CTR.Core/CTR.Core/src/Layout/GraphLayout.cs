// =============================================================================
// CTR.Core — Graph-Based Container Layout
// =============================================================================
// Reads node positions from the visualizer (data.GraphLayout.Nodes) and
// translates them to a normalised Revit grid: relative arrangement (which
// nodes are left/right/above/below) is preserved while every container
// keeps the standard Core size and uses CONTAINER_SPACING_FACTOR for gaps.
//
// Key behaviours:
//   - Existing containers are preserved EXACTLY (their stored XY survives)
//     so any elements assigned to them stay associated.
//   - New containers are placed beneath their option's existing stack, or
//     at the ideal grid position if the option has no existing containers.
//   - Coordinates round to 100 mm so Revit grids snap cleanly.
//   - Options that aren't in the graph fall through to a grid below the
//     main cluster.
//
// Returns null if no GraphLayout data exists in the project.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using CTR.Core.Common;
using CTR.Core.Containers;
using CTR.Core.Schema;

namespace CTR.Core.Layout;

internal static class GraphLayout
{
    /// <summary>
    /// Compute container positions from the visualizer's graph layout.
    /// Returns the full container set (existing preserved + new), or null
    /// if no graph data is available.
    /// </summary>
    public static Dictionary<string, ContainerData>? TryCompute(LayoutInput input)
    {
        var nodes = input.Data.GraphLayout?.Nodes;
        if (nodes == null || nodes.Count == 0)
            return null;

        var nodePositions = ParseNodePositions(nodes);
        if (nodePositions.Count == 0)
            return null;

        // Lookup: option code → list of value entries from the option list.
        var byCode = new Dictionary<string, List<LayoutOptionEntry>>();
        foreach (var o in input.Options)
        {
            if (!byCode.TryGetValue(o.OptionCode, out var list))
                byCode[o.OptionCode] = list = new List<LayoutOptionEntry>();
            list.Add(o);
        }

        // Bucket graph positions into discrete column / row indices.
        var allGx = nodePositions.Values.Select(n => n.Gx);
        var allGy = nodePositions.Values.Select(n => n.Gy);
        var colMap = BucketPositions(allGx, LayoutConstants.GraphBucketMergeX);
        var rowMap = BucketPositions(allGy, LayoutConstants.GraphBucketMergeY);

        // Assign each node a (col, row) cell.
        var nodeGrid = new Dictionary<string, (int Col, int Row)>();
        foreach (var (code, info) in nodePositions)
            nodeGrid[code] = (colMap[info.Gx], rowMap[info.Gy]);

        // Resolve collisions: when two nodes share a cell, push extras into
        // freshly-allocated columns to the right of the cluster.
        var cellOccupants = new Dictionary<(int, int), List<string>>();
        foreach (var (code, cell) in nodeGrid)
        {
            if (!cellOccupants.TryGetValue(cell, out var list))
                cellOccupants[cell] = list = new List<string>();
            list.Add(code);
        }
        int numCols = colMap.Count > 0 ? colMap.Values.Max() + 1 : 1;
        foreach (var (cell, codes) in cellOccupants)
        {
            if (codes.Count <= 1) continue;
            for (int i = 1; i < codes.Count; i++)
            {
                numCols++;
                nodeGrid[codes[i]] = (numCols - 1, cell.Item2);
            }
        }

        // Per-row stack heights: how tall is the tallest option in this row?
        var rowMaxValues = new Dictionary<int, int>();
        foreach (var (code, (col, row)) in nodeGrid)
        {
            int n = nodePositions[code].Values.Count;
            if (byCode.TryGetValue(code, out var entries))
                n = Math.Max(n, entries.Count);
            rowMaxValues[row] = Math.Max(rowMaxValues.GetValueOrDefault(row, 1), n);
        }
        int numRows = rowMap.Count > 0 ? rowMap.Values.Max() + 1 : 1;

        // Spacing (feet).
        double colSpacing   = input.ContainerWidthFeet  * LayoutConstants.ContainerSpacingFactor;
        double valueSpacing = input.ContainerHeightFeet * LayoutConstants.ContainerSpacingFactor;

        // Cumulative Y-offset per row (graph top → Revit top, going down).
        var rowYOffsets = new Dictionary<int, double>();
        double cumulativeY = 0.0;
        for (int r = 0; r < numRows; r++)
        {
            rowYOffsets[r] = cumulativeY;
            double stackH = rowMaxValues.GetValueOrDefault(r, 1) * valueSpacing;
            cumulativeY += stackH + input.ContainerHeightFeet * 0.5; // gap between rows
        }
        double totalHeight = cumulativeY > 0 ? cumulativeY : input.ContainerHeightFeet;

        // Reference point: anchor the cluster to the right of the Core.
        double coreHalfW = input.ContainerWidthFeet / 2.0;
        double refX = input.CoreCenterXFeet + coreHalfW + LayoutConstants.CoreClearanceBuffer + input.ContainerWidthFeet / 2.0;
        double refY = input.CoreCenterYFeet + totalHeight / 2.0;

        double widthMm  = Units.FeetToMm(input.ContainerWidthFeet);
        double heightMm = Units.FeetToMm(input.ContainerHeightFeet);
        double stepMm   = Units.FeetToMm(valueSpacing);

        // Anchor adjustment: when existing containers are present, the
        // freshly-computed reference point may differ from the previous run
        // (totalHeight grows as new rows appear). Find the topmost existing
        // container in any option and shift refX/refY so the ideal grid
        // position lines up with the actual stored position.
        if (input.ExistingContainers.Count > 0)
        {
            foreach (var (anchorCode, anchorInfo) in nodePositions)
            {
                if (!byCode.TryGetValue(anchorCode, out var anchorEntries))
                    continue;
                if (!nodeGrid.TryGetValue(anchorCode, out var anchorCell))
                    continue;

                // Topmost (highest Y) existing container for this option.
                ContainerData? topmost = null;
                foreach (var entry in anchorEntries)
                {
                    string vc = ValueCodes.Make(entry.OptionCode, entry.ValueName);
                    if (input.ExistingContainers.TryGetValue(vc, out var ec)
                        && (topmost == null || ec.Y > topmost.Y))
                    {
                        topmost = ec;
                    }
                }
                if (topmost == null) continue;

                // Ideal position for this option's topmost container in the
                // freshly-computed grid (no vertical offset within the stack).
                double idealX = refX + anchorCell.Col * colSpacing;
                double idealY = refY - rowYOffsets[anchorCell.Row];
                double idealXMm = RoundMm(idealX);
                double idealYMm = RoundMm(idealY);

                // Shift refX/refY so ideal lines up with actual.
                refX += Units.MmToFeet(topmost.X - idealXMm);
                refY += Units.MmToFeet(topmost.Y - idealYMm);
                break; // anchor on the first option that qualifies
            }
        }

        // Build the result. Core is preserved if it already exists.
        var containers = new Dictionary<string, ContainerData>();
        if (input.ExistingContainers.TryGetValue(ContainerNames.CoreCode, out var coreExisting))
            containers[ContainerNames.CoreCode] = coreExisting;
        else
            containers[ContainerNames.CoreCode] = new ContainerData
            {
                X          = RoundMm(input.CoreCenterXFeet),
                Y          = RoundMm(input.CoreCenterYFeet),
                Width      = widthMm,
                Height     = heightMm,
                Zone       = ContainerNames.CoreZone,
                OptionCode = ContainerNames.CoreCode,
                ValueName  = ContainerNames.CoreLabel
            };

        // Track occupied positions for overlap detection / nudging.
        var occupied = new List<(double X, double Y)>();
        foreach (var info in input.ExistingContainers.Values)
            occupied.Add((info.X, info.Y));

        // Place containers per option, in graph node iteration order.
        foreach (var (optCode, nodeInfo) in nodePositions)
        {
            if (!byCode.TryGetValue(optCode, out var optionEntries))
                continue;

            var (col, row) = nodeGrid[optCode];

            // Centre of this option's stack — node position.
            double nodeX = refX + col * colSpacing;
            double nodeY = refY - rowYOffsets[row];

            // Order values to match the graph's "values" list order. Values
            // not present in the graph fall to the end in code order.
            var ordered = OrderValuesByGraph(optionEntries, nodeInfo.Values);

            // Pass 1: preserve every existing container exactly.
            var existingForOption = new List<ContainerData>();
            var newForOption      = new List<LayoutOptionEntry>();
            foreach (var entry in ordered)
            {
                string vc = ValueCodes.Make(entry.OptionCode, entry.ValueName);
                if (input.ExistingContainers.TryGetValue(vc, out var ec))
                {
                    containers[vc] = ec;
                    existingForOption.Add(ec);
                }
                else
                {
                    newForOption.Add(entry);
                }
            }

            // Pass 2: place new containers below existing ones in this stack.
            double baseXMm;
            double nextYMm;
            if (existingForOption.Count > 0)
            {
                double lowestYMm = existingForOption.Min(c => c.Y);
                baseXMm = existingForOption[0].X; // align with same column
                nextYMm = lowestYMm - stepMm;
            }
            else
            {
                baseXMm = RoundMm(nodeX);
                nextYMm = RoundMm(nodeY);
            }

            foreach (var entry in newForOption)
            {
                double xMm = baseXMm;
                double yMm = nextYMm;
                (xMm, yMm) = NudgeClear(xMm, yMm, occupied, widthMm, heightMm, stepMm);

                string vc = ValueCodes.Make(entry.OptionCode, entry.ValueName);
                containers[vc] = MakeContainer(entry, xMm, yMm, widthMm, heightMm);
                occupied.Add((xMm, yMm));
                nextYMm = yMm - stepMm;
            }
        }

        // Options that weren't in the graph go in a fallback grid below the cluster.
        var missing = input.Options
            .Where(o =>
            {
                string vc = ValueCodes.Make(o.OptionCode, o.ValueName);
                return !containers.ContainsKey(vc) && vc != ContainerNames.CoreCode;
            })
            .ToList();

        if (missing.Count > 0)
        {
            double bottomY = refY - totalHeight - LayoutConstants.CoreClearanceBuffer;
            int cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(missing.Count)));

            for (int idx = 0; idx < missing.Count; idx++)
            {
                var entry = missing[idx];
                string vc = ValueCodes.Make(entry.OptionCode, entry.ValueName);

                if (input.ExistingContainers.TryGetValue(vc, out var ec))
                {
                    containers[vc] = ec;
                    continue;
                }

                int c = idx % cols;
                int r = idx / cols;
                double cx = refX + (c - (cols - 1) / 2.0) * colSpacing;
                double cy = bottomY - r * valueSpacing;
                double xMm = RoundMm(cx);
                double yMm = RoundMm(cy);
                (xMm, yMm) = NudgeClear(xMm, yMm, occupied, widthMm, heightMm, stepMm);

                containers[vc] = MakeContainer(entry, xMm, yMm, widthMm, heightMm);
                occupied.Add((xMm, yMm));
            }
        }

        return containers;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed record GraphNodeInfo(double Gx, double Gy, IReadOnlyList<string> Values);

    /// <summary>Parse node positions from the GraphLayout JSON array.</summary>
    private static Dictionary<string, GraphNodeInfo> ParseNodePositions(JsonArray nodes)
    {
        var result = new Dictionary<string, GraphNodeInfo>();
        foreach (var node in nodes)
        {
            if (node is not JsonObject obj) continue;

            string? type = (string?)obj["type"];
            if (type != "option" && type != "suboption") continue;

            string? code = (string?)obj["code"];
            if (string.IsNullOrEmpty(code)) continue;

            double gx = obj["x"] is JsonValue jx && jx.TryGetValue<double>(out var x) ? x : 0.0;
            double gy = obj["y"] is JsonValue jy && jy.TryGetValue<double>(out var y) ? y : 0.0;

            var values = new List<string>();
            if (obj["values"] is JsonArray valuesArray)
            {
                foreach (var v in valuesArray)
                {
                    if (v is JsonObject vobj)
                        values.Add((string?)vobj["name"] ?? v.ToString());
                    else if (v is JsonValue jv && jv.TryGetValue<string>(out var s))
                        values.Add(s);
                    else if (v != null)
                        values.Add(v.ToString());
                }
            }

            result[code!] = new GraphNodeInfo(gx, gy, values);
        }
        return result;
    }

    /// <summary>
    /// Group similar position values into ordered buckets. Sorts unique
    /// values; merges consecutive ones within <paramref name="threshold"/>
    /// into the same bucket. Returns a map from each original value to its
    /// zero-based bucket index.
    /// </summary>
    private static Dictionary<double, int> BucketPositions(IEnumerable<double> values, double threshold)
    {
        var sorted = values.Distinct().OrderBy(v => v).ToList();
        var result = new Dictionary<double, int>();
        if (sorted.Count == 0) return result;

        var buckets = new List<List<double>> { new() { sorted[0] } };
        for (int i = 1; i < sorted.Count; i++)
        {
            var v = sorted[i];
            if (v - buckets[^1][^1] <= threshold)
                buckets[^1].Add(v);
            else
                buckets.Add(new List<double> { v });
        }
        for (int idx = 0; idx < buckets.Count; idx++)
            foreach (var v in buckets[idx])
                result[v] = idx;
        return result;
    }

    /// <summary>
    /// Sort an option's value list to match the graph's "values" array order.
    /// Values not present in the graph go to the end in their original code order.
    /// </summary>
    private static List<LayoutOptionEntry> OrderValuesByGraph(
        IReadOnlyList<LayoutOptionEntry> options,
        IReadOnlyList<string> graphOrder)
    {
        var result = new List<LayoutOptionEntry>();
        foreach (var graphValue in graphOrder)
        {
            foreach (var o in options)
            {
                if (o.ValueName == graphValue && !result.Contains(o))
                {
                    result.Add(o);
                    break;
                }
            }
        }
        foreach (var o in options)
            if (!result.Contains(o))
                result.Add(o);
        return result;
    }

    /// <summary>
    /// Shift y downward (decrease) until the (x, y) point doesn't overlap
    /// any container in the occupied list. Bounded to prevent runaway loops.
    /// </summary>
    private static (double X, double Y) NudgeClear(
        double xMm, double yMm,
        IReadOnlyList<(double X, double Y)> occupied,
        double widthMm, double heightMm, double stepMm)
    {
        for (int i = 0; i < 200; i++)
        {
            bool overlaps = false;
            foreach (var (ox, oy) in occupied)
            {
                if (Math.Abs(xMm - ox) < widthMm && Math.Abs(yMm - oy) < heightMm)
                {
                    overlaps = true;
                    break;
                }
            }
            if (!overlaps) return (xMm, yMm);
            yMm -= stepMm;
        }
        return (xMm, yMm);
    }

    private static double RoundMm(double feet)
        => Math.Round(Units.FeetToMm(feet) / LayoutConstants.CoordinateRoundingMm)
            * LayoutConstants.CoordinateRoundingMm;

    private static ContainerData MakeContainer(
        LayoutOptionEntry entry, double xMm, double yMm, double widthMm, double heightMm)
    {
        return new ContainerData
        {
            X          = xMm,
            Y          = yMm,
            Width      = widthMm,
            Height     = heightMm,
            Zone       = entry.Category,
            OptionCode = entry.OptionCode,
            ValueName  = entry.ValueName,
            Dependent  = entry.IsDependent
        };
    }
}
