// =============================================================================
// CTR.App — Map Profiles
// =============================================================================
// A "map profile" is a named set of the six CAD2Revit map JSON files.
// Different ACA standards apply in different parts of the country, so a job
// can be mapped against a region-specific profile instead of one global set.
//
// Layout under the configured library root:
//   _InteropMaps\*.json                      → the Default profile
//   _InteropMaps\Profiles\<name>\*.json       → a named profile
//
// The active profile name is stored per-project (CtrSettings.ActiveMapProfile).
// The Settings dialog manages + selects it; the Map Editor edits it; the
// CAD2Revit importer consumes it.
// =============================================================================

using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;
using CTR.Core.Storage;

namespace CTR.App.Cad2Revit;

public static class MapProfiles
{
    /// <summary>Subfolder of _InteropMaps holding named profiles.</summary>
    public const string ProfilesSubdir = "Profiles";

    /// <summary>Display name for the un-named root profile (_InteropMaps\*.json).</summary>
    public const string DefaultProfileName = "Default";

    /// <summary>File extension for an exported, shareable single-file profile (a zip).</summary>
    public const string ExportExtension = ".bimprofile";

    /// <summary>Manifest entry inside an exported profile holding the original name.</summary>
    private const string ManifestEntry = "profile.json";

    /// <summary>
    /// The files that make up a profile: the four map JSONs plus the per-profile
    /// PSD config. Used for duplicate / export / import so none get left behind.
    /// </summary>
    public static readonly string[] ProfileFiles =
    {
        MapPaths.DoorMapFile, MapPaths.WindowMapFile,
        MapPaths.FixtureMapFile, MapPaths.WallTypeMapFile,
        MapPaths.PsdConfigFile,
    };

    /// <summary>True when <paramref name="profile"/> means the Default profile.</summary>
    public static bool IsDefault(string? profile) =>
        string.IsNullOrWhiteSpace(profile) ||
        string.Equals(profile.Trim(), DefaultProfileName, System.StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolve the directory holding a profile's six map JSONs.
    /// Default → <c>&lt;library&gt;\_InteropMaps</c>; a named profile →
    /// <c>&lt;library&gt;\_InteropMaps\Profiles\&lt;name&gt;</c>.
    /// </summary>
    public static string ResolveMapDir(string libraryRoot, string? profile)
    {
        string interop = Path.Combine(libraryRoot, MapPaths.InteropMapSubdir);
        return IsDefault(profile)
            ? interop
            : Path.Combine(interop, ProfilesSubdir, profile!.Trim());
    }

    /// <summary>
    /// List the available profile names — always "Default" first, then each
    /// subfolder of <c>_InteropMaps\Profiles</c> (alphabetical). A missing
    /// or unreachable library yields just "Default".
    /// </summary>
    public static List<string> List(string? libraryRoot)
    {
        var names = new List<string> { DefaultProfileName };
        if (string.IsNullOrWhiteSpace(libraryRoot)) return names;

        string profilesDir = Path.Combine(libraryRoot, MapPaths.InteropMapSubdir, ProfilesSubdir);
        if (!Directory.Exists(profilesDir)) return names;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(profilesDir)
                                         .OrderBy(d => d, System.StringComparer.OrdinalIgnoreCase))
                names.Add(Path.GetFileName(dir));
        }
        catch
        {
            // Unreadable Profiles folder — just offer Default.
        }
        return names;
    }

    /// <summary>
    /// Create a new profile by copying the six map files from
    /// <paramref name="sourceProfile"/> into a fresh <paramref name="newName"/>
    /// folder. Returns null on success, an error message otherwise. A map file
    /// missing from the source is simply skipped — the new profile just won't
    /// have that one until the user authors it.
    /// </summary>
    public static string? Create(string libraryRoot, string? sourceProfile, string newName)
    {
        string? err = ValidateNewName(libraryRoot, newName, out string destDir);
        if (err != null) return err;

        try
        {
            Directory.CreateDirectory(destDir);
            string srcDir = ResolveMapDir(libraryRoot, sourceProfile);
            foreach (var file in ProfileFiles)
            {
                string src = Path.Combine(srcDir, file);
                if (File.Exists(src))
                    File.Copy(src, Path.Combine(destDir, file), overwrite: false);
            }
            return null;
        }
        catch (System.Exception ex)
        {
            return $"Could not create the profile: {ex.Message}";
        }
    }

    /// <summary>
    /// Create a new, EMPTY profile folder (no map files). The map JSONs are
    /// authored from scratch / created on first save. Returns null on success.
    /// </summary>
    public static string? CreateBlank(string libraryRoot, string newName)
    {
        string? err = ValidateNewName(libraryRoot, newName, out string destDir);
        if (err != null) return err;

        try
        {
            Directory.CreateDirectory(destDir);
            return null;
        }
        catch (System.Exception ex)
        {
            return $"Could not create the profile: {ex.Message}";
        }
    }

    /// <summary>
    /// Delete a named profile folder and everything in it. The Default profile
    /// (the _InteropMaps root) can't be deleted. Returns null on success.
    /// </summary>
    public static string? Delete(string libraryRoot, string? profile)
    {
        if (IsDefault(profile))
            return "The Default profile can't be deleted.";

        string dir = ResolveMapDir(libraryRoot, profile);
        if (!Directory.Exists(dir))
            return $"Profile '{profile}' was not found.";

        try
        {
            Directory.Delete(dir, recursive: true);
            return null;
        }
        catch (System.Exception ex)
        {
            return $"Could not delete the profile: {ex.Message}";
        }
    }

    /// <summary>
    /// Export a profile to a single shareable file (a zip of its
    /// <see cref="ProfileFiles"/> + a name manifest). Returns null on success.
    /// </summary>
    public static string? Export(string libraryRoot, string? profile, string destFile)
    {
        string srcDir = ResolveMapDir(libraryRoot, profile);
        if (!Directory.Exists(srcDir))
            return $"Profile folder not found:\n{srcDir}";

        string name = IsDefault(profile) ? DefaultProfileName : profile!.Trim();

        try
        {
            if (File.Exists(destFile)) File.Delete(destFile);
            using var zip = ZipFile.Open(destFile, ZipArchiveMode.Create);

            var manifest = zip.CreateEntry(ManifestEntry);
            using (var w = new StreamWriter(manifest.Open()))
                w.Write(new JsonObject { ["name"] = name }.ToCompactJson());

            foreach (var f in ProfileFiles)
            {
                string p = Path.Combine(srcDir, f);
                if (File.Exists(p)) zip.CreateEntryFromFile(p, f);
            }
            return null;
        }
        catch (System.Exception ex)
        {
            return $"Could not export the profile: {ex.Message}";
        }
    }

    /// <summary>The original profile name stored in an exported file, or the
    /// file's base name when no manifest is present (used to default the
    /// import name prompt).</summary>
    public static string ReadExportName(string srcFile)
    {
        try
        {
            using var zip = ZipFile.OpenRead(srcFile);
            var e = zip.GetEntry(ManifestEntry);
            if (e != null)
            {
                using var r = new StreamReader(e.Open());
                var node = JsonNode.Parse(r.ReadToEnd());
                string? n = node?["name"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(n)) return n!.Trim();
            }
        }
        catch
        {
            // Fall through to the filename.
        }
        return Path.GetFileNameWithoutExtension(srcFile);
    }

    /// <summary>
    /// Import an exported profile file into a new profile named
    /// <paramref name="newName"/>. Only the known <see cref="ProfileFiles"/>
    /// are extracted (and flattened) so a tampered archive can't write
    /// elsewhere. Returns null on success.
    /// </summary>
    public static string? Import(string libraryRoot, string srcFile, string newName)
    {
        string? err = ValidateNewName(libraryRoot, newName, out string destDir);
        if (err != null) return err;
        if (!File.Exists(srcFile))
            return $"File not found:\n{srcFile}";

        var allowed = new HashSet<string>(ProfileFiles, System.StringComparer.OrdinalIgnoreCase);

        try
        {
            using var zip = ZipFile.OpenRead(srcFile);
            Directory.CreateDirectory(destDir);
            foreach (var entry in zip.Entries)
            {
                string leaf = Path.GetFileName(entry.FullName);
                if (leaf.Length == 0 || !allowed.Contains(leaf)) continue;   // ignore manifest / anything unexpected
                entry.ExtractToFile(Path.Combine(destDir, leaf), overwrite: true);
            }
            return null;
        }
        catch (System.Exception ex)
        {
            return $"Could not import the profile: {ex.Message}";
        }
    }

    /// <summary>Shared name validation for create/duplicate/import.</summary>
    private static string? ValidateNewName(string libraryRoot, string newName, out string destDir)
    {
        destDir = string.Empty;
        newName = (newName ?? string.Empty).Trim();
        if (newName.Length == 0)
            return "Profile name cannot be empty.";
        if (IsDefault(newName))
            return $"'{newName}' is reserved — pick a different name.";
        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "Profile name contains characters that aren't valid in a folder name.";

        destDir = ResolveMapDir(libraryRoot, newName);
        if (Directory.Exists(destDir))
            return $"A profile named '{newName}' already exists.";
        return null;
    }
}
