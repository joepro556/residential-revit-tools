// =============================================================================
// CTR.Core — Category Catalogue
// =============================================================================
// The fixed set of trade-prefix categories (STR/CAB/PLB/...) used by Options,
// SubOptions, and Containers. Mirrors CATEGORY_ORDER / CATEGORY_NAMES in
// ctr_storage.py.
// =============================================================================

using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace CTR.Core.Schema;

public static class OptionCategories
{
    public const string Other = "Other";

    /// <summary>Display order for category groupings in UIs.</summary>
    public static readonly IReadOnlyList<string> Order = new ReadOnlyCollection<string>(new[]
    {
        "STR", "CAB", "PLB", "ELC", "HVC", "LVT", "WIN", "EXT", Other
    });

    /// <summary>Map from category code to human-readable label.</summary>
    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["STR"]   = "Structural",
        ["CAB"]   = "Cabinetry",
        ["PLB"]   = "Plumbing",
        ["ELC"]   = "Electrical",
        ["HVC"]   = "HVAC",
        ["LVT"]   = "Low Voltage",
        ["WIN"]   = "Windows",
        ["EXT"]   = "Exterior",
        [Other]   = "Other"
    };

    /// <summary>
    /// Extract the category prefix from an option code like "STR-BED-LOFT".
    /// Returns "Other" if the prefix is missing or unrecognised.
    /// </summary>
    public static string FromOptionCode(string? optionCode)
    {
        if (string.IsNullOrEmpty(optionCode))
            return Other;

        int dash = optionCode!.IndexOf('-');
        string prefix = (dash > 0 ? optionCode[..dash] : optionCode).ToUpperInvariant();

        foreach (var c in Order)
        {
            if (c == prefix)
                return c;
        }
        return Other;
    }

    /// <summary>Resolve a (possibly mis-cased) category code to its canonical form.</summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return Other;
        string upper = raw!.ToUpperInvariant();
        foreach (var c in Order)
        {
            if (c.ToUpperInvariant() == upper)
                return c;
        }
        return Other;
    }

    public static string DisplayName(string code)
        => Names.TryGetValue(code, out var n) ? n : code;
}
