// =============================================================================
// CTR.App — Family Check: parameter fixes
// =============================================================================
// Applies the automated repairs the checker marked on parameter findings, in
// one transaction:
//   AddParameter  — a missing parameter is created (shared from the office
//                   shared parameter file by GUID, else from the add-in's own
//                   file with that GUID; family parameters by name/data type;
//                   Family Type parameters by category).
//   MakeShared    — a family parameter the standard wants shared is replaced
//                   by the shared definition (values and labels carry over —
//                   FamilyManager.ReplaceParameter does that).
//   MakeInstance / MakeType, ChangeGroup (ReplaceParameter with the new group),
//   SetFormula    — straight FamilyManager calls.
// Order: additions first (formulas may need them), then shared / instance /
// group changes, formulas last. Geometry findings are never touched.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.App.Casework;

namespace CTR.App.FamilyCheck;

public sealed class FixResult
{
    public List<string> Applied { get; } = new();
    public List<string> Failed  { get; } = new();

    public string Summary()
    {
        var lines = new List<string>();
        if (Applied.Count > 0) lines.Add($"Applied {Applied.Count}:\n  " + string.Join("\n  ", Applied));
        if (Failed.Count > 0)  lines.Add($"Could not apply {Failed.Count}:\n  " + string.Join("\n  ", Failed));
        return lines.Count == 0 ? "Nothing to fix." : string.Join("\n\n", lines);
    }
}

public static class FamilyFixer
{
    private static readonly FixKind[] Order =
    {
        FixKind.AddParameter, FixKind.MakeShared, FixKind.MakeInstance, FixKind.MakeType,
        FixKind.ChangeGroup, FixKind.SetFormula,
    };

    /// <summary>Apply every fixable finding. Must be called with no transaction open.</summary>
    public static FixResult Apply(Document doc, FamilyStandard std, IEnumerable<CheckFinding> findings)
    {
        var res  = new FixResult();
        var todo = findings.Where(f => f.Fixable).ToList();
        if (todo.Count == 0) return res;

        var fm  = doc.FamilyManager;
        var app = doc.Application;

        using var t = new Transaction(doc, "CT | Revit — Family Check fixes");
        t.Start();
        var opts = t.GetFailureHandlingOptions();
        opts.SetFailuresPreprocessor(new WarningSwallower());
        t.SetFailureHandlingOptions(opts);

        foreach (var kind in Order)
        {
            foreach (var f in todo.Where(x => x.Fix == kind))
            {
                var rule = std.FindParameter(f.Item);
                if (rule == null)
                {
                    res.Failed.Add($"{f.Item}: the standard has no parameter of that name.");
                    continue;
                }
                try
                {
                    string done = ApplyOne(doc, fm, app, rule, kind);
                    res.Applied.Add(done);
                }
                catch (Exception ex)
                {
                    res.Failed.Add($"{rule.Name} ({Verb(kind)}): {ex.Message}");
                }
            }
        }

        if (res.Applied.Count == 0)
        {
            t.RollBack();
            return res;
        }

        var status = t.Commit();
        if (status != TransactionStatus.Committed)
        {
            res.Failed.AddRange(res.Applied.Select(a => a + " (the transaction did not commit)"));
            res.Applied.Clear();
        }
        return res;
    }

    private static string Verb(FixKind kind) => kind switch
    {
        FixKind.AddParameter => "add",
        FixKind.MakeShared   => "make shared",
        FixKind.MakeInstance => "make instance",
        FixKind.MakeType     => "make type",
        FixKind.ChangeGroup  => "change group",
        FixKind.SetFormula   => "set formula",
        _                    => kind.ToString(),
    };

    private static string ApplyOne(Document doc, FamilyManager fm, Autodesk.Revit.ApplicationServices.Application app,
                                   ParameterRule rule, FixKind kind)
    {
        switch (kind)
        {
            case FixKind.AddParameter:
            {
                if (FindParameter(fm, rule.Name) != null)
                    return $"{rule.Name}: already present.";
                var fp = AddParameter(doc, fm, app, rule);
                return $"{rule.Name}: added as a {(rule.IsShared ? "shared " : "")}{rule.KindText} parameter under {Group(rule).label}.";
            }
            case FixKind.MakeShared:
            {
                var fp  = Require(fm, rule.Name);
                var def = SharedDefinition(app, rule, out string source);
                var (group, label) = Group(rule);
                fm.ReplaceParameter(fp, def, group, rule.IsInstance);
                return $"{rule.Name}: replaced by the shared parameter {rule.Guid} ({source}).";
            }
            case FixKind.MakeInstance:
            {
                var fp = Require(fm, rule.Name);
                fm.MakeInstance(fp);
                return $"{rule.Name}: now an instance parameter.";
            }
            case FixKind.MakeType:
            {
                var fp = Require(fm, rule.Name);
                fm.MakeType(fp);
                return $"{rule.Name}: now a type parameter.";
            }
            case FixKind.ChangeGroup:
            {
                var fp = Require(fm, rule.Name);
                var (group, label) = Group(rule);
                bool isInstance = fp.IsInstance;
                if (fp.IsShared)
                {
                    var def = SharedDefinition(app, new ParameterRule
                    {
                        Name = rule.Name, IsShared = true, Guid = fp.GUID,
                        DataTypeId = rule.DataTypeId, DataTypeLabel = rule.DataTypeLabel,
                    }, out _);
                    fm.ReplaceParameter(fp, def, group, isInstance);
                }
                else
                {
                    fm.ReplaceParameter(fp, fp.Definition.Name, group, isInstance);
                }
                return $"{rule.Name}: moved to the {label} group.";
            }
            case FixKind.SetFormula:
            {
                var fp = Require(fm, rule.Name);
                if (string.IsNullOrWhiteSpace(rule.Formula))
                    throw new InvalidOperationException("the standard holds no formula for it");
                fm.SetFormula(fp, rule.Formula);
                return $"{rule.Name}: formula set to \"{rule.Formula}\".";
            }
            default:
                throw new InvalidOperationException("no automated fix for this finding");
        }
    }

    // -------------------------------------------------------------------------
    // Adding
    // -------------------------------------------------------------------------

    private static FamilyParameter AddParameter(Document doc, FamilyManager fm,
                                                Autodesk.Revit.ApplicationServices.Application app, ParameterRule rule)
    {
        var (group, _) = Group(rule);

        if (rule.IsShared)
        {
            var def = SharedDefinition(app, rule, out _);
            return WithGroupFallback(
                () => fm.AddParameter(def, group, rule.IsInstance),
                () => fm.AddParameter(def, GroupTypeId.General, rule.IsInstance));
        }

        if (string.IsNullOrWhiteSpace(rule.DataTypeId))
            throw new InvalidOperationException("the standard records no data type for it");

        var dataType = new ForgeTypeId(rule.DataTypeId);
        if (Category.IsBuiltInCategory(dataType))
        {
            var cat = Category.GetCategory(doc, Category.GetBuiltInCategory(dataType))
                   ?? throw new InvalidOperationException($"the Family Type category {rule.DataTypeLabel} is not in this family");
            return WithGroupFallback(
                () => fm.AddParameter(rule.Name, group, cat, rule.IsInstance),
                () => fm.AddParameter(rule.Name, GroupTypeId.General, cat, rule.IsInstance));
        }

        return WithGroupFallback(
            () => fm.AddParameter(rule.Name, group, dataType, rule.IsInstance),
            () => fm.AddParameter(rule.Name, GroupTypeId.General, dataType, rule.IsInstance));
    }

    private static FamilyParameter WithGroupFallback(Func<FamilyParameter> first, Func<FamilyParameter> fallback)
    {
        try { return first(); }
        catch (Autodesk.Revit.Exceptions.ArgumentException) { return fallback(); }
    }

    private static (ForgeTypeId group, string label) Group(ParameterRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.GroupId))
        {
            try
            {
                var g = new ForgeTypeId(rule.GroupId);
                return (g, string.IsNullOrEmpty(rule.GroupLabel) ? FamilyInspector.GroupLabel(g) : rule.GroupLabel);
            }
            catch { }
        }
        return (GroupTypeId.General, "Other");
    }

    /// <summary>
    /// The shared definition for a rule: looked up by GUID in Revit's current
    /// shared parameter file first (the office file), else created in the
    /// add-in's own file with the standard's GUID, name and data type.
    /// </summary>
    private static ExternalDefinition SharedDefinition(Autodesk.Revit.ApplicationServices.Application app,
                                                       ParameterRule rule, out string source)
    {
        if (rule.Guid == Guid.Empty)
            throw new InvalidOperationException("the standard records no GUID for this shared parameter");

        try
        {
            var file = app.OpenSharedParameterFile();
            if (file != null)
            {
                foreach (DefinitionGroup g in file.Groups)
                {
                    foreach (Definition d in g.Definitions)
                    {
                        if (d is ExternalDefinition ed && ed.GUID == rule.Guid)
                        {
                            source = "from the shared parameter file";
                            return ed;
                        }
                    }
                }
            }
        }
        catch { /* fall through to the add-in's file */ }

        if (string.IsNullOrWhiteSpace(rule.DataTypeId))
            throw new InvalidOperationException("the standard records no data type for it and the shared parameter file does not hold its GUID");

        var def = CrownMoldingParameters.ExternalDefinitionFor(
            app, rule.Name, rule.Guid, new ForgeTypeId(rule.DataTypeId), string.Empty, out string? err);
        if (def == null)
            throw new InvalidOperationException(err ?? "the shared definition could not be created");
        source = "created in the add-in's shared parameter file with the standard's GUID";
        return def;
    }

    private static FamilyParameter Require(FamilyManager fm, string name) =>
        FindParameter(fm, name) ?? throw new InvalidOperationException("the parameter is not in the family");

    private static FamilyParameter? FindParameter(FamilyManager fm, string name)
    {
        FamilyParameter? ci = null;
        foreach (FamilyParameter fp in fm.Parameters)
        {
            string n;
            try { n = fp.Definition.Name; } catch { continue; }
            if (string.Equals(n, name, StringComparison.Ordinal)) return fp;
            if (ci == null && string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) ci = fp;
        }
        return ci;
    }

    private sealed class WarningSwallower : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            foreach (var f in accessor.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning)
                    accessor.DeleteWarning(f);
            }
            return FailureProcessingResult.Continue;
        }
    }
}
