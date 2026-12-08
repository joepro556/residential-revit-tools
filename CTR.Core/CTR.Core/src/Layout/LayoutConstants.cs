// =============================================================================
// CTR.Core — Container Layout Constants
// =============================================================================
// Shared layout tuning values. Both ZoneLayout and GraphLayout reference
// these so the spacing model stays consistent across algorithms.
// =============================================================================

using System.Collections.Generic;

namespace CTR.Core.Layout;

public static class LayoutConstants
{
    // -------------------------------------------------------------------------
    // Zone positions — direction multipliers from the Core for each category.
    // Vectors are NOT normalised: (0, 2) is twice as far as (0, 1) so the
    // "Other" zone stays out of the STR zone's footprint.
    // -------------------------------------------------------------------------

    public static readonly IReadOnlyDictionary<string, (int Dx, int Dy)> ZonePositions =
        new Dictionary<string, (int, int)>
        {
            ["STR"]   = (0,  1),    // North of core
            ["CAB"]   = (1,  1),    // Northeast
            ["PLB"]   = (1,  0),    // East
            ["ELC"]   = (1, -1),    // Southeast
            ["HVC"]   = (0, -1),    // South
            ["LVT"]   = (-1, -1),   // Southwest
            ["WIN"]   = (-1, 0),    // West
            ["EXT"]   = (-1, 1),    // Northwest
            ["Other"] = (0,  2)     // Far north
        };

    // -------------------------------------------------------------------------
    // Spacing tuning
    // -------------------------------------------------------------------------

    /// <summary>Gap between containers as a fraction of container size. 1.5 = 50% gap.</summary>
    public const double ContainerSpacingFactor = 1.5;

    /// <summary>Minimum feet of clearance between core edge and nearest zone.</summary>
    public const double CoreClearanceBuffer = 100.0;

    /// <summary>Feet of padding around nesting group boxes.</summary>
    public const double NestingGroupMargin = 25.0;

    /// <summary>Absolute floor (feet) for zone distance regardless of grid size.</summary>
    public const double MinimumZoneDistance = 500.0;

    /// <summary>
    /// Round container coordinates to this granularity (mm) so boxes align
    /// cleanly in Revit — humans can read the numbers and grids snap nicely.
    /// </summary>
    public const double CoordinateRoundingMm = 100.0;

    /// <summary>
    /// Graph-bucket merge thresholds: nodes within this many graph-editor
    /// pixels collapse into the same column / row. ~half a typical 280 px node.
    /// </summary>
    public const double GraphBucketMergeX = 140.0;
    public const double GraphBucketMergeY =  80.0;

    // -------------------------------------------------------------------------
    // Directional layout
    // -------------------------------------------------------------------------

    /// <summary>Feet from the Core's edge to the first directional container's edge.</summary>
    public const double DirectionalBaseOffsetFeet = 200.0;

    /// <summary>Feet between consecutive container edges along a directional axis.</summary>
    public const double DirectionalInterGapFeet = 40.0;

    /// <summary>Cardinal compass letters mapped to unit vectors in (X, Y) feet (Y is north).</summary>
    public static readonly IReadOnlyDictionary<string, (double Dx, double Dy)> CardinalVectors =
        new Dictionary<string, (double, double)>
        {
            ["N"] = (0,  1),
            ["E"] = (1,  0),
            ["S"] = (0, -1),
            ["W"] = (-1, 0),
        };

    /// <summary>Valid Option Location codes.</summary>
    public static readonly IReadOnlyList<string> LocationCodes = new[] { "F", "R", "G", "I" };
}
