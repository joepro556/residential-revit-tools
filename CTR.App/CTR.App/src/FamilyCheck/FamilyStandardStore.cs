// =============================================================================
// CTR.App — Family Check: standards file
// =============================================================================
// Where FamilyStandards.json lives and how it is read and written:
//   <library>\_RevitStandards\FamilyStandards.json  → the office-shared copy
//   %APPDATA%\CTR\Revit\FamilyStandards.json    → fallback with no library
// Same convention as Worksets.json / Keynotes.json. A missing file is an empty
// standards set (the Capture button is how the first one gets written); an
// unreadable file is reported, never overwritten silently.
// =============================================================================

using System.IO;
using System.Text.Json.Nodes;
using CTR.App.Cad2Revit;
using CTR.Core.Storage;

namespace CTR.App.FamilyCheck;

public static class FamilyStandardStore
{
    public const string FileName = "FamilyStandards.json";

    public static string ResolvePath(string? libraryRoot) =>
        !string.IsNullOrWhiteSpace(libraryRoot)
            ? Path.Combine(MapPaths.StandardsDirIn(libraryRoot!), FileName)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CTR", "Revit", FileName);

    /// <summary>Load the file; a missing file yields an empty set. <paramref name="error"/>
    /// is set when the file exists but could not be read or parsed.</summary>
    public static FamilyStandardsFile Load(string path, out string? error)
    {
        error = null;
        if (!File.Exists(path)) return new FamilyStandardsFile();
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root == null)
            {
                error = $"{path} does not hold a JSON object.";
                return new FamilyStandardsFile();
            }
            return FamilyStandardJson.Read(root);
        }
        catch (Exception ex)
        {
            error = $"Could not read {path}: {ex.Message}";
            return new FamilyStandardsFile();
        }
    }

    /// <summary>Write the file (atomic: temp + move). Returns null on success,
    /// else a user-facing error.</summary>
    public static string? Save(string path, FamilyStandardsFile file)
    {
        try
        {
            string dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            string text = FamilyStandardJson.Write(file).ToIndentedJson();
            string tmp  = path + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, overwrite: true);
            return null;
        }
        catch (Exception ex)
        {
            return $"Could not write {path}: {ex.Message}";
        }
    }
}
