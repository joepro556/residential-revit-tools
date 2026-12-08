// =============================================================================
// CTR.App — Wall Trim settings (office-wide)
// =============================================================================
// The few knobs the Wall Trim tool needs that are policy rather than per-run
// input, shared by everyone on the library like Worksets.json / Keynotes.json:
//
//   <library>\_RevitStandards\WallTrim.json      → office-wide
//   %APPDATA%\CTR\Revit\WallTrim.json        → fallback (no library configured)
//
//   {
//     "category":        "OST_Walls",      DirectShape category the trim is created in
//     "casingParameter": "Trim Width",     door/window parameter read for the casing width
//     "casingWidthIn":   2.25,             fallback casing width when the family has no such parameter
//     "minPieceIn":      1.0               pieces shorter than this are not generated
//   }
//
// Edited on the Settings dialog's "Wall Trim" tab; a missing or unreadable
// file yields the defaults. JSON via JsonNodeText (never JsonSerializer).
// =============================================================================

using System;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using CTR.App.Cad2Revit;
using CTR.Core.Storage;

namespace CTR.App.Trim;

public sealed class WallTrimSettings
{
    public const string FileName = "WallTrim.json";

    /// <summary>BuiltInCategory name the trim DirectShapes are created in.</summary>
    public string Category        { get; set; } = "OST_Walls";
    /// <summary>Door / window parameter (instance, then type) read as the casing width.</summary>
    public string CasingParameter { get; set; } = "Trim Width";
    /// <summary>Casing width used when the family carries no such parameter (inches).</summary>
    public double CasingWidthIn   { get; set; } = 2.25;
    /// <summary>Shortest piece worth generating (inches).</summary>
    public double MinPieceIn      { get; set; } = 1.0;

    /// <summary>Categories offered in Settings. Walls is what the user asked for;
    /// the others avoid the shared-parameter side effect described in
    /// WallTrimParameters (Trim.* params show up empty on every real wall).</summary>
    public static readonly (string Name, string Label)[] CategoryChoices =
    {
        ("OST_Walls",        "Walls"),
        ("OST_GenericModel", "Generic Models"),
        ("OST_Casework",     "Casework"),
    };

    public BuiltInCategory BuiltInCategory =>
        Enum.TryParse<BuiltInCategory>(Category, out var bic) ? bic : Autodesk.Revit.DB.BuiltInCategory.OST_Walls;

    public string CategoryLabel
    {
        get
        {
            foreach (var (name, label) in CategoryChoices)
                if (string.Equals(name, Category, StringComparison.OrdinalIgnoreCase)) return label;
            return Category;
        }
    }

    public WallTrimSettings Clone() => new()
    {
        Category        = Category,
        CasingParameter = CasingParameter,
        CasingWidthIn   = CasingWidthIn,
        MinPieceIn      = MinPieceIn,
    };

    public bool SameAs(WallTrimSettings o) =>
        string.Equals(Category, o.Category, StringComparison.Ordinal)
     && string.Equals(CasingParameter, o.CasingParameter, StringComparison.Ordinal)
     && Math.Abs(CasingWidthIn - o.CasingWidthIn) < 1e-9
     && Math.Abs(MinPieceIn - o.MinPieceIn) < 1e-9;

    // -------------------------------------------------------------------------
    // Persistence
    // -------------------------------------------------------------------------

    public static string ResolvePath(string? libraryRoot) =>
        !string.IsNullOrWhiteSpace(libraryRoot)
            ? Path.Combine(MapPaths.StandardsDirIn(libraryRoot!), FileName)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CTR", "Revit", FileName);

    public static WallTrimSettings Load(string? libraryRoot)
    {
        var s = new WallTrimSettings();
        string path = ResolvePath(libraryRoot);
        try
        {
            if (!File.Exists(path)) return s;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return s;
            if (o["category"] is JsonValue c && c.TryGetValue<string>(out var cat) && !string.IsNullOrWhiteSpace(cat))
                s.Category = cat.Trim();
            if (o["casingParameter"] is JsonValue p && p.TryGetValue<string>(out var prm))
                s.CasingParameter = prm.Trim();
            if (o["casingWidthIn"] is JsonValue w && w.TryGetValue<double>(out var wi) && wi >= 0)
                s.CasingWidthIn = wi;
            if (o["minPieceIn"] is JsonValue m && m.TryGetValue<double>(out var mi) && mi >= 0)
                s.MinPieceIn = mi;
        }
        catch
        {
            // Unreadable file → defaults.
        }
        return s;
    }

    /// <summary>Returns null on success, else a user-facing error.</summary>
    public static string? Save(string? libraryRoot, WallTrimSettings s)
    {
        string path = ResolvePath(libraryRoot);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var o = new JsonObject
            {
                ["category"]        = s.Category,
                ["casingParameter"] = s.CasingParameter,
                ["casingWidthIn"]   = s.CasingWidthIn,
                ["minPieceIn"]      = s.MinPieceIn,
            };
            File.WriteAllText(path, o.ToIndentedJson());
            return null;
        }
        catch (Exception ex)
        {
            return $"Could not write {path}: {ex.Message}";
        }
    }
}
