// =============================================================================
// CTR.App — length text ↔ feet (dialog boxes)
// =============================================================================
// Revit's own parser/formatter for the project's length units first; a
// feet-inches fallback so 7'-6", 90", 2 1/4 and 7.5' always parse. A bare
// number is INCHES (what the boxes show by default). Needs the Document's
// Units object, so call from an API context (modal dialogs inside Execute
// qualify).
// =============================================================================

using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace CTR.App.Trim;

public static class LengthText
{
    public static bool TryParse(Document doc, string? text, out double feet)
    {
        Units? units = null;
        try { units = doc.GetUnits(); } catch { }
        return TryParse(units, text, out feet);
    }

    /// <summary>
    /// Same parse over a Units object snapshotted earlier (a modeless window
    /// keeps one from its command's API context instead of the Document).
    /// Null units = bare number + feet-inches only.
    /// </summary>
    public static bool TryParse(Units? units, string? text, out double feet)
    {
        feet = 0;
        text = (text ?? "").Trim();
        if (text.Length == 0) return false;

        // A bare number is inches — Revit's parser would read it in the
        // project's default unit (feet in most templates), so test that first.
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double bare))
        {
            feet = bare / 12.0;
            return true;
        }

        try
        {
            if (units != null && UnitFormatUtils.TryParse(units, SpecTypeId.Length, text, out feet))
                return true;
        }
        catch { /* fall through */ }

        var m = Regex.Match(text,
            @"^\s*(-)?\s*(?:(\d+(?:\.\d+)?)\s*'\s*-?\s*)?(?:(\d+(?:\.\d+)?)(?:\s+(\d+)/(\d+))?\s*""?)?\s*$");
        if (!m.Success || (m.Groups[2].Length == 0 && m.Groups[3].Length == 0)) return false;
        double ft   = m.Groups[2].Length > 0 ? double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        double inch = m.Groups[3].Length > 0 ? double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
        if (m.Groups[4].Length > 0)
            inch += double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture)
                  / double.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
        feet = ft + inch / 12;
        if (m.Groups[1].Length > 0) feet = -feet;
        return true;
    }

    public static string Format(Document doc, double feet)
    {
        Units? units = null;
        try { units = doc.GetUnits(); } catch { }
        return Format(units, feet);
    }

    /// <summary>Format over a snapshotted Units object (null = feet-inches).</summary>
    public static string Format(Units? units, double feet)
    {
        try
        {
            if (units != null) return UnitFormatUtils.Format(units, SpecTypeId.Length, feet, false);
        }
        catch { /* fall through */ }
        return FtIn(feet);
    }

    /// <summary>1' - 2 1/4" style, 1/16" precision.</summary>
    public static string FtIn(double feet)
    {
        string sign = feet < 0 ? "-" : "";
        double totalIn = Math.Round(Math.Abs(feet) * 12 * 16) / 16;
        int ft = (int)(totalIn / 12);
        double inch = totalIn - ft * 12;
        int whole = (int)inch;
        int sixteenths = (int)Math.Round((inch - whole) * 16);
        if (sixteenths == 16) { whole++; sixteenths = 0; }
        if (whole == 12) { ft++; whole = 0; }
        string frac = "";
        if (sixteenths > 0)
        {
            int n = sixteenths, d = 16;
            while (n % 2 == 0) { n /= 2; d /= 2; }
            frac = $" {n}/{d}";
        }
        string inches = whole == 0 && frac.Length > 0 ? frac.Trim() : $"{whole}{frac}";
        return ft > 0 ? $"{sign}{ft}' - {inches}\"" : $"{sign}{inches}\"";
    }

    /// <summary>Inches with up to 3 decimals, no unit mark (for settings boxes).</summary>
    public static string Inches(double feet) =>
        (feet * 12).ToString("0.###", CultureInfo.InvariantCulture);
}
