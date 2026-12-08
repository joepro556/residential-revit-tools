// =============================================================================
// CTR.Core — Container Lookup
// =============================================================================
// Spatial lookup over a dictionary of containers. Used by every tool that
// needs to ask "which container is this element in?" (AssignAll, AssignOption,
// OptionSolver, etc.). Containers are tested as axis-aligned rectangles in
// Revit feet — the same coordinate system the picker returns.
// =============================================================================

using System.Collections.Generic;
using CTR.Core.Schema;

namespace CTR.Core.Containers;

public static class ContainerLookup
{
    /// <summary>
    /// True if (xFeet, yFeet) falls inside the container's footprint
    /// (inclusive of the edges).
    /// </summary>
    public static bool ContainsXY(this ContainerData c, double xFeet, double yFeet)
    {
        var (minX, minY, maxX, maxY) = c.BoundsFeet();
        return xFeet >= minX && xFeet <= maxX && yFeet >= minY && yFeet <= maxY;
    }

    /// <summary>
    /// Find the first container whose footprint contains the point. Returns
    /// (null, null) if the point is outside every container.
    /// </summary>
    public static (string? Code, ContainerData? Container) FindByPoint(
        IReadOnlyDictionary<string, ContainerData> containers,
        double xFeet,
        double yFeet)
    {
        foreach (var kvp in containers)
        {
            if (kvp.Value.ContainsXY(xFeet, yFeet))
                return (kvp.Key, kvp.Value);
        }
        return (null, null);
    }
}
