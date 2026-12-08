// =============================================================================
// CTR.App — Option Entry (dialog view-model)
// =============================================================================
// One row in the Move-to-Container picker. Carries the bits a dialog needs to
// render the option (code, value, required/dependent flags) and the bits the
// command needs after selection (the same — no transformation step).
//
// Kept here in CTR.App rather than Core so Core stays free of WPF/dialog
// concerns. Solver UI and any future picker can build their own view-models
// off the same Core schema.
// =============================================================================

namespace CTR.App.UI;

public sealed class OptionEntry
{
    public required string OptionCode { get; init; }
    public required string ValueName  { get; init; }
    public required string Category   { get; init; }
    public          bool   Required   { get; init; }
    public          bool   Dependent  { get; init; }

    /// <summary>Current OptionValue.IsBase flag — part of the Base House.</summary>
    public          bool   IsBase     { get; init; }

    /// <summary>Label shown next to the radio button. Mirrors the Python format.</summary>
    public string Label => $"{OptionCode} - {ValueName}"
                         + (Dependent ? " [DEP]"  : string.Empty)
                         + (Required  ? " *"      : string.Empty)
                         + (IsBase    ? " [BASE]" : string.Empty);
}
