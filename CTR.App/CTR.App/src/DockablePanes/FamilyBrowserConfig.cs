// =============================================================================
// CTR.App — Family Browser Configuration
// =============================================================================
// Persists the Family Browser's library root path in a small JSON sidecar
// next to the host assembly. This is MACHINE-LOCAL (not stored in the project)
// — different workstations and users may have different network paths or
// local libraries, and the value should survive across documents.
//
// File:  <assembly dir>\family_browser_config.json
// Shape: { "library_path": "X:\\RevitLibrary\\..." }
// =============================================================================

using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using CTR.Core.Storage;

namespace CTR.App.DockablePanes;

public static class FamilyBrowserConfig
{
    private const string ConfigFileName = "family_browser_config.json";
    private const string LibraryPathKey = "library_path";

    /// <summary>Read the configured library path. Returns null when no
    /// path is set yet.</summary>
    public static string? GetLibraryPath()
    {
        try
        {
            var path = ConfigPath();
            if (!File.Exists(path)) return null;

            var node = JsonNode.Parse(File.ReadAllText(path));
            string? configured = node?[LibraryPathKey]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(configured) ? null : configured;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Persist the chosen library path. Pass null to clear.</summary>
    public static void SetLibraryPath(string? libraryPath)
    {
        try
        {
            var node = new JsonObject
            {
                [LibraryPathKey] = libraryPath ?? string.Empty
            };
            File.WriteAllText(
                ConfigPath(),
                node.ToIndentedJson());
        }
        catch
        {
            // Best-effort; the panel will fall back to "no library configured" UX.
        }
    }

    private static string ConfigPath()
    {
        var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
               ?? Environment.CurrentDirectory;
        return Path.Combine(dir, ConfigFileName);
    }
}
