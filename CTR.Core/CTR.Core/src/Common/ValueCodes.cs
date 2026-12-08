// =============================================================================
// CTR.Core — Value Code Helpers
// =============================================================================
// The "value code" format ties an option to one of its values for use as a
// container key or view name.
//
//   "STR-BED-LOFT", "Bedroom 6"  ->  "str-bed-loft__bedroom-6"
//
// Mirrors generate_value_code / parse_value_code in ctr_storage.py.
// =============================================================================

using System;
using System.Text.RegularExpressions;

namespace CTR.Core.Common;

public static partial class ValueCodes
{
    public const string Separator = "__";
    public const string ViewPrefix = "OPT_";

    /// <summary>
    /// Sanitise an option code + value name into a stable lower-case key.
    /// Non-alphanumeric runs collapse into single dashes.
    /// </summary>
    public static string Make(string optionCode, string valueName)
    {
        if (string.IsNullOrEmpty(optionCode))
            throw new ArgumentException("Option code is required.", nameof(optionCode));

        string sanitised = NonAlnum().Replace(valueName ?? string.Empty, "-")
            .Trim('-')
            .ToLowerInvariant();

        return $"{optionCode.ToLowerInvariant()}{Separator}{sanitised}";
    }

    /// <summary>
    /// Split a value code back into (optionCode, valuePart). Returns
    /// (input, null) if the separator is absent.
    /// </summary>
    public static (string OptionCode, string? ValuePart) Parse(string valueCode)
    {
        if (string.IsNullOrEmpty(valueCode))
            return (valueCode, null);

        int idx = valueCode.IndexOf(Separator, StringComparison.Ordinal);
        if (idx < 0)
            return (valueCode, null);

        return (valueCode[..idx], valueCode[(idx + Separator.Length)..]);
    }

    /// <summary>Strip an "OPT_" prefix off a Revit view name, if present.</summary>
    public static string FromViewName(string viewName)
        => viewName.StartsWith(ViewPrefix, StringComparison.Ordinal)
            ? viewName[ViewPrefix.Length..]
            : viewName;

    [GeneratedRegex("[^a-zA-Z0-9]+")]
    private static partial Regex NonAlnum();
}
