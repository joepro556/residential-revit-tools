// =============================================================================
// CTR.App — shared-parameter binding helper
// =============================================================================
// Binds a shared instance parameter with a FIXED GUID out of the add-in's own
// shared parameter file (%APPDATA%\CTR\Revit\CTR_SharedParameters.txt)
// to a category — Revit's SharedParametersFilename is swapped only for the
// lookup and restored. 3D Wiring's Wire.* parameters bind through here.
//
// The Trim.* parameter set this file used to own (DirectShape trim, removed
// 2026-09-27) is gone with WallTrimStorage/WallTrimUpdater; models that carry
// those parameters keep them, they are just no longer written. Git history
// has the definitions (GUIDs ...9a20-9a26).
// =============================================================================
using System;
using System.IO;
using Autodesk.Revit.DB;

namespace CTR.App.Trim;

public static class WallTrimParameters
{
    private const string GroupName = "CTR";

    private static string OwnFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "CTR_SharedParameters.txt");

    /// <summary>
    /// Bind one shared instance parameter (fixed GUID, the add-in's own shared
    /// parameter file) to <paramref name="category"/>; also used by 3D Wiring.
    /// </summary>
    internal static string? EnsureBinding(Document doc, BuiltInCategory category, string name, Guid guid,
                                         ForgeTypeId dataType, ForgeTypeId group, string description)
    {
        var app = doc.Application;

        Definition? def = null;
        InstanceBinding? existing = null;
        try
        {
            def = SharedParameterElement.Lookup(doc, guid)?.GetDefinition();
            if (def != null)
            {
                var it = doc.ParameterBindings.ForwardIterator();
                it.Reset();
                while (it.MoveNext())
                {
                    if (it.Key is InternalDefinition idf && idf.Id == ((InternalDefinition)def).Id
                        && it.Current is InstanceBinding ib)
                    {
                        existing = ib;
                        break;
                    }
                }
            }
        }
        catch { def = null; existing = null; }

        if (def == null)
        {
            def = ExternalDefinitionFor(app, name, guid, dataType, description, out string? fileErr);
            if (def == null) return fileErr ?? $"Could not obtain the shared parameter \"{name}\".";
        }

        var cat = doc.Settings.Categories.get_Item(category);
        if (cat == null) return $"The {category} category is missing from this project.";

        var cats = app.Create.NewCategorySet();
        if (existing != null)
        {
            foreach (Category c in existing.Categories)
            {
                if (c.Id == cat.Id) return null;   // already bound here
                cats.Insert(c);
            }
        }
        cats.Insert(cat);

        var binding = app.Create.NewInstanceBinding(cats);
        bool ok = existing != null
            ? doc.ParameterBindings.ReInsert(def, binding, group)
            : doc.ParameterBindings.Insert(def, binding, group);
        return ok ? null : $"Revit refused to bind \"{name}\" to {cat.Name}.";
    }

    private static ExternalDefinition? ExternalDefinitionFor(
        Autodesk.Revit.ApplicationServices.Application app, string name, Guid guid,
        ForgeTypeId dataType, string description, out string? error)
    {
        error = null;
        string original = app.SharedParametersFilename;
        try
        {
            string path = OwnFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) File.WriteAllText(path, string.Empty);

            app.SharedParametersFilename = path;
            var file = app.OpenSharedParameterFile();
            if (file == null)
            {
                error = $"Revit could not open the shared parameter file {path}.";
                return null;
            }

            foreach (DefinitionGroup g in file.Groups)
            {
                foreach (Definition d in g.Definitions)
                {
                    if (d is ExternalDefinition ed && ed.GUID == guid) return ed;
                }
            }

            var group = file.Groups.get_Item(GroupName) ?? file.Groups.Create(GroupName);
            var opts = new ExternalDefinitionCreationOptions(name, dataType)
            {
                GUID           = guid,
                UserModifiable = true,
                Visible        = true,
                Description    = description,
            };
            var created = group.Definitions.Create(opts) as ExternalDefinition;
            if (created == null) error = $"Revit did not create \"{name}\" in {path}.";
            return created;
        }
        catch (Exception ex)
        {
            error = $"Shared parameter \"{name}\": {ex.Message}";
            return null;
        }
        finally
        {
            try { app.SharedParametersFilename = original; } catch { /* keep ours */ }
        }
    }

}
