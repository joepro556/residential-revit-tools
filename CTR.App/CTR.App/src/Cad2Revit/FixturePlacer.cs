// =============================================================================
// CTR.App — Fixture Placer
// =============================================================================
// Places a non-hosted FamilyInstance (light, electrical device, plumbing
// fixture) at the ACA MvBlock's X/Y/Z (inches) and rotates it about the
// vertical axis by the recorded angle (radians).
//
// Wall-hosted families (e.g. receptacle .rfa with Wall as host) cannot be
// placed by this method — the failure surfaces in the report so the user
// knows to either swap the family for a non-hosted variant or wait for a
// future host-resolve pass.
//
// Caller owns the surrounding Transaction.
// =============================================================================

using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace CTR.App.Cad2Revit;

public static class FixturePlacer
{
    public static PlaceFixtureResult TryPlace(
        Document doc,
        JsonObject fixture,
        FamilySymbol symbol,
        Level targetLevel,
        bool useLevelElevation = false)
    {
        double x, y, z;
        try
        {
            x = InchesToFeet(fixture.GetDouble("x"));
            y = InchesToFeet(fixture.GetDouble("y"));
            // "Ignore Z": drop the MV block's elevation and sit the fixture on
            // the assigned level's elevation (already in feet) instead.
            z = useLevelElevation
                ? targetLevel.Elevation
                : InchesToFeet(fixture.GetDouble("z"));
        }
        catch
        {
            return PlaceFixtureResult.Fail("invalid position");
        }
        XYZ origin = new(x, y, z);

        OpeningPlacer.ActivateSymbol(symbol);

        FamilyInstance fi;
        try
        {
            fi = doc.Create.NewFamilyInstance(
                origin, symbol, targetLevel, StructuralType.NonStructural);
        }
        catch (Exception ex)
        {
            // Wall-hosted families (e.g. receptacles keyed to a Wall-Based
            // .rfa) can't be placed without a host — flag clearly so the
            // user knows the family template needs to be non-hosted or we
            // need a host-resolve pass in a later phase.
            return PlaceFixtureResult.Fail($"NewFamilyInstance failed ({ex.Message})");
        }

        try
        {
            double? rotation = fixture.FirstNumeric("rotation");
            if (rotation is double r && Math.Abs(r) > 1e-6)
            {
                // Use ElementTransformUtils rather than fi.Location.Rotate —
                // calling Location.Rotate on an instance that was just placed
                // (no Regenerate yet) is a known Revit crash trigger.
                Line axis = Line.CreateBound(origin, new XYZ(x, y, z + 1.0));
                ElementTransformUtils.RotateElement(doc, fi.Id, axis, r);
            }
        }
        catch
        {
            // Rotation is nice-to-have; placement already succeeded.
        }

        return PlaceFixtureResult.Ok();
    }

    private static double InchesToFeet(double v) => v / 12.0;
}

public sealed record PlaceFixtureResult(bool Success, string Message)
{
    public static PlaceFixtureResult Ok()           => new(true,  "placed");
    public static PlaceFixtureResult Fail(string m) => new(false, m);
}
