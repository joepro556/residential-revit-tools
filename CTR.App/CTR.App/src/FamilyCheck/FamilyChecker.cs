// =============================================================================
// CTR.App — Family Check: the rule engine
// =============================================================================
// Compares one FamilySnapshot against one FamilyStandard and produces the
// findings list. Pure: no Revit types, no side effects, so it runs in the
// offline harness. The flex tests are NOT here — they need a live family
// document (FamilyFlexTester) and append their findings to the same report.
//
// Severity policy:
//   Error   — the family will not behave as the standard intends (missing
//             parameter / plane / labelled dimension, wrong data type or GUID,
//             wrong category or placement type, required nested family gone).
//   Warning — works, but not to the standard (instance vs type, group, formula,
//             Is Reference, unlocked plane, link missing, hard-coded material,
//             solid on no subcategory, empty identity field).
//   Info    — worth a look, never wrong by itself (extra parameters, extra
//             nested families, unnamed planes, inspector notes).
// A finding may carry a FixKind the FamilyFixer knows how to apply; only
// parameter fixes are automated — geometry stays report-only.
// =============================================================================

using System.Text.RegularExpressions;

namespace CTR.App.FamilyCheck;

public enum FindingSeverity { Info = 0, Warning = 1, Error = 2 }

/// <summary>Automated repairs the fixer can apply for a finding.</summary>
public enum FixKind { None, AddParameter, MakeInstance, MakeType, ChangeGroup, MakeShared, SetFormula }

public sealed class CheckFinding
{
    public FindingSeverity Severity { get; init; }
    public string          Section  { get; init; } = string.Empty;
    public string          Item     { get; init; } = string.Empty;
    public string          Message  { get; init; } = string.Empty;
    public FixKind         Fix      { get; init; } = FixKind.None;

    public bool Fixable => Fix != FixKind.None;

    public string SeverityText => Severity switch
    {
        FindingSeverity.Error   => "Error",
        FindingSeverity.Warning => "Warning",
        _                       => "Info",
    };

    public override string ToString() => $"{SeverityText}: [{Section}] {Item} — {Message}";
}

public sealed class CheckReport
{
    public string FamilyName   { get; set; } = string.Empty;
    public string FilePath     { get; set; } = string.Empty;
    public string StandardName { get; set; } = string.Empty;
    public List<CheckFinding> Findings { get; } = new();

    public int Errors   => Findings.Count(f => f.Severity == FindingSeverity.Error);
    public int Warnings => Findings.Count(f => f.Severity == FindingSeverity.Warning);
    public int Infos    => Findings.Count(f => f.Severity == FindingSeverity.Info);
    public bool Passed  => Errors == 0;

    public string Summary => $"{Errors} error(s), {Warnings} warning(s), {Infos} info";

    public void Add(FindingSeverity severity, string section, string item, string message, FixKind fix = FixKind.None) =>
        Findings.Add(new CheckFinding { Severity = severity, Section = section, Item = item, Message = message, Fix = fix });

    public void Add(RuleLevel level, string section, string item, string message)
    {
        switch (level)
        {
            case RuleLevel.Error:   Add(FindingSeverity.Error,   section, item, message); break;
            case RuleLevel.Warning: Add(FindingSeverity.Warning, section, item, message); break;
            case RuleLevel.Info:    Add(FindingSeverity.Info,    section, item, message); break;
            // Ignore: nothing
        }
    }

    /// <summary>Errors first, then by section order, then item.</summary>
    public void Sort()
    {
        var sorted = Findings
            .OrderByDescending(f => (int)f.Severity)
            .ThenBy(f => FamilyChecker.SectionOrder(f.Section))
            .ThenBy(f => f.Item, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Findings.Clear();
        Findings.AddRange(sorted);
    }
}

public static class FamilyChecker
{
    public const string SecSettings   = "Settings";
    public const string SecParameters = "Parameters";
    public const string SecPlanes     = "Reference planes";
    public const string SecDimensions = "Dimensions";
    public const string SecNested     = "Nested families";
    public const string SecGeometry   = "Geometry";
    public const string SecTypes      = "Types";
    public const string SecIdentity   = "Identity";
    public const string SecFlex       = "Flex";
    public const string SecInspector  = "Inspector";

    private static readonly string[] Sections =
    {
        SecSettings, SecParameters, SecPlanes, SecDimensions, SecNested,
        SecGeometry, SecTypes, SecIdentity, SecFlex, SecInspector,
    };

    public static int SectionOrder(string section)
    {
        int i = Array.IndexOf(Sections, section);
        return i < 0 ? Sections.Length : i;
    }

    public static CheckReport Check(FamilySnapshot snap, FamilyStandard std)
    {
        var r = new CheckReport
        {
            FamilyName   = snap.FamilyName,
            FilePath     = snap.FilePath,
            StandardName = std.Name,
        };

        CheckSettings(snap, std, r);
        CheckParameters(snap, std, r);
        CheckPlanes(snap, std, r);
        CheckDimensions(snap, std, r);
        CheckNested(snap, std, r);
        CheckGeometry(snap, std, r);
        CheckTypes(snap, std, r);
        CheckIdentity(snap, std, r);

        foreach (var note in snap.Notes)
            r.Add(FindingSeverity.Info, SecInspector, string.Empty, note);

        r.Sort();
        return r;
    }

    // -------------------------------------------------------------------------
    // Settings
    // -------------------------------------------------------------------------

    private static void CheckSettings(FamilySnapshot snap, FamilyStandard std, CheckReport r)
    {
        if (!string.IsNullOrWhiteSpace(std.Category)
            && !Eq(std.Category, snap.Category))
        {
            r.Add(FindingSeverity.Error, SecSettings, "Category",
                $"The family category is \"{snap.Category}\"; the standard expects \"{std.Category}\".");
        }

        if (!string.IsNullOrWhiteSpace(std.PlacementType)
            && !Eq(std.PlacementType, snap.PlacementType))
        {
            r.Add(FindingSeverity.Error, SecSettings, "Placement type",
                $"The family is {Pretty(snap.PlacementType)}; the standard expects {Pretty(std.PlacementType!)} "
              + "(the template the family was started from decides this).");
        }

        foreach (var (label, expected) in std.Settings)
        {
            if (!snap.Settings.TryGetValue(label, out var actual))
            {
                r.Add(FindingSeverity.Info, SecSettings, label,
                    "This setting could not be read from the family.");
                continue;
            }
            if (!Eq(expected, actual))
            {
                r.Add(FindingSeverity.Warning, SecSettings, label,
                    $"Set to \"{actual}\"; the standard expects \"{expected}\".");
            }
        }
    }

    // -------------------------------------------------------------------------
    // Parameters
    // -------------------------------------------------------------------------

    private static void CheckParameters(FamilySnapshot snap, FamilyStandard std, CheckReport r)
    {
        var matched = new HashSet<ParameterSnapshot>();

        foreach (var rule in std.Parameters)
        {
            var p = snap.FindParameter(rule.Name);
            bool byGuid = false;
            if (p == null && rule.IsShared && rule.Guid != Guid.Empty)
            {
                p = snap.FindSharedParameter(rule.Guid);
                byGuid = p != null;
            }

            if (p == null)
            {
                if (rule.Required)
                {
                    r.Add(FindingSeverity.Error, SecParameters, rule.Name,
                        $"Missing: {Describe(rule)}.", FixKind.AddParameter);
                }
                else
                {
                    r.Add(FindingSeverity.Info, SecParameters, rule.Name,
                        $"Optional parameter not present ({Describe(rule)}).");
                }
                continue;
            }
            matched.Add(p);

            if (byGuid)
            {
                r.Add(FindingSeverity.Warning, SecParameters, rule.Name,
                    $"The shared parameter {rule.Guid} is here under the name \"{p.Name}\" "
                  + "(shared parameter names come from the shared parameter file).");
            }

            if (rule.IsShared && !p.IsShared)
            {
                r.Add(FindingSeverity.Warning, SecParameters, rule.Name,
                    "Is a family parameter; the standard expects the shared parameter"
                  + (rule.Guid != Guid.Empty ? $" {rule.Guid}." : "."),
                    FixKind.MakeShared);
            }
            else if (!rule.IsShared && p.IsShared)
            {
                r.Add(FindingSeverity.Warning, SecParameters, rule.Name,
                    $"Is a shared parameter ({p.Guid}); the standard expects a family parameter.");
            }
            else if (rule.IsShared && p.IsShared && rule.Guid != Guid.Empty && p.Guid != rule.Guid)
            {
                r.Add(FindingSeverity.Error, SecParameters, rule.Name,
                    $"Shared parameter GUID is {p.Guid}; the standard expects {rule.Guid}. "
                  + "Same name, different definition — schedules and tags will not line up.");
            }

            if (!string.IsNullOrEmpty(rule.DataTypeId) && !string.IsNullOrEmpty(p.DataTypeId)
                && !Eq(rule.DataTypeId, p.DataTypeId))
            {
                r.Add(FindingSeverity.Error, SecParameters, rule.Name,
                    $"Data type is {Label(p.DataTypeLabel, p.DataTypeId)}; the standard expects {Label(rule.DataTypeLabel, rule.DataTypeId)}.");
            }

            if (rule.IsInstance != p.IsInstance)
            {
                r.Add(FindingSeverity.Warning, SecParameters, rule.Name,
                    $"Is a {p.KindText} parameter; the standard expects {rule.KindText}.",
                    rule.IsInstance ? FixKind.MakeInstance : FixKind.MakeType);
            }

            if (!string.IsNullOrEmpty(rule.GroupId) && !string.IsNullOrEmpty(p.GroupId)
                && !Eq(rule.GroupId, p.GroupId))
            {
                r.Add(FindingSeverity.Warning, SecParameters, rule.Name,
                    $"Grouped under {Label(p.GroupLabel, p.GroupId)}; the standard puts it under {Label(rule.GroupLabel, rule.GroupId)}.",
                    FixKind.ChangeGroup);
            }

            CheckFormula(rule, p, r);

            if (rule.IsReporting != p.IsReporting)
            {
                r.Add(FindingSeverity.Warning, SecParameters, rule.Name,
                    rule.IsReporting
                        ? "Is not a reporting parameter; the standard expects one."
                        : "Is a reporting parameter; the standard expects an ordinary one.");
            }
        }

        if (std.UnlistedParameters != RuleLevel.Ignore)
        {
            foreach (var p in snap.Parameters)
            {
                if (p.IsBuiltIn || matched.Contains(p)) continue;
                if (std.FindParameter(p.Name) != null) continue;
                r.Add(std.UnlistedParameters, SecParameters, p.Name,
                    $"Not in the standard ({p.KindText} {Label(p.DataTypeLabel, p.DataTypeId)}"
                  + (p.IsShared ? ", shared" : string.Empty) + ").");
            }
        }
    }

    private static void CheckFormula(ParameterRule rule, ParameterSnapshot p, CheckReport r)
    {
        switch (rule.FormulaRule)
        {
            case FormulaRule.Exact:
            {
                string want = NormalizeFormula(rule.Formula);
                string have = NormalizeFormula(p.Formula);
                if (want.Length == 0)
                {
                    if (have.Length > 0)
                        r.Add(FindingSeverity.Info, SecParameters, rule.Name,
                            $"Has the formula \"{p.Formula}\"; the standard has none.");
                }
                else if (have.Length == 0)
                {
                    r.Add(FindingSeverity.Warning, SecParameters, rule.Name,
                        $"Has no formula; the standard expects \"{rule.Formula}\".", FixKind.SetFormula);
                }
                else if (!string.Equals(want, have, StringComparison.Ordinal))
                {
                    r.Add(FindingSeverity.Warning, SecParameters, rule.Name,
                        $"Formula is \"{p.Formula}\"; the standard expects \"{rule.Formula}\".", FixKind.SetFormula);
                }
                break;
            }
            case FormulaRule.Any:
                if (!p.HasFormula)
                {
                    r.Add(FindingSeverity.Warning, SecParameters, rule.Name,
                        "Has no formula; the standard expects one.",
                        string.IsNullOrWhiteSpace(rule.Formula) ? FixKind.None : FixKind.SetFormula);
                }
                break;
            case FormulaRule.None:
                if (p.HasFormula)
                {
                    r.Add(FindingSeverity.Info, SecParameters, rule.Name,
                        $"Has the formula \"{p.Formula}\"; the standard expects a plain value.");
                }
                break;
        }
    }

    /// <summary>Whitespace-insensitive formula text for comparisons.</summary>
    public static string NormalizeFormula(string? formula)
    {
        if (string.IsNullOrWhiteSpace(formula)) return string.Empty;
        // All whitespace dropped: Revit ignores it between tokens, and a name
        // with an inner space ("Default Elevation") compares the same both ways.
        return Regex.Replace(formula, @"\s+", string.Empty);
    }

    private static string Describe(ParameterRule rule)
    {
        var parts = new List<string> { rule.IsShared ? "shared" : "family", rule.KindText };
        if (!string.IsNullOrEmpty(rule.DataTypeLabel) || !string.IsNullOrEmpty(rule.DataTypeId))
            parts.Add(Label(rule.DataTypeLabel, rule.DataTypeId));
        string text = string.Join(" ", parts) + " parameter";
        if (!string.IsNullOrEmpty(rule.GroupLabel)) text += $" under {rule.GroupLabel}";
        if (!string.IsNullOrWhiteSpace(rule.Formula)) text += $", formula \"{rule.Formula}\"";
        return text;
    }

    // -------------------------------------------------------------------------
    // Reference planes
    // -------------------------------------------------------------------------

    private static void CheckPlanes(FamilySnapshot snap, FamilyStandard std, CheckReport r)
    {
        foreach (var rule in std.ReferencePlanes)
        {
            var pl = snap.FindPlane(rule.Name);
            if (pl == null)
            {
                r.Add(FindingSeverity.Error, SecPlanes, rule.Name,
                    "Missing: no reference plane carries this name"
                  + (string.IsNullOrEmpty(rule.IsReference) ? "." : $" (Is Reference = {rule.IsReference})."));
                continue;
            }

            if (!string.IsNullOrEmpty(rule.IsReference) && !Eq(rule.IsReference, pl.IsReference))
            {
                r.Add(FindingSeverity.Warning, SecPlanes, rule.Name,
                    $"Is Reference is \"{pl.IsReference}\"; the standard expects \"{rule.IsReference}\".");
            }

            if (rule.DefinesOrigin != pl.DefinesOrigin)
            {
                r.Add(FindingSeverity.Warning, SecPlanes, rule.Name,
                    rule.DefinesOrigin
                        ? "Does not define the origin; the standard expects Defines Origin on."
                        : "Defines the origin; the standard expects Defines Origin off.");
            }

            if (rule.RequireLocks && pl.LockCount == 0)
            {
                r.Add(FindingSeverity.Warning, SecPlanes, rule.Name,
                    "No geometry is locked to this plane (no alignment constraint references it).");
            }
        }

        if (snap.UnnamedReferencePlanes > 0)
        {
            r.Add(FindingSeverity.Info, SecPlanes, "(unnamed)",
                $"{snap.UnnamedReferencePlanes} reference plane(s) have no name.");
        }
    }

    // -------------------------------------------------------------------------
    // Dimensions
    // -------------------------------------------------------------------------

    private static void CheckDimensions(FamilySnapshot snap, FamilyStandard std, CheckReport r)
    {
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in std.Dimensions)
        {
            listed.Add(rule.Parameter);
            var labelled = snap.Dimensions
                .Where(d => d.Label != null && Eq(d.Label, rule.Parameter))
                .ToList();

            if (labelled.Count == 0)
            {
                r.Add(FindingSeverity.Error, SecDimensions, rule.Parameter,
                    "No dimension is labelled with this parameter"
                  + (rule.Between is { Count: > 0 } ? $" (expected between {Join(rule.Between)})." : "."));
                continue;
            }

            if (rule.Between is { Count: > 0 } && !labelled.Any(d => d.ReferencesAll(rule.Between)))
            {
                string found = string.Join("; ", labelled.Select(d => Join(d.References)));
                r.Add(FindingSeverity.Warning, SecDimensions, rule.Parameter,
                    $"Labels a dimension, but not one between {Join(rule.Between)} (found: {found}).");
            }
        }

        foreach (var d in snap.Dimensions)
        {
            if (d.Label == null || listed.Contains(d.Label)) continue;
            var p = snap.FindParameter(d.Label);
            if (p != null && p.IsBuiltIn) continue;
            listed.Add(d.Label);
            r.Add(FindingSeverity.Info, SecDimensions, d.Label,
                $"Labels a dimension ({Join(d.References)}) that the standard does not list.");
        }
    }

    // -------------------------------------------------------------------------
    // Nested families
    // -------------------------------------------------------------------------

    private static void CheckNested(FamilySnapshot snap, FamilyStandard std, CheckReport r)
    {
        foreach (var rule in std.NestedFamilies)
        {
            var nf = snap.FindNested(rule.Name);
            if (nf == null)
            {
                if (rule.Required)
                    r.Add(FindingSeverity.Error, SecNested, rule.Name, "Missing: this nested family is not loaded.");
                else
                    r.Add(FindingSeverity.Info, SecNested, rule.Name, "Optional nested family not present.");
                continue;
            }

            if (!string.IsNullOrEmpty(rule.Category) && !Eq(rule.Category, nf.Category))
            {
                r.Add(FindingSeverity.Warning, SecNested, rule.Name,
                    $"Category is \"{nf.Category}\"; the standard expects \"{rule.Category}\".");
            }

            if (rule.IsShared.HasValue && rule.IsShared.Value != nf.IsShared)
            {
                r.Add(FindingSeverity.Warning, SecNested, rule.Name,
                    rule.IsShared.Value
                        ? "Is not Shared; the standard expects a shared nested family."
                        : "Is Shared; the standard expects a non-shared nested family.");
            }

            if (rule.Required && nf.InstanceCount == 0)
            {
                r.Add(FindingSeverity.Warning, SecNested, rule.Name,
                    "Loaded but not placed — no instance in the family.");
            }

            foreach (var link in rule.Links)
            {
                var have = nf.FindLink(link.NestedParameter);
                if (have == null)
                {
                    r.Add(FindingSeverity.Warning, SecNested, rule.Name,
                        $"\"{link.NestedParameter}\" is not linked to the host parameter \"{link.HostParameter}\".");
                }
                else if (!Eq(have.HostParameter, link.HostParameter))
                {
                    r.Add(FindingSeverity.Warning, SecNested, rule.Name,
                        $"\"{link.NestedParameter}\" is linked to \"{have.HostParameter}\"; the standard links it to \"{link.HostParameter}\".");
                }
            }
        }

        if (std.UnlistedNestedFamilies != RuleLevel.Ignore)
        {
            foreach (var nf in snap.NestedFamilies)
            {
                if (std.FindNested(nf.Name) != null) continue;
                r.Add(std.UnlistedNestedFamilies, SecNested, nf.Name,
                    $"Not in the standard ({nf.Category}, {nf.InstanceCount} instance(s)).");
            }
        }
    }

    // -------------------------------------------------------------------------
    // Geometry
    // -------------------------------------------------------------------------

    private static void CheckGeometry(FamilySnapshot snap, FamilyStandard std, CheckReport r)
    {
        foreach (var s in snap.Solids)
        {
            if (!s.IsSolid) continue;

            if (s.MaterialParameter == null)
            {
                if (std.RequireMaterialByParameter)
                {
                    r.Add(FindingSeverity.Warning, SecGeometry, s.Display,
                        $"Material is set directly ({MaterialText(s.MaterialName)}); the standard drives materials through a parameter"
                      + (std.MaterialParameters.Count > 0 ? $" ({Join(std.MaterialParameters)})." : "."));
                }
            }
            else if (std.MaterialParameters.Count > 0
                     && !std.MaterialParameters.Any(m => Eq(m, s.MaterialParameter)))
            {
                r.Add(FindingSeverity.Info, SecGeometry, s.Display,
                    $"Material comes from \"{s.MaterialParameter}\", which is not one of the standard's material parameters ({Join(std.MaterialParameters)}).");
            }

            if (s.Subcategory == null)
            {
                if (std.RequireSubcategory)
                {
                    r.Add(FindingSeverity.Warning, SecGeometry, s.Display,
                        "Sits on the family category itself; the standard puts every solid on a subcategory"
                      + (std.Subcategories.Count > 0 ? $" ({Join(std.Subcategories)})." : "."));
                }
            }
            else if (std.Subcategories.Count > 0
                     && !std.Subcategories.Any(c => Eq(c, s.Subcategory)))
            {
                r.Add(FindingSeverity.Warning, SecGeometry, s.Display,
                    $"Subcategory \"{s.Subcategory}\" is not in the standard ({Join(std.Subcategories)}).");
            }
        }
    }

    private static string MaterialText(string name) =>
        string.IsNullOrWhiteSpace(name) ? "By Category" : name;

    // -------------------------------------------------------------------------
    // Types + identity
    // -------------------------------------------------------------------------

    private static void CheckTypes(FamilySnapshot snap, FamilyStandard std, CheckReport r)
    {
        if (snap.TypeNames.Count < std.MinimumTypes)
        {
            r.Add(FindingSeverity.Warning, SecTypes, "Types",
                $"{snap.TypeNames.Count} family type(s); the standard expects at least {std.MinimumTypes}.");
        }

        if (!string.IsNullOrWhiteSpace(std.TypeNamePattern))
        {
            Regex? rx = null;
            try { rx = new Regex(std.TypeNamePattern!, RegexOptions.IgnoreCase); }
            catch
            {
                r.Add(FindingSeverity.Info, SecTypes, "Types",
                    $"The standard's type name pattern \"{std.TypeNamePattern}\" is not a valid regular expression.");
            }
            if (rx != null)
            {
                foreach (var t in snap.TypeNames)
                {
                    if (!rx.IsMatch(t))
                        r.Add(FindingSeverity.Warning, SecTypes, t,
                            $"Type name does not match the standard's pattern \"{std.TypeNamePattern}\".");
                }
            }
        }
    }

    private static void CheckIdentity(FamilySnapshot snap, FamilyStandard std, CheckReport r)
    {
        foreach (var label in std.Identity)
        {
            if (!snap.Identity.TryGetValue(label, out var value))
            {
                r.Add(FindingSeverity.Info, SecIdentity, label, "This identity field could not be read.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(value))
                r.Add(FindingSeverity.Warning, SecIdentity, label, "Empty; the standard expects a value.");
        }
    }

    // -------------------------------------------------------------------------
    // helpers
    // -------------------------------------------------------------------------

    private static bool Eq(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Join(IEnumerable<string> items) => string.Join(", ", items);

    private static string Label(string label, string id) =>
        !string.IsNullOrEmpty(label) ? label : (string.IsNullOrEmpty(id) ? "?" : id);

    /// <summary>"OneLevelBased" → "one level based" for messages.</summary>
    private static string Pretty(string enumName)
    {
        if (string.IsNullOrEmpty(enumName)) return "?";
        return Regex.Replace(enumName, "(?<=[a-z])([A-Z])", " $1").ToLowerInvariant();
    }
}
