// =============================================================================
// CTR.App — CabSpec request → generation plan (+ check against a master)
// =============================================================================
// Revit-free. The wizard fills a CabSpecRequest; CabSpecPlanner turns it into
// the exact family name, type names and parameter values the generator will
// write, and CabSpecPlanner.Check marks each value against the master's real
// parameters (MasterInventory) so the REVIEW tab shows what will happen before
// anything is generated. Values are text, lengths in inches; the generator
// converts them by each parameter's data type.
// =============================================================================

using System.Globalization;
using System.Text.RegularExpressions;

namespace CTR.App.CabSpec;

public enum CabSpecOutput { LoadableFamily, Project }

public sealed class CabSpecRequest
{
    public CabTypeDef   Type      { get; set; } = new();
    /// <summary>Null = Custom style (everything from OVERRIDES).</summary>
    public StyleDef?    Style     { get; set; }
    public List<double> Widths    { get; set; } = new();
    public double       Depth     { get; set; }
    public double       Height    { get; set; }

    // Components (null = leave the master's value)
    public int?         DrawerCount   { get; set; }
    public bool?        DrawersEqual  { get; set; }
    /// <summary>Unequal drawer heights, top down (one fewer than the drawers).</summary>
    public List<double> DrawerHeights { get; set; } = new();
    public double?      TopDrawerHeight { get; set; }
    public bool?        Shelf         { get; set; }
    public bool?        DrawerBoxes   { get; set; }

    // Overrides (null = not overridden)
    public double?      StileWidth { get; set; }
    public double?      RailWidth  { get; set; }
    public int?         PullType   { get; set; }
    public bool?        Pulls      { get; set; }
    public bool?        Hinges     { get; set; }
    public string?      DoorInfill { get; set; }

    // Output
    public CabSpecOutput Output           { get; set; } = CabSpecOutput.LoadableFamily;
    public string?       OutputFolder     { get; set; }
    public bool          TypeCatalog      { get; set; } = true;
    /// <summary>Parameters written as type-catalog columns.</summary>
    public HashSet<string> CatalogParams  { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Title of the open project the family is loaded into (Output = Project).</summary>
    public string?       TargetProject    { get; set; }
}

public enum ValueKind { Length, Integer, YesNo, Text }

public sealed class PlannedValue
{
    public string    Name     { get; init; } = "";
    /// <summary>Text; lengths in inches, Yes/No as 1/0.</summary>
    public string    Value    { get; init; } = "";
    public ValueKind Kind     { get; init; }
    /// <summary>Type, Style, Size, Component, Override.</summary>
    public string    Source   { get; init; } = "";
    /// <summary>Differs per family type (made a type parameter when the master has it as instance).</summary>
    public bool      PerType  { get; init; }
    /// <summary>Generation stops when a required parameter is missing from the master.</summary>
    public bool      Required { get; init; }
}

public sealed class PlannedType
{
    public string             Name   { get; init; } = "";
    public double             Width  { get; init; }
    public string?            Spec   { get; init; }
    public List<PlannedValue> Values { get; } = new();
}

public sealed class GenerationPlan
{
    public string             FamilyName { get; set; } = "";
    public string             MasterPath { get; set; } = "";
    /// <summary>Written on every type.</summary>
    public List<PlannedValue> Shared     { get; } = new();
    public List<PlannedType>  Types      { get; } = new();
    public List<string>       Errors     { get; } = new();

    /// <summary>Every parameter the plan writes, shared first, then the per-type ones (one entry each).</summary>
    public IEnumerable<PlannedValue> AllNames =>
        Shared.Concat(Types.Count > 0 ? Types[0].Values : Enumerable.Empty<PlannedValue>());
}

// ---------------------------------------------------------------------------------
// Master inventory (filled by MasterInventoryReader inside Revit)
// ---------------------------------------------------------------------------------

public sealed class MasterParam
{
    public string    Name        { get; init; } = "";
    public bool      IsInstance  { get; init; }
    public bool      IsShared    { get; init; }
    public bool      IsReporting { get; init; }
    public string?   Formula     { get; init; }
    /// <summary>Length, Integer, YesNo, Text, Number, Material, Other.</summary>
    public string    DataType    { get; init; } = "";
    /// <summary>Current type's value, formatted (lengths in inches).</summary>
    public string?   Value       { get; init; }
}

public sealed class MasterInventory
{
    public string Path       { get; init; } = "";
    public DateTime Stamp    { get; init; }
    public string FamilyName { get; init; } = "";
    public string Category   { get; init; } = "";
    public List<string> TypeNames { get; } = new();
    public Dictionary<string, MasterParam> Params { get; } = new(StringComparer.Ordinal);
    public string? Error     { get; init; }
}

public enum CheckStatus { NotChecked, Ok, BecomesType, InstanceDefault, Formula, Reporting, MissingOptional, MissingRequired, WrongKind }

public sealed class CheckedValue
{
    public PlannedValue Value  { get; init; } = new();
    public CheckStatus  Status { get; init; }
    public string       Note   { get; init; } = "";
    public bool Blocking => Status is CheckStatus.MissingRequired or CheckStatus.WrongKind;
}

// ---------------------------------------------------------------------------------
// Planner
// ---------------------------------------------------------------------------------

public static class CabSpecPlanner
{
    public static string Num(double inches) =>
        Math.Round(inches, 4).ToString("0.####", CultureInfo.InvariantCulture);

    public static string ResolveMaster(string? mastersFolder, string master)
    {
        if (string.IsNullOrWhiteSpace(master)) return "";
        if (System.IO.Path.IsPathRooted(master)) return master;
        return string.IsNullOrWhiteSpace(mastersFolder) ? master : System.IO.Path.Combine(mastersFolder, master);
    }

    /// <summary>The code with {N} filled in (Other base: 0W … 4W).</summary>
    public static string CodeFor(CabSpecRequest r) =>
        r.Type.Code.Replace("{N}", (r.DrawerCount ?? r.Type.Drawers).ToString(CultureInfo.InvariantCulture));

    public static int PullFor(CabSpecRequest r, CabSpecCatalog cat)
    {
        if (r.PullType.HasValue) return r.PullType.Value;
        if (r.Style?.PullType is int s) return s;
        if (cat.Params.PullType != null && r.Type.Params.TryGetValue(cat.Params.PullType, out var v)
            && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int t)) return t;
        return cat.Pulls.FirstOrDefault()?.Value ?? 1;
    }

    public static string StyleCode(CabSpecRequest r) => r.Style?.Code ?? "SX";

    public static string Expand(string pattern, CabSpecRequest r, CabSpecCatalog cat, double width)
    {
        var category = cat.CategoryFor(r.Type.Category);
        string code  = CodeFor(r);
        string dh    = r.Type.TopDrawer && r.TopDrawerHeight.HasValue ? Num(r.TopDrawerHeight.Value) : "";
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Cat"]    = r.Type.Category.ToString(),
            ["C"]      = category.Letter,
            ["Code"]   = code,
            ["CodeDH"] = code + dh,
            ["W"]      = Num(width),
            ["D"]      = Num(r.Depth),
            ["H"]      = Num(r.Height),
            ["DH"]     = dh,
            ["S"]      = StyleCode(r),
            ["Pull"]   = PullFor(r, cat).ToString(CultureInfo.InvariantCulture),
        };
        string s = Regex.Replace(pattern ?? "", @"\{(\w+)\}",
            m => tokens.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);
        return Sanitize(s);
    }

    /// <summary>Strip what Revit refuses in family / type names and file names.</summary>
    public static string Sanitize(string name)
    {
        var bad = System.IO.Path.GetInvalidFileNameChars().Concat(new[] { '{', '}', '[', ']', ';', ':', '|', '\\', '`', '~' }).ToHashSet();
        var chars = name.Select(c => bad.Contains(c) ? '_' : c).ToArray();
        return new string(chars).Trim();
    }

    public static GenerationPlan Build(CabSpecCatalog cat, CabSpecRequest r, string? mastersFolder)
    {
        var p    = cat.Params;
        var plan = new GenerationPlan
        {
            MasterPath = ResolveMaster(mastersFolder, r.Type.Master),
            FamilyName = Expand(cat.Naming.FamilyName, r, cat, r.Widths.FirstOrDefault()),
        };

        // ---- shared values: later sources win ---------------------------------
        var shared = new Dictionary<string, PlannedValue>(StringComparer.Ordinal);
        var order  = new List<string>();
        void Put(string? name, string value, ValueKind kind, string source, bool required = false)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            if (!shared.ContainsKey(name)) order.Add(name);
            shared[name] = new PlannedValue { Name = name, Value = value, Kind = kind, Source = source, Required = required };
        }
        static string YesNo(bool b) => b ? "1" : "0";

        foreach (var kv in r.Type.Params)  Put(kv.Key, kv.Value, Guess(kv.Value), "Type");
        if (r.Style != null)
            foreach (var kv in r.Style.Params) Put(kv.Key, kv.Value, Guess(kv.Value), "Style");
        if (r.Style?.PullType is int stylePull) Put(p.PullType, stylePull.ToString(CultureInfo.InvariantCulture), ValueKind.Integer, "Style");

        if (r.Type.Custom && r.DrawerCount.HasValue)
            Put(p.DrawerCount, r.DrawerCount.Value.ToString(CultureInfo.InvariantCulture), ValueKind.Integer, "Component", required: true);
        int drawers = r.Type.Custom ? (r.DrawerCount ?? 0) : r.Type.Drawers;
        if (drawers > 1 && r.DrawersEqual.HasValue)
        {
            Put(p.DrawersEqual, YesNo(r.DrawersEqual.Value), ValueKind.YesNo, "Component");
            if (!r.DrawersEqual.Value)
            {
                for (int i = 0; i < r.DrawerHeights.Count && i < p.DrawerHeights.Count && i < drawers - 1; i++)
                    Put(p.DrawerHeights[i], Num(r.DrawerHeights[i]), ValueKind.Length, "Override");
            }
        }
        if (r.Type.TopDrawer && r.TopDrawerHeight.HasValue)
            Put(p.TopDrawerHeight, Num(r.TopDrawerHeight.Value), ValueKind.Length, "Component");
        if (r.Type.Shelf && r.Shelf.HasValue)
            Put(p.Shelf, YesNo(r.Shelf.Value), ValueKind.YesNo, "Component");
        if (drawers > 0 && r.DrawerBoxes.HasValue)
            Put(p.DrawerBoxes, YesNo(r.DrawerBoxes.Value), ValueKind.YesNo, "Component");

        if (r.StileWidth.HasValue) Put(p.StileWidth, Num(r.StileWidth.Value), ValueKind.Length, "Override");
        if (r.RailWidth.HasValue)  Put(p.RailWidth,  Num(r.RailWidth.Value),  ValueKind.Length, "Override");
        if (r.PullType.HasValue)   Put(p.PullType,   r.PullType.Value.ToString(CultureInfo.InvariantCulture), ValueKind.Integer, "Override");
        if (r.Pulls.HasValue)      Put(p.Pulls,      YesNo(r.Pulls.Value),  ValueKind.YesNo, "Override");
        if (r.Hinges.HasValue)     Put(p.Hinges,     YesNo(r.Hinges.Value), ValueKind.YesNo, "Override");
        if (!string.IsNullOrEmpty(r.DoorInfill)) Put(p.DoorInfill, r.DoorInfill!, ValueKind.Text, "Override");

        // The size parameters vary per type — never also write them as shared values.
        var perTypeNames = new HashSet<string>(new[] { p.Width, p.Depth, p.Height, p.Spec ?? "" }.Where(n => n.Length > 0), StringComparer.Ordinal);
        foreach (var name in order.Where(n => !perTypeNames.Contains(n))) plan.Shared.Add(shared[name]);

        // ---- one type per width ------------------------------------------------
        foreach (double w in r.Widths.Distinct().OrderBy(x => x))
        {
            var spec = string.IsNullOrWhiteSpace(p.Spec) ? null : Expand(cat.Naming.Spec, r, cat, w);
            var t = new PlannedType { Name = Expand(cat.Naming.TypeName, r, cat, w), Width = w, Spec = spec };
            t.Values.Add(new PlannedValue { Name = p.Width,  Value = Num(w),        Kind = ValueKind.Length, Source = "Size", PerType = true, Required = true });
            t.Values.Add(new PlannedValue { Name = p.Depth,  Value = Num(r.Depth),  Kind = ValueKind.Length, Source = "Size", PerType = true, Required = true });
            t.Values.Add(new PlannedValue { Name = p.Height, Value = Num(r.Height), Kind = ValueKind.Length, Source = "Size", PerType = true, Required = true });
            if (spec != null)
                t.Values.Add(new PlannedValue { Name = p.Spec!, Value = spec, Kind = ValueKind.Text, Source = "Name", PerType = true });
            plan.Types.Add(t);
        }

        // ---- sanity ---------------------------------------------------------------
        if (plan.Types.Count == 0) plan.Errors.Add("Pick at least one width.");
        if (string.IsNullOrWhiteSpace(plan.FamilyName)) plan.Errors.Add("The family name pattern gives an empty name.");
        var dupes = plan.Types.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dupes.Count > 0)
            plan.Errors.Add("Two sizes would get the same type name (" + string.Join(", ", dupes)
                          + ") — the type name pattern needs {W}.");
        return plan;
    }

    private static ValueKind Guess(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ? ValueKind.Integer
      : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? ValueKind.Length
      : ValueKind.Text;

    // -------------------------------------------------------------------------
    // Check against the master
    // -------------------------------------------------------------------------

    public static List<CheckedValue> Check(GenerationPlan plan, MasterInventory? inv)
    {
        var list = new List<CheckedValue>();
        foreach (var v in plan.AllNames)
        {
            if (inv == null || inv.Error != null)
            {
                list.Add(new CheckedValue { Value = v, Status = CheckStatus.NotChecked, Note = "not checked yet" });
                continue;
            }
            if (!inv.Params.TryGetValue(v.Name, out var mp))
            {
                list.Add(v.Required
                    ? new CheckedValue { Value = v, Status = CheckStatus.MissingRequired, Note = "not in the master" }
                    : new CheckedValue { Value = v, Status = CheckStatus.MissingOptional, Note = "not in the master — skipped" });
                continue;
            }
            if (mp.IsReporting)
            {
                list.Add(new CheckedValue { Value = v, Status = CheckStatus.Reporting, Note = "reporting parameter — skipped" });
                continue;
            }
            if (!string.IsNullOrEmpty(mp.Formula))
            {
                list.Add(new CheckedValue
                {
                    Value = v, Status = v.Required ? CheckStatus.WrongKind : CheckStatus.Formula,
                    Note = $"set by formula ({mp.Formula})" + (v.Required ? "" : " — skipped"),
                });
                continue;
            }
            if (!KindFits(v, mp))
            {
                list.Add(new CheckedValue
                {
                    Value = v, Status = v.Required ? CheckStatus.WrongKind : CheckStatus.MissingOptional,
                    Note = $"the master's {v.Name} is {mp.DataType}, the value is not" + (v.Required ? "" : " — skipped"),
                });
                continue;
            }
            if (mp.IsInstance)
            {
                list.Add(v.PerType
                    ? new CheckedValue { Value = v, Status = CheckStatus.BecomesType, Note = "instance in the master — made a type parameter" }
                    : new CheckedValue { Value = v, Status = CheckStatus.InstanceDefault, Note = "instance — every type's default" });
                continue;
            }
            list.Add(new CheckedValue { Value = v, Status = CheckStatus.Ok, Note = "type parameter" });
        }
        return list;
    }

    private static bool KindFits(PlannedValue v, MasterParam mp)
    {
        bool isInt   = int.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        bool isNum   = double.TryParse(v.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
        return mp.DataType switch
        {
            "Length" or "Number" => isNum,
            "Integer"            => isInt,
            "YesNo"              => v.Value is "0" or "1" || v.Value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                                    || v.Value.Equals("no", StringComparison.OrdinalIgnoreCase)
                                    || v.Value.Equals("true", StringComparison.OrdinalIgnoreCase)
                                    || v.Value.Equals("false", StringComparison.OrdinalIgnoreCase),
            "Text" or "Material" => true,
            _                    => false,
        };
    }
}
