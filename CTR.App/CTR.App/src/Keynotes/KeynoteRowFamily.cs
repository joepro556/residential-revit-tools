// =============================================================================
// CTR.App — Keynote Row Family
// =============================================================================
// Revit can't schedule tags, so the per-sheet keynote schedules are Note Block
// schedules of a tiny Generic Annotation family, "CTR_KeynoteRow": one
// invisible instance per (sheet, keynote) parked in a hidden drafting view,
// carrying Key.Tag / Key.Define / Key.Sheet as shared instance parameters.
//
// The family has no geometry, so it can be GENERATED from Revit's Generic
// Annotation template with the API (NewFamilyDocument → AddParameter ×3 →
// SaveAs) — no hand authoring. It's saved beside Keynotes.json so the office
// shares one copy; machines that can't write the share fall back to APPDATA.
// A saved .rfa is reused as-is (no shared parameter file needed after that).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using CTR.App.UI;
using RevitApplication = Autodesk.Revit.ApplicationServices.Application;

namespace CTR.App.Keynotes;

public static class KeynoteRowFamily
{
    public const string FamilyName = "CTR_KeynoteRow";

    public static Family? Find(Document doc) => FindNamed(doc, FamilyName);

    /// <summary>
    /// The row family a model got before the CTR rename (Compat.LegacyNames.KeynoteRowFamily),
    /// renamed to <see cref="FamilyName"/> in its own transaction so the schedules keep their
    /// rows. Null when the model has none. Must be called OUTSIDE any open transaction; if
    /// Revit refuses the rename the family is returned under its old name and still works.
    /// </summary>
    public static Family? AdoptLegacy(Document doc)
    {
        var legacy = FindNamed(doc, CTR.Core.Compat.LegacyNames.KeynoteRowFamily);
        if (legacy == null) return null;
        try
        {
            using var t = new Transaction(doc, "CT | Revit: Rename Keynote Row Family");
            t.Start();
            legacy.Name = FamilyName;
            if (t.Commit() != TransactionStatus.Committed) return legacy;
        }
        catch { /* keep the old name */ }
        return legacy;
    }

    private static Family? FindNamed(Document doc, string name)
    {
        try
        {
            return new FilteredElementCollector(doc).OfClass(typeof(Family))
                .Cast<Family>()
                .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Return the loaded row family, loading the saved .rfa or generating it
    /// first. Must be called OUTSIDE any open transaction on <paramref name="doc"/>
    /// (LoadFamily / NewFamilyDocument rules). Null with <paramref name="error"/>
    /// when it can't be produced.
    /// </summary>
    public static Family? EnsureLoaded(Document doc, KeynoteParamSet p, string preferredDir, out string? error)
    {
        error = null;
        var loaded = Find(doc) ?? AdoptLegacy(doc);
        if (loaded != null) return loaded;

        // 1. A previously generated .rfa (office share, then local fallback) —
        //    under the CTR name, else the one generated before the rename.
        foreach (var dir in CandidateDirs(preferredDir))
        {
            foreach (string name in new[] { FamilyName, CTR.Core.Compat.LegacyNames.KeynoteRowFamily })
            {
                string existing = Path.Combine(dir, name + ".rfa");
                if (!File.Exists(existing)) continue;
                var fam = Load(doc, existing, out error);
                if (fam != null) return name == FamilyName ? fam : AdoptLegacy(doc) ?? fam;
            }
        }

        // 2. Generate. Needs all three definitions from the shared parameter file.
        if (p.TagDef == null || p.DefineDef == null || p.SheetDef == null)
        {
            error = $"The keynote row family ({FamilyName}.rfa) doesn't exist yet and can't be generated: "
                  + $"{KeynoteParameters.TagParam}, {KeynoteParameters.DefineParam} and "
                  + $"{KeynoteParameters.SheetParam} must all exist in the active shared parameter file "
                  + $"({p.SharedFilePath ?? "none set"}).";
            return null;
        }

        var app = doc.Application;
        string? template = FindGenericAnnotationTemplate(app);
        if (template == null)
        {
            error = "Revit's \"Generic Annotation.rft\" family template was not found, so the keynote "
                  + "row family can't be generated. Check Revit's family template path (Options → File Locations).";
            return null;
        }

        string? savedPath = null;
        Document? famDoc = null;
        try
        {
            famDoc = app.NewFamilyDocument(template);
            using (var t = new Transaction(famDoc, "Add keynote parameters"))
            {
                t.Start();
                var fm = famDoc.FamilyManager;
                fm.AddParameter(p.TagDef,    GroupTypeId.Text, true);
                fm.AddParameter(p.DefineDef, GroupTypeId.Text, true);
                fm.AddParameter(p.SheetDef,  GroupTypeId.Text, true);
                t.Commit();
            }

            foreach (var dir in CandidateDirs(preferredDir))
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, FamilyName + ".rfa");
                    famDoc.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });
                    savedPath = path;
                    break;
                }
                catch
                {
                    // Read-only share → try the next location.
                }
            }
        }
        catch (Exception ex)
        {
            error = "Could not generate the keynote row family:\n" + ex.Message;
            return null;
        }
        finally
        {
            try { famDoc?.Close(false); } catch { /* already closed */ }
        }

        if (savedPath == null)
        {
            error = "The generated keynote row family could not be saved to the library or to APPDATA.";
            return null;
        }

        return Load(doc, savedPath, out error);
    }

    private static Family? Load(Document doc, string path, out string? error)
    {
        error = null;
        try
        {
            Family? family = null;
            using (var t = new Transaction(doc, "CT | Revit: Load Keynote Row Family"))
            {
                t.Start();
                doc.LoadFamily(path, new OverwriteFamilyLoadOptions(), out family);
                t.Commit();
            }
            family ??= Find(doc) ?? FindNamed(doc, CTR.Core.Compat.LegacyNames.KeynoteRowFamily);
            if (family == null) error = $"Revit did not load {path}.";
            return family;
        }
        catch (Exception ex)
        {
            error = $"Could not load {path}:\n{ex.Message}";
            return null;
        }
    }

    private static IEnumerable<string> CandidateDirs(string preferredDir)
    {
        if (!string.IsNullOrWhiteSpace(preferredDir)) yield return preferredDir;
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CTR", "Revit");
    }

    /// <summary>Locate the Generic Annotation template in the configured family
    /// template folder (may be a relative path in Revit.ini), else Revit's
    /// ProgramData defaults.</summary>
    private static string? FindGenericAnnotationTemplate(RevitApplication app)
    {
        var roots = new List<string>();
        try
        {
            string tp = app.FamilyTemplatePath;
            if (!string.IsNullOrWhiteSpace(tp))
            {
                if (Path.IsPathRooted(tp))
                {
                    roots.Add(tp);
                }
                else
                {
                    string? exeDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule?.FileName);
                    if (exeDir != null) roots.Add(Path.GetFullPath(Path.Combine(exeDir, tp)));
                }
            }
        }
        catch { /* ignore */ }

        string ver = "2025";
        try { ver = app.VersionNumber; } catch { /* keep default */ }
        roots.Add($@"C:\ProgramData\Autodesk\RVT {ver}\Family Templates");

        string[] preferred =
        {
            @"English-Imperial\Annotations\Generic Annotation.rft",
            @"English\Annotations\Metric Generic Annotation.rft",
            @"English_I\Annotations\Generic Annotation.rft",
            @"Annotations\Generic Annotation.rft",
        };

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var rel in preferred)
            {
                string full = Path.Combine(root, rel);
                if (File.Exists(full)) return full;
            }
            try
            {
                var found = Directory.EnumerateFiles(root, "*Generic Annotation.rft", SearchOption.AllDirectories)
                                     .FirstOrDefault();
                if (found != null) return found;
            }
            catch { /* permissions */ }
        }
        return null;
    }
}
