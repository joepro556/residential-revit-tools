// =============================================================================
// CTR.App — Wall Placer
// =============================================================================
// Places one Revit Wall per ACA wall instance from the export JSON. The
// non-trivial bit is the geometry: ACA walls are drawn clockwise along their
// core-face exterior, but Wall.Create takes a CENTERLINE curve. We compute
// the centerline by shifting the start/end points toward the wall's interior
// (right-perpendicular of the direction vector) by the centerline-to-core-
// exterior distance, then set WALL_KEY_REF_PARAM to CoreExterior so Revit
// continues to interpret the line as the original ACA reference.
//
// This file mirrors place_wall_instance() in script.py (lines 421–489) line-
// for-line by design: the Python implementation has been validated against
// real ACA exports and reproducing its behaviour exactly is the goal.
//
// Caller owns the surrounding Transaction.
// =============================================================================

using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace CTR.App.Cad2Revit;

public sealed class WallPlacer
{
    private readonly Document _doc;
    private readonly IReadOnlyDictionary<string, WallType> _wallTypesByAcaStyle;
    private readonly Level _targetLevel;

    /// <summary>ACA element handle → placed Revit Wall (used to resolve door/window hosts later).</summary>
    public Dictionary<string, Wall> AcaHandleToWall { get; } = new(StringComparer.Ordinal);

    public WallPlacer(Document doc, IReadOnlyDictionary<string, WallType> wallTypesByAcaStyle, Level targetLevel)
    {
        _doc = doc;
        _wallTypesByAcaStyle = wallTypesByAcaStyle;
        _targetLevel = targetLevel;
    }

    public PlaceWallResult TryPlace(JsonObject inst)
    {
        string styleName = inst.GetString("styleName");
        if (!_wallTypesByAcaStyle.TryGetValue(styleName, out var wt))
            return PlaceWallResult.Fail($"No wall type for style '{styleName}'");

        var sp = inst.FirstPoint("startPoint");
        var ep = inst.FirstPoint("endPoint");
        if (sp is null || ep is null)
            return PlaceWallResult.Fail("Missing start/end");

        double sx = InchesToFeet(sp.Value.X), sy = InchesToFeet(sp.Value.Y);
        double ex = InchesToFeet(ep.Value.X), ey = InchesToFeet(ep.Value.Y);

        // Guard against zero-length walls.
        double dx = ex - sx, dy = ey - sy;
        double length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 0.01)
            return PlaceWallResult.Fail("Zero-length wall");

        if (inst.GetBool("isCurved"))
            return PlaceWallResult.Fail("Curved wall (skipped in Phase 1)");

        // ACA walls are drawn clockwise along their core-face exterior, so
        // the start/end points represent the core-face-exterior line — not
        // the centerline that Wall.Create expects. Shift the curve toward
        // the interior (right-perpendicular of direction in plan, since
        // Revit's exterior is on the left of direction, matching ACA's
        // clockwise convention) by the centerline-to-core-exterior distance.
        double offsetFt = CoreExteriorOffsetFromCenterline(wt);
        if (offsetFt > 0)
        {
            double ux = dx / length, uy = dy / length;
            // right-perpendicular = (uy, -ux) — points to the interior
            double ox = uy * offsetFt, oy = -ux * offsetFt;
            sx += ox; sy += oy;
            ex += ox; ey += oy;
        }

        // Curve on the level plane (Z=0). Elevation handled via level/offset.
        XYZ start = new(sx, sy, 0.0);
        XYZ end   = new(ex, ey, 0.0);
        Line curve;
        try { curve = Line.CreateBound(start, end); }
        catch (Exception lex) { return PlaceWallResult.Fail($"Line failed: {lex.Message}"); }

        double heightInches = inst.FirstNumeric(HeightKeys) ?? 0.0;
        double heightFt = InchesToFeet(heightInches);
        if (heightFt <= 0)
        {
            // Height missing from export — Wall.Create requires > 0, so use a
            // conservative fallback. User can fix post-import.
            heightFt = 10.0;
        }

        Wall wall;
        try
        {
            wall = Wall.Create(
                _doc, curve, wt.Id, _targetLevel.Id, heightFt, 0.0,
                flip: false, structural: false);

            try
            {
                Parameter? locParam = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
                if (locParam != null && !locParam.IsReadOnly)
                {
                    // WallLocationLine.CoreExterior == 4
                    locParam.Set(4);
                }
            }
            catch
            {
                // Best effort — wall is placed regardless of reference-line tweak.
            }
        }
        catch (Exception cex)
        {
            return PlaceWallResult.Fail($"Wall.Create failed: {cex.Message}");
        }

        // Index by ACA handle so doors/windows can resolve their host.
        string handle = inst.GetString("handle");
        if (handle.Length > 0)
            AcaHandleToWall[handle] = wall;

        return PlaceWallResult.Ok(wall);
    }

    // -------------------------------------------------------------------------
    // Geometry helpers (faithful to the Python implementation)
    // -------------------------------------------------------------------------

    private static readonly string[] HeightKeys =
    {
        "height", "baseHeight", "heightAboveBase",
        "wallHeight", "overallHeight",
    };

    private static double InchesToFeet(double v) => v / 12.0;

    /// <summary>
    /// Distance (feet) from a wall type's centerline to its core-face
    /// exterior, measured toward the exterior side. For a wall type with no
    /// compound structure (treated as solid core) this is half the total
    /// width.
    /// </summary>
    private static double CoreExteriorOffsetFromCenterline(WallType wt)
    {
        double totalW;
        try { totalW = wt.Width; }
        catch { return 0.0; }
        if (totalW <= 0) return 0.0;

        CompoundStructure? cs;
        try { cs = wt.GetCompoundStructure(); }
        catch { cs = null; }
        if (cs == null) return totalW / 2.0;

        int firstCore;
        IList<CompoundStructureLayer> layers;
        try
        {
            firstCore = cs.GetFirstCoreLayerIndex();
            layers    = cs.GetLayers();
        }
        catch
        {
            return totalW / 2.0;
        }

        double exteriorLayersW = 0.0;
        for (int i = 0; i < firstCore && i < layers.Count; i++)
        {
            try { exteriorLayersW += layers[i].Width; }
            catch { /* skip bad layer */ }
        }
        return (totalW / 2.0) - exteriorLayersW;
    }
}

public sealed record PlaceWallResult(bool Success, string Message, Wall? Wall)
{
    public static PlaceWallResult Ok(Wall w)         => new(true,  "placed", w);
    public static PlaceWallResult Fail(string why)   => new(false, why,      null);
}
