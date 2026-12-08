// =============================================================================
// CTR.App — Wall Trim: remembered dialog inputs (per machine, per mode)
// =============================================================================
// %APPDATA%\CTR\Revit\WallTrim.last.json — the profile and its placement
// the user last generated Base / Crown with, so the next run opens ready.
// Best effort: unreadable → defaults. JSON via JsonNodeText.
// =============================================================================

using System;
using System.IO;
using System.Text.Json.Nodes;
using CTR.Core.Storage;

namespace CTR.App.Trim;

public sealed class WallTrimModeMemory
{
    public string?          Profile        { get; set; }
    public ProfilePlacement Placement      { get; set; } = new();
    public double?          Elevation      { get; set; }   // feet
    public string?          Material       { get; set; }
    public bool?            CutOpenings    { get; set; }
    public bool?            WrapOpenings   { get; set; }
    public bool?            IncludeColumns { get; set; }
    public bool?            Replace        { get; set; }
}

public sealed class WallTrimLastUsed
{
    public WallTrimModeMemory Base  { get; } = new();
    public WallTrimModeMemory Crown { get; } = new();

    public WallTrimModeMemory For(TrimMode mode) => mode == TrimMode.Crown ? Crown : Base;

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "WallTrim.last.json");

    public static WallTrimLastUsed Load()
    {
        var m = new WallTrimLastUsed();
        try
        {
            if (!File.Exists(FilePath)) return m;
            if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject o) return m;
            Read(o["base"] as JsonObject, m.Base);
            Read(o["crown"] as JsonObject, m.Crown);
        }
        catch { /* defaults */ }
        return m;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var o = new JsonObject
            {
                ["base"]  = Write(Base),
                ["crown"] = Write(Crown),
            };
            File.WriteAllText(FilePath, o.ToIndentedJson());
        }
        catch { /* best effort */ }
    }

    private static void Read(JsonObject? o, WallTrimModeMemory m)
    {
        if (o == null) return;
        m.Profile        = o["profile"]?.GetValue<string>();
        m.Elevation      = o["elevation"]?.GetValue<double>();
        m.Material       = o["material"]?.GetValue<string>();
        m.CutOpenings    = o["cutOpenings"]?.GetValue<bool>();
        m.WrapOpenings   = o["wrapOpenings"]?.GetValue<bool>();
        m.IncludeColumns = o["includeColumns"]?.GetValue<bool>();
        m.Replace        = o["replace"]?.GetValue<bool>();
        if (o["placement"] is JsonObject p)
        {
            m.Placement = new ProfilePlacement
            {
                RotationDeg = p["rotation"]?.GetValue<double>() ?? 0,
                FlipH       = p["flipH"]?.GetValue<bool>() ?? false,
                FlipV       = p["flipV"]?.GetValue<bool>() ?? false,
                OffsetX     = p["offsetX"]?.GetValue<double>() ?? 0,
                OffsetY     = p["offsetY"]?.GetValue<double>() ?? 0,
                AnchorX     = Enum.TryParse<ProfileAnchorX>(p["anchorX"]?.GetValue<string>() ?? "", out var ax) ? ax : ProfileAnchorX.Back,
                AnchorY     = Enum.TryParse<ProfileAnchorY>(p["anchorY"]?.GetValue<string>() ?? "", out var ay) ? ay : ProfileAnchorY.Bottom,
            };
        }
    }

    private static JsonObject Write(WallTrimModeMemory m) => new()
    {
        ["profile"]        = m.Profile,
        ["elevation"]      = m.Elevation,
        ["material"]       = m.Material,
        ["cutOpenings"]    = m.CutOpenings,
        ["wrapOpenings"]   = m.WrapOpenings,
        ["includeColumns"] = m.IncludeColumns,
        ["replace"]        = m.Replace,
        ["placement"]      = new JsonObject
        {
            ["rotation"] = m.Placement.RotationDeg,
            ["flipH"]    = m.Placement.FlipH,
            ["flipV"]    = m.Placement.FlipV,
            ["offsetX"]  = m.Placement.OffsetX,
            ["offsetY"]  = m.Placement.OffsetY,
            ["anchorX"]  = m.Placement.AnchorX.ToString(),
            ["anchorY"]  = m.Placement.AnchorY.ToString(),
        },
    };
}
