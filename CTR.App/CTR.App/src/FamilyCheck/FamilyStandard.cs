// =============================================================================
// CTR.App — Family Check: the standard
// =============================================================================
// What a family of a given kind must look like, as the user set it up: the
// parameters it must carry (with data type, group, instance/type, shared GUID
// and formula), the named reference planes and what their Is Reference /
// Defines Origin settings are, which parameter labels a dimension between
// which planes, the nested families and how their parameters are linked to
// the host, how materials and subcategories are assigned, identity fields
// that must be filled, and the flex tests that prove the driving parameters
// really move the geometry.
//
// Stored as <library>\_RevitStandards\FamilyStandards.json (one file, one
// entry per kind — "Casework", "Doors", …). Normally written by "Capture
// standard from this family" on a golden family and then trimmed by hand;
// the JSON uses labels wherever the Family Editor shows labels so it reads
// naturally. JsonNode only (the repo's rule: no reflection serializer).
// =============================================================================

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CTR.App.FamilyCheck;

/// <summary>How hard a rule bites.</summary>
public enum RuleLevel { Ignore, Info, Warning, Error }

/// <summary>What the checker does with a parameter's formula.</summary>
public enum FormulaRule
{
    /// <summary>Formulas are not compared.</summary>
    Ignore,
    /// <summary>The formula must read exactly as the standard's (whitespace aside).</summary>
    Exact,
    /// <summary>The parameter must have some formula.</summary>
    Any,
    /// <summary>The parameter must have no formula.</summary>
    None,
}

/// <summary>The whole standards file.</summary>
public sealed class FamilyStandardsFile
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public List<FamilyStandard> Standards { get; } = new();

    public FamilyStandard? Find(string name) =>
        Standards.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The standard that best fits a family: a name-pattern match wins,
    /// then a category match, else null.</summary>
    public FamilyStandard? BestMatch(string category, string familyName)
    {
        foreach (var s in Standards)
            if (s.AppliesTo(category, familyName, requirePattern: true)) return s;
        foreach (var s in Standards)
            if (s.AppliesTo(category, familyName, requirePattern: false)) return s;
        return null;
    }

    /// <summary>Add or replace the standard of that name (case-insensitive).</summary>
    public void Put(FamilyStandard standard)
    {
        int i = Standards.FindIndex(s => string.Equals(s.Name, standard.Name, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) Standards[i] = standard; else Standards.Add(standard);
    }
}

/// <summary>One kind of family and everything it must satisfy.</summary>
public sealed class FamilyStandard
{
    public string    Name               { get; set; } = string.Empty;
    /// <summary>Auto-selected for families of this category (null = never auto-selected by category).</summary>
    public string?   AppliesCategory    { get; set; }
    /// <summary>Regex on the family name; a match beats the category rule.</summary>
    public string?   AppliesNamePattern { get; set; }
    public string?   CapturedFrom       { get; set; }
    public DateTime? CapturedUtc        { get; set; }

    // --- Family settings -----------------------------------------------------
    public string? Category      { get; set; }
    public string? PlacementType { get; set; }
    /// <summary>Family Category and Parameters values by dialog label ("Work Plane-Based" → "Yes").</summary>
    public Dictionary<string, string> Settings { get; } = new(StringComparer.OrdinalIgnoreCase);

    // --- Parameters ----------------------------------------------------------
    public List<ParameterRule> Parameters         { get; } = new();
    /// <summary>What to say about a parameter the family has but the standard does not list.</summary>
    public RuleLevel           UnlistedParameters { get; set; } = RuleLevel.Info;

    // --- Reference planes + dimensions ---------------------------------------
    public List<ReferencePlaneRule> ReferencePlanes { get; } = new();
    public List<DimensionRule>      Dimensions      { get; } = new();

    // --- Nested families -----------------------------------------------------
    public List<NestedFamilyRule> NestedFamilies         { get; } = new();
    public RuleLevel              UnlistedNestedFamilies { get; set; } = RuleLevel.Info;

    // --- Geometry ------------------------------------------------------------
    /// <summary>Family parameters that may drive a solid's material.</summary>
    public List<string> MaterialParameters         { get; } = new();
    /// <summary>Every solid's material must come from a family parameter, never be set directly.</summary>
    public bool         RequireMaterialByParameter { get; set; }
    /// <summary>Subcategories solids may sit on.</summary>
    public List<string> Subcategories              { get; } = new();
    /// <summary>Every solid must sit on a subcategory, not on the family category itself.</summary>
    public bool         RequireSubcategory         { get; set; }

    // --- Types + identity ----------------------------------------------------
    public int          MinimumTypes    { get; set; } = 1;
    public string?      TypeNamePattern { get; set; }
    /// <summary>Built-in identity fields (by label) that must not be empty.</summary>
    public List<string> Identity        { get; } = new();

    // --- Flex tests ----------------------------------------------------------
    public List<FlexTestRule> FlexTests { get; } = new();

    public ParameterRule? FindParameter(string name) =>
        Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    public ParameterRule? FindSharedParameter(Guid guid) =>
        guid == Guid.Empty ? null : Parameters.FirstOrDefault(p => p.IsShared && p.Guid == guid);

    public NestedFamilyRule? FindNested(string name) =>
        NestedFamilies.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether this standard should be picked for a family automatically. With
    /// <paramref name="requirePattern"/> only standards carrying a name pattern
    /// that matches count; without it, a category match is enough. A standard
    /// with neither a pattern nor a category is never auto-selected.
    /// </summary>
    public bool AppliesTo(string category, string familyName, bool requirePattern)
    {
        bool hasPattern  = !string.IsNullOrWhiteSpace(AppliesNamePattern);
        bool hasCategory = !string.IsNullOrWhiteSpace(AppliesCategory);
        if (requirePattern && !hasPattern) return false;

        if (hasPattern)
        {
            try
            {
                if (!Regex.IsMatch(familyName ?? string.Empty, AppliesNamePattern!, RegexOptions.IgnoreCase))
                    return false;
            }
            catch { return false; }
        }

        if (hasCategory && !string.Equals(AppliesCategory, category, StringComparison.OrdinalIgnoreCase))
            return false;

        return hasPattern || hasCategory;
    }
}

public sealed class ParameterRule
{
    public string      Name          { get; set; } = string.Empty;
    public bool        IsShared      { get; set; }
    public Guid        Guid          { get; set; }
    public string      DataTypeId    { get; set; } = string.Empty;
    public string      DataTypeLabel { get; set; } = string.Empty;
    public string      GroupId       { get; set; } = string.Empty;
    public string      GroupLabel    { get; set; } = string.Empty;
    public bool        IsInstance    { get; set; }
    public string?     Formula       { get; set; }
    public FormulaRule FormulaRule   { get; set; } = FormulaRule.Ignore;
    public bool        IsReporting   { get; set; }
    /// <summary>false = report its absence as Info only.</summary>
    public bool        Required      { get; set; } = true;

    public string KindText => IsInstance ? "instance" : "type";
}

public sealed class ReferencePlaneRule
{
    public string Name          { get; set; } = string.Empty;
    /// <summary>Expected Is Reference label; empty = not checked.</summary>
    public string IsReference   { get; set; } = string.Empty;
    public bool   DefinesOrigin { get; set; }
    /// <summary>At least one alignment lock must hold geometry to this plane.</summary>
    public bool   RequireLocks  { get; set; }
}

public sealed class DimensionRule
{
    /// <summary>The family parameter that must label a dimension.</summary>
    public string        Parameter { get; set; } = string.Empty;
    /// <summary>Reference plane names the labelled dimension must run between; null = any references.</summary>
    public List<string>? Between   { get; set; }
}

public sealed class NestedFamilyRule
{
    public string Name     { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    /// <summary>null = not checked.</summary>
    public bool?  IsShared { get; set; }
    public bool   Required { get; set; } = true;
    public List<ParameterLinkRule> Links { get; } = new();
}

public sealed class ParameterLinkRule
{
    public string NestedParameter { get; set; } = string.Empty;
    public string HostParameter   { get; set; } = string.Empty;
    public bool   IsTypeParameter { get; set; }
}

/// <summary>Set a Length parameter up by DeltaInches; the family's extent along Axis must grow by the same amount.</summary>
public sealed class FlexTestRule
{
    public string Parameter   { get; set; } = string.Empty;
    /// <summary>"X", "Y" or "Z".</summary>
    public string Axis        { get; set; } = "X";
    public double DeltaInches { get; set; } = 6;
}

// =============================================================================
// JSON
// =============================================================================

public static class FamilyStandardJson
{
    public static JsonObject Write(FamilyStandardsFile file)
    {
        var arr = new JsonArray();
        foreach (var s in file.Standards) arr.Add(Write(s));
        return new JsonObject
        {
            ["version"]   = file.Version,
            ["standards"] = arr,
        };
    }

    public static JsonObject Write(FamilyStandard s)
    {
        var o = new JsonObject { ["name"] = s.Name };

        var applies = new JsonObject();
        if (!string.IsNullOrWhiteSpace(s.AppliesCategory))    applies["category"]    = s.AppliesCategory;
        if (!string.IsNullOrWhiteSpace(s.AppliesNamePattern)) applies["namePattern"] = s.AppliesNamePattern;
        o["appliesTo"] = applies;

        if (!string.IsNullOrWhiteSpace(s.CapturedFrom)) o["capturedFrom"] = s.CapturedFrom;
        if (s.CapturedUtc.HasValue) o["capturedUtc"] = s.CapturedUtc.Value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

        var settings = new JsonObject();
        if (!string.IsNullOrWhiteSpace(s.Category))      settings["category"]      = s.Category;
        if (!string.IsNullOrWhiteSpace(s.PlacementType)) settings["placementType"] = s.PlacementType;
        var values = new JsonObject();
        foreach (var (k, v) in s.Settings.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)) values[k] = v;
        settings["values"] = values;
        o["settings"] = settings;

        var ps = new JsonArray();
        foreach (var p in s.Parameters)
        {
            var po = new JsonObject
            {
                ["name"]     = p.Name,
                ["shared"]   = p.IsShared,
            };
            if (p.IsShared && p.Guid != Guid.Empty) po["guid"] = p.Guid.ToString();
            po["dataType"]      = p.DataTypeId;
            po["dataTypeLabel"] = p.DataTypeLabel;
            po["group"]         = p.GroupId;
            po["groupLabel"]    = p.GroupLabel;
            po["instance"]      = p.IsInstance;
            if (p.Formula != null) po["formula"] = p.Formula;
            po["formulaRule"]   = p.FormulaRule.ToString().ToLowerInvariant();
            if (p.IsReporting)  po["reporting"] = true;
            if (!p.Required)    po["required"]  = false;
            ps.Add(po);
        }
        o["parameters"]         = ps;
        o["unlistedParameters"] = s.UnlistedParameters.ToString().ToLowerInvariant();

        var planes = new JsonArray();
        foreach (var r in s.ReferencePlanes)
        {
            planes.Add(new JsonObject
            {
                ["name"]          = r.Name,
                ["isReference"]   = r.IsReference,
                ["definesOrigin"] = r.DefinesOrigin,
                ["requireLocks"]  = r.RequireLocks,
            });
        }
        o["referencePlanes"] = planes;

        var dims = new JsonArray();
        foreach (var d in s.Dimensions)
        {
            var dob = new JsonObject { ["parameter"] = d.Parameter };
            if (d.Between != null && d.Between.Count > 0) dob["between"] = Arr(d.Between);
            dims.Add(dob);
        }
        o["dimensions"] = dims;

        var nested = new JsonArray();
        foreach (var n in s.NestedFamilies)
        {
            var no = new JsonObject
            {
                ["name"]     = n.Name,
                ["category"] = n.Category,
            };
            if (n.IsShared.HasValue) no["shared"] = n.IsShared.Value;
            no["required"] = n.Required;
            var links = new JsonArray();
            foreach (var l in n.Links)
            {
                var lo = new JsonObject { ["nested"] = l.NestedParameter, ["host"] = l.HostParameter };
                if (l.IsTypeParameter) lo["type"] = true;
                links.Add(lo);
            }
            no["links"] = links;
            nested.Add(no);
        }
        o["nestedFamilies"]         = nested;
        o["unlistedNestedFamilies"] = s.UnlistedNestedFamilies.ToString().ToLowerInvariant();

        o["geometry"] = new JsonObject
        {
            ["materialParameters"]         = Arr(s.MaterialParameters),
            ["requireMaterialByParameter"] = s.RequireMaterialByParameter,
            ["subcategories"]              = Arr(s.Subcategories),
            ["requireSubcategory"]         = s.RequireSubcategory,
        };

        var types = new JsonObject { ["minimum"] = s.MinimumTypes };
        if (!string.IsNullOrWhiteSpace(s.TypeNamePattern)) types["namePattern"] = s.TypeNamePattern;
        o["types"] = types;

        o["identity"] = Arr(s.Identity);

        var flex = new JsonArray();
        foreach (var f in s.FlexTests)
        {
            flex.Add(new JsonObject
            {
                ["parameter"]   = f.Parameter,
                ["axis"]        = f.Axis,
                ["deltaInches"] = f.DeltaInches,
            });
        }
        o["flexTests"] = flex;
        return o;
    }

    public static FamilyStandardsFile Read(JsonObject root)
    {
        var file = new FamilyStandardsFile { Version = I(root["version"], FamilyStandardsFile.CurrentVersion) };
        if (root["standards"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonObject o)
                {
                    var s = ReadStandard(o);
                    if (!string.IsNullOrWhiteSpace(s.Name)) file.Standards.Add(s);
                }
            }
        }
        return file;
    }

    public static FamilyStandard ReadStandard(JsonObject o)
    {
        var s = new FamilyStandard { Name = S(o["name"]) ?? string.Empty };

        if (o["appliesTo"] is JsonObject applies)
        {
            s.AppliesCategory    = S(applies["category"]);
            s.AppliesNamePattern = S(applies["namePattern"]);
        }
        s.CapturedFrom = S(o["capturedFrom"]);
        if (DateTime.TryParse(S(o["capturedUtc"]), null,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var utc))
            s.CapturedUtc = utc;

        if (o["settings"] is JsonObject settings)
        {
            s.Category      = S(settings["category"]);
            s.PlacementType = S(settings["placementType"]);
            if (settings["values"] is JsonObject values)
            {
                foreach (var (k, v) in values)
                {
                    string? text = S(v);
                    if (!string.IsNullOrWhiteSpace(k) && text != null) s.Settings[k] = text;
                }
            }
        }

        if (o["parameters"] is JsonArray ps)
        {
            foreach (var item in ps)
            {
                if (item is not JsonObject po) continue;
                var p = new ParameterRule
                {
                    Name          = S(po["name"]) ?? string.Empty,
                    IsShared      = B(po["shared"]),
                    DataTypeId    = S(po["dataType"]) ?? string.Empty,
                    DataTypeLabel = S(po["dataTypeLabel"]) ?? string.Empty,
                    GroupId       = S(po["group"]) ?? string.Empty,
                    GroupLabel    = S(po["groupLabel"]) ?? string.Empty,
                    IsInstance    = B(po["instance"]),
                    Formula       = S(po["formula"]),
                    FormulaRule   = E(S(po["formulaRule"]), FormulaRule.Ignore),
                    IsReporting   = B(po["reporting"]),
                    Required      = B(po["required"], true),
                };
                if (Guid.TryParse(S(po["guid"]), out var g)) p.Guid = g;
                if (p.Name.Length > 0) s.Parameters.Add(p);
            }
        }
        s.UnlistedParameters = E(S(o["unlistedParameters"]), RuleLevel.Info);

        if (o["referencePlanes"] is JsonArray planes)
        {
            foreach (var item in planes)
            {
                if (item is not JsonObject ro) continue;
                var r = new ReferencePlaneRule
                {
                    Name          = S(ro["name"]) ?? string.Empty,
                    IsReference   = S(ro["isReference"]) ?? string.Empty,
                    DefinesOrigin = B(ro["definesOrigin"]),
                    RequireLocks  = B(ro["requireLocks"]),
                };
                if (r.Name.Length > 0) s.ReferencePlanes.Add(r);
            }
        }

        if (o["dimensions"] is JsonArray dims)
        {
            foreach (var item in dims)
            {
                if (item is not JsonObject dob) continue;
                var d = new DimensionRule { Parameter = S(dob["parameter"]) ?? string.Empty };
                var between = SL(dob["between"]);
                if (between.Count > 0) d.Between = between;
                if (d.Parameter.Length > 0) s.Dimensions.Add(d);
            }
        }

        if (o["nestedFamilies"] is JsonArray nested)
        {
            foreach (var item in nested)
            {
                if (item is not JsonObject no) continue;
                var n = new NestedFamilyRule
                {
                    Name     = S(no["name"]) ?? string.Empty,
                    Category = S(no["category"]) ?? string.Empty,
                    Required = B(no["required"], true),
                };
                if (no["shared"] is JsonValue sv && sv.TryGetValue<bool>(out var shared)) n.IsShared = shared;
                if (no["links"] is JsonArray links)
                {
                    foreach (var li in links)
                    {
                        if (li is not JsonObject lo) continue;
                        var l = new ParameterLinkRule
                        {
                            NestedParameter = S(lo["nested"]) ?? string.Empty,
                            HostParameter   = S(lo["host"]) ?? string.Empty,
                            IsTypeParameter = B(lo["type"]),
                        };
                        if (l.NestedParameter.Length > 0 && l.HostParameter.Length > 0) n.Links.Add(l);
                    }
                }
                if (n.Name.Length > 0) s.NestedFamilies.Add(n);
            }
        }
        s.UnlistedNestedFamilies = E(S(o["unlistedNestedFamilies"]), RuleLevel.Info);

        if (o["geometry"] is JsonObject geo)
        {
            s.MaterialParameters.AddRange(SL(geo["materialParameters"]));
            s.RequireMaterialByParameter = B(geo["requireMaterialByParameter"]);
            s.Subcategories.AddRange(SL(geo["subcategories"]));
            s.RequireSubcategory = B(geo["requireSubcategory"]);
        }

        if (o["types"] is JsonObject types)
        {
            s.MinimumTypes    = I(types["minimum"], 1);
            s.TypeNamePattern = S(types["namePattern"]);
        }

        s.Identity.AddRange(SL(o["identity"]));

        if (o["flexTests"] is JsonArray flex)
        {
            foreach (var item in flex)
            {
                if (item is not JsonObject fo) continue;
                var f = new FlexTestRule
                {
                    Parameter   = S(fo["parameter"]) ?? string.Empty,
                    Axis        = (S(fo["axis"]) ?? "X").ToUpperInvariant(),
                    DeltaInches = D(fo["deltaInches"], 6),
                };
                if (f.Parameter.Length > 0 && f.Axis is "X" or "Y" or "Z") s.FlexTests.Add(f);
            }
        }

        return s;
    }

    // --- helpers -------------------------------------------------------------

    private static string? S(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool B(JsonNode? n, bool dflt = false) =>
        n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : dflt;

    private static int I(JsonNode? n, int dflt)
    {
        if (n is not JsonValue v) return dflt;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        return dflt;
    }

    private static double D(JsonNode? n, double dflt)
    {
        if (n is not JsonValue v) return dflt;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        return dflt;
    }

    private static List<string> SL(JsonNode? n)
    {
        var list = new List<string>();
        if (n is JsonArray a)
        {
            foreach (var item in a)
            {
                string? s = S(item);
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
            }
        }
        return list;
    }

    private static JsonArray Arr(IEnumerable<string> items)
    {
        var a = new JsonArray();
        foreach (var s in items) a.Add(s);
        return a;
    }

    private static T E<T>(string? text, T dflt) where T : struct =>
        text != null && Enum.TryParse<T>(text, ignoreCase: true, out var e) ? e : dflt;
}
