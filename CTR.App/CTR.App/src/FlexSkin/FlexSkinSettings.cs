// =============================================================================
// CTR.App — Flex Duct Skin settings (remembered per user)
// =============================================================================
// %APPDATA%\CTR\Revit\FlexDuctSkin.json — the dialog's last choices. The
// updater reads the same file when it rebuilds a skin, so a skin that follows
// its duct keeps the look the user chose last. Lengths in feet. Missing /
// unreadable file → defaults.
// =============================================================================

using System.IO;
using System.Text.Json.Nodes;
using CTR.Core.Storage;

namespace CTR.App.FlexSkin;

internal enum FlexSkinScope { Selected, View, All }

internal sealed class FlexSkinSettings
{
    public FlexSkinScope Scope       { get; set; } = FlexSkinScope.View;
    /// <summary>Crest above trough.</summary>
    public double        PleatHeight { get; set; } = 3.0 / 8 / 12;
    /// <summary>Crest to crest.</summary>
    public double        Pitch       { get; set; } = 1.0 / 12;
    /// <summary>Smooth length at each end.</summary>
    public double        Collar      { get; set; } = 2.0 / 12;
    public int           Around      { get; set; } = 24;
    public int           PerPitch    { get; set; } = 6;
    public bool          Plate       { get; set; } = true;
    /// <summary>Set the skinned ducts' types to Flex Pattern = Undefined (plan shows only the centre line).</summary>
    public bool          FlexPatternUndefined { get; set; } = true;
    /// <summary>BuiltInCategory name of the DirectShape's category.</summary>
    public string        Category    { get; set; } = "OST_FlexDuctCurves";
    /// <summary>Material name (null / empty = by category).</summary>
    public string?       Material    { get; set; }

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "FlexDuctSkin.json");

    public static FlexSkinSettings Load()
    {
        var s = new FlexSkinSettings();
        try
        {
            if (!File.Exists(FilePath)) return s;
            if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject o) return s;

            if (Enum.TryParse(o["scope"]?.GetValue<string>(), out FlexSkinScope scope)) s.Scope = scope;
            s.PleatHeight = Positive(o["pleatHeight"], s.PleatHeight);
            s.Pitch       = Positive(o["pitch"], s.Pitch);
            s.Collar      = NonNegative(o["collar"], s.Collar);
            s.Around      = Clamp(o["around"], s.Around, 8, 64);
            s.PerPitch    = Clamp(o["perPitch"], s.PerPitch, 3, 16);
            s.Plate       = o["plate"]?.GetValue<bool>() ?? s.Plate;
            s.FlexPatternUndefined = o["flexPatternUndefined"]?.GetValue<bool>() ?? s.FlexPatternUndefined;
            var cat = o["category"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(cat)) s.Category = cat;
            s.Material    = o["material"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(s.Material)) s.Material = null;
        }
        catch { /* defaults */ }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var o = new JsonObject
            {
                ["scope"]       = Scope.ToString(),
                ["pleatHeight"] = PleatHeight,
                ["pitch"]       = Pitch,
                ["collar"]      = Collar,
                ["around"]      = Around,
                ["perPitch"]    = PerPitch,
                ["plate"]       = Plate,
                ["flexPatternUndefined"] = FlexPatternUndefined,
                ["category"]    = Category,
                ["material"]    = Material,
            };
            File.WriteAllText(FilePath, o.ToIndentedJson());
        }
        catch { /* not worth failing the command over */ }
    }

    private static double Positive(JsonNode? node, double fallback)
    {
        try
        {
            double v = node?.GetValue<double>() ?? fallback;
            return double.IsFinite(v) && v > 0 ? v : fallback;
        }
        catch { return fallback; }
    }

    private static double NonNegative(JsonNode? node, double fallback)
    {
        try
        {
            double v = node?.GetValue<double>() ?? fallback;
            return double.IsFinite(v) && v >= 0 ? v : fallback;
        }
        catch { return fallback; }
    }

    private static int Clamp(JsonNode? node, int fallback, int min, int max)
    {
        try
        {
            int v = node?.GetValue<int>() ?? fallback;
            return Math.Clamp(v, min, max);
        }
        catch { return fallback; }
    }
}
