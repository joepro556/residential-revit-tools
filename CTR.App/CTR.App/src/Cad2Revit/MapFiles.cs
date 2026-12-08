// =============================================================================
// CTR.App — Map Files
// =============================================================================
// Read/write/auto-populate the six JSON map files that translate ACA Style
// names into Revit Family + Type names. All six live under X:\RevitLibrary
// \_InteropMaps\ — they're authored by users (or by the MapEditor tool) and
// read by CAD2Revit on every import.
//
// Two schemas:
//
//   • Sized maps (door_family_map.json, window_family_map.json):
//       {
//         "<ACA Style>": { "family": "<RevitFam>", "types": { "<WH>": "<RevitType>" } },
//         ...
//       }
//
//   • Flat map (fixture_map.json) — all MV blocks, keyed on the MV block's
//                MVBlockStyles_CM:Name PSD value:
//       { "<MVBlockStyles_CM:Name>": { "family": "<RevitFam>", "type": "<RevitType>" }, ... }
//
//   • Wall-type map (wall_type_map.json) — the simplest, just a string:
//       { "<ACA Style>": "<RevitWallType>", ... }
//
// On every import, sync_* methods auto-add any new Style/WidthHeight combo
// found in the export so the user can see and edit them in the MapEditor.
// =============================================================================

using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using CTR.Core.Storage;

namespace CTR.App.Cad2Revit;

public static class MapPaths
{
    /// <summary>Network library root that hosts maps + .rfa families.</summary>
    public const string LibraryRoot = @"X:\RevitLibrary";

    /// <summary>Subfolder of the library root that holds the map JSONs.</summary>
    public const string InteropMapSubdir = "_InteropMaps";

    /// <summary>
    /// Subfolder of the library root that holds reference .rvt files for
    /// "open-and-copy" tools — WallTypes.rvt (wall-type library), PipeSystems.rvt
    /// (pipe systems / types / fittings), etc. New standards .rvts go here.
    /// </summary>
    public const string StandardsSubdir = "_RevitStandards";

    // The four map filenames. A "map directory" (the _InteropMaps root for the
    // Default profile, or _InteropMaps\Profiles\<name> for a named one) holds
    // exactly these four files. See MapProfiles + MapSet. (Lighting, electrical
    // and plumbing fixtures were merged into one fixture_map.json keyed on the
    // MV block's MVBlockStyles_CM:Name PSD.)
    public const string DoorMapFile     = "door_family_map.json";
    public const string WindowMapFile   = "window_family_map.json";
    public const string FixtureMapFile  = "fixture_map.json";
    public const string WallTypeMapFile = "wall_type_map.json";
    // PSD names + field names that the importer reads door/window Style + Size
    // from. Lives alongside the six map JSONs so each profile (Default,
    // Oakwood, …) can target its own ACA property-set names.
    public const string PsdConfigFile     = "psd_config.json";

    // Standards .rvt filenames (live under <library>\_RevitStandards\).
    public const string WallTypesRvtFile    = "WallTypes.rvt";
    public const string PipeSystemsRvtFile  = "PipeSystems.rvt";
    public const string WallFrmgFamsRvtFile = "WallFrmg_Fams.rvt";

    /// <summary>Full path to the standards subfolder under <paramref name="libraryRoot"/>.</summary>
    public static string StandardsDirIn(string libraryRoot)
        => Path.Combine(libraryRoot, StandardsSubdir);

    /// <summary>Full path to WallTypes.rvt under <paramref name="libraryRoot"/>.</summary>
    public static string WallTypesRvtIn(string libraryRoot)
        => Path.Combine(libraryRoot, StandardsSubdir, WallTypesRvtFile);

    /// <summary>Full path to PipeSystems.rvt under <paramref name="libraryRoot"/>.</summary>
    public static string PipeSystemsRvtIn(string libraryRoot)
        => Path.Combine(libraryRoot, StandardsSubdir, PipeSystemsRvtFile);

    /// <summary>Full path to WallFrmg_Fams.rvt under <paramref name="libraryRoot"/>.</summary>
    public static string WallFrmgFamsRvtIn(string libraryRoot)
        => Path.Combine(libraryRoot, StandardsSubdir, WallFrmgFamsRvtFile);

    /// <summary>Resolve the six map paths for a given map directory.</summary>
    public static MapSet SetFor(string mapDir) => new(
        Door:     Path.Combine(mapDir, DoorMapFile),
        Window:   Path.Combine(mapDir, WindowMapFile),
        Fixture:  Path.Combine(mapDir, FixtureMapFile),
        WallType: Path.Combine(mapDir, WallTypeMapFile));
}

/// <summary>The four map-file paths for one map directory (profile).</summary>
public sealed record MapSet(
    string Door,
    string Window,
    string Fixture,
    string WallType);

// -----------------------------------------------------------------------------
// Sized maps (doors / windows)
// -----------------------------------------------------------------------------

/// <summary>
/// One (size → type) entry. The type name is the only required field; the
/// optional Offset overrides the default half-width insertion shift, and
/// Flip tells the placer to flipFacing the door after insertion.
/// </summary>
public sealed class SizedTypeEntry
{
    public string  Type         { get; set; } = string.Empty;

    /// <summary>
    /// Insertion offset in inches along the opening's direction vector.
    /// Null = use default (half the opening's width). Negative shifts the
    /// other way.
    /// </summary>
    public double? OffsetInches { get; set; }

    /// <summary>True → call FamilyInstance.flipFacing() after placement.</summary>
    public bool    Flip         { get; set; }

    public bool IsDefault => !OffsetInches.HasValue && !Flip;
}

public sealed class SizedMapEntry
{
    public string                              Family { get; set; } = string.Empty;
    public Dictionary<string, SizedTypeEntry>  Types  { get; set; } = new();
}

public sealed class SizedMap
{
    public Dictionary<string, SizedMapEntry> ByStyle { get; } = new(StringComparer.Ordinal);

    public bool TryGetSymbol(string style, string widthHeight,
                              out string family, out string typeName,
                              out SizedTypeEntry? entry, out string? error)
    {
        family = string.Empty; typeName = string.Empty; entry = null; error = null;

        if (!ByStyle.TryGetValue(style, out var styleEntry))
        { error = $"Style '{style}' not in map"; return false; }

        family = (styleEntry.Family ?? string.Empty).Trim();
        if (family.Length == 0)
        { error = $"Style '{style}' has blank 'family' in map"; return false; }

        if (!styleEntry.Types.TryGetValue(widthHeight, out var typeEntry) ||
            typeEntry is null ||
            string.IsNullOrWhiteSpace(typeEntry.Type))
        { error = $"Style '{style}' WidthHeight '{widthHeight}' has no type in map"; return false; }

        typeName = typeEntry.Type.Trim();
        entry    = typeEntry;
        return true;
    }
}

public static class SizedMapFile
{
    private const string Header =
        "Maps ACA Style -> Revit Family and (Style, WidthHeight) -> Revit Type. " +
        "Edit 'family' and entries under 'types' to point at the correct Revit " +
        "family + type names. Each type value can be either a plain string " +
        "(\"<TypeName>\") for the default placement, or an object " +
        "{\"type\":\"<TypeName>\", \"offset_inches\":<number>, \"flip\":true} " +
        "to override the half-width insertion offset and/or flip doors on " +
        "placement. The '_comment' key is ignored.";

    public static SizedMap Load(string path)
    {
        var map = new SizedMap();
        if (!File.Exists(path)) return map;

        try
        {
            string text = StripBom(File.ReadAllText(path));
            if (JsonNode.Parse(text) is not JsonObject root) return map;

            foreach (var (key, node) in root)
            {
                if (key == "_comment") continue;
                if (node is not JsonObject obj) continue;

                var entry = new SizedMapEntry
                {
                    Family = obj["family"]?.GetValue<string>() ?? string.Empty
                };
                if (obj["types"] is JsonObject types)
                {
                    foreach (var (wh, typeNode) in types)
                    {
                        var typeEntry = ParseTypeNode(typeNode);
                        if (typeEntry != null) entry.Types[wh] = typeEntry;
                    }
                }
                map.ByStyle[key] = entry;
            }
        }
        catch
        {
            // Fall through with empty map.
        }
        return map;
    }

    /// <summary>
    /// Parse a single types[wh] value. Accepts the legacy plain-string format
    /// ("<TypeName>") and the new object format ({type, offset_inches, flip}).
    /// Returns null when the input is blank/unrecognized.
    /// </summary>
    private static SizedTypeEntry? ParseTypeNode(JsonNode? node)
    {
        if (node is null) return null;

        if (node is JsonValue v)
        {
            string? s;
            try { s = v.GetValue<string>(); }
            catch { return null; }
            return string.IsNullOrWhiteSpace(s) ? null : new SizedTypeEntry { Type = s.Trim() };
        }

        if (node is JsonObject o)
        {
            string type = o["type"]?.GetValue<string>() ?? string.Empty;
            double? offset = null;
            try
            {
                var off = o["offset_inches"];
                if (off is JsonValue ov)
                {
                    try { offset = ov.GetValue<double>(); }
                    catch
                    {
                        try { offset = ov.GetValue<int>(); }
                        catch
                        {
                            try
                            {
                                string? raw = ov.GetValue<string>();
                                if (double.TryParse(raw, out var parsed)) offset = parsed;
                            }
                            catch { /* ignore */ }
                        }
                    }
                }
            }
            catch { /* ignore */ }

            bool flip = false;
            try { flip = o["flip"]?.GetValue<bool>() ?? false; } catch { /* ignore */ }

            if (string.IsNullOrWhiteSpace(type) && offset is null && !flip) return null;
            return new SizedTypeEntry { Type = type.Trim(), OffsetInches = offset, Flip = flip };
        }

        return null;
    }

    public static void Save(string path, SizedMap map)
    {
        var root = new JsonObject { ["_comment"] = Header };
        foreach (var style in map.ByStyle.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var entry = map.ByStyle[style];
            var types = new JsonObject();
            foreach (var wh in entry.Types.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                var t = entry.Types[wh];
                // Write the compact string form when there's no offset
                // override and no flip — keeps existing maps clean for the
                // common case. Falls into the object form only when needed.
                if (t.IsDefault)
                {
                    types[wh] = t.Type;
                }
                else
                {
                    var obj = new JsonObject { ["type"] = t.Type };
                    if (t.OffsetInches.HasValue) obj["offset_inches"] = t.OffsetInches.Value;
                    if (t.Flip)                  obj["flip"]          = true;
                    types[wh] = obj;
                }
            }

            root[style] = new JsonObject
            {
                ["family"] = entry.Family ?? string.Empty,
                ["types"]  = types
            };
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, root.ToIndentedJson());
        }
        catch
        {
            // Best effort — failure to save just means the next import will
            // re-detect the same "new" entries.
        }
    }

    /// <summary>
    /// Auto-add any (Style, WidthHeight) combination found in
    /// <paramref name="entities"/> under <paramref name="psd"/> that
    /// isn't yet in the map. Best-guess defaults: family = Style,
    /// types[WH] = WH. Returns the new entries for the user-facing report.
    /// </summary>
    public static List<NewSizedEntry> Sync(string path, IEnumerable<JsonObject> entities, PsdSpec psd)
    {
        var map = Load(path);
        var added = new List<NewSizedEntry>();

        foreach (var ent in entities)
        {
            // Style key is the opening's top-level styleName — PSD only
            // contributes the size lookup, not the style identifier.
            string style = (ent["styleName"]?.GetValue<string>() ?? string.Empty).Trim();
            if (style.Length == 0) continue;

            var pset = ent.PropertySet(psd.PsdName);
            if (pset is null) continue;

            string wh = psd.ResolveSize(pset);
            if (wh.Length == 0) continue;

            if (!map.ByStyle.TryGetValue(style, out var entry))
            {
                entry = new SizedMapEntry { Family = style };
                map.ByStyle[style] = entry;
                added.Add(new NewSizedEntry(style, wh, "new-style"));
            }
            if (string.IsNullOrEmpty(entry.Family)) entry.Family = style;

            if (!entry.Types.ContainsKey(wh))
            {
                entry.Types[wh] = new SizedTypeEntry { Type = wh };
                if (!added.Any(a => a.Style == style && a.WidthHeight == wh))
                    added.Add(new NewSizedEntry(style, wh, "new-size"));
            }
        }

        if (added.Count > 0) Save(path, map);

        // Re-load is cheaper than mutating the API surface back through the
        // returned list, but the in-memory `map` is already current — pass
        // it back out so the caller can use it without re-reading disk.
        // (We simply trust the caller will Load() again themselves; keep
        //  this method's contract minimal and add-only.)
        return added;
    }

    private static string StripBom(string text) =>
        text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
}

public sealed record NewSizedEntry(string Style, string WidthHeight, string Reason);

// -----------------------------------------------------------------------------
// Flat maps (light fixtures / electrical devices / plumbing fixtures)
// -----------------------------------------------------------------------------

public sealed class FlatMapEntry
{
    public string Family { get; set; } = string.Empty;
    public string Type   { get; set; } = string.Empty;

    /// <summary>
    /// When true, the importer ignores the MV block's Z/elevation and places
    /// the fixture at the target level's elevation instead.
    /// </summary>
    public bool IgnoreZ { get; set; }
}

public sealed class FlatMap
{
    public Dictionary<string, FlatMapEntry> ByStyle { get; } = new(StringComparer.Ordinal);

    public bool TryGetSymbol(string style, out string family, out string typeName,
                             out bool ignoreZ, out string? error)
    {
        family = string.Empty; typeName = string.Empty; ignoreZ = false; error = null;

        style = (style ?? string.Empty).Trim();
        if (style.Length == 0) { error = "blank style"; return false; }

        if (!ByStyle.TryGetValue(style, out var entry))
        { error = $"Style '{style}' not in map"; return false; }

        family   = (entry.Family ?? string.Empty).Trim();
        typeName = (entry.Type   ?? string.Empty).Trim();
        ignoreZ  = entry.IgnoreZ;
        if (family.Length == 0)   { error = $"Style '{style}' has blank 'family' in map"; return false; }
        if (typeName.Length == 0) { error = $"Style '{style}' has blank 'type' in map";   return false; }
        return true;
    }
}

public static class FlatMapFile
{
    private const string Header =
        "Maps ACA MvBlock Style -> Revit Family + Type. One entry per style; " +
        "edit 'family' and 'type' to point at the correct Revit family + type " +
        "names. The '_comment' key is ignored.";

    public static FlatMap Load(string path)
    {
        var map = new FlatMap();
        if (!File.Exists(path)) return map;

        try
        {
            string text = StripBom(File.ReadAllText(path));
            if (JsonNode.Parse(text) is not JsonObject root) return map;

            foreach (var (style, node) in root)
            {
                if (style == "_comment") continue;
                if (node is not JsonObject obj) continue;
                bool ignoreZ = false;
                try { ignoreZ = obj["ignore_z"]?.GetValue<bool>() ?? false; } catch { /* leave false */ }
                map.ByStyle[style] = new FlatMapEntry
                {
                    Family  = obj["family"]?.GetValue<string>() ?? string.Empty,
                    Type    = obj["type"]  ?.GetValue<string>() ?? string.Empty,
                    IgnoreZ = ignoreZ,
                };
            }
        }
        catch
        {
            // Fall through with empty map.
        }
        return map;
    }

    public static void Save(string path, FlatMap map)
    {
        var root = new JsonObject { ["_comment"] = Header };
        foreach (var style in map.ByStyle.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var entry = map.ByStyle[style];
            var obj = new JsonObject
            {
                ["family"] = entry.Family ?? string.Empty,
                ["type"]   = entry.Type   ?? string.Empty,
            };
            if (entry.IgnoreZ) obj["ignore_z"] = true;   // omit the common (false) case
            root[style] = obj;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, root.ToIndentedJson());
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>
    /// Auto-add any new fixture key found among <paramref name="fixtures"/>.
    /// The key is the fixture's <paramref name="spec"/> PSD field value
    /// (default MVBlockStyles_CM:Name); ALL MV blocks are considered (no
    /// per-category split). New entries are added blank for the user to map.
    /// Returns the keys added.
    /// </summary>
    public static List<string> Sync(string path, IEnumerable<JsonObject> fixtures, PsdSpec spec)
    {
        var map = Load(path);
        var added = new List<string>();

        foreach (var f in fixtures)
        {
            string key = ResolveFixtureKey(f, spec);
            if (key.Length == 0 || map.ByStyle.ContainsKey(key)) continue;

            map.ByStyle[key] = new FlatMapEntry { Family = string.Empty, Type = string.Empty };
            added.Add(key);
        }

        if (added.Count > 0) Save(path, map);
        return added;
    }

    /// <summary>
    /// The fixture map key = the configured PSD field value (default
    /// MVBlockStyles_CM:Name). Returns empty when the fixture carries no such
    /// property set / property.
    /// </summary>
    public static string ResolveFixtureKey(JsonObject fixture, PsdSpec spec)
    {
        var pset = fixture.PropertySet(spec.PsdName);
        if (pset is null) return string.Empty;

        string field = string.IsNullOrWhiteSpace(spec.StyleField) ? "Name" : spec.StyleField;
        var node = pset[field];
        if (node is null) return string.Empty;
        try   { return (node.GetValue<string>() ?? string.Empty).Trim(); }
        catch { return node.ToString().Trim(); }
    }

    private static string StripBom(string text) =>
        text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
}

// -----------------------------------------------------------------------------
// Wall-type map (string-only)
// -----------------------------------------------------------------------------

public sealed class WallTypeMap
{
    public Dictionary<string, string> AcaToRevit { get; } = new(StringComparer.Ordinal);
}

public static class WallTypeMapFile
{
    private const string Header =
        "Maps ACA wall style name -> Revit wall type name in WallTypes.rvt. " +
        "Blank values are skipped on import; new entries are auto-added when " +
        "a DWG references a style that isn't yet mapped.";

    public static WallTypeMap Load(string path)
    {
        var map = new WallTypeMap();
        if (!File.Exists(path)) return map;

        try
        {
            string text = StripBom(File.ReadAllText(path));
            if (JsonNode.Parse(text) is not JsonObject root) return map;

            foreach (var (key, node) in root)
            {
                if (key == "_comment") continue;
                string val = node?.GetValue<string>() ?? string.Empty;
                map.AcaToRevit[key] = val.Trim();
            }
        }
        catch
        {
            // Fall through.
        }
        return map;
    }

    public static void Save(string path, WallTypeMap map)
    {
        var root = new JsonObject { ["_comment"] = Header };
        foreach (var key in map.AcaToRevit.Keys.OrderBy(k => k, StringComparer.Ordinal))
            root[key] = map.AcaToRevit[key] ?? string.Empty;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, root.ToIndentedJson());
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>
    /// Add a blank entry for any ACA style referenced in this DWG that isn't
    /// in the map yet. Returns the new entries' names for the report.
    /// </summary>
    public static List<string> Sync(string path, IEnumerable<string> referencedStyles)
    {
        var map = Load(path);
        var added = new List<string>();

        foreach (var raw in referencedStyles)
        {
            string style = (raw ?? string.Empty).Trim();
            if (style.Length == 0 || map.AcaToRevit.ContainsKey(style)) continue;
            map.AcaToRevit[style] = string.Empty;
            added.Add(style);
        }

        if (added.Count > 0) Save(path, map);
        return added;
    }

    private static string StripBom(string text) =>
        text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
}

// -----------------------------------------------------------------------------
// PSD Config — which ACA property-set definition + field names the importer
// pulls door/window Style + Size from. Per-profile so a DWG family that uses
// different PSD names (e.g. Oakwood) just gets its own profile with its own
// psd_config.json. The six map JSONs already live per-profile; this file
// joins them in the same folder. Default values match the CT | Revit template.
// -----------------------------------------------------------------------------

public sealed class PsdSpec
{
    public string PsdName    { get; set; } = string.Empty;
    public string StyleField { get; set; } = "Style";

    /// <summary>
    /// Single combined size field (e.g. "WidthHeight" → "3612"). Used when
    /// <see cref="WidthField"/> + <see cref="HeightField"/> aren't both set.
    /// </summary>
    public string SizeField   { get; set; } = "WidthHeight";

    /// <summary>
    /// Optional split-size mode: width and height live in separate PSD
    /// fields and get concatenated to form the lookup key. When both
    /// <see cref="WidthField"/> and <see cref="HeightField"/> are non-empty
    /// they override <see cref="SizeField"/>. Used by ACA templates that
    /// don't ship a pre-concatenated Width&amp;Height field.
    /// </summary>
    public string WidthField  { get; set; } = string.Empty;
    public string HeightField { get; set; } = string.Empty;

    public PsdSpec() { }
    public PsdSpec(string psdName, string styleField = "Style", string sizeField = "WidthHeight",
                   string widthField = "", string heightField = "")
    {
        PsdName     = psdName;
        StyleField  = styleField;
        SizeField   = sizeField;
        WidthField  = widthField;
        HeightField = heightField;
    }

    /// <summary>True when split width+height mode is active.</summary>
    public bool UsesSplitSize =>
        !string.IsNullOrWhiteSpace(WidthField) && !string.IsNullOrWhiteSpace(HeightField);

    /// <summary>
    /// Resolve the size key for a single opening: concatenate Width+Height
    /// values when split mode is active, otherwise read SizeField directly.
    /// Returns empty string if the relevant field(s) are missing.
    /// </summary>
    public string ResolveSize(JsonObject pset)
    {
        // Always go through ReadAsString: GetValue<string>() THROWS on numeric
        // nodes (it doesn't return null), so the old `?.GetValue<string>() ??`
        // form never reached the numeric fallback and aborted the import on
        // ACA exports with numeric Width/Height.
        if (UsesSplitSize)
        {
            string w = ReadAsString(pset, WidthField).Trim();
            string h = ReadAsString(pset, HeightField).Trim();
            if (w.Length == 0 || h.Length == 0) return string.Empty;
            return w + h;
        }
        return ReadAsString(pset, SizeField).Trim();
    }

    /// <summary>
    /// Read a PSD field as a string regardless of whether it was serialised
    /// as a JSON string or a number. ACA exports sometimes use numeric
    /// values for Width / Height (e.g. 48, not "48"); .GetValue&lt;string&gt;()
    /// throws on those, so fall back to ToJsonString for numeric values.
    /// </summary>
    private static string ReadAsString(JsonObject pset, string field)
    {
        var node = pset[field];
        if (node is null) return string.Empty;
        try { return node.GetValue<string>(); }
        catch { /* not a string */ }
        // For numbers / bools, ToJsonString gives "48" or "true". Strip any
        // surrounding quotes (shouldn't be any for non-strings, but be safe).
        string raw = node.ToCompactJson();
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
            raw = raw[1..^1];
        return raw;
    }

    public PsdSpec Clone() => new(PsdName, StyleField, SizeField, WidthField, HeightField);
}

public sealed class PsdConfig
{
    public PsdSpec Doors   { get; set; } = new("DoorStyles_BA");
    public PsdSpec Windows { get; set; } = new("WindowStyles_BA");

    /// <summary>
    /// Fixture (MV block) key PSD. The fixture map is keyed on this PSD's
    /// <see cref="PsdSpec.StyleField"/> value (default MVBlockStyles_CM:Name).
    /// Swappable via PSD Names so a different template's PSD can be targeted
    /// without a code change.
    /// </summary>
    public PsdSpec Fixtures { get; set; } = new("MVBlockStyles_CM", styleField: "Name");

    public static PsdConfig Defaults() => new();
}

public static class PsdConfigFile
{
    private const string Header =
        "ACA property-set definition + field names that CAD2Revit reads door " +
        "and window Style/Size from. Edit if your DWGs use a different PSD " +
        "(e.g. 'DoorStyles_Oakwood') or different field names. " +
        "The '_comment' key is ignored.";

    /// <summary>
    /// Path to psd_config.json inside a map directory (a profile folder).
    /// </summary>
    public static string PathFor(string mapDir) =>
        System.IO.Path.Combine(mapDir, MapPaths.PsdConfigFile);

    /// <summary>
    /// Load the PSD config from the given map directory. Missing file or
    /// missing keys fall back to the CT | Revit defaults so the importer can
    /// always proceed with a sensible attempt.
    /// </summary>
    public static PsdConfig Load(string mapDir)
    {
        var cfg = PsdConfig.Defaults();
        string path = PathFor(mapDir);
        if (!File.Exists(path)) return cfg;

        try
        {
            string text = StripBom(File.ReadAllText(path));
            if (JsonNode.Parse(text) is not JsonObject root) return cfg;

            ApplyCategory(root, "doors",    cfg.Doors);
            ApplyCategory(root, "windows",  cfg.Windows);
            ApplyCategory(root, "fixtures", cfg.Fixtures);
        }
        catch
        {
            // Best-effort parse — fall through with defaults so a bad file
            // doesn't block an import.
        }
        return cfg;
    }

    /// <summary>
    /// Save the PSD config to the given map directory. Creates the directory
    /// if missing.
    /// </summary>
    public static void Save(string mapDir, PsdConfig cfg)
    {
        var root = new JsonObject
        {
            ["_comment"] = Header,
            ["doors"]    = ToJson(cfg.Doors),
            ["windows"]  = ToJson(cfg.Windows),
            ["fixtures"] = ToJson(cfg.Fixtures),
        };
        try
        {
            Directory.CreateDirectory(mapDir);
            File.WriteAllText(PathFor(mapDir),
                root.ToIndentedJson());
        }
        catch
        {
            // Best effort — caller has no good fallback either way.
        }
    }

    private static JsonObject ToJson(PsdSpec spec) => new()
    {
        ["psd_name"]     = spec.PsdName    ?? string.Empty,
        ["style_field"]  = string.IsNullOrWhiteSpace(spec.StyleField) ? "Style"       : spec.StyleField,
        ["size_field"]   = string.IsNullOrWhiteSpace(spec.SizeField)  ? "WidthHeight" : spec.SizeField,
        ["width_field"]  = spec.WidthField  ?? string.Empty,
        ["height_field"] = spec.HeightField ?? string.Empty,
    };

    private static void ApplyCategory(JsonObject root, string key, PsdSpec target)
    {
        if (root[key] is not JsonObject obj) return;

        string? psd         = obj["psd_name"]    ?.GetValue<string>();
        string? styleField  = obj["style_field"] ?.GetValue<string>();
        string? sizeField   = obj["size_field"]  ?.GetValue<string>();
        string? widthField  = obj["width_field"] ?.GetValue<string>();
        string? heightField = obj["height_field"]?.GetValue<string>();

        if (!string.IsNullOrWhiteSpace(psd))         target.PsdName     = psd!.Trim();
        if (!string.IsNullOrWhiteSpace(styleField))  target.StyleField  = styleField!.Trim();
        if (!string.IsNullOrWhiteSpace(sizeField))   target.SizeField   = sizeField!.Trim();
        // Width/Height accept empty string explicitly so the user can clear
        // split mode after enabling it (without deleting the keys by hand).
        if (widthField  != null) target.WidthField  = widthField.Trim();
        if (heightField != null) target.HeightField = heightField.Trim();
    }

    private static string StripBom(string text) =>
        text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
}
