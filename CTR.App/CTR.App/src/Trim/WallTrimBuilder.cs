// =============================================================================
// CTR.App — trim path helpers
// =============================================================================
// What is left of the DirectShape trim builder after the 2026-09-27 move to
// family-based trim (TrimFamily.cs): the two path helpers the planners and
// TrimFamily still share. The sweep / miter-cut / ExtensibleStorage machinery
// (Create, Materialize, JoinToNeighbours, SplitAt, Resync, DriftOf, …) went
// with the DirectShape tools — git history has it.
// =============================================================================

using System;
using Autodesk.Revit.DB;

namespace CTR.App.Trim;

public static class WallTrimBuilder
{
    private const double MinLength = 1.0 / 12 / 16;   // 1/16" — anything shorter is not a piece

    /// <summary>Unit in-plan direction of travel at either end.</summary>
    public static XYZ TangentAt(Curve c, bool atStart)
    {
        XYZ d;
        try
        {
            d = c.ComputeDerivatives(c.GetEndParameter(atStart ? 0 : 1), false).BasisX;
        }
        catch
        {
            d = c.GetEndPoint(1) - c.GetEndPoint(0);
        }
        var t = new XYZ(d.X, d.Y, 0);
        if (t.GetLength() < 1e-9)
        {
            var chord = c.GetEndPoint(1) - c.GetEndPoint(0);
            t = new XYZ(chord.X, chord.Y, 0);
        }
        return t.GetLength() < 1e-9 ? XYZ.BasisX : t.Normalize();
    }

    /// <summary>Sub-curve between normalized parameters, re-based to <paramref name="z"/>.</summary>
    public static Curve? SubCurve(Curve c, double u0, double u1, double? z = null)
    {
        try
        {
            XYZ At(double u)
            {
                var p = c.Evaluate(u, true);
                return z == null ? p : new XYZ(p.X, p.Y, z.Value);
            }
            var a = At(u0); var b = At(u1);
            if (a.DistanceTo(b) < MinLength) return null;
            return c is Arc ? Arc.Create(a, b, At((u0 + u1) / 2)) : Line.CreateBound(a, b);
        }
        catch
        {
            return null;
        }
    }
}
