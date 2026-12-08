// =============================================================================
// CTR.App — Template Launcher (shared SaveAs + OpenAndActivate helper)
// =============================================================================
// Used by both:
//   • FamilyTemplatesWindow  — start-screen path (no UIDocument exists yet)
//   • FamilyOperationHandler — doc-open path (dock's Templates tab)
//
// Why this exists: NewFamilyDocument / NewProjectDocument return a Document
// but Revit does NOT make it the active UIDocument when it's created in
// memory. On the start screen the new doc is effectively invisible — Revit
// stays in zero-doc state. The public Revit API has no documented way to
// activate an unsaved document; OpenAndActivateDocument requires a file path.
//
// Workaround: SaveAs the new doc to a timestamped draft under
// "Documents\CT | Revit Drafts\", close the in-memory copy, then
// OpenAndActivateDocument the draft. From the user's perspective Revit
// jumps straight into the new doc. The draft acts as a scratch file —
// Save overwrites it in place, and the user does Save-As (Ctrl+Shift+S)
// when they want to commit it to a real location. This is the closest the
// public API gets to Revit's internal File → New → Family behavior.
// =============================================================================

using System;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace CTR.App.DockablePanes;

internal static class TemplateLauncher
{
    // On-disk folder name under Documents (a '|' is an illegal path char). The
    // drafts folder of earlier builds (Compat.LegacyNames.DraftsFolder) is moved
    // here at start-up by LegacyFileMigration.
    private const string DraftsSubfolder = "CTR Drafts";

    /// <summary>
    /// Create a new family/project document from a template and open it as
    /// the active doc in Revit. Returns null on success, or an error
    /// message on failure.
    /// </summary>
    public static string? Launch(UIApplication app, string templatePath)
    {
        if (!File.Exists(templatePath))
            return "Template file not found.";

        string ext = Path.GetExtension(templatePath).ToLowerInvariant();
        bool isProject = ext == ".rte";
        if (!isProject && ext != ".rft")
            return $"Unsupported template type '{ext}'. Expected .rft or .rte.";

        string draftPath;
        try
        {
            draftPath = BuildDraftPath(templatePath, isProject);
        }
        catch (Exception ex)
        {
            return "Could not prepare drafts folder: " + ex.Message;
        }

        Document? newDoc = null;
        try
        {
            newDoc = isProject
                ? app.Application.NewProjectDocument(templatePath)
                : app.Application.NewFamilyDocument(templatePath);

            if (newDoc == null)
                return "Revit could not create a document from the template.";

            // Persist to disk so we can reopen via the activate-by-path API.
            var saveOpts = new SaveAsOptions { OverwriteExistingFile = true };
            newDoc.SaveAs(draftPath, saveOpts);

            // Close the in-memory handle — OpenAndActivateDocument will
            // bring the file back as the active UIDocument.
            newDoc.Close(false);
            newDoc = null;

            app.OpenAndActivateDocument(draftPath);
            return null;
        }
        catch (Exception ex)
        {
            // If SaveAs/Activate threw partway through, make sure we don't
            // leak the in-memory Document.
            try { newDoc?.Close(false); } catch { /* best effort */ }
            return "Could not open document: " + ex.Message;
        }
    }

    private static string BuildDraftPath(string templatePath, bool isProject)
    {
        string draftsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            DraftsSubfolder);
        Directory.CreateDirectory(draftsRoot);

        string baseName = Path.GetFileNameWithoutExtension(templatePath);
        string stamp    = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string ext      = isProject ? ".rvt" : ".rfa";

        return Path.Combine(draftsRoot, $"{baseName}-{stamp}{ext}");
    }
}
