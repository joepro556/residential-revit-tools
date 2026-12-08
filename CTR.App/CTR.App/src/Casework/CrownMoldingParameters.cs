// =============================================================================
// CTR.App — Crown Molding parameters
// =============================================================================
// A DirectShape has no material or elevation of its own, so the crown gets two
// shared INSTANCE parameters bound to the Casework category:
//
//   Crown.Material   (Material)  — face material of the swept solid
//   Crown.Elevation  (Length)    — height of the profile origin above the level
//
// Editing either in the Properties palette makes CrownMoldingUpdater rebuild
// or move the crown, so the element behaves like a normal Revit element.
//
// The definitions carry FIXED GUIDs (so schedules/tags match across projects
// and machines) and live in the add-in's OWN shared parameter file under
// %APPDATA%\CTR\Revit — the office file is never touched. Revit's
// SharedParametersFilename is swapped to that file only for the duration of
// the lookup and restored afterwards.
// =============================================================================

using System;
using System.IO;
using Autodesk.Revit.DB;

namespace CTR.App.Casework;

public static class CrownMoldingParameters
{
    public const string MaterialName  = "Crown.Material";
    public const string ElevationName = "Crown.Elevation";

    /// <summary>NEVER change: identity of the shared parameters across projects.</summary>
    public static readonly Guid MaterialGuid  = new("6b0d3e1a-7c52-4f7e-9a1d-2f4c8e5b7a10");
    public static readonly Guid ElevationGuid = new("6b0d3e1a-7c52-4f7e-9a1d-2f4c8e5b7a11");

    private const string GroupName = "CTR";

    private static string OwnFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "CTR_SharedParameters.txt");

    /// <summary>
    /// Bind both parameters to Casework as instance parameters (idempotent;
    /// an existing binding that lacks Casework is extended). Must run inside
    /// an open transaction. Returns null on success, else a user-facing error.
    /// </summary>
    public static string? EnsureBindings(Document doc)
    {
        string? err = EnsureBinding(doc, ElevationName, ElevationGuid, SpecTypeId.Length,
                                    GroupTypeId.Geometry, "Height of the crown molding profile origin above the level.");
        if (err != null) return err;
        return EnsureBinding(doc, MaterialName, MaterialGuid, SpecTypeId.Reference.Material,
                             GroupTypeId.Materials, "Material of the crown molding.");
    }

    private static string? EnsureBinding(Document doc, string name, Guid guid, ForgeTypeId dataType,
                                         ForgeTypeId group, string description)
    {
        var app = doc.Application;

        // Already in the project (bound somewhere)? Extend that binding.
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

        var casework = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Casework);
        if (casework == null) return "The Casework category is missing from this project.";

        var cats = app.Create.NewCategorySet();
        if (existing != null)
        {
            foreach (Category c in existing.Categories)
            {
                if (c.Id == casework.Id) return null;   // already bound to Casework
                cats.Insert(c);
            }
        }
        cats.Insert(casework);

        var binding = app.Create.NewInstanceBinding(cats);
        bool ok = existing != null
            ? doc.ParameterBindings.ReInsert(def, binding, group)
            : doc.ParameterBindings.Insert(def, binding, group);
        return ok ? null : $"Revit refused to bind \"{name}\" to Casework.";
    }

    /// <summary>
    /// The definition from the add-in's own shared parameter file, created
    /// with the fixed GUID when missing. Swaps and restores Revit's shared
    /// parameter file setting.
    /// </summary>
    internal static ExternalDefinition? ExternalDefinitionFor(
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

    // -------------------------------------------------------------------------
    // Element access
    // -------------------------------------------------------------------------

    public static Parameter? Material (Element el) => el.get_Parameter(MaterialGuid);
    public static Parameter? Elevation(Element el) => el.get_Parameter(ElevationGuid);
}
