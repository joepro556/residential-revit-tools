// =============================================================================
// CTR.App — Schema Template Storage
// =============================================================================
// Persists the canonical "default" CT | Revit schema as a JSON file in the
// shared family library so new projects can seed from it. Admin-only: the
// Save side is gated by CtrAdminMode.IsUnlocked at the UI layer.
//
// Path:  <library>\_CTR\schema_template.json
//        (library = FamilyBrowserConfig.GetLibraryPath())
//
// File format: identical to the raw JSON blob stored in ExtensibleStorage
// (Options / SubOptions / Containers / Categories / ...). That keeps
// Save/Load symmetric — what an admin sees in the Schema Viewer's JSON
// tab is exactly what writes to the template, and Load reverses it.
// =============================================================================

using System;
using System.IO;
using CTR.App.DockablePanes;

namespace CTR.App.Application;

public static class SchemaTemplateStorage
{
    // On-disk folder under the family library. Libraries set up before the CTR
    // rename (2026-12-08) hold the template in Compat.LegacyNames.SchemaTemplateFolder;
    // it is read from there until a template is saved under the CTR name (the
    // library is shared, so the old file is never moved or deleted).
    private const string TemplateSubdir   = "_CTR";
    private const string TemplateFileName = "schema_template.json";

    /// <summary>
    /// Full path to the schema template file derived from the configured
    /// family library path. Returns null when no library is configured —
    /// the Schema Viewer disables Save/Load Template in that case.
    /// </summary>
    public static string? GetTemplatePath()
    {
        string? library = FamilyBrowserConfig.GetLibraryPath();
        if (string.IsNullOrEmpty(library)) return null;
        return Path.Combine(library, TemplateSubdir, TemplateFileName);
    }

    public static bool TemplateExists() => ExistingTemplatePath() != null;

    /// <summary>The template file to read: the CTR one, else the one saved before the rename.</summary>
    private static string? ExistingTemplatePath()
    {
        string? path = GetTemplatePath();
        if (string.IsNullOrEmpty(path)) return null;
        if (File.Exists(path)) return path;
        string? library = FamilyBrowserConfig.GetLibraryPath();
        if (string.IsNullOrEmpty(library)) return null;
        string legacy = Path.Combine(library, CTR.Core.Compat.LegacyNames.SchemaTemplateFolder, TemplateFileName);
        return File.Exists(legacy) ? legacy : null;
    }

    /// <summary>
    /// Write the raw JSON blob to the template file, creating the
    /// <c>_CTR</c> subfolder if needed. Throws on failure so the caller
    /// can surface an error to the admin.
    /// </summary>
    public static void SaveTemplate(string rawJson)
    {
        string? path = GetTemplatePath();
        if (string.IsNullOrEmpty(path))
            throw new InvalidOperationException(
                "No family library configured. Set the library path in the Family Browser pane first.");

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(path, rawJson);
    }

    /// <summary>Read the template JSON from the library. Returns null when no template exists.</summary>
    public static string? LoadTemplate()
    {
        string? path = ExistingTemplatePath();
        return path == null ? null : File.ReadAllText(path);
    }
}
