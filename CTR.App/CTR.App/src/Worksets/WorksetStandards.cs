// =============================================================================
// CTR.App — Workset Standards
// =============================================================================
// The office-standard workset configuration:
//   • the list of workset names the Worksets tool creates in a project
//   • an optional category → workset map ("every Wall defaults to Arch")
//   • the on/off switch for live auto-assignment of newly modeled elements
//
// Stored as a small JSON file next to the other shared standards so every
// user on the library shares one configuration:
//
//   <library>\_RevitStandards\Worksets.json      → office-wide
//   %APPDATA%\CTR\Revit\Worksets.json        → fallback when no family
//                                                  library is configured
//
// The Settings dialog (Project Standards tab) edits it; the Worksets ribbon
// command and WorksetAssignUpdater consume it. A missing or unreadable file
// yields the built-in defaults, so the tools work before anyone customises
// anything.
//
// File shape:
//   {
//     "worksets": [ "Arch", "E-Pwr", ... ],          // order = creation order
//     "autoAssignByCategory": false,
//     "categoryWorksets": { "OST_Walls": "Arch", ... }   // BuiltInCategory keys
//   }
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using CTR.App.Cad2Revit;
using CTR.Core.Storage;

namespace CTR.App.Worksets;

/// <summary>The full contents of Worksets.json. See file-header comment.</summary>
public sealed class WorksetStandardsData
{
    /// <summary>Workset names in creation order.</summary>
    public List<string> Worksets { get; set; } = new();

    /// <summary>When true, WorksetAssignUpdater moves newly created elements
    /// onto their mapped workset as they're modeled.</summary>
    public bool AutoAssignByCategory { get; set; }

    /// <summary>BuiltInCategory name (e.g. "OST_Walls") → workset name.
    /// Categories not present have no default workset.</summary>
    public Dictionary<string, string> CategoryWorksets { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public bool SameAs(WorksetStandardsData other) =>
        AutoAssignByCategory == other.AutoAssignByCategory
        && Worksets.SequenceEqual(other.Worksets, StringComparer.Ordinal)
        && CategoryWorksets.Count == other.CategoryWorksets.Count
        && CategoryWorksets.All(kv =>
               other.CategoryWorksets.TryGetValue(kv.Key, out var v)
               && string.Equals(kv.Value, v, StringComparison.Ordinal));
}

public static class WorksetStandards
{
    /// <summary>Filename under <c>_RevitStandards\</c> (or the APPDATA fallback).</summary>
    public const string FileName = "Worksets.json";

    private const string WorksetsKey    = "worksets";
    private const string AutoAssignKey  = "autoAssignByCategory";
    private const string CategoryMapKey = "categoryWorksets";

    /// <summary>
    /// Characters Revit rejects in workset (and most other element) names.
    /// Used by the Settings-dialog validator so a bad name is caught at entry
    /// rather than at creation time.
    /// </summary>
    public const string InvalidNameChars = "\\:{}[]|;<>?`~";

    /// <summary>The built-in standard list, in creation order.</summary>
    public static readonly IReadOnlyList<string> Defaults = new[]
    {
        "Arch",
        "E-Pwr",
        "E-Ltg",
        "P-Gas",
        "P-Supply",
        "P-DWV",
        "P-Fire",
        "Mech",
    };

    /// <summary>
    /// Where the configuration lives: the shared library's _RevitStandards
    /// folder when a library is configured, else a per-machine APPDATA file
    /// so the tools still work standalone.
    /// </summary>
    public static string ResolvePath(string? libraryRoot) =>
        !string.IsNullOrWhiteSpace(libraryRoot)
            ? Path.Combine(MapPaths.StandardsDirIn(libraryRoot!), FileName)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CTR", "Revit", FileName);

    /// <summary>
    /// Validate one workset name. Returns null when acceptable, else a
    /// user-facing error message.
    /// </summary>
    public static string? ValidateName(string? name)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0)
            return "Enter a workset name.";
        if (name.IndexOfAny(InvalidNameChars.ToCharArray()) >= 0)
            return $"Workset names can't contain any of:  {InvalidNameChars}";
        return null;
    }

    /// <summary>Just the workset names (the Worksets ribbon command's view).</summary>
    public static List<string> Load(string? libraryRoot) => LoadData(libraryRoot).Worksets;

    /// <summary>
    /// Load the full configuration. A present, parseable file wins (even when
    /// the user deliberately emptied the list); a missing or unreadable file
    /// yields the built-in defaults (default list, auto-assign off, empty map).
    /// </summary>
    public static WorksetStandardsData LoadData(string? libraryRoot)
    {
        string path = ResolvePath(libraryRoot);
        if (!File.Exists(path))
            return DefaultData();

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (node == null)
                return DefaultData();

            var data = new WorksetStandardsData();

            if (node[WorksetsKey] is JsonArray arr)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in arr)
                {
                    string? s = item?.GetValue<string>()?.Trim();
                    if (!string.IsNullOrEmpty(s) && seen.Add(s!))
                        data.Worksets.Add(s!);
                }
            }
            else
            {
                data.Worksets = Defaults.ToList();
            }

            data.AutoAssignByCategory =
                node[AutoAssignKey] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

            if (node[CategoryMapKey] is JsonObject map)
            {
                foreach (var (key, value) in map)
                {
                    string? ws = (value as JsonValue)?.GetValue<string>()?.Trim();
                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrEmpty(ws))
                        data.CategoryWorksets[key] = ws!;
                }
            }

            return data;
        }
        catch
        {
            return DefaultData();
        }
    }

    /// <summary>
    /// Persist the configuration. Returns null on success, else a user-facing
    /// error message (e.g. the library share is read-only).
    /// </summary>
    public static string? SaveData(string? libraryRoot, WorksetStandardsData data)
    {
        string path = ResolvePath(libraryRoot);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var arr = new JsonArray();
            foreach (var n in data.Worksets)
            {
                string t = (n ?? string.Empty).Trim();
                if (t.Length > 0) arr.Add(t);
            }

            var map = new JsonObject();
            foreach (var (cat, ws) in data.CategoryWorksets.OrderBy(
                         kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(ws))
                    map[cat] = ws.Trim();
            }

            var root = new JsonObject
            {
                [WorksetsKey]    = arr,
                [AutoAssignKey]  = data.AutoAssignByCategory,
                [CategoryMapKey] = map,
            };

            // ToIndentedJson, NOT ToJsonString(new JsonSerializerOptions...):
            // see JsonNodeText — the serializer path crashes when a co-loaded
            // add-in disables reflection-based System.Text.Json.
            File.WriteAllText(path, root.ToIndentedJson());
            return null;
        }
        catch (Exception ex)
        {
            return $"Could not save the workset configuration to:\n{path}\n\n{ex.Message}";
        }
    }

    private static WorksetStandardsData DefaultData() => new()
    {
        Worksets = Defaults.ToList(),
    };

    // -------------------------------------------------------------------------
    // Cached accessor — for WorksetAssignUpdater, which runs on every element
    // addition. Re-stats the file at most every couple of seconds; reloads
    // only when the file's timestamp changed, so a Save & Close in Settings
    // (on any machine writing the shared library) is picked up automatically.
    // -------------------------------------------------------------------------

    private static readonly object _cacheLock = new();
    private static string?               _cachedPath;
    private static DateTime              _cachedWriteUtc;
    private static DateTime              _lastStatUtc;
    private static WorksetStandardsData? _cachedData;

    public static WorksetStandardsData GetCached(string? libraryRoot)
    {
        string path = ResolvePath(libraryRoot);
        lock (_cacheLock)
        {
            var now = DateTime.UtcNow;
            if (_cachedData != null && path == _cachedPath
                && (now - _lastStatUtc).TotalSeconds < 2)
                return _cachedData;

            _lastStatUtc = now;
            DateTime writeUtc;
            try { writeUtc = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
            catch { writeUtc = DateTime.MinValue; }

            if (_cachedData == null || path != _cachedPath || writeUtc != _cachedWriteUtc)
            {
                _cachedData     = LoadData(libraryRoot);
                _cachedPath     = path;
                _cachedWriteUtc = writeUtc;
            }
            return _cachedData;
        }
    }
}
