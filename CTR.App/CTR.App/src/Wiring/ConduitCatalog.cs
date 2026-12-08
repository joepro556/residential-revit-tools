// =============================================================================
// CTR.App — Conduit types and sizes (3D Wiring)
// =============================================================================
// What the project offers to draw the wiring with: every conduit type — with or
// without fittings, and whether it has a bend (no bend = pieces can't be joined)
// — and the trade sizes of its standard (Electrical Settings → Conduit Settings
// → Size) with each size's outside diameter and bend radius. Read in a command
// (an API context) and handed to the dialog as plain data.
//
// Default: the remembered type when it still exists and has a bend, else the
// first "without fittings" type with a bend (a run of bent conduit, bends
// counted in its length), else any type with a bend; the size nearest to the
// remembered one, else ½".
// =============================================================================

using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;

namespace CTR.App.Wiring;

/// <summary>A trade size: nominal (the size Revit schedules), outside diameter, bend radius (feet).</summary>
internal sealed record ConduitSizeChoice(double Nominal, double Outer, double BendRadius, string Label);

internal sealed class ConduitTypeChoice
{
    public ConduitTypeChoice(long id, string name, bool withFittings, bool hasBend, List<ConduitSizeChoice> sizes)
    {
        Id = id; Name = name; WithFittings = withFittings; HasBend = hasBend; Sizes = sizes;
    }

    public long   Id           { get; }
    public string Name         { get; }
    public bool   WithFittings { get; }
    public bool   HasBend      { get; }
    public List<ConduitSizeChoice> Sizes { get; }

    public string Display => $"{Name} ({(WithFittings ? "with fittings" : "without fittings")})"
                           + (HasBend ? "" : " — no bend set");
}

/// <summary>The conduit a run is drawn with.</summary>
internal sealed class ConduitSpec
{
    public ElementId TypeId       { get; init; } = ElementId.InvalidElementId;
    public string    TypeName     { get; init; } = "";
    public bool      WithFittings { get; init; }
    public double    Nominal      { get; init; }
    public double    Outer        { get; init; }
    public double    BendRadius   { get; init; }
    public string    SizeLabel    { get; init; } = "";
}

internal static class ConduitCatalog
{
    public static List<ConduitTypeChoice> Read(Document doc)
    {
        var standards = Standards(doc);
        var list = new List<ConduitTypeChoice>();
        foreach (var t in new FilteredElementCollector(doc).OfClass(typeof(ConduitType)).Cast<ConduitType>())
        {
            try
            {
                string std = StandardOf(t);
                var sizes = standards.TryGetValue(std, out var s) && s.Count > 0
                    ? s
                    : standards.Values.SelectMany(v => v).GroupBy(x => Math.Round(x.Nominal * 1e4))
                               .Select(g => g.First()).OrderBy(x => x.Nominal).ToList();
                list.Add(new ConduitTypeChoice(t.Id.Value, t.Name, IsWithFitting(t), HasBend(t), sizes));
            }
            catch { /* a type we can't read isn't offered */ }
        }
        return list.OrderBy(c => c.HasBend ? 0 : 1).ThenBy(c => c.WithFittings ? 1 : 0)
                   .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>The type to preselect (see the header), or null when none has a bend.</summary>
    public static ConduitTypeChoice? DefaultType(IReadOnlyList<ConduitTypeChoice> types, string? preferred)
    {
        var usable = types.Where(t => t.HasBend).ToList();
        return usable.FirstOrDefault(t => string.Equals(t.Name, preferred, StringComparison.CurrentCultureIgnoreCase))
            ?? usable.FirstOrDefault(t => !t.WithFittings)
            ?? usable.FirstOrDefault();
    }

    /// <summary>The size nearest <paramref name="nominal"/> (feet).</summary>
    public static ConduitSizeChoice? SizeFor(ConduitTypeChoice type, double nominal)
        => type.Sizes.OrderBy(s => Math.Abs(s.Nominal - nominal)).FirstOrDefault();

    /// <summary>The conduit to draw with, or null when the project has no conduit type with a bend.</summary>
    public static ConduitSpec? Resolve(IReadOnlyList<ConduitTypeChoice> types, string? typeName, double nominal)
    {
        var type = DefaultType(types, typeName);
        if (type == null) return null;
        var size = SizeFor(type, nominal);
        double nom = size?.Nominal ?? nominal;
        return new ConduitSpec
        {
            TypeId       = new ElementId(type.Id),
            TypeName     = type.Name,
            WithFittings = type.WithFittings,
            Nominal      = nom,
            Outer        = size?.Outer > 0 ? size.Outer : nom * 1.4,
            BendRadius   = size?.BendRadius > 0 ? size.BendRadius : nom * 6,
            SizeLabel    = size?.Label ?? TradeLabel(nom),
        };
    }

    /// <summary>½", ¾", 1", 1-¼" … for inch sizes; "21 mm" for metric ones.</summary>
    public static string TradeLabel(double feet)
    {
        double inches = feet * 12;
        double eighths = Math.Round(inches * 8);
        if (Math.Abs(inches * 8 - eighths) > 0.05) return $"{feet * 304.8:0} mm";
        int whole = (int)(eighths / 8);
        int rest = (int)(eighths % 8);
        if (rest == 0) return $"{whole}\"";
        int num = rest, den = 8;
        while (num % 2 == 0) { num /= 2; den /= 2; }
        return whole > 0 ? $"{whole}-{num}/{den}\"" : $"{num}/{den}\"";
    }

    // -------------------------------------------------------------------------

    /// <summary>Trade sizes per conduit standard (EMT, RMC, …), smallest first.</summary>
    private static Dictionary<string, List<ConduitSizeChoice>> Standards(Document doc)
    {
        var map = new Dictionary<string, List<ConduitSizeChoice>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var settings = ConduitSizeSettings.GetConduitSizeSettings(doc);
            foreach (KeyValuePair<string, ConduitSizes> kv in settings)
            {
                var sizes = new List<ConduitSizeChoice>();
                foreach (ConduitSize s in kv.Value)
                {
                    if (!s.UsedInSizeLists || s.NominalDiameter <= 0) continue;
                    sizes.Add(new ConduitSizeChoice(s.NominalDiameter, s.OuterDiameter, s.BendRadius, TradeLabel(s.NominalDiameter)));
                }
                map[kv.Key] = sizes.OrderBy(s => s.Nominal).ToList();
            }
        }
        catch { /* no size table: sizes fall back to the setting */ }
        return map;
    }

    private static string StandardOf(ConduitType t)
    {
        try
        {
            var p = t.get_Parameter(BuiltInParameter.CONDUIT_STANDARD_TYPE_PARAM);
            if (p == null) return "";
            return (p.StorageType == StorageType.String ? p.AsString() : p.AsValueString()) ?? "";
        }
        catch { return ""; }
    }

    private static bool IsWithFitting(ConduitType t)
    {
        try { return t.IsWithFitting; }
        catch { return false; }
    }

    /// <summary>True when the type has a bend (elbow) family — without one, pieces can't be joined.</summary>
    private static bool HasBend(ConduitType t)
    {
        try { if (t.Elbow != null) return true; } catch { }
        foreach (var bip in new[] { BuiltInParameter.RBS_CURVETYPE_DEFAULT_BEND_PARAM, BuiltInParameter.RBS_CURVETYPE_DEFAULT_ELBOW_PARAM })
        {
            try
            {
                var id = t.get_Parameter(bip)?.AsElementId();
                if (id != null && id != ElementId.InvalidElementId) return true;
            }
            catch { }
        }
        return false;
    }
}
