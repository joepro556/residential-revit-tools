// =============================================================================
// CTR.Core — Layout Option Entry
// =============================================================================
// Flattened (option, value) record consumed by the layout algorithms. One
// per OptionValue across both Options and SubOptions.
// =============================================================================

namespace CTR.Core.Layout;

public sealed class LayoutOptionEntry
{
    public required string  OptionCode  { get; init; }
    public required string  ValueName   { get; init; }
    public required string  Category    { get; init; }
    public          bool    IsDependent { get; init; }

    /// <summary>"OPT_CODE:ValueName" reference to a parent value, or null for root options.</summary>
    public string? ParentValue { get; init; }

    /// <summary>0 for root options, 1 for direct children, etc. Drives sort order within a zone.</summary>
    public int Depth { get; init; }

    /// <summary>
    /// Per-option directional placement tag: "F" (Front), "R" (Rear),
    /// "G" (Garage), "I" (Interior). Default "F". Used by DirectionalLayout
    /// to map options to a cardinal direction off the Core given the model's
    /// orientation.
    /// </summary>
    public string Location { get; init; } = "F";
}
