// =============================================================================
// CTR.Core — Nesting Group Analyzer
// =============================================================================
// Pure data analysis (no Revit access): walks containers' ParentValue chain
// to bucket related options together, then classifies each bucket as either:
//
//   - Node group       — every member shares the same OptionCode (i.e. one
//                        option's stack of values). Drawn with the OptBox
//                        "Node" type at render time.
//   - Dependency group — members span multiple OptionCodes (a parent option
//                        plus its dependent children). Drawn with the
//                        OptBox "Group" type.
//
// Singleton buckets (one container) are dropped: they don't need a bounding
// box around themselves.
//
// Used by ContainerBoxes; will also be used by GenerateContainers when its
// nesting-group rendering phase lands.
// =============================================================================

using System.Collections.Generic;
using System.Linq;
using CTR.Core.Schema;

namespace CTR.Core.Containers;

public sealed class NestingGroupResult
{
    /// <summary>Keys are root option codes; values are container value-codes in the group.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> NodeGroups { get; init; }

    /// <summary>Keys are root option codes; values are container value-codes in the group.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> DependencyGroups { get; init; }

    public bool IsEmpty => NodeGroups.Count == 0 && DependencyGroups.Count == 0;
}

public static class NestingGroupAnalyzer
{
    /// <summary>
    /// Analyse a containers dictionary and return its nesting groups. The
    /// Core container is excluded.
    /// </summary>
    public static NestingGroupResult Analyse(IReadOnlyDictionary<string, ContainerData> containers)
    {
        // Bucket containers by root option code.
        var byRoot = new Dictionary<string, HashSet<string>>();

        foreach (var (valueCode, info) in containers)
        {
            if (valueCode == ContainerNames.CoreCode)
                continue;

            string optCode = info.OptionCode ?? string.Empty;

            string root = (string.IsNullOrEmpty(info.ParentValue) || info.Depth == 0)
                ? optCode
                : FindRootOption(info.ParentValue!, containers) ?? optCode;

            if (!byRoot.TryGetValue(root, out var bucket))
                byRoot[root] = bucket = new HashSet<string>();
            bucket.Add(valueCode);
        }

        // Classify: same-option-code buckets → node groups, mixed → dependency.
        var nodeGroups = new Dictionary<string, IReadOnlyList<string>>();
        var depGroups  = new Dictionary<string, IReadOnlyList<string>>();

        foreach (var (root, members) in byRoot)
        {
            if (members.Count < 2) continue;

            var optCodesInGroup = new HashSet<string>();
            foreach (var vc in members)
                if (containers.TryGetValue(vc, out var info))
                    optCodesInGroup.Add(info.OptionCode ?? string.Empty);

            var memberList = members.OrderBy(s => s).ToList();
            if (optCodesInGroup.Count <= 1)
                nodeGroups[root] = memberList;
            else
                depGroups[root] = memberList;
        }

        return new NestingGroupResult
        {
            NodeGroups       = nodeGroups,
            DependencyGroups = depGroups
        };
    }

    /// <summary>
    /// Compute the bounding rectangle (in feet) around a set of containers,
    /// expanded by <paramref name="marginFeet"/> on every side. Returns null
    /// if no members resolve.
    /// </summary>
    public static (double MinX, double MinY, double MaxX, double MaxY)? BoundsForGroup(
        IReadOnlyList<string> members,
        IReadOnlyDictionary<string, ContainerData> containers,
        double marginFeet)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        bool any = false;

        foreach (var vc in members)
        {
            if (!containers.TryGetValue(vc, out var c)) continue;
            var (cMinX, cMinY, cMaxX, cMaxY) = c.BoundsFeet();
            minX = System.Math.Min(minX, cMinX);
            minY = System.Math.Min(minY, cMinY);
            maxX = System.Math.Max(maxX, cMaxX);
            maxY = System.Math.Max(maxY, cMaxY);
            any = true;
        }

        if (!any) return null;
        return (minX - marginFeet, minY - marginFeet, maxX + marginFeet, maxY + marginFeet);
    }

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    /// <summary>
    /// Walk the ParentValue chain to find the depth-0 ancestor's option code.
    /// Cycle-safe via the visited set.
    /// </summary>
    private static string? FindRootOption(
        string parentValue,
        IReadOnlyDictionary<string, ContainerData> containers)
    {
        var visited = new HashSet<string>();
        string? current = parentValue;

        while (!string.IsNullOrEmpty(current) && current.Contains(':'))
        {
            if (!visited.Add(current))
                return null;

            int colon = current.IndexOf(':');
            string parentOpt = current[..colon];
            string parentVal = current[(colon + 1)..];

            // Find the parent's container so we can read ITS ParentValue.
            ContainerData? parentContainer = null;
            foreach (var (_, info) in containers)
            {
                if (info.OptionCode == parentOpt && info.ValueName == parentVal)
                {
                    parentContainer = info;
                    break;
                }
            }

            if (parentContainer == null)
                return parentOpt;     // Best-effort: no further info, treat as root.

            string? next = parentContainer.ParentValue;
            if (string.IsNullOrEmpty(next))
                return parentOpt;     // Reached a depth-0 ancestor.

            current = next;
        }

        return null;
    }
}
