// =============================================================================
// CTR.App — ACA Export JSON Reader
// =============================================================================
// AcaCadToRevitExport.exe drives ACA via COM and dumps five JSON files into
// the user's TEMP folder:
//
//   styles.json    → { "wallStyles": [ ... ] }
//   walls.json     → { "wallInstances": [ {styleName, handle, startPoint,
//                                          endPoint, height, isCurved, ...} ] }
//   doors.json     → { "doors":  [ {styleName, location, hostHandle,
//                                   propertySets:{DoorStyles_BA:{Style,
//                                   WidthHeight}}, ...} ] }
//   windows.json   → { "windows": [ ... same shape, WindowStyles_BA ] }
//   fixtures.json  → { "fixtures": [ {category, style, x,y,z, rotation, ...} ] }
//
// Field shapes vary slightly across runs; the importer reads them by name
// with permissive helpers so a missing/renamed field falls through to
// sensible defaults rather than blowing up the whole import.
// =============================================================================

using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using CTR.Core.Storage;

namespace CTR.App.Cad2Revit;

/// <summary>Top-level container for the five JSON dumps.</summary>
public sealed class AcaExportData
{
    public List<JsonObject> WallStyles    { get; init; } = new();
    public List<JsonObject> WallInstances { get; init; } = new();
    public List<JsonObject> Doors         { get; init; } = new();
    public List<JsonObject> Windows       { get; init; } = new();
    public List<JsonObject> Fixtures      { get; init; } = new();
}

/// <summary>Output paths the exporter writes to (we own the temp paths).</summary>
public sealed record AcaExportPaths(
    string DwgListFile,
    string StylesJson,
    string WallsJson,
    string DoorsJson,
    string WindowsJson,
    string FixturesJson)
{
    public static AcaExportPaths InTemp()
    {
        string tmp = Path.GetTempPath();
        return new AcaExportPaths(
            DwgListFile: Path.Combine(tmp, "ctr_cad2revit_dwg_list.txt"),
            StylesJson:  Path.Combine(tmp, "ctr_cad2revit_styles.json"),
            WallsJson:   Path.Combine(tmp, "ctr_cad2revit_walls.json"),
            DoorsJson:   Path.Combine(tmp, "ctr_cad2revit_doors.json"),
            WindowsJson: Path.Combine(tmp, "ctr_cad2revit_windows.json"),
            FixturesJson:Path.Combine(tmp, "ctr_cad2revit_fixtures.json"));
    }

    /// <summary>Delete any prior export so a partial result can't be confused with a fresh one.</summary>
    public void DeleteOutputs()
    {
        foreach (var p in new[] { StylesJson, WallsJson, DoorsJson, WindowsJson, FixturesJson })
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { /* best effort */ }
        }
    }
}

public static class AcaJsonReader
{
    /// <summary>
    /// Read all five export JSON files into one <see cref="AcaExportData"/>
    /// snapshot. A missing file is treated as an empty array — callers should
    /// validate population themselves (e.g. zero walls is usually fatal).
    /// </summary>
    public static AcaExportData ReadAll(AcaExportPaths paths)
    {
        return new AcaExportData
        {
            WallStyles    = ReadArray(paths.StylesJson,   "wallStyles"),
            WallInstances = ReadArray(paths.WallsJson,    "wallInstances"),
            Doors         = ReadArray(paths.DoorsJson,    "doors"),
            Windows       = ReadArray(paths.WindowsJson,  "windows"),
            Fixtures      = ReadArray(paths.FixturesJson, "fixtures"),
        };
    }

    private static List<JsonObject> ReadArray(string path, string arrayKey)
    {
        var empty = new List<JsonObject>();
        if (!File.Exists(path)) return empty;

        try
        {
            string text = StripBom(File.ReadAllText(path));
            var node = JsonNode.Parse(text);
            if (node is not JsonObject root) return empty;
            if (root[arrayKey] is not JsonArray arr) return empty;

            var list = new List<JsonObject>(arr.Count);
            foreach (var item in arr)
            {
                if (item is JsonObject obj) list.Add(obj);
            }
            return list;
        }
        catch
        {
            return empty;
        }
    }

    private static string StripBom(string text) =>
        text.Length > 0 && text[0] == '﻿' ? text[1..] : text;

    // -------------------------------------------------------------------------
    // Permissive accessors used throughout the importer
    // -------------------------------------------------------------------------

    public static string GetString(this JsonObject obj, string key)
    {
        // GetValue<string>() throws on non-string nodes; a numeric hostId /
        // wallId must come back as its string form ("123"), not abort the
        // import transaction.
        var node = obj[key];
        if (node is null) return string.Empty;
        return node is JsonValue v && v.TryGetValue<string>(out var s)
            ? s
            : node.ToCompactJson().Trim('"');
    }

    public static double GetDouble(this JsonObject obj, string key, double @default = 0.0)
    {
        var node = obj[key];
        if (node is null) return @default;
        try { return node.GetValue<double>(); }
        catch
        {
            try { return node.GetValue<int>(); }
            catch { return @default; }
        }
    }

    public static bool GetBool(this JsonObject obj, string key, bool @default = false)
    {
        var node = obj[key];
        if (node is null) return @default;
        try { return node.GetValue<bool>(); }
        catch { return @default; }
    }

    /// <summary>Try the first key whose value is a string; returns null if none match.</summary>
    public static string? FirstString(this JsonObject obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            // Skip non-string nodes instead of throwing (GetValue<string>()
            // throws on numbers/bools — the opposite of "permissive").
            if (obj[k] is JsonValue v && v.TryGetValue<string>(out var s)
                && !string.IsNullOrEmpty(s))
                return s;
        }
        return null;
    }

    /// <summary>Try the first key whose value parses as a number; returns null if none match.</summary>
    public static double? FirstNumeric(this JsonObject obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            var node = obj[k];
            if (node is null) continue;
            try { return node.GetValue<double>(); } catch { /* try next */ }
            try { return node.GetValue<int>(); }    catch { /* try next */ }
        }
        return null;
    }

    /// <summary>
    /// Try the first key that holds an {x,y,(z)} object; returns null if none match.
    /// </summary>
    public static (double X, double Y, double Z)? FirstPoint(this JsonObject obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (obj[k] is JsonObject pt)
            {
                double? x = pt.FirstNumeric("x");
                double? y = pt.FirstNumeric("y");
                if (x is null || y is null) continue;
                double z = pt.FirstNumeric("z") ?? 0.0;
                return (x.Value, y.Value, z);
            }
        }
        return null;
    }

    /// <summary>Read a nested propertySets[psdName] object, or null if absent.</summary>
    public static JsonObject? PropertySet(this JsonObject obj, string psdName)
    {
        if (obj["propertySets"] is JsonObject psets && psets[psdName] is JsonObject psd)
            return psd;
        return null;
    }
}
