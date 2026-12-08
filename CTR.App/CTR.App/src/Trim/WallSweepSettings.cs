// =============================================================================
// CTR.App — Wall Sweep settings (remembered per user)
// =============================================================================
// %APPDATA%\CTR\Revit\WallSweep.json — the Wall Sweep dialog's last
// choices, one set per mode (base / crown) so the two trims keep their own
// type, height and side. Lengths in feet. Missing / unreadable file → defaults.
// =============================================================================

using System.IO;
using System.Text.Json.Nodes;
using CTR.Core.Storage;

namespace CTR.App.Trim;

/// <summary>Which side(s) of each wall get a sweep.</summary>
public enum SweepSideChoice { FacingRoom, Interior, Exterior, Both }

/// <summary>Where the height is measured from.</summary>
public enum SweepMeasure { FromBase, FromTop }

public sealed class WallSweepModeSettings
{
    /// <summary>Wall sweep type name (null = first in the list).</summary>
    public string?         Type     { get; set; }
    public SweepMeasure    Measure  { get; set; } = SweepMeasure.FromBase;
    /// <summary>Feet; null = the mode's default (0 for base, the typical room height for crown).</summary>
    public double?         Distance { get; set; }
    public SweepSideChoice Side     { get; set; } = SweepSideChoice.FacingRoom;
    /// <summary>Feet, + away from the wall.</summary>
    public double          Offset   { get; set; }
    public bool            Flip     { get; set; }
}

public sealed class WallSweepSettings
{
    public TrimMode              Mode  { get; set; } = TrimMode.Base;
    public WallSweepModeSettings Base  { get; set; } = new();
    public WallSweepModeSettings Crown { get; set; } = new();

    public WallSweepModeSettings For(TrimMode mode) => mode == TrimMode.Crown ? Crown : Base;

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "WallSweep.json");

    public static WallSweepSettings Load()
    {
        var s = new WallSweepSettings();
        try
        {
            if (!File.Exists(FilePath)) return s;
            if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject o) return s;
            if (Enum.TryParse(o["mode"]?.GetValue<string>(), out TrimMode mode)) s.Mode = mode;
            s.Base  = ReadMode(o["base"]  as JsonObject);
            s.Crown = ReadMode(o["crown"] as JsonObject);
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
                ["mode"]  = Mode.ToString(),
                ["base"]  = WriteMode(Base),
                ["crown"] = WriteMode(Crown),
            };
            File.WriteAllText(FilePath, o.ToIndentedJson());
        }
        catch { /* not worth failing the command over */ }
    }

    private static WallSweepModeSettings ReadMode(JsonObject? o)
    {
        var m = new WallSweepModeSettings();
        if (o == null) return m;
        try
        {
            m.Type = o["type"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(m.Type)) m.Type = null;
            if (Enum.TryParse(o["measure"]?.GetValue<string>(), out SweepMeasure measure)) m.Measure = measure;
            if (Enum.TryParse(o["side"]?.GetValue<string>(), out SweepSideChoice side)) m.Side = side;
            double? d = o["distance"]?.GetValue<double>();
            m.Distance = d is double dv && double.IsFinite(dv) ? dv : null;
            double off = o["offset"]?.GetValue<double>() ?? 0;
            m.Offset = double.IsFinite(off) ? off : 0;
            m.Flip = o["flip"]?.GetValue<bool>() ?? false;
        }
        catch { /* keep what was read */ }
        return m;
    }

    private static JsonObject WriteMode(WallSweepModeSettings m) => new()
    {
        ["type"]     = m.Type,
        ["measure"]  = m.Measure.ToString(),
        ["distance"] = m.Distance,
        ["side"]     = m.Side.ToString(),
        ["offset"]   = m.Offset,
        ["flip"]     = m.Flip,
    };
}
