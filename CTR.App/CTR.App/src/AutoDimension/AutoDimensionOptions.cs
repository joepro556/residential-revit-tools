// =============================================================================
// CTR.App — Auto Dimensions: Options + Result records
// =============================================================================
// Auto Dimensions produces a fixed "by-side" architectural layout: every
// element is dimensioned from the building side it is nearest to (a dimension
// string never crosses the building), and each side carries a stack of tiers,
// ordered from the building outward:
//
//   #4 Interior doors      (closest to the building)
//   #3 Interior walls      (room widths along that side)
//   #2 Exterior doors/windows in that side's exterior wall
//   #1 Overall             (exterior core to opposite exterior core — furthest)
//
// The overall (#1) is drawn once per direction (width on North, depth on West).
// There are no Style / Alignment / Direction choices — the layout is fixed; the
// only knobs are the placement spacings below.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.AutoDimension;

/// <summary>
/// Placement spacings for the by-side layout. All distances are feet (Revit
/// internal units).
/// </summary>
public sealed record AutoDimensionOptions(
    double MarginFeet,     // gap from the building edge to the innermost tier
    double TierStepFeet)   // gap between stacked tiers on one side
{
    public static AutoDimensionOptions Default() => new(MarginFeet: 3.0, TierStepFeet: 2.5);
}

/// <summary>Outcome of one attempted dimension string.</summary>
public sealed record DimensionResult(
    string     Status,        // "placed" or "skipped — <reason>"
    string     Label,         // human-readable tier / side label
    int        RefCount,
    ElementId? DimensionId)
{
    public bool Placed => Status == "placed";

    public static DimensionResult Skipped(string label, int refCount, string reason)
        => new($"skipped — {reason}", label, refCount, null);

    public static DimensionResult PlacedOk(string label, int refCount, ElementId id)
        => new("placed", label, refCount, id);
}
