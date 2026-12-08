// =============================================================================
// CTR.App — Keynote Parameters + Tag Family
// =============================================================================
// The CT-R keynote system stores keys on the MODEL ELEMENT (not in any family
// and not in Revit's keynote table): one project-bound shared instance
// parameter, Key.Tag, holds every keynote on the element as a sorted list
// ("01.14.12, 05.52.01" or one per line — see KeynoteLayout). A Multi-
// Category Tag family whose label reads Key.Tag displays it with a native
// leader. Two more shared parameters live only on the generated keynote ROW
// family that feeds the per-sheet schedules (see KeynoteScheduleBuilder):
// Key.Define (description) and Key.Sheet (sheet number filter).
//
// All three are looked up by NAME in the project first (SharedParameterElement
// — works on machines whose active shared parameter file differs), then in
// the active shared parameter file. Key.Sheet can be created in that file on
// demand (same group as Key.Tag).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.App.Keynotes;

/// <summary>Resolved keynote parameter identities for one document.</summary>
public sealed class KeynoteParamSet
{
    public Guid? TagGuid;
    public Guid? DefineGuid;
    public Guid? SheetGuid;

    /// <summary>Definitions from the active shared parameter file (null when
    /// the file is unavailable or lacks them).</summary>
    public ExternalDefinition? TagDef;
    public ExternalDefinition? DefineDef;
    public ExternalDefinition? SheetDef;

    public string? SharedFilePath;

    public bool HasTag => TagGuid != null || TagDef != null;
}

public static class KeynoteParameters
{
    public const string TagParam    = "Key.Tag";
    public const string DefineParam = "Key.Define";
    public const string SheetParam  = "Key.Sheet";

    /// <summary>Group created in the shared parameter file when Key.Tag's own
    /// group can't be found (e.g. the file has Key.Tag under a different name).</summary>
    public const string FallbackGroupName = "CTR Keynotes";

    // -------------------------------------------------------------------------
    // Resolution
    // -------------------------------------------------------------------------

    public static KeynoteParamSet Resolve(Document doc)
    {
        var set = new KeynoteParamSet();

        // 1. Project-level shared parameter elements (present once bound or
        //    once a family carrying them is loaded).
        try
        {
            foreach (SharedParameterElement spe in new FilteredElementCollector(doc)
                         .OfClass(typeof(SharedParameterElement)))
            {
                string name = spe.Name;
                if (Is(name, TagParam))    set.TagGuid    ??= spe.GuidValue;
                if (Is(name, DefineParam)) set.DefineGuid ??= spe.GuidValue;
                if (Is(name, SheetParam))  set.SheetGuid  ??= spe.GuidValue;
            }
        }
        catch { /* read-only inspection; ignore */ }

        // 2. Active shared parameter file.
        try
        {
            var app = doc.Application;
            set.SharedFilePath = app.SharedParametersFilename;
            var file = app.OpenSharedParameterFile();
            if (file != null)
            {
                foreach (DefinitionGroup g in file.Groups)
                foreach (Definition d in g.Definitions)
                {
                    if (d is not ExternalDefinition ed) continue;
                    if (Is(ed.Name, TagParam))    { set.TagDef    ??= ed; set.TagGuid    ??= ed.GUID; }
                    if (Is(ed.Name, DefineParam)) { set.DefineDef ??= ed; set.DefineGuid ??= ed.GUID; }
                    if (Is(ed.Name, SheetParam))  { set.SheetDef  ??= ed; set.SheetGuid  ??= ed.GUID; }
                }
            }
        }
        catch { /* no file / unreachable share → project lookup only */ }

        return set;
    }

    /// <summary>
    /// Name match that ignores case AND punctuation: the office file was
    /// found to hold "Key,Tag" (comma) for what everything else calls
    /// "Key.Tag" — the GUID is what binds, so a separator typo mustn't hide
    /// the definition. "Key.Tag" ≡ "Key,Tag" ≡ "Key_Tag" ≡ "KeyTag".
    /// </summary>
    private static bool Is(string? a, string b) => Canon(a) == Canon(b);

    private static string Canon(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new System.Text.StringBuilder(s!.Length);
        foreach (char ch in s) if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    // -------------------------------------------------------------------------
    // Element access
    // -------------------------------------------------------------------------

    public static Parameter? TagParameter(Element e, KeynoteParamSet p)    => Param(e, p.TagGuid, TagParam);
    public static Parameter? DefineParameter(Element e, KeynoteParamSet p) => Param(e, p.DefineGuid, DefineParam);
    public static Parameter? SheetParameter(Element e, KeynoteParamSet p)  => Param(e, p.SheetGuid, SheetParam);

    private static Parameter? Param(Element e, Guid? guid, string name)
    {
        try
        {
            if (guid != null)
            {
                var q = e.get_Parameter(guid.Value);
                if (q != null) return q;
            }
            var byName = e.LookupParameter(name);
            if (byName != null) return byName;
            // Punctuation-tolerant fallback (see Is()).
            foreach (Parameter p in e.Parameters)
                if (Is(p.Definition?.Name, name)) return p;
            return null;
        }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Binding
    // -------------------------------------------------------------------------

    /// <summary>
    /// Bind Key.Tag as an INSTANCE parameter to every model category that
    /// accepts bound parameters, adding any categories a previous binding
    /// missed. Must run inside an open transaction. Returns null on success,
    /// else a user-facing error.
    /// </summary>
    public static string? EnsureTagBinding(Document doc, KeynoteParamSet p)
    {
        // Prefer the project's own definition (already bound somewhere) so we
        // extend that binding instead of trying to add a second one.
        Definition? def = null;
        InstanceBinding? existing = null;
        try
        {
            var it = doc.ParameterBindings.ForwardIterator();
            it.Reset();
            while (it.MoveNext())
            {
                if (it.Key is not InternalDefinition idf || !Is(idf.Name, TagParam)) continue;
                if (it.Current is InstanceBinding ib) { def = idf; existing = ib; }
                break;
            }
        }
        catch { /* fall through */ }

        if (def == null && p.TagGuid != null)
        {
            try { def = SharedParameterElement.Lookup(doc, p.TagGuid.Value)?.GetDefinition(); }
            catch { /* ignore */ }
        }
        def ??= p.TagDef;
        if (def == null)
        {
            return $"The shared parameter \"{TagParam}\" was not found in this project or in the "
                 + $"shared parameter file ({p.SharedFilePath ?? "none set"}).\n\n"
                 + "Add Key.Tag (Multiline Text) to the office shared parameter file, or point "
                 + "Revit at that file (Manage → Shared Parameters).";
        }

        var app  = doc.Application;
        var cats = app.Create.NewCategorySet();
        bool changed = false;

        if (existing != null)
        {
            foreach (Category c in existing.Categories) cats.Insert(c);
        }

        foreach (Category c in doc.Settings.Categories)
        {
            try
            {
                if (c.CategoryType != CategoryType.Model || !c.AllowsBoundParameters) continue;
                if (cats.Contains(c)) continue;
                cats.Insert(c);
                changed = true;
            }
            catch
            {
                // A category that throws on inspection can't be bound; skip it.
            }
        }

        if (existing != null && !changed) return null;
        if (cats.IsEmpty) return "No model categories accept bound parameters in this project.";

        var binding = app.Create.NewInstanceBinding(cats);
        bool ok = existing != null
            ? doc.ParameterBindings.ReInsert(def, binding, GroupTypeId.IdentityData)
            : doc.ParameterBindings.Insert(def, binding, GroupTypeId.IdentityData);

        return ok ? null : $"Revit refused to bind \"{TagParam}\" to the model categories.";
    }

    // -------------------------------------------------------------------------
    // Shared parameter file maintenance
    // -------------------------------------------------------------------------

    /// <summary>
    /// Make sure <paramref name="name"/> exists in the active shared parameter
    /// file, creating it (Text) in Key.Tag's group when missing. Returns null
    /// on success (with the definition), else an error.
    /// </summary>
    public static string? EnsureSharedDefinition(Document doc, string name, ForgeTypeId dataType,
                                                 string description, out ExternalDefinition? def)
    {
        def = null;
        DefinitionFile? file = null;
        try { file = doc.Application.OpenSharedParameterFile(); }
        catch { /* handled below */ }
        if (file == null)
            return "No shared parameter file is set in Revit (Manage → Shared Parameters), so "
                 + $"\"{name}\" can't be added.";

        DefinitionGroup? tagGroup = null;
        foreach (DefinitionGroup g in file.Groups)
        {
            foreach (Definition d in g.Definitions)
            {
                if (d is not ExternalDefinition ed) continue;
                if (Is(ed.Name, name)) { def = ed; return null; }
                if (Is(ed.Name, TagParam)) tagGroup = g;
            }
        }

        try
        {
            var group = tagGroup
                     ?? file.Groups.get_Item(FallbackGroupName)
                     ?? file.Groups.get_Item(CTR.Core.Compat.LegacyNames.KeynoteParameterGroup)
                     ?? file.Groups.Create(FallbackGroupName);
            var opts = new ExternalDefinitionCreationOptions(name, dataType)
            {
                UserModifiable = true,
                Visible        = true,
                Description    = description,
            };
            def = group.Definitions.Create(opts) as ExternalDefinition;
            return def == null ? $"Revit did not create \"{name}\" in the shared parameter file." : null;
        }
        catch (Exception ex)
        {
            return $"Could not add \"{name}\" to the shared parameter file:\n{ex.Message}";
        }
    }
}

/// <summary>Keynote tag family resolution + lookups.</summary>
public static class KeynoteTags
{
    /// <summary>The office keynote tag family (Multi-Category Tag, label = Key.Tag).</summary>
    public const string OfficeTagFamily = "Tag_Keynote";

    /// <summary>Every loaded Multi-Category Tag type as (family, type, id),
    /// ordered by family then type — the Settings dropdown's source.</summary>
    public static List<(string Family, string Type, ElementId Id)> ListTagSymbols(Document doc)
    {
        var list = new List<(string, string, ElementId)>();
        try
        {
            foreach (FamilySymbol s in new FilteredElementCollector(doc)
                         .OfCategory(BuiltInCategory.OST_MultiCategoryTags)
                         .OfClass(typeof(FamilySymbol)))
            {
                list.Add((s.Family?.Name ?? string.Empty, s.Name, s.Id));
            }
        }
        catch { /* empty */ }
        list.Sort((a, b) =>
        {
            int c = string.Compare(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    /// <summary>
    /// The tag type to place: the configured family/type, else the first
    /// multi-category tag family whose name contains "keynote". Null (with
    /// <paramref name="error"/>) when nothing suitable is loaded.
    /// </summary>
    public static FamilySymbol? ResolveSymbol(Document doc, KeynoteSettings settings, out string? error)
    {
        error = null;
        var all = ListTagSymbols(doc);
        if (all.Count == 0)
        {
            error = "No Multi-Category Tag family is loaded. Load the office keynote tag family "
                  + "(a Multi-Category Tag whose label reads Key.Tag) and try again.";
            return null;
        }

        IEnumerable<(string Family, string Type, ElementId Id)> candidates = all;
        if (!string.IsNullOrWhiteSpace(settings.TagFamily))
        {
            var inFamily = all.Where(t => string.Equals(t.Family, settings.TagFamily, StringComparison.OrdinalIgnoreCase)).ToList();
            if (inFamily.Count == 0)
            {
                error = $"The keynote tag family \"{settings.TagFamily}\" (Settings → Keynotes) is not loaded in this project.";
                return null;
            }
            candidates = inFamily;
            if (!string.IsNullOrWhiteSpace(settings.TagType))
            {
                var exact = inFamily.Where(t => string.Equals(t.Type, settings.TagType, StringComparison.OrdinalIgnoreCase)).ToList();
                if (exact.Count > 0) candidates = exact;
            }
        }
        else
        {
            // The office family is "Tag_Keynote"; fall back to anything named *keynote*.
            var named = all.Where(t => string.Equals(t.Family, OfficeTagFamily, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 0)
                named = all.Where(t => t.Family.IndexOf("keynote", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (named.Count == 0)
            {
                error = "No loaded Multi-Category Tag family has \"keynote\" in its name, and none is "
                      + "chosen in Settings → Keynotes. Pick the keynote tag family there.";
                return null;
            }
            candidates = named;
        }

        var pick = candidates.First();
        return doc.GetElement(pick.Id) as FamilySymbol;
    }

    public static bool IsKeynoteTag(Document doc, IndependentTag tag, ElementId familyId)
    {
        try
        {
            return doc.GetElement(tag.GetTypeId()) is FamilySymbol fs && fs.Family?.Id == familyId;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Keynote tags (of <paramref name="familyId"/>) visible in a view.</summary>
    public static List<IndependentTag> TagsInView(Document doc, ElementId viewId, ElementId familyId)
    {
        var list = new List<IndependentTag>();
        try
        {
            foreach (IndependentTag t in new FilteredElementCollector(doc, viewId).OfClass(typeof(IndependentTag)))
                if (IsKeynoteTag(doc, t, familyId)) list.Add(t);
        }
        catch { /* view can't be collected (e.g. sheet-less schedule) */ }
        return list;
    }

    /// <summary>The keynote tag already attached to <paramref name="hostId"/>
    /// in <paramref name="view"/>, if any.</summary>
    public static IndependentTag? FindTagFor(Document doc, View view, ElementId hostId, ElementId familyId)
    {
        foreach (var t in TagsInView(doc, view.Id, familyId))
        {
            try
            {
                if (t.GetTaggedLocalElementIds().Contains(hostId)) return t;
            }
            catch { /* skip */ }
        }
        return null;
    }

    /// <summary>Every keynote tag (of <paramref name="familyId"/>) pointing at
    /// <paramref name="hostId"/>, across ALL views — keys live on the element,
    /// but each view showing them carries its own tag.</summary>
    public static List<IndependentTag> TagsFor(Document doc, ElementId hostId, ElementId familyId)
    {
        var list = new List<IndependentTag>();
        try
        {
            foreach (IndependentTag t in new FilteredElementCollector(doc).OfClass(typeof(IndependentTag)))
            {
                if (!IsKeynoteTag(doc, t, familyId)) continue;
                try
                {
                    if (t.GetTaggedLocalElementIds().Contains(hostId)) list.Add(t);
                }
                catch { /* orphaned */ }
            }
        }
        catch { /* empty */ }
        return list;
    }

    /// <summary>The local element a keynote tag points at (null for orphaned /
    /// linked-element tags).</summary>
    public static Element? HostOf(Document doc, IndependentTag tag)
    {
        try
        {
            foreach (var id in tag.GetTaggedLocalElementIds())
            {
                var e = doc.GetElement(id);
                if (e != null) return e;
            }
        }
        catch { /* orphaned */ }
        return null;
    }
}
