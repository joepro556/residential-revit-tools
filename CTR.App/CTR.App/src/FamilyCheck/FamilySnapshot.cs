// =============================================================================
// CTR.App — Family Check: snapshot
// =============================================================================
// Everything the rule engine needs to know about one family, read ONCE by
// FamilyInspector inside Revit and then handed to the pure checker / capture
// code. No Revit types live here, so FamilyChecker and FamilyStandardCapture
// compile and run in an offline harness against synthetic snapshots.
//
// Labels, not ids, wherever Revit shows the user a label (data types, groups,
// Is Reference values): the standard file is meant to be read and edited by
// hand, and labels are what the Family Editor shows. Ids ride along beside
// them so comparisons stay exact.
// =============================================================================

namespace CTR.App.FamilyCheck;

/// <summary>One family as the checker sees it.</summary>
public sealed class FamilySnapshot
{
    public string FamilyName    { get; set; } = string.Empty;
    public string FilePath      { get; set; } = string.Empty;
    public string Category      { get; set; } = string.Empty;
    public string PlacementType { get; set; } = string.Empty;

    /// <summary>Family Category and Parameters settings by their dialog label
    /// ("Work Plane-Based" → "Yes"), plus a few more family-level flags.</summary>
    public Dictionary<string, string> Settings { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<ParameterSnapshot>      Parameters      { get; } = new();
    public List<ReferencePlaneSnapshot> ReferencePlanes { get; } = new();
    /// <summary>Reference planes without a name — a rule cannot address them.</summary>
    public int UnnamedReferencePlanes { get; set; }
    public List<DimensionSnapshot>      Dimensions      { get; } = new();
    public List<NestedFamilySnapshot>   NestedFamilies  { get; } = new();
    public List<SolidSnapshot>          Solids          { get; } = new();
    public List<string>                 TypeNames       { get; } = new();

    /// <summary>Built-in identity values (Description, Manufacturer, …) of the
    /// current type, by label.</summary>
    public Dictionary<string, string> Identity { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Things the inspector could not read; reported as Info findings.</summary>
    public List<string> Notes { get; } = new();

    public ParameterSnapshot? FindParameter(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        return Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal))
            ?? Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public ParameterSnapshot? FindSharedParameter(Guid guid)
    {
        if (guid == Guid.Empty) return null;
        return Parameters.FirstOrDefault(p => p.IsShared && p.Guid == guid);
    }

    public ReferencePlaneSnapshot? FindPlane(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        return ReferencePlanes.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public NestedFamilySnapshot? FindNested(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        return NestedFamilies.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>One family parameter.</summary>
public sealed class ParameterSnapshot
{
    public string  Name          { get; set; } = string.Empty;
    public bool    IsShared      { get; set; }
    public Guid    Guid          { get; set; }
    /// <summary>ForgeTypeId string, e.g. "autodesk.spec.aec:length-2.0.0".</summary>
    public string  DataTypeId    { get; set; } = string.Empty;
    public string  DataTypeLabel { get; set; } = string.Empty;
    /// <summary>ForgeTypeId string of the parameter group.</summary>
    public string  GroupId       { get; set; } = string.Empty;
    public string  GroupLabel    { get; set; } = string.Empty;
    public bool    IsInstance    { get; set; }
    public string? Formula       { get; set; }
    public bool    IsReporting   { get; set; }
    /// <summary>A Revit built-in family parameter (Description, Default Elevation…).</summary>
    public bool    IsBuiltIn     { get; set; }
    /// <summary>"Double" / "Integer" / "String" / "ElementId" / "None".</summary>
    public string  Storage       { get; set; } = string.Empty;
    public string  ValueText     { get; set; } = string.Empty;
    public bool    IsFamilyTypeParam { get; set; }

    public bool HasFormula => !string.IsNullOrWhiteSpace(Formula);

    public bool IsLength => DataTypeId.Contains(":length-", StringComparison.OrdinalIgnoreCase);

    public string KindText => IsInstance ? "instance" : "type";
}

/// <summary>One named reference plane.</summary>
public sealed class ReferencePlaneSnapshot
{
    public string Name          { get; set; } = string.Empty;
    /// <summary>The Is Reference label: "Left", "Strong Reference", "Not a Reference"…</summary>
    public string IsReference   { get; set; } = string.Empty;
    public bool   DefinesOrigin { get; set; }
    /// <summary>"X" (normal along X, i.e. a Left/Right-style plane), "Y", "Z" or "".</summary>
    public string Axis          { get; set; } = string.Empty;
    /// <summary>Alignment constraints (padlocks) whose references include this plane.</summary>
    public int    LockCount     { get; set; }
    /// <summary>A level standing in for a horizontal plane ("Level: Ref. Level"); never a plane rule, but dimensions may run from it.</summary>
    public bool   IsLevel       { get; set; }
}

/// <summary>One dimension or constraint in the family.</summary>
public sealed class DimensionSnapshot
{
    /// <summary>The labelling family parameter's name, or null when unlabelled.</summary>
    public string?      Label         { get; set; }
    /// <summary>What it measures between: reference plane names as-is, other
    /// references as "Level: X", "Geometry: Extrusion", "Nested: Drawer_Box".</summary>
    public List<string> References    { get; } = new();
    public bool         IsLocked      { get; set; }
    /// <summary>An alignment / equality constraint rather than a dimension.</summary>
    public bool         IsConstraint  { get; set; }
    public int          Segments      { get; set; }
    public bool         EqualSegments { get; set; }

    public bool ReferencesAll(IEnumerable<string> names) =>
        names.All(n => References.Any(r => string.Equals(r, n, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>A loadable family nested in this one.</summary>
public sealed class NestedFamilySnapshot
{
    public string Name          { get; set; } = string.Empty;
    public string Category      { get; set; } = string.Empty;
    public bool   IsShared      { get; set; }
    public int    InstanceCount { get; set; }
    /// <summary>Nested parameters associated to a host family parameter.</summary>
    public List<ParameterLinkSnapshot> Links { get; } = new();

    public ParameterLinkSnapshot? FindLink(string nestedParameter) =>
        Links.FirstOrDefault(l => string.Equals(l.NestedParameter, nestedParameter, StringComparison.OrdinalIgnoreCase));
}

/// <summary>"Nested parameter P is driven by host parameter Q".</summary>
public sealed class ParameterLinkSnapshot
{
    public string NestedParameter { get; set; } = string.Empty;
    public string HostParameter   { get; set; } = string.Empty;
    /// <summary>The nested parameter is a type parameter (linked through the symbol).</summary>
    public bool   IsTypeParameter { get; set; }
}

/// <summary>One piece of geometry the family draws itself (extrusion, sweep, …).</summary>
public sealed class SolidSnapshot
{
    public string  Kind              { get; set; } = string.Empty;
    public long    Id                { get; set; }
    public bool    IsSolid           { get; set; } = true;
    /// <summary>Subcategory name; null when the form sits on the family category itself.</summary>
    public string? Subcategory       { get; set; }
    /// <summary>The family parameter driving the material; null when the material is set directly.</summary>
    public string? MaterialParameter { get; set; }
    public string  MaterialName      { get; set; } = string.Empty;
    /// <summary>Detail levels / view kinds the form shows in, as a short text.</summary>
    public string  Visibility        { get; set; } = string.Empty;

    public string Display => $"{Kind} #{Id}";
}
