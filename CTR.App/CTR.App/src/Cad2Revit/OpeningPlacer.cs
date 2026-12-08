// =============================================================================
// CTR.App — Opening Placer
// =============================================================================
// Places doors and windows on previously-created host walls. The opening's
// host is identified by an ACA handle that WallPlacer indexed during the
// wall-instance pass; if the handle isn't in that index, the opening is
// reported as a failure for the user to investigate.
//
// Width / height / sill values from the ACA export are pushed into the
// matching Revit instance parameters when present (best-effort — missing
// or read-only params are silently skipped).
//
// Caller owns the surrounding Transaction.
// =============================================================================

using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace CTR.App.Cad2Revit;

public static class OpeningPlacer
{
    public static readonly string[] LocationKeys =
    {
        "location", "insertionPoint", "position", "origin", "basePoint",
    };

    public static readonly string[] HostKeys =
    {
        "hostHandle", "wallHandle", "ownerHandle", "anchoredHostHandle",
        "hostId", "wallId", "ownerId",
    };

    private static readonly string[] WidthKeys  = { "width",  "openingWidth",  "overallWidth"  };
    private static readonly string[] HeightKeys = { "height", "openingHeight", "overallHeight" };
    private static readonly string[] SillKeys   = { "sillHeight", "sill", "headHeight" };

    /// <summary>
    /// Place a door or window on a wall, applying the ACA → Revit insertion
    /// convention shift.
    ///
    /// ACA stores the opening's location at the LEFT side of the opening
    /// (along the wall's run direction). Revit places family instances at
    /// the CENTER. So by default we shift the location by half the opening's
    /// width along the wall direction.
    ///
    /// <paramref name="offsetOverrideInches"/> bypasses the half-width
    /// default — useful when a specific family has a non-centered insertion
    /// point or the user wants a fixed offset. Negative values shift the
    /// other way along the direction vector.
    ///
    /// <paramref name="flipFacing"/> calls <see cref="FamilyInstance.flipFacing"/>
    /// after placement so the door swings to the other side of the wall —
    /// driven by the MapEditor's per-row Flip checkbox.
    /// </summary>
    public static PlaceOpeningResult TryPlace(
        Document doc,
        JsonObject opening,
        FamilySymbol symbol,
        Wall hostWall,
        Level targetLevel,
        double? offsetOverrideInches = null,
        bool   flipFacing            = false)
    {
        var pt = opening.FirstPoint(LocationKeys);
        if (pt is null)
            return PlaceOpeningResult.Fail("no insertion point");

        // Z of the opening is relative to the host wall's base. The wall was
        // created on targetLevel, so its base sits at that level's elevation —
        // the opening's absolute insertion Z must therefore include it. Without
        // this, every import to a level above Level 1 places the opening down
        // at elevation ~0, below the wall, and Revit can't host it ("can't find
        // the host wall"). On Level 1 (elevation 0) the term is 0, so this is a
        // no-op there — which is why the bug only showed on upper floors.
        double xInches = pt.Value.X;
        double yInches = pt.Value.Y;
        double zInches = pt.Value.Z;

        // Apply the ACA-to-Revit insertion shift along the wall direction.
        // Default: half the opening's width. Override: caller-supplied value.
        // The opening's "direction" field on the export is a unit vector
        // along the host wall — exactly what we need to shift along.
        double offsetInches;
        if (offsetOverrideInches.HasValue)
        {
            offsetInches = offsetOverrideInches.Value;
        }
        else
        {
            double widthInches = opening.FirstNumeric(WidthKeys) ?? 0.0;
            offsetInches = widthInches / 2.0;
        }

        if (Math.Abs(offsetInches) > 1e-6)
        {
            var dir = TryReadDirection(opening);
            if (dir.HasValue)
            {
                xInches += dir.Value.X * offsetInches;
                yInches += dir.Value.Y * offsetInches;
            }
        }

        double zFeet = targetLevel.Elevation + InchesToFeet(zInches);
        XYZ location = new(InchesToFeet(xInches), InchesToFeet(yInches), zFeet);

        ActivateSymbol(symbol);

        FamilyInstance fi;
        try
        {
            fi = doc.Create.NewFamilyInstance(
                location, symbol, hostWall, targetLevel, StructuralType.NonStructural);
        }
        catch (Exception ex)
        {
            return PlaceOpeningResult.Fail($"NewFamilyInstance failed: {ex.Message}");
        }

        // Try to push width/height/sill from the ACA export into Revit params.
        // Doors expose DOOR_WIDTH/DOOR_HEIGHT; windows reuse the same family-
        // instance dimensions. The sill uses INSTANCE_SILL_HEIGHT_PARAM on
        // both. TrySetDim no-ops on missing/read-only params so each call
        // is independent.
        TrySetDim(fi, BuiltInParameter.DOOR_WIDTH,                opening.FirstNumeric(WidthKeys));
        TrySetDim(fi, BuiltInParameter.DOOR_HEIGHT,               opening.FirstNumeric(HeightKeys));
        TrySetDim(fi, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, opening.FirstNumeric(SillKeys));

        if (flipFacing)
        {
            try { fi.flipFacing(); }
            catch { /* not all family instances support flipFacing — silently skip */ }
        }

        return PlaceOpeningResult.Ok();
    }

    /// <summary>
    /// Read the opening's "direction" field as a 2D unit vector (z ignored).
    /// The ACA export writes it as {"x":..,"y":..,"z":..}. Returns null if
    /// the field isn't present or isn't a vector — caller falls back to
    /// "no shift" (the insertion stays at the ACA location).
    /// </summary>
    private static (double X, double Y)? TryReadDirection(JsonObject opening)
    {
        if (opening["direction"] is not JsonObject dir) return null;
        double? x = dir.FirstNumeric("x");
        double? y = dir.FirstNumeric("y");
        if (x is null || y is null) return null;
        double len = Math.Sqrt(x.Value * x.Value + y.Value * y.Value);
        if (len < 1e-9) return null;
        return (x.Value / len, y.Value / len);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Activate one symbol. The follow-up Regenerate() is the caller's
    /// responsibility — batching activations and regenerating once per
    /// stage avoids repeated geometry recomputation (and the chance that
    /// a regen partway through a placement loop crashes Revit if a
    /// previously-placed element has invalid intermediate state).
    /// </summary>
    internal static void ActivateSymbol(FamilySymbol sym)
    {
        if (!sym.IsActive) sym.Activate();
    }

    private static void TrySetDim(FamilyInstance fi, BuiltInParameter bip, double? valueInches)
    {
        if (valueInches is null) return;
        try
        {
            Parameter? p = fi.get_Parameter(bip);
            if (p is null || p.IsReadOnly) return;
            p.Set(InchesToFeet(valueInches.Value));
        }
        catch
        {
            // Silently no-op — width/height/sill are nice-to-have, not required.
        }
    }

    private static double InchesToFeet(double v) => v / 12.0;
}

public sealed record PlaceOpeningResult(bool Success, string Message)
{
    public static PlaceOpeningResult Ok()           => new(true,  "placed");
    public static PlaceOpeningResult Fail(string m) => new(false, m);
}
