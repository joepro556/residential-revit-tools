// =============================================================================
// CTR.App — Keynote Database
// =============================================================================
// The office keynote library, stored as one JSON file beside the other shared
// standards (NOT Revit's tab-delimited keynote table — the CT-R keynote system
// bypasses Revit keynotes entirely; see KeynotePlacer / KeynoteScheduleBuilder):
//
//   <library>\_RevitStandards\Keynotes.json      → office-wide
//   %APPDATA%\CTR\Revit\Keynotes.json        → fallback when no family
//                                                  library is configured
//
// File shape:
//   {
//     "settings":   { "layout": "Right"|"Below", "tagFamily": "", "tagType": "",
//                     "scheduleTitle": "KEYNOTES",
//                     "scheduleOffsetXIn": 8.0, "scheduleOffsetYIn": 1.0 },
//     "categories": [ { "key": "00", "title": "General Requirements", "parent": "" },
//                     { "key": "01", "title": "Codes & Standards",    "parent": "00" } ],
//     "keynotes":   [ { "key": "01.14", "text": "…", "parent": "01",
//                       "notes": "", "retired": false } ]
//   }
//
// Hierarchy is EXPLICIT, exactly like Revit's keynote table (key / text /
// parent key): sections hold categories hold keynotes, to any depth, and a
// child's key need not start with its parent's ("01" sits under "00", "11"
// under "10"). When an entry has no parent recorded, the longest category key
// that prefixes it with a dot is used instead ("01.14" before "01") — the
// pre-parent behaviour, kept so older files and hand-typed keys still land.
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using CTR.App.Cad2Revit;
using CTR.Core.Storage;

namespace CTR.App.Keynotes;

/// <summary>How several keynotes on one element are laid out in its tag.</summary>
public enum KeynoteLayout
{
    /// <summary>Side by side, comma-separated: "01.14.12, 05.52.01".</summary>
    Right,
    /// <summary>Stacked, one key per line.</summary>
    Below,
}

public sealed class KeynoteCategory
{
    public string Key    { get; set; } = string.Empty;
    public string Title  { get; set; } = string.Empty;
    /// <summary>Key of the parent category; empty = top level (a "section").</summary>
    public string Parent { get; set; } = string.Empty;
}

public sealed class KeynoteEntry
{
    public string Key     { get; set; } = string.Empty;
    public string Text    { get; set; } = string.Empty;
    /// <summary>Key of the owning category; empty = infer from the key prefix.</summary>
    public string Parent  { get; set; } = string.Empty;
    public string Notes   { get; set; } = string.Empty;
    public bool   Retired { get; set; }
}

/// <summary>Office-wide keynote tool settings (edited in Settings → Keynotes).</summary>
public sealed class KeynoteSettings
{
    public KeynoteLayout Layout { get; set; } = KeynoteLayout.Right;

    /// <summary>Multi-Category Tag family used for keynote tags; empty = auto
    /// (first loaded multi-category tag family whose name contains "keynote").</summary>
    public string TagFamily { get; set; } = string.Empty;

    /// <summary>Type within <see cref="TagFamily"/>; empty = the family's first type.</summary>
    public string TagType { get; set; } = string.Empty;

    /// <summary>Text written before / after EACH key in the tag value, so a
    /// multi-keynote tag reads "[01.14.12], [05.52.01]" — put the brackets here,
    /// not in the tag family's label (that would only wrap the whole list).</summary>
    public string KeyPrefix { get; set; } = "[";
    public string KeySuffix { get; set; } = "]";

    /// <summary>Horizontal gap between the leader elbow and the tag's near
    /// edge in 3-click placement, in paper inches (scaled by the view).</summary>
    public double ShoulderIn { get; set; } = 0.25;

    /// <summary>Prefix of the per-sheet schedule view names ("KEYNOTES - A101").</summary>
    public string ScheduleTitle { get; set; } = "KEYNOTES";

    /// <summary>Where a NEW per-sheet schedule lands: its top-left corner sits
    /// this many inches left of / below the titleblock's top-right corner.</summary>
    public double ScheduleOffsetXIn { get; set; } = 8.0;
    public double ScheduleOffsetYIn { get; set; } = 1.0;

    public KeynoteSettings Clone() => (KeynoteSettings)MemberwiseClone();

    public bool SameAs(KeynoteSettings o) =>
        Layout == o.Layout
        && string.Equals(TagFamily, o.TagFamily, StringComparison.Ordinal)
        && string.Equals(TagType, o.TagType, StringComparison.Ordinal)
        && string.Equals(KeyPrefix, o.KeyPrefix, StringComparison.Ordinal)
        && string.Equals(KeySuffix, o.KeySuffix, StringComparison.Ordinal)
        && Math.Abs(ShoulderIn - o.ShoulderIn) < 1e-9
        && string.Equals(ScheduleTitle, o.ScheduleTitle, StringComparison.Ordinal)
        && Math.Abs(ScheduleOffsetXIn - o.ScheduleOffsetXIn) < 1e-9
        && Math.Abs(ScheduleOffsetYIn - o.ScheduleOffsetYIn) < 1e-9;
}

public sealed class KeynoteDatabase
{
    public const string FileName = "Keynotes.json";

    public KeynoteSettings       Settings   { get; set; } = new();
    public List<KeynoteCategory> Categories { get; set; } = new();
    public List<KeynoteEntry>    Keynotes   { get; set; } = new();

    /// <summary>Where the file was loaded from / will be saved to.</summary>
    public string Path { get; private set; } = string.Empty;

    /// <summary>True when the file existed and parsed at load time.</summary>
    public bool LoadedFromDisk { get; private set; }

    // -------------------------------------------------------------------------
    // Paths
    // -------------------------------------------------------------------------

    public static string ResolvePath(string? libraryRoot) =>
        !string.IsNullOrWhiteSpace(libraryRoot)
            ? System.IO.Path.Combine(MapPaths.StandardsDirIn(libraryRoot!), FileName)
            : System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CTR", "Revit", FileName);

    /// <summary>Folder the database lives in (also where generated helper
    /// files such as the keynote row family are written).</summary>
    public string Directory => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;

    // -------------------------------------------------------------------------
    // Lookup
    // -------------------------------------------------------------------------

    public KeynoteEntry? Find(string key) =>
        Keynotes.FirstOrDefault(k => string.Equals(k.Key, key, StringComparison.OrdinalIgnoreCase));

    public KeynoteCategory? FindCategory(string key) =>
        Categories.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>The category a keynote belongs to: its recorded parent when
    /// that category exists, else the longest category key that prefixes the
    /// keynote key with a dot ("01.14" wins over "01"); null when neither.</summary>
    public KeynoteCategory? CategoryOf(KeynoteEntry k)
    {
        if (k.Parent.Length > 0)
        {
            var explicitCat = FindCategory(k.Parent);
            if (explicitCat != null) return explicitCat;
        }
        return CategoryByPrefix(k.Key);
    }

    /// <summary>Prefix-inferred category for a bare key (see <see cref="CategoryOf(KeynoteEntry)"/>).</summary>
    public KeynoteCategory? CategoryByPrefix(string key)
    {
        KeynoteCategory? best = null;
        foreach (var c in Categories)
        {
            if (c.Key.Length == 0) continue;
            if (!key.StartsWith(c.Key + ".", StringComparison.OrdinalIgnoreCase)) continue;
            if (best == null || c.Key.Length > best.Key.Length) best = c;
        }
        return best;
    }

    /// <summary>A category's parent category: its recorded parent when that
    /// exists (and isn't itself), else prefix-inferred; null at top level.</summary>
    public KeynoteCategory? ParentOf(KeynoteCategory c)
    {
        if (c.Parent.Length > 0 && !string.Equals(c.Parent, c.Key, StringComparison.OrdinalIgnoreCase))
        {
            var p = FindCategory(c.Parent);
            if (p != null) return p;
        }
        return CategoryByPrefix(c.Key);
    }

    /// <summary>True when <paramref name="c"/> is <paramref name="ancestor"/> or sits
    /// anywhere beneath it. Cycle-safe.</summary>
    public bool IsWithin(KeynoteCategory c, KeynoteCategory ancestor)
    {
        var seen = new HashSet<KeynoteCategory>();
        for (KeynoteCategory? cur = c; cur != null && seen.Add(cur); cur = ParentOf(cur))
            if (ReferenceEquals(cur, ancestor)) return true;
        return false;
    }

    /// <summary>"00 › 01 › …" path of a category (root first).</summary>
    public List<KeynoteCategory> PathTo(KeynoteCategory c)
    {
        var path = new List<KeynoteCategory>();
        var seen = new HashSet<KeynoteCategory>();
        for (KeynoteCategory? cur = c; cur != null && seen.Add(cur); cur = ParentOf(cur))
            path.Insert(0, cur);
        return path;
    }

    /// <summary>Description text for a key; a marker string when the key is
    /// unknown so a stale tag still reads as something on the sheet.</summary>
    public string TextFor(string key) => Find(key)?.Text ?? $"({key} is not in the keynote database)";

    public void SortAll()
    {
        Categories.Sort((a, b) => KeynoteKeys.Compare(a.Key, b.Key));
        Keynotes.Sort((a, b) => KeynoteKeys.Compare(a.Key, b.Key));
    }

    // -------------------------------------------------------------------------
    // Load / Save
    // -------------------------------------------------------------------------

    /// <summary>Load the database; a missing or unreadable file yields an empty
    /// database (with default settings) whose Path is still set for saving.</summary>
    public static KeynoteDatabase Load(string? libraryRoot)
    {
        string path = ResolvePath(libraryRoot);
        var db = new KeynoteDatabase { Path = path };
        if (!File.Exists(path)) return db;

        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return db;

            if (root["settings"] is JsonObject s)
            {
                db.Settings.Layout = string.Equals(Str(s["layout"]), "Below", StringComparison.OrdinalIgnoreCase)
                    ? KeynoteLayout.Below : KeynoteLayout.Right;
                db.Settings.TagFamily         = Str(s["tagFamily"]);
                db.Settings.TagType           = Str(s["tagType"]);
                db.Settings.KeyPrefix         = Str(s["keyPrefix"], "[");
                db.Settings.KeySuffix         = Str(s["keySuffix"], "]");
                db.Settings.ShoulderIn        = Dbl(s["shoulderIn"], 0.25);
                db.Settings.ScheduleTitle     = Str(s["scheduleTitle"], "KEYNOTES");
                db.Settings.ScheduleOffsetXIn = Dbl(s["scheduleOffsetXIn"], 8.0);
                db.Settings.ScheduleOffsetYIn = Dbl(s["scheduleOffsetYIn"], 1.0);
            }

            if (root["categories"] is JsonArray cats)
            {
                foreach (var n in cats.OfType<JsonObject>())
                {
                    string key = KeynoteKeys.Normalize(Str(n["key"]));
                    if (key.Length == 0 || db.FindCategory(key) != null) continue;
                    db.Categories.Add(new KeynoteCategory
                    {
                        Key    = key,
                        Title  = Str(n["title"]),
                        Parent = KeynoteKeys.Normalize(Str(n["parent"])),
                    });
                }
            }

            if (root["keynotes"] is JsonArray notes)
            {
                foreach (var n in notes.OfType<JsonObject>())
                {
                    string key = KeynoteKeys.Normalize(Str(n["key"]));
                    if (key.Length == 0 || db.Find(key) != null) continue;
                    db.Keynotes.Add(new KeynoteEntry
                    {
                        Key     = key,
                        Text    = Str(n["text"]),
                        Parent  = KeynoteKeys.Normalize(Str(n["parent"])),
                        Notes   = Str(n["notes"]),
                        Retired = n["retired"] is JsonValue v && v.TryGetValue<bool>(out var b) && b,
                    });
                }
            }

            db.SortAll();
            db.LoadedFromDisk = true;
        }
        catch
        {
            // Unreadable file → behave as empty; the editor's Save rewrites it.
        }
        return db;
    }

    /// <summary>Persist. Returns null on success, else a user-facing error.</summary>
    public string? Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            SortAll();

            var settings = new JsonObject
            {
                ["layout"]            = Settings.Layout.ToString(),
                ["tagFamily"]         = Settings.TagFamily ?? string.Empty,
                ["tagType"]           = Settings.TagType ?? string.Empty,
                ["keyPrefix"]         = Settings.KeyPrefix ?? string.Empty,
                ["keySuffix"]         = Settings.KeySuffix ?? string.Empty,
                ["shoulderIn"]        = Settings.ShoulderIn,
                ["scheduleTitle"]     = Settings.ScheduleTitle ?? "KEYNOTES",
                ["scheduleOffsetXIn"] = Settings.ScheduleOffsetXIn,
                ["scheduleOffsetYIn"] = Settings.ScheduleOffsetYIn,
            };

            var cats = new JsonArray();
            foreach (var c in Categories)
            {
                cats.Add(new JsonObject
                {
                    ["key"]    = c.Key,
                    ["title"]  = c.Title ?? string.Empty,
                    ["parent"] = c.Parent ?? string.Empty,
                });
            }

            var notes = new JsonArray();
            foreach (var k in Keynotes)
            {
                notes.Add(new JsonObject
                {
                    ["key"]     = k.Key,
                    ["text"]    = k.Text ?? string.Empty,
                    ["parent"]  = k.Parent ?? string.Empty,
                    ["notes"]   = k.Notes ?? string.Empty,
                    ["retired"] = k.Retired,
                });
            }

            var root = new JsonObject
            {
                ["settings"]   = settings,
                ["categories"] = cats,
                ["keynotes"]   = notes,
            };

            // ToIndentedJson, NOT ToJsonString(new JsonSerializerOptions...) —
            // see JsonNodeText (co-loaded add-ins can disable the serializer path).
            File.WriteAllText(Path, root.ToIndentedJson());
            LoadedFromDisk = true;
            return null;
        }
        catch (Exception ex)
        {
            return $"Could not save the keynote database to:\n{Path}\n\n{ex.Message}";
        }
    }

    /// <summary>Replace only the settings block on disk (the Settings dialog's
    /// save path — never clobbers keynotes edited elsewhere meanwhile).</summary>
    public static string? SaveSettings(string? libraryRoot, KeynoteSettings settings)
    {
        var db = Load(libraryRoot);
        db.Settings = settings.Clone();
        return db.Save();
    }

    // -------------------------------------------------------------------------
    // Revit keynote .txt interchange (tab-delimited: key, text, parent key)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Merge a Revit keynote table file (key TAB text TAB parent; '#' comment
    /// lines ignored) into this database. An entry is a CATEGORY when it has
    /// no parent OR when any other entry names it as parent; everything else
    /// is a keynote. Parents are kept. Existing keys are kept unless
    /// <paramref name="overwrite"/>. Returns counts.
    /// </summary>
    public (int Categories, int Keynotes) ImportRevitKeynoteFile(string path, bool overwrite)
    {
        // Tab-delimited (Revit's own format) or comma-delimited (Excel "Save
        // as CSV" of the same three columns, quoted fields allowed).
        bool csv = path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
        var rows = new List<(string Key, string Text, string Parent)>();
        foreach (var raw in File.ReadAllLines(path))
        {
            string line = raw.TrimEnd('\r');
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith("#")) continue;
            var parts = csv ? SplitCsv(line) : line.Split('\t');
            string key = KeynoteKeys.Normalize(parts.Length > 0 ? parts[0] : string.Empty);
            if (key.Length == 0) continue;
            rows.Add((key,
                      parts.Length > 1 ? parts[1].Trim() : string.Empty,
                      parts.Length > 2 ? KeynoteKeys.Normalize(parts[2]) : string.Empty));
        }

        var parentsUsed = new HashSet<string>(rows.Select(r => r.Parent).Where(p => p.Length > 0),
                                              StringComparer.OrdinalIgnoreCase);
        int nc = 0, nk = 0;
        foreach (var (key, text, parent) in rows)
        {
            bool isCategory = parent.Length == 0 || parentsUsed.Contains(key);
            if (isCategory)
            {
                var existing = FindCategory(key);
                if (existing == null)
                {
                    Categories.Add(new KeynoteCategory { Key = key, Title = text, Parent = parent });
                    nc++;
                }
                else if (overwrite)
                {
                    existing.Title = text;
                    if (parent.Length > 0) existing.Parent = parent;
                    nc++;
                }
            }
            else
            {
                var existing = Find(key);
                if (existing == null)
                {
                    Keynotes.Add(new KeynoteEntry { Key = key, Text = text, Parent = parent });
                    nk++;
                }
                else if (overwrite)
                {
                    existing.Text = text;
                    if (parent.Length > 0) existing.Parent = parent;
                    nk++;
                }
            }
        }
        SortAll();
        return (nc, nk);
    }

    /// <summary>Minimal RFC-4180 field splitter: commas inside double quotes are
    /// kept, doubled quotes unescape.</summary>
    private static string[] SplitCsv(string line)
    {
        var fields = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else quoted = false;
                }
                else cur.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == ',') { fields.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(ch);
        }
        fields.Add(cur.ToString());
        return fields.ToArray();
    }

    /// <summary>Write a Revit-compatible keynote table (UTF-16, tab-delimited)
    /// so the same numbering can still feed Revit's native keynote tools.</summary>
    public void ExportRevitKeynoteFile(string path)
    {
        var lines = new List<string>();
        foreach (var c in Categories)
        {
            string parent = ParentOf(c)?.Key ?? string.Empty;
            lines.Add(parent.Length > 0 ? $"{c.Key}\t{c.Title}\t{parent}" : $"{c.Key}\t{c.Title}");
        }
        foreach (var k in Keynotes.Where(k => !k.Retired))
        {
            string parent = CategoryOf(k)?.Key ?? string.Empty;
            lines.Add(parent.Length > 0 ? $"{k.Key}\t{k.Text}\t{parent}" : $"{k.Key}\t{k.Text}");
        }
        File.WriteAllLines(path, lines, System.Text.Encoding.Unicode);
    }

    private static string Str(JsonNode? n, string fallback = "")
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : fallback;

    private static double Dbl(JsonNode? n, double fallback)
        => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : fallback;
}

/// <summary>Key parsing, ordering and tag-string composition.</summary>
public static class KeynoteKeys
{
    /// <summary>Line separator written into a stacked (Below) tag value.</summary>
    public const string LineBreak = "\r\n";
    /// <summary>Separator written into a side-by-side (Right) tag value.</summary>
    public const string CommaSeparator = ", ";

    public static string Normalize(string? key) => (key ?? string.Empty).Trim();

    /// <summary>"01.14.12" → "01.14"; "01" → "".</summary>
    public static string ParentKey(string key)
    {
        int i = key.LastIndexOf('.');
        return i > 0 ? key[..i] : string.Empty;
    }

    /// <summary>Segment-wise numeric ordering: 01.14.12 &lt; 05.52.01 &lt; 05.52.10;
    /// non-numeric segments compare case-insensitively.</summary>
    public static int Compare(string? a, string? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return -1;
        if (b == null) return 1;
        var sa = a.Split('.');
        var sb = b.Split('.');
        int n = Math.Min(sa.Length, sb.Length);
        for (int i = 0; i < n; i++)
        {
            bool na = long.TryParse(sa[i], out long ia);
            bool nb = long.TryParse(sb[i], out long ib);
            int c = na && nb
                ? ia.CompareTo(ib)
                : string.Compare(sa[i], sb[i], StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        return sa.Length.CompareTo(sb.Length);
    }

    public static readonly IComparer<string> Comparer = Comparer<string>.Create(Compare);

    /// <summary>Marker appended after a key's suffix for optional-scope
    /// keynotes: "[01.14.12]*" (no space). The per-sheet schedule explains it
    /// with a "* Denotes an optional item" footnote row.</summary>
    public const string OptMarker = "*";

    /// <summary>The retired first-pass marker ("OPT [key]") — still parsed so
    /// tags placed with it migrate to the "*" form on the next sweep.</summary>
    private const string LegacyOptPrefix = "OPT";

    /// <summary>One keynote inside a tag value: the bare key plus whether it
    /// carries the OPT marker.</summary>
    public readonly record struct MarkedKey(string Key, bool Opt);

    /// <summary>Characters stripped from both ends of each key when reading a
    /// tag value back — covers the configurable prefix/suffix and common
    /// bracket styles, so a layout or bracket change never orphans a key.</summary>
    private static readonly char[] Wrappers = { '[', ']', '(', ')', '{', '}', '<', '>', ' ', '\t' };

    /// <summary>Split a tag parameter value (either layout, with or without
    /// per-key wrappers / OPT markers) into (key, opt) pairs, de-duplicated by
    /// key and sorted numerically. A key seen both with and without OPT keeps
    /// the marker.</summary>
    public static List<MarkedKey> SplitMarked(string? tagValue)
    {
        var list = new List<MarkedKey>();
        if (string.IsNullOrWhiteSpace(tagValue)) return list;
        foreach (var part in tagValue!.Split(new[] { ',', '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string s = part.Trim();
            bool opt = false;
            while (s.EndsWith(OptMarker, StringComparison.Ordinal))
            {
                opt = true;
                s = s[..^OptMarker.Length].TrimEnd();
            }
            if (s.Length > LegacyOptPrefix.Length
                && s.StartsWith(LegacyOptPrefix, StringComparison.OrdinalIgnoreCase)
                && !char.IsLetterOrDigit(s[LegacyOptPrefix.Length]))
            {
                opt = true;
                s = s[LegacyOptPrefix.Length..];
            }
            string k = s.Trim(Wrappers);
            if (k.Length == 0) continue;
            int i = list.FindIndex(m => string.Equals(m.Key, k, StringComparison.OrdinalIgnoreCase));
            if (i < 0) list.Add(new MarkedKey(k, opt));
            else if (opt && !list[i].Opt) list[i] = list[i] with { Opt = true };
        }
        list.Sort((a, b) => Compare(a.Key, b.Key));
        return list;
    }

    /// <summary>Split into bare keys (markers dropped), de-duplicated, sorted —
    /// what the schedules key on.</summary>
    public static List<string> Split(string? tagValue)
        => SplitMarked(tagValue).Select(m => m.Key).ToList();

    /// <summary>Compose the tag parameter value from (key, opt) pairs: unique,
    /// sorted, "OPT " ahead of the prefix where flagged, joined per layout.</summary>
    public static string Join(IEnumerable<MarkedKey> keys, KeynoteLayout layout,
                              string? prefix = null, string? suffix = null)
    {
        var list = new List<MarkedKey>();
        foreach (var m in keys)
        {
            string k = Normalize(m.Key).Trim(Wrappers);
            if (k.Length == 0) continue;
            int i = list.FindIndex(x => string.Equals(x.Key, k, StringComparison.OrdinalIgnoreCase));
            if (i < 0) list.Add(new MarkedKey(k, m.Opt));
            else if (m.Opt && !list[i].Opt) list[i] = list[i] with { Opt = true };
        }
        list.Sort((a, b) => Compare(a.Key, b.Key));
        string pre = prefix ?? string.Empty, suf = suffix ?? string.Empty;
        return string.Join(layout == KeynoteLayout.Below ? LineBreak : CommaSeparator,
                           list.Select(m => pre + m.Key + suf + (m.Opt ? OptMarker : string.Empty)));
    }

    public static string Join(IEnumerable<MarkedKey> keys, KeynoteSettings s)
        => Join(keys, s.Layout, s.KeyPrefix, s.KeySuffix);

    /// <summary>Compose from bare keys (no OPT markers).</summary>
    public static string Join(IEnumerable<string> keys, KeynoteLayout layout,
                              string? prefix = null, string? suffix = null)
        => Join(keys.Select(k => new MarkedKey(k, false)), layout, prefix, suffix);

    /// <summary>Compose the tag value using the office settings (layout + wrappers).</summary>
    public static string Join(IEnumerable<string> keys, KeynoteSettings s)
        => Join(keys, s.Layout, s.KeyPrefix, s.KeySuffix);
}
