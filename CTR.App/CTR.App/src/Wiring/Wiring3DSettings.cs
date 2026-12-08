// =============================================================================
// CTR.App — 3D Wiring settings (remembered per user)
// =============================================================================
// %APPDATA%\CTR\Revit\Wiring3D.json — the dialog's last choices. Lengths in
// feet. Missing / unreadable file → defaults. Draw from Lines uses the same
// conduit type, size and heights.
// =============================================================================

using System.IO;
using System.Text.Json.Nodes;
using CTR.Core.Storage;

namespace CTR.App.Wiring;

internal sealed class Wiring3DSettings
{
    public FeedMode UpperFloors     { get; set; } = FeedMode.Auto;
    /// <summary>Conduit type name (null = the first "without fittings" type with a bend).</summary>
    public string?  ConduitType     { get; set; }
    /// <summary>Trade size, nominal (feet).</summary>
    public double   ConduitSize     { get; set; } = 0.5 / 12.0;
    public double   InWallRise      { get; set; } = 6.0 / 12.0;
    public double   PlenumClearance { get; set; } = 6.0 / 12.0;
    /// <summary>Homeruns run beside walls, never on top: nearest run to a wall face.</summary>
    public double   HomerunOffset   { get; set; } = 1.5;
    public bool     Replace         { get; set; } = true;

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "Wiring3D.json");

    public static Wiring3DSettings Load()
    {
        var s = new Wiring3DSettings();
        try
        {
            if (!File.Exists(FilePath)) return s;
            if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject o) return s;

            if (Enum.TryParse(o["upperFloors"]?.GetValue<string>(), out FeedMode mode)) s.UpperFloors = mode;
            s.ConduitType     = o["conduitType"]?.GetValue<string>();
            s.ConduitSize     = Positive(o["conduitSize"], s.ConduitSize);
            s.InWallRise      = Positive(o["inWallRise"], s.InWallRise);
            s.PlenumClearance = Positive(o["plenumClearance"], s.PlenumClearance);
            s.HomerunOffset   = Positive(o["homerunOffset"], s.HomerunOffset);
            s.Replace         = o["replace"]?.GetValue<bool>() ?? s.Replace;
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
                ["upperFloors"]     = UpperFloors.ToString(),
                ["conduitType"]     = ConduitType,
                ["conduitSize"]     = ConduitSize,
                ["inWallRise"]      = InWallRise,
                ["plenumClearance"] = PlenumClearance,
                ["homerunOffset"]   = HomerunOffset,
                ["replace"]         = Replace,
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
}
