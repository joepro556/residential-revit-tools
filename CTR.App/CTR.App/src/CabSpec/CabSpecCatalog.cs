// =============================================================================
// CTR.App — CabSpec catalog (what the wizard offers, and what each choice
// sets in the master family)
// =============================================================================
// Revit-free. The catalog maps every TYPE tile to a master family file and the
// parameter values that configure it, every STYLE to parameter values, and the
// wizard's components / overrides to parameter names. The C# engine is a thin
// parameter driver — the geometry lives in the hand-built masters
// (Base_Cab_Std.rfa drives every drawer layout through Drwr.Qty).
//
// A CabSpec.json beside the masters replaces the built-in catalog, so names and
// values can be corrected without a rebuild ("Edit catalog" on the TYPE tab
// writes the built-in one there as a starting point). All lengths are INCHES.
//
// Built-in defaults were read from the user's own work (2026-10-14): the
// Drwr_Base_1..4 / Cab_Base_1D1W type catalogs (Cab.Width/Height/Depth,
// Drwr.Height, Pull.Type; type names "B9-1D1W8-P1"), Base_Cab_Std's formulas
// in the Revit journals (Drwr.Qty, Drwr.EQ, Height.T1/M1/B1) and the Spec.Cab
// example "S2-B32W-1D1W6". Style parameters and pull names are best guesses —
// the REVIEW tab checks every one against the real master before generating.
// =============================================================================

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CTR.App.CabSpec;

public enum CabCategory { Base, Wall, Tall }

public enum FrontKind { Door, Drawer, FalseFront }

/// <summary>How a style is drawn on the wizard's tiles (the family decides the real look).</summary>
public enum StyleLook { Slab, InsetShaker, OverlayShaker }

public enum PullLook { Knob, Bar, None }

/// <summary>One horizontal band of fronts, top to bottom.</summary>
public sealed class FrontRow
{
    public FrontKind Kind { get; set; } = FrontKind.Door;
    /// <summary>Fronts side by side in this band (2 = a pair of doors).</summary>
    public int Count { get; set; } = 1;
    /// <summary>Inches; 0 = share what the fixed bands leave.</summary>
    public double Height { get; set; }

    public FrontRow() { }
    public FrontRow(FrontKind kind, int count = 1, double height = 0)
    {
        Kind = kind; Count = count; Height = height;
    }
}

public sealed class SizePreset
{
    public string Name   { get; set; } = "";
    public double Inches { get; set; }

    public SizePreset() { }
    public SizePreset(string name, double inches) { Name = name; Inches = inches; }
}

public sealed class CategoryDef
{
    public CabCategory      Category { get; set; }
    /// <summary>Letter used in names: B / W / T.</summary>
    public string           Letter   { get; set; } = "B";
    public List<double>     Widths   { get; set; } = new();
    public List<SizePreset> Heights  { get; set; } = new();
    public List<SizePreset> Depths   { get; set; } = new();
}

public sealed class CabTypeDef
{
    public string       Id          { get; set; } = "";
    public string       Name        { get; set; } = "";
    public CabCategory  Category    { get; set; }
    /// <summary>Short code used in names: 1D, 1D1W, 3W …</summary>
    public string       Code        { get; set; } = "";
    /// <summary>Master .rfa — a file name in the masters folder, or a full path.</summary>
    public string       Master      { get; set; } = "";
    public List<FrontRow> Layout    { get; set; } = new();
    /// <summary>Fixed parameter values that make the master this type (text; lengths in inches).</summary>
    public Dictionary<string, string> Params { get; set; } = new();
    /// <summary>Drawers stacked in the box (drives the drawer count / equal sizes / heights controls).</summary>
    public int          Drawers     { get; set; }
    /// <summary>A drawer band over doors whose height the user sets (Drwr.Height).</summary>
    public bool         TopDrawer   { get; set; }
    /// <summary>Has a shelf behind its doors.</summary>
    public bool         Shelf       { get; set; }
    /// <summary>The "Other type" tile: drawer count picked on the SIZE tab.</summary>
    public bool         Custom      { get; set; }
    /// <summary>Width the tile is drawn at, inches.</summary>
    public double       SketchWidth { get; set; } = 18;
    public string?      Note        { get; set; }

    [JsonIgnore] public bool HasDoors   => Layout.Any(r => r.Kind == FrontKind.Door);
    [JsonIgnore] public bool HasDrawers => Drawers > 0 || Custom || Layout.Any(r => r.Kind == FrontKind.Drawer);
}

public sealed class StyleDef
{
    public string    Id          { get; set; } = "";
    public string    Name        { get; set; } = "";
    /// <summary>Style code used in names (S1, S2 …).</summary>
    public string    Code        { get; set; } = "";
    public StyleLook Look        { get; set; }
    public PullLook  PullLook    { get; set; } = PullLook.Bar;
    /// <summary>Pull.Type value this style uses unless overridden.</summary>
    public int?      PullType    { get; set; }
    public Dictionary<string, string> Params { get; set; } = new();
    public string?   Description { get; set; }
}

public sealed class PullDef
{
    public int    Value { get; set; }
    public string Name  { get; set; } = "";

    public PullDef() { }
    public PullDef(int value, string name) { Value = value; Name = name; }
    public override string ToString() => $"{Value} – {Name}";
}

/// <summary>The master-family parameter each wizard control writes. Blank = that control is off.</summary>
public sealed class CatalogParamNames
{
    public string  Width        { get; set; } = "Cab.Width";
    public string  Depth        { get; set; } = "Cab.Depth";
    public string  Height       { get; set; } = "Cab.Height";
    public string? Spec         { get; set; } = "Spec.Cab";
    public string? DrawerCount  { get; set; } = "Drwr.Qty";
    public string? DrawersEqual { get; set; } = "Drwr.EQ";
    /// <summary>Unequal drawer heights, top to bottom (the last drawer takes what is left).</summary>
    public List<string> DrawerHeights { get; set; } = new() { "Height.T1", "Height.M1", "Height.B1" };
    public string? TopDrawerHeight { get; set; } = "Drwr.Height";
    public string? Shelf        { get; set; } = "Shelf.Visible";
    public string? DrawerBoxes  { get; set; } = "show.Drwr";
    public string? StileWidth   { get; set; } = "Stile.Width";
    public string? RailWidth    { get; set; } = "Rail.Width";
    public string? PullType     { get; set; } = "Pull.Type";
    public string? Pulls        { get; set; }
    public string? Hinges       { get; set; } = "Hinges";
    public string? DoorInfill   { get; set; }
}

/// <summary>
/// Name patterns. Tokens: {Cat} Base/Wall/Tall · {C} B/W/T · {Code} · {CodeDH}
/// (code + top-drawer height, e.g. 1D1W8) · {W} {D} {H} {DH} inches · {S} style
/// code · {Pull} pull number.
/// </summary>
public sealed class CatalogNaming
{
    public string FamilyName { get; set; } = "Cab_{Cat}_{Code}_{S}";
    public string TypeName   { get; set; } = "{C}{W}-{CodeDH}-P{Pull}";
    public string Spec       { get; set; } = "{S}-{C}{W}W-{CodeDH}";
}

public sealed class CabSpecCatalog
{
    public const string FileName = "CabSpec.json";

    public int               Version     { get; set; } = 1;
    public string?           Comment     { get; set; }
    public CatalogParamNames Params      { get; set; } = new();
    public CatalogNaming     Naming      { get; set; } = new();
    public List<CategoryDef> Categories  { get; set; } = new();
    public List<CabTypeDef>  Types       { get; set; } = new();
    public List<StyleDef>    Styles      { get; set; } = new();
    public List<PullDef>     Pulls       { get; set; } = new();
    public List<string>      DoorInfills { get; set; } = new();

    /// <summary>"built-in" or the CabSpec.json path it came from.</summary>
    [JsonIgnore] public string  Source    { get; private set; } = "built-in";
    /// <summary>Why a CabSpec.json beside the masters was not used (null = fine / none there).</summary>
    [JsonIgnore] public string? LoadError { get; private set; }

    public CategoryDef CategoryFor(CabCategory c) =>
        Categories.FirstOrDefault(x => x.Category == c) ?? new CategoryDef { Category = c, Letter = c.ToString()[..1] };

    // -------------------------------------------------------------------------
    // Load / save
    // -------------------------------------------------------------------------

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
        WriteIndented               = true,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
        Converters                  = { new JsonStringEnumConverter() },
    };

    public static string? PathIn(string? mastersFolder) =>
        string.IsNullOrWhiteSpace(mastersFolder) ? null : Path.Combine(mastersFolder, FileName);

    /// <summary>The masters folder's CabSpec.json when there is a readable one, else the built-in catalog.</summary>
    public static CabSpecCatalog Load(string? mastersFolder)
    {
        string? path = PathIn(mastersFolder);
        if (path == null || !File.Exists(path)) return CreateDefault();
        try
        {
            var cat = JsonSerializer.Deserialize<CabSpecCatalog>(File.ReadAllText(path), Json);
            if (cat == null || cat.Types.Count == 0)
                return CreateDefault(loadError: $"{FileName} has no types; using the built-in catalog.");
            cat.Source = path;
            return cat;
        }
        catch (Exception ex)
        {
            return CreateDefault(loadError: $"{FileName} could not be read ({ex.Message}); using the built-in catalog.");
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    // -------------------------------------------------------------------------
    // Built-in catalog
    // -------------------------------------------------------------------------

    private const string BaseMaster = "Base_Cab_Std.rfa";

    public static CabSpecCatalog CreateDefault(string? loadError = null)
    {
        static List<double> Range(double from, double to, double step)
        {
            var list = new List<double>();
            for (double w = from; w <= to + 1e-9; w += step) list.Add(w);
            return list;
        }

        var cat = new CabSpecCatalog
        {
            Comment = "CabSpec catalog. Lengths are inches. Each type names its master family "
                    + "(a file in this folder) and the parameter values that configure it; styles, "
                    + "components and overrides write the parameters named under 'params'. "
                    + "Name tokens: {Cat} {C} {Code} {CodeDH} {W} {D} {H} {DH} {S} {Pull}.",
            LoadError = loadError,
        };

        cat.Categories.Add(new CategoryDef
        {
            Category = CabCategory.Base, Letter = "B",
            Widths   = Range(9, 48, 3),
            Heights  = { new("Kitchen", 34.5), new("Bathroom", 31.5) },
            Depths   = { new("Kitchen", 24),   new("Bathroom", 21) },
        });
        cat.Categories.Add(new CategoryDef
        {
            Category = CabCategory.Wall, Letter = "W",
            Widths   = Range(9, 48, 3),
            Heights  = { new("Standard", 30), new("Tall", 36), new("To ceiling", 42) },
            Depths   = { new("Standard", 12) },
        });
        cat.Categories.Add(new CategoryDef
        {
            Category = CabCategory.Tall, Letter = "T",
            Widths   = Range(15, 36, 3),
            Heights  = { new("84\"", 84), new("90\"", 90), new("96\"", 96) },
            Depths   = { new("Kitchen", 24) },
        });

        // ---- Tall / Wall: no masters yet ------------------------------------
        cat.Types.Add(new CabTypeDef
        {
            Id = "tall-3d", Name = "Pantry · 3 Doors", Category = CabCategory.Tall, Code = "3D",
            Master = "Cab_Tall_3D.rfa", SketchWidth = 18, Shelf = true,
            Layout = { new(FrontKind.Door), new(FrontKind.Door), new(FrontKind.Door) },
        });
        cat.Types.Add(new CabTypeDef
        {
            Id = "wall-1d", Name = "Wall · 1 Door", Category = CabCategory.Wall, Code = "1D",
            Master = "Cab_Wall_1D.rfa", SketchWidth = 15, Shelf = true,
            Layout = { new(FrontKind.Door) },
        });
        cat.Types.Add(new CabTypeDef
        {
            Id = "wall-2d", Name = "Wall · 2 Doors", Category = CabCategory.Wall, Code = "2D",
            Master = "Cab_Wall_2D.rfa", SketchWidth = 30, Shelf = true,
            Layout = { new(FrontKind.Door, 2) },
        });

        // ---- Base -------------------------------------------------------------
        cat.Types.Add(new CabTypeDef
        {
            Id = "base-1d", Name = "Base · 1 Door", Category = CabCategory.Base, Code = "1D",
            Master = "Cab_Base_1D.rfa", SketchWidth = 18, Shelf = true,
            Layout = { new(FrontKind.Door) },
        });
        cat.Types.Add(new CabTypeDef
        {
            Id = "base-1d1w", Name = "Base · Drawer over Door", Category = CabCategory.Base, Code = "1D1W",
            Master = "Cab_Base_1D1W.rfa", SketchWidth = 18, TopDrawer = true, Shelf = true,
            Layout = { new(FrontKind.Drawer, 1, 6), new(FrontKind.Door) },
            Note = "Base_Cab_Std + Door_Single nested in one family (the Cab_Base_1D1W pattern).",
        });
        for (int n = 1; n <= 4; n++)
        {
            var t = new CabTypeDef
            {
                Id = $"base-{n}w", Name = n == 1 ? "Base · 1 Drawer" : $"Base · {n} Drawers",
                Category = CabCategory.Base, Code = $"{n}W", Master = BaseMaster, SketchWidth = 18,
                Drawers = n, Params = { ["Drwr.Qty"] = n.ToString() },
            };
            for (int i = 0; i < n; i++) t.Layout.Add(new FrontRow(FrontKind.Drawer));
            cat.Types.Add(t);
        }
        cat.Types.Add(new CabTypeDef
        {
            Id = "base-2d2w", Name = "Base · 2 Drawers over 2 Doors", Category = CabCategory.Base, Code = "2D2W",
            Master = "Cab_Base_2D2W.rfa", SketchWidth = 36, TopDrawer = true, Shelf = true,
            Layout = { new(FrontKind.Drawer, 2, 6), new(FrontKind.Door, 2) },
        });
        cat.Types.Add(new CabTypeDef
        {
            Id = "base-2d", Name = "Base · 2 Doors", Category = CabCategory.Base, Code = "2D",
            Master = "Cab_Base_2D.rfa", SketchWidth = 36, Shelf = true,
            Layout = { new(FrontKind.Door, 2) },
        });
        cat.Types.Add(new CabTypeDef
        {
            Id = "base-custom", Name = "Other base", Category = CabCategory.Base, Code = "{N}W",
            Master = BaseMaster, SketchWidth = 18, Custom = true,
            Note = "Base_Cab_Std with the drawer count chosen on the SIZE tab; everything else in OVERRIDES.",
        });

        // ---- Styles (parameters: best guess, checked on REVIEW) ----------------
        cat.Styles.Add(new StyleDef
        {
            Id = "slab", Name = "Slab", Code = "S1", Look = StyleLook.Slab, PullLook = PullLook.Knob, PullType = 1,
            Params = { ["Drwr.Flat"] = "1", ["Door.Flush"] = "0" },
            Description = "Flat slab fronts, full overlay, knobs.",
        });
        cat.Styles.Add(new StyleDef
        {
            Id = "inset-shaker", Name = "Inset Shaker", Code = "S2", Look = StyleLook.InsetShaker, PullLook = PullLook.Bar, PullType = 2,
            Params = { ["Drwr.Flat"] = "0", ["Drwr.Recessed"] = "1", ["Door.Flush"] = "1" },
            Description = "Shaker fronts set flush inside the face frame, bar pulls.",
        });
        cat.Styles.Add(new StyleDef
        {
            Id = "overlay-shaker", Name = "Overlay Shaker", Code = "S3", Look = StyleLook.OverlayShaker, PullLook = PullLook.Bar, PullType = 2,
            Params = { ["Drwr.Flat"] = "0", ["Drwr.Recessed"] = "0", ["Door.Flush"] = "0" },
            Description = "Shaker fronts over the face frame, bar pulls.",
        });

        cat.Pulls.Add(new PullDef(1, "Knob"));
        cat.Pulls.Add(new PullDef(2, "Bar"));
        cat.Pulls.Add(new PullDef(3, "Arch"));
        cat.DoorInfills.AddRange(new[] { "Panel", "Glass" });
        return cat;
    }
}
