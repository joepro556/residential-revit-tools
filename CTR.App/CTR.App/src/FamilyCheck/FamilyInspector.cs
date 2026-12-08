// =============================================================================
// CTR.App — Family Check: inspector (Revit → snapshot)
// =============================================================================
// Reads one family document into a FamilySnapshot. Read-only: no transaction
// is needed for anything here (FamilyManager, reference planes, dimensions,
// nested instances and their parameter associations, forms, types and the
// family settings are all readable as they are). Every section is wrapped so
// one unreadable element becomes a note, never a failed check.
//
// Facts this relies on (2025 API):
//  - Family settings live on Document.OwnerFamily (FAMILY_WORK_PLANE_BASED,
//    FAMILY_ALWAYS_VERTICAL, FAMILY_SHARED, ROOM_CALCULATION_POINT,
//    FAMILY_ALLOW_CUT_WITH_VOIDS, FAMILY_CAN_HOST_REBAR, …).
//  - A reference plane's Is Reference is ELEM_REFERENCE_NAME (an enumerated
//    integer; AsValueString gives the label), Defines Origin is
//    DATUM_PLANE_DEFINES_ORIGIN.
//  - Dimension.FamilyLabel is the labelling family parameter; alignment locks
//    are Dimension elements in the Constraints category, and their References
//    say what they hold together.
//  - FamilyManager.GetAssociatedFamilyParameter(parameter) answers "which host
//    parameter drives this nested instance / symbol / form parameter".
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.FamilyCheck;

public static class FamilyInspector
{
    /// <summary>Family Category and Parameters settings, by their dialog label.</summary>
    private static readonly (string Label, BuiltInParameter Bip)[] SettingParams =
    {
        ("Work Plane-Based",                BuiltInParameter.FAMILY_WORK_PLANE_BASED),
        ("Always vertical",                 BuiltInParameter.FAMILY_ALWAYS_VERTICAL),
        ("Cut with Voids When Loaded",      BuiltInParameter.FAMILY_ALLOW_CUT_WITH_VOIDS),
        ("Shared",                          BuiltInParameter.FAMILY_SHARED),
        ("Room Calculation Point",          BuiltInParameter.ROOM_CALCULATION_POINT),
        ("Can host rebar",                  BuiltInParameter.FAMILY_CAN_HOST_REBAR),
        ("Maintain Annotation Orientation", BuiltInParameter.FAMILY_ELECTRICAL_MAINTAIN_ANNOTATION_ORIENTATION),
    };

    /// <summary>Built-in identity parameters, by their Family Types label.</summary>
    private static readonly (string Label, BuiltInParameter Bip)[] IdentityParams =
    {
        ("Description",      BuiltInParameter.ALL_MODEL_DESCRIPTION),
        ("Manufacturer",     BuiltInParameter.ALL_MODEL_MANUFACTURER),
        ("Model",            BuiltInParameter.ALL_MODEL_MODEL),
        ("URL",              BuiltInParameter.ALL_MODEL_URL),
        ("Type Comments",    BuiltInParameter.ALL_MODEL_TYPE_COMMENTS),
        ("Keynote",          BuiltInParameter.KEYNOTE_PARAM),
        ("Assembly Code",    BuiltInParameter.UNIFORMAT_CODE),
        ("OmniClass Number", BuiltInParameter.OMNICLASS_CODE),
    };

    public static FamilySnapshot Read(Document doc)
    {
        if (!doc.IsFamilyDocument)
            throw new InvalidOperationException("Family Check reads family documents only.");

        var snap = new FamilySnapshot
        {
            FamilyName = FamilyNameOf(doc),
            FilePath   = SafePath(doc),
        };
        var fm = doc.FamilyManager;

        ReadFamilySettings(doc, fm, snap);
        ReadParameters(fm, snap);
        var planeById = ReadReferencePlanes(doc, snap);
        ReadDimensions(doc, snap, planeById);
        ReadNested(doc, fm, snap);
        ReadForms(doc, fm, snap);
        ReadTypes(fm, snap);
        return snap;
    }

    // -------------------------------------------------------------------------
    // Family settings
    // -------------------------------------------------------------------------

    private static void ReadFamilySettings(Document doc, FamilyManager fm, FamilySnapshot snap)
    {
        Family? family = null;
        try { family = doc.OwnerFamily; } catch { }

        try { snap.Category = family?.FamilyCategory?.Name ?? string.Empty; }
        catch { snap.Notes.Add("The family category could not be read."); }

        try { snap.PlacementType = family?.FamilyPlacementType.ToString() ?? string.Empty; }
        catch { snap.Notes.Add("The family placement type could not be read."); }

        foreach (var (label, bip) in SettingParams)
        {
            string? text = null;
            try
            {
                var p = family?.get_Parameter(bip);
                if (p != null) text = ParamText(p);
            }
            catch { text = null; }

            if (text == null)
            {
                // Some settings surface as built-in family parameters instead.
                try
                {
                    var fp = FindBuiltIn(fm, bip);
                    if (fp != null) text = ValueText(fm.CurrentType, fp);
                }
                catch { text = null; }
            }

            if (text != null) snap.Settings[label] = text;
        }
    }

    // -------------------------------------------------------------------------
    // Parameters
    // -------------------------------------------------------------------------

    private static void ReadParameters(FamilyManager fm, FamilySnapshot snap)
    {
        FamilyType? current = null;
        try { current = fm.CurrentType; } catch { }

        foreach (FamilyParameter fp in fm.Parameters)
        {
            try
            {
                var p = Describe(fp, current);
                snap.Parameters.Add(p);

                if (p.IsBuiltIn && fp.Definition is InternalDefinition idef)
                {
                    foreach (var (label, bip) in IdentityParams)
                    {
                        if (idef.BuiltInParameter == bip)
                        {
                            snap.Identity[label] = p.ValueText;
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                string name;
                try { name = fp.Definition.Name; } catch { name = "?"; }
                snap.Notes.Add($"Parameter \"{name}\" could not be read: {ex.Message}");
            }
        }

        snap.Parameters.Sort((a, b) =>
        {
            int c = a.IsInstance.CompareTo(b.IsInstance);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static ParameterSnapshot Describe(FamilyParameter fp, FamilyType? current)
    {
        var def = fp.Definition;
        ForgeTypeId? dataType = null;
        try { dataType = def.GetDataType(); } catch { }
        ForgeTypeId? group = null;
        try { group = def.GetGroupTypeId(); } catch { }

        bool isShared = false; Guid guid = Guid.Empty;
        try { isShared = fp.IsShared; if (isShared) guid = fp.GUID; } catch { isShared = false; }

        bool builtIn = false;
        try { builtIn = def is InternalDefinition idef && idef.BuiltInParameter != BuiltInParameter.INVALID; } catch { }

        string? formula = null;
        try { formula = fp.Formula; } catch { }

        bool reporting = false;
        try { reporting = fp.IsReporting; } catch { }

        bool familyType = false;
        try { familyType = dataType != null && Category.IsBuiltInCategory(dataType); } catch { }

        return new ParameterSnapshot
        {
            Name              = def.Name,
            IsShared          = isShared,
            Guid              = guid,
            DataTypeId        = dataType?.TypeId ?? string.Empty,
            DataTypeLabel     = SpecLabel(dataType),
            GroupId           = group?.TypeId ?? string.Empty,
            GroupLabel        = GroupLabel(group),
            IsInstance        = fp.IsInstance,
            Formula           = string.IsNullOrWhiteSpace(formula) ? null : formula,
            IsReporting       = reporting,
            IsBuiltIn         = builtIn,
            Storage           = fp.StorageType.ToString(),
            ValueText         = ValueText(current, fp),
            IsFamilyTypeParam = familyType,
        };
    }

    /// <summary>The label the Family Editor shows for a data type ("Length", "Material", "Yes/No"…).</summary>
    public static string SpecLabel(ForgeTypeId? id)
    {
        if (id == null) return string.Empty;
        try { if (id.Empty()) return string.Empty; } catch { }
        try
        {
            string label = LabelUtils.GetLabelForSpec(id);
            if (!string.IsNullOrWhiteSpace(label)) return label;
        }
        catch { }
        try
        {
            if (Category.IsBuiltInCategory(id))
            {
                string label = LabelUtils.GetLabelFor(Category.GetBuiltInCategory(id));
                if (!string.IsNullOrWhiteSpace(label)) return "Family Type: " + label;
            }
        }
        catch { }
        return Tidy(id.TypeId);
    }

    public static string GroupLabel(ForgeTypeId? id)
    {
        if (id == null) return string.Empty;
        try
        {
            string label = LabelUtils.GetLabelForGroup(id);
            if (!string.IsNullOrWhiteSpace(label)) return label;
        }
        catch { }
        return Tidy(id.TypeId);
    }

    /// <summary>"autodesk.spec.reference:material-2.0.0" → "Material".</summary>
    private static string Tidy(string typeId)
    {
        if (string.IsNullOrEmpty(typeId)) return string.Empty;
        string s = typeId;
        int colon = s.LastIndexOf(':');
        if (colon >= 0) s = s[(colon + 1)..];
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        s = s.Replace('.', ' ');
        return s.Length == 0 ? typeId : char.ToUpperInvariant(s[0]) + s[1..];
    }

    private static string ValueText(FamilyType? current, FamilyParameter fp)
    {
        if (current == null) return string.Empty;
        try
        {
            if (!current.HasValue(fp)) return string.Empty;
            switch (fp.StorageType)
            {
                case StorageType.Double:
                    return current.AsValueString(fp) ?? current.AsDouble(fp)?.ToString() ?? string.Empty;
                case StorageType.Integer:
                    return current.AsValueString(fp) ?? current.AsInteger(fp)?.ToString() ?? string.Empty;
                case StorageType.String:
                    return current.AsString(fp) ?? string.Empty;
                case StorageType.ElementId:
                    return current.AsValueString(fp) ?? string.Empty;
            }
        }
        catch { }
        return string.Empty;
    }

    private static string? ParamText(Parameter p)
    {
        try
        {
            switch (p.StorageType)
            {
                case StorageType.Integer:
                {
                    string? s = p.AsValueString();
                    if (!string.IsNullOrEmpty(s)) return s;
                    bool yesNo = false;
                    try { yesNo = p.Definition.GetDataType() == SpecTypeId.Boolean.YesNo; } catch { }
                    int i = p.AsInteger();
                    return yesNo ? (i == 1 ? "Yes" : "No") : i.ToString();
                }
                case StorageType.Double:
                    return p.AsValueString() ?? p.AsDouble().ToString("0.####");
                case StorageType.String:
                    return p.AsString() ?? string.Empty;
                case StorageType.ElementId:
                    return p.AsValueString() ?? string.Empty;
            }
        }
        catch { }
        return null;
    }

    private static FamilyParameter? FindBuiltIn(FamilyManager fm, BuiltInParameter bip)
    {
        foreach (FamilyParameter fp in fm.Parameters)
        {
            try
            {
                if (fp.Definition is InternalDefinition idef && idef.BuiltInParameter == bip) return fp;
            }
            catch { }
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // Reference planes + levels
    // -------------------------------------------------------------------------

    private static readonly string[] IsReferenceLabels =
    {
        "Not a Reference", "Strong Reference", "Weak Reference", "Left", "Center (Left/Right)",
        "Right", "Front", "Center (Front/Back)", "Back", "Bottom", "Center (Elevation)", "Top",
    };

    private static Dictionary<ElementId, ReferencePlaneSnapshot> ReadReferencePlanes(Document doc, FamilySnapshot snap)
    {
        var byId = new Dictionary<ElementId, ReferencePlaneSnapshot>();

        foreach (var rp in new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>())
        {
            try
            {
                string name = PlaneName(rp);
                if (name.Length == 0)
                {
                    snap.UnnamedReferencePlanes++;
                    continue;
                }

                var s = new ReferencePlaneSnapshot
                {
                    Name          = name,
                    IsReference   = IsReferenceLabel(rp),
                    DefinesOrigin = DefinesOrigin(rp),
                    Axis          = AxisOf(rp),
                };
                snap.ReferencePlanes.Add(s);
                byId[rp.Id] = s;
            }
            catch (Exception ex)
            {
                snap.Notes.Add($"Reference plane #{rp.Id.Value} could not be read: {ex.Message}");
            }
        }

        // Levels take part in dimensions (heights run from Ref. Level); they are
        // addressed as "Level: <name>" and never become reference plane rules.
        foreach (var lv in new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>())
        {
            try
            {
                var s = new ReferencePlaneSnapshot
                {
                    Name    = LevelName(lv),
                    Axis    = "Z",
                    IsLevel = true,
                };
                snap.ReferencePlanes.Add(s);
                byId[lv.Id] = s;
            }
            catch { }
        }

        return byId;
    }

    private static string PlaneName(ReferencePlane rp)
    {
        string name;
        try { name = rp.Name ?? string.Empty; } catch { name = string.Empty; }
        name = name.Trim();
        return string.Equals(name, "Reference Plane", StringComparison.OrdinalIgnoreCase) ? string.Empty : name;
    }

    private static string LevelName(Level lv) => "Level: " + lv.Name;

    private static string IsReferenceLabel(ReferencePlane rp)
    {
        try
        {
            var p = rp.get_Parameter(BuiltInParameter.ELEM_REFERENCE_NAME);
            if (p == null) return string.Empty;
            string? s = p.AsValueString();
            if (!string.IsNullOrWhiteSpace(s)) return s!;
            int i = p.AsInteger();
            return i >= 0 && i < IsReferenceLabels.Length ? IsReferenceLabels[i] : i.ToString();
        }
        catch { return string.Empty; }
    }

    private static bool DefinesOrigin(ReferencePlane rp)
    {
        try { return rp.get_Parameter(BuiltInParameter.DATUM_PLANE_DEFINES_ORIGIN)?.AsInteger() == 1; }
        catch { return false; }
    }

    private static string AxisOf(ReferencePlane rp)
    {
        try
        {
            var n = rp.Normal;
            if (Math.Abs(n.X) > 0.9) return "X";
            if (Math.Abs(n.Y) > 0.9) return "Y";
            if (Math.Abs(n.Z) > 0.9) return "Z";
        }
        catch { }
        return string.Empty;
    }

    // -------------------------------------------------------------------------
    // Dimensions + constraints
    // -------------------------------------------------------------------------

    private static void ReadDimensions(Document doc, FamilySnapshot snap, Dictionary<ElementId, ReferencePlaneSnapshot> planeById)
    {
        foreach (var dim in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
        {
            var d = new DimensionSnapshot();
            try
            {
                try { d.IsConstraint = dim.Category?.BuiltInCategory == BuiltInCategory.OST_Constraints; } catch { }
                try { d.Label = dim.FamilyLabel?.Definition?.Name; } catch { }
                try { d.IsLocked = dim.IsLocked; } catch { }
                try { d.Segments = dim.NumberOfSegments; } catch { }
                try { d.EqualSegments = dim.AreSegmentsEqual; } catch { }

                var refs = dim.References;
                if (refs != null)
                {
                    foreach (Reference r in refs)
                    {
                        Element? el = null;
                        try { el = doc.GetElement(r); } catch { }
                        d.References.Add(DescribeReference(el));
                        if (d.IsConstraint && el != null && planeById.TryGetValue(el.Id, out var ps))
                            ps.LockCount++;
                    }
                }
                snap.Dimensions.Add(d);
            }
            catch (Exception ex)
            {
                snap.Notes.Add($"Dimension #{dim.Id.Value} could not be read: {ex.Message}");
            }
        }
    }

    private static string DescribeReference(Element? el)
    {
        switch (el)
        {
            case null:            return "?";
            case ReferencePlane rp:
            {
                string name = PlaneName(rp);
                return name.Length > 0 ? name : "(unnamed plane)";
            }
            case Level lv:        return LevelName(lv);
            case FamilyInstance fi:
            {
                string fam;
                try { fam = fi.Symbol?.Family?.Name ?? "?"; } catch { fam = "?"; }
                return "Nested: " + fam;
            }
            case GenericForm gf:  return "Geometry: " + gf.GetType().Name;
            default:
            {
                string cat;
                try { cat = el.Category?.Name ?? el.GetType().Name; } catch { cat = el.GetType().Name; }
                return cat;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Nested families + parameter links
    // -------------------------------------------------------------------------

    private static void ReadNested(Document doc, FamilyManager fm, FamilySnapshot snap)
    {
        var byFamily = new Dictionary<ElementId, NestedFamilySnapshot>();
        ElementId? ownerId = null;
        try { ownerId = doc.OwnerFamily?.Id; } catch { }

        foreach (var fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
        {
            try
            {
                var fam = fi.Symbol?.Family;
                if (fam == null) continue;
                if (!byFamily.TryGetValue(fam.Id, out var nf))
                {
                    nf = NewNested(fam);
                    byFamily[fam.Id] = nf;
                    snap.NestedFamilies.Add(nf);
                }
                nf.InstanceCount++;
                CollectLinks(fm, fi.Parameters, isType: false, nf);
                try { CollectLinks(fm, fi.Symbol.Parameters, isType: true, nf); } catch { }
            }
            catch (Exception ex)
            {
                snap.Notes.Add($"Nested instance #{fi.Id.Value} could not be read: {ex.Message}");
            }
        }

        // Loaded but never placed.
        foreach (var fam in new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>())
        {
            try
            {
                if (ownerId != null && fam.Id == ownerId) continue;
                if (byFamily.ContainsKey(fam.Id)) continue;
                bool editable;
                try { editable = fam.IsEditable && !fam.IsInPlace; } catch { editable = false; }
                if (!editable) continue;
                var nf = NewNested(fam);
                byFamily[fam.Id] = nf;
                snap.NestedFamilies.Add(nf);
            }
            catch { }
        }

        snap.NestedFamilies.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static NestedFamilySnapshot NewNested(Family fam)
    {
        string cat;
        try { cat = fam.FamilyCategory?.Name ?? string.Empty; } catch { cat = string.Empty; }
        bool shared = false;
        try { shared = fam.get_Parameter(BuiltInParameter.FAMILY_SHARED)?.AsInteger() == 1; } catch { }
        return new NestedFamilySnapshot { Name = fam.Name, Category = cat, IsShared = shared };
    }

    private static void CollectLinks(FamilyManager fm, ParameterSet set, bool isType, NestedFamilySnapshot nf)
    {
        foreach (Parameter p in set)
        {
            FamilyParameter? host = null;
            try { host = fm.GetAssociatedFamilyParameter(p); } catch { continue; }
            if (host == null) continue;

            string nestedName, hostName;
            try { nestedName = p.Definition.Name; hostName = host.Definition.Name; } catch { continue; }

            bool dup = nf.Links.Any(l =>
                l.IsTypeParameter == isType
                && string.Equals(l.NestedParameter, nestedName, StringComparison.OrdinalIgnoreCase));
            if (dup) continue;

            nf.Links.Add(new ParameterLinkSnapshot
            {
                NestedParameter = nestedName,
                HostParameter   = hostName,
                IsTypeParameter = isType,
            });
        }
    }

    // -------------------------------------------------------------------------
    // Forms (solids / voids)
    // -------------------------------------------------------------------------

    private static void ReadForms(Document doc, FamilyManager fm, FamilySnapshot snap)
    {
        foreach (var gf in new FilteredElementCollector(doc).OfClass(typeof(GenericForm)).Cast<GenericForm>())
        {
            try
            {
                bool solid = true;
                try { solid = gf.IsSolid; } catch { }
                Category? sub = null;
                try { sub = gf.Subcategory; } catch { }
                var s = DescribeForm(fm, gf, gf.GetType().Name, solid, sub, snap.Category);
                try { s.Visibility = VisibilityText(gf.GetVisibility()); } catch { }
                snap.Solids.Add(s);
            }
            catch (Exception ex)
            {
                snap.Notes.Add($"Form #{gf.Id.Value} could not be read: {ex.Message}");
            }
        }

        foreach (var ff in new FilteredElementCollector(doc).OfClass(typeof(FreeFormElement)).Cast<FreeFormElement>())
        {
            try
            {
                Category? sub = null;
                try { sub = ff.Subcategory; } catch { }
                snap.Solids.Add(DescribeForm(fm, ff, "FreeForm", true, sub, snap.Category));
            }
            catch (Exception ex)
            {
                snap.Notes.Add($"Free-form element #{ff.Id.Value} could not be read: {ex.Message}");
            }
        }

        snap.Solids.Sort((a, b) => a.Id.CompareTo(b.Id));
    }

    private static SolidSnapshot DescribeForm(FamilyManager fm, Element form, string kind, bool solid,
                                              Category? sub, string familyCategory)
    {
        string? subName = null;
        try
        {
            subName = sub?.Name;
            if (subName != null && string.Equals(subName, familyCategory, StringComparison.OrdinalIgnoreCase))
                subName = null;
        }
        catch { subName = null; }

        string? materialParam = null; string materialName = string.Empty;
        try
        {
            var mp = form.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
            if (mp != null)
            {
                try { materialParam = fm.GetAssociatedFamilyParameter(mp)?.Definition.Name; } catch { }
                try { materialName = mp.AsValueString() ?? string.Empty; } catch { }
            }
        }
        catch { }

        return new SolidSnapshot
        {
            Kind              = kind,
            Id                = form.Id.Value,
            IsSolid           = solid,
            Subcategory       = subName,
            MaterialParameter = materialParam,
            MaterialName      = materialName,
        };
    }

    private static string VisibilityText(FamilyElementVisibility v)
    {
        var hidden = new List<string>();
        if (!v.IsShownInCoarse)    hidden.Add("coarse");
        if (!v.IsShownInMedium)    hidden.Add("medium");
        if (!v.IsShownInFine)      hidden.Add("fine");
        if (!v.IsShownInPlanRCPCut) hidden.Add("plan/RCP");
        if (!v.IsShownInFrontBack) hidden.Add("front/back");
        if (!v.IsShownInLeftRight) hidden.Add("left/right");
        if (!v.IsShownInTopBottom) hidden.Add("top/bottom");
        return hidden.Count == 0 ? "all" : "hidden in " + string.Join(", ", hidden);
    }

    // -------------------------------------------------------------------------
    // Types
    // -------------------------------------------------------------------------

    private static void ReadTypes(FamilyManager fm, FamilySnapshot snap)
    {
        try
        {
            foreach (FamilyType t in fm.Types)
            {
                string name;
                try { name = t.Name; } catch { continue; }
                if (!string.IsNullOrWhiteSpace(name)) snap.TypeNames.Add(name);
            }
        }
        catch (Exception ex)
        {
            snap.Notes.Add($"Family types could not be read: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // Names
    // -------------------------------------------------------------------------

    public static string FamilyNameOf(Document doc)
    {
        string title;
        try { title = doc.Title ?? string.Empty; } catch { title = string.Empty; }
        if (title.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase)) title = title[..^4];
        return title;
    }

    private static string SafePath(Document doc)
    {
        try { return doc.PathName ?? string.Empty; } catch { return string.Empty; }
    }
}
