// =============================================================================
// CTR.App — Family Check: flex tests
// =============================================================================
// Proves that the driving parameters really move the geometry, the way a
// family author flexes a family by hand: inside ONE transaction that is
// always rolled back, each test sets its Length parameter up by DeltaInches,
// regenerates, and measures the family's solid extent along the test's axis.
// The extent must grow by the same amount (±1/16"); a regeneration that
// throws means the geometry is over-constrained or a formula breaks. Nothing
// is saved — the family is exactly as it was when the tests finish.
//
// This is the same trick the trim beam generator's length self-test used
// (set Length, regenerate, measure the bounding box).
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.FamilyCheck;

public static class FamilyFlexTester
{
    public const double ToleranceInches = 1.0 / 16;

    /// <summary>Run the standard's flex tests on <paramref name="doc"/> and add
    /// the findings to <paramref name="report"/>. Returns how many tests ran.
    /// Must be called with no transaction open.</summary>
    public static int Run(Document doc, FamilyStandard std, CheckReport report)
    {
        if (std.FlexTests.Count == 0) return 0;

        var fm = doc.FamilyManager;
        if (SafeCurrentType(fm) == null)
        {
            report.Add(FindingSeverity.Info, FamilyChecker.SecFlex, string.Empty,
                "The family has no current type — flex tests skipped.");
            return 0;
        }

        int ran = 0;
        var t = new Transaction(doc, "CT | Revit — Family Check (flex)");
        try
        {
            t.Start();
            foreach (var test in std.FlexTests)
            {
                var fp = FindParameter(fm, test.Parameter);
                if (fp == null) continue;                       // the checker already reported it missing

                if (fp.StorageType != StorageType.Double)
                {
                    report.Add(FindingSeverity.Info, FamilyChecker.SecFlex, test.Parameter,
                        "Not a number parameter — flex test skipped.");
                    continue;
                }

                bool byFormula = false;
                try { byFormula = fp.IsDeterminedByFormula; } catch { }
                if (byFormula)
                {
                    report.Add(FindingSeverity.Info, FamilyChecker.SecFlex, test.Parameter,
                        "Driven by a formula — it cannot be flexed directly.");
                    continue;
                }

                var current = SafeCurrentType(fm);
                double? value = null;
                try { if (current != null && current.HasValue(fp)) value = current.AsDouble(fp); } catch { }
                if (value == null)
                {
                    report.Add(FindingSeverity.Warning, FamilyChecker.SecFlex, test.Parameter,
                        "Has no value in the current type — it cannot be flexed.");
                    continue;
                }

                var before = Measure(doc);
                if (before == null)
                {
                    report.Add(FindingSeverity.Info, FamilyChecker.SecFlex, test.Parameter,
                        "The family has no solid geometry to measure — flex tests skipped.");
                    break;
                }

                ran++;
                double delta = test.DeltaInches / 12.0;
                string? failure = null;
                try
                {
                    fm.Set(fp, value.Value + delta);
                    doc.Regenerate();
                }
                catch (Exception ex) { failure = ex.Message; }

                if (failure != null)
                {
                    report.Add(FindingSeverity.Error, FamilyChecker.SecFlex, test.Parameter,
                        $"Setting it from {Inches(value.Value)} to {Inches(value.Value + delta)} fails: {failure} "
                      + "(over-constrained geometry or a formula that breaks).");
                    Restart(t);
                    continue;
                }

                var after = Measure(doc);
                if (after == null)
                {
                    report.Add(FindingSeverity.Error, FamilyChecker.SecFlex, test.Parameter,
                        $"After flexing by +{test.DeltaInches:0.##}\" the family has no measurable geometry.");
                    Restart(t);
                    continue;
                }

                double grew = after.Along(test.Axis) - before.Along(test.Axis);
                if (Math.Abs(grew - delta) > ToleranceInches / 12.0)
                {
                    report.Add(FindingSeverity.Error, FamilyChecker.SecFlex, test.Parameter,
                        $"Flexed +{test.DeltaInches:0.##}\" but the family's {test.Axis} extent changed by {grew * 12:0.##}\" "
                      + "— the parameter does not drive the geometry as the standard expects (check the labelled dimension and the locks).");
                }
                else
                {
                    report.Add(FindingSeverity.Info, FamilyChecker.SecFlex, test.Parameter,
                        $"Flex +{test.DeltaInches:0.##}\" along {test.Axis}: OK ({before.Along(test.Axis) * 12:0.##}\" → {after.Along(test.Axis) * 12:0.##}\").");
                }

                foreach (var axis in new[] { "X", "Y", "Z" })
                {
                    if (axis == test.Axis) continue;
                    double other = after.Along(axis) - before.Along(axis);
                    if (Math.Abs(other) > ToleranceInches / 12.0)
                    {
                        report.Add(FindingSeverity.Info, FamilyChecker.SecFlex, test.Parameter,
                            $"Flexing it also changed the {axis} extent by {other * 12:0.##}\".");
                    }
                }

                // Back to the original value so the next test starts clean.
                try
                {
                    fm.Set(fp, value.Value);
                    doc.Regenerate();
                }
                catch { Restart(t); }
            }
        }
        finally
        {
            try { if (t.HasStarted()) t.RollBack(); } catch { }
            try { t.Dispose(); } catch { }
        }
        return ran;
    }

    private static void Restart(Transaction t)
    {
        try { if (t.HasStarted()) t.RollBack(); } catch { }
        try { t.Start(); } catch { }
    }

    private static FamilyType? SafeCurrentType(FamilyManager fm)
    {
        try { return fm.CurrentType; } catch { return null; }
    }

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

    private static string Inches(double feet) => $"{feet * 12:0.##}\"";

    // -------------------------------------------------------------------------
    // Measuring
    // -------------------------------------------------------------------------

    /// <summary>Union bounding box of the family's solid forms, free-form
    /// elements and nested instances; null when there is nothing.</summary>
    private static Extent? Measure(Document doc)
    {
        Extent? e = null;

        foreach (var gf in new FilteredElementCollector(doc).OfClass(typeof(GenericForm)).Cast<GenericForm>())
        {
            bool solid = true;
            try { solid = gf.IsSolid; } catch { }
            if (!solid) continue;
            e = Extent.Union(e, BoxOf(gf));
        }
        foreach (var ff in new FilteredElementCollector(doc).OfClass(typeof(FreeFormElement)))
            e = Extent.Union(e, BoxOf(ff));
        foreach (var fi in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)))
            e = Extent.Union(e, BoxOf(fi));

        return e;
    }

    private static Extent? BoxOf(Element el)
    {
        try
        {
            var bb = el.get_BoundingBox(null);
            if (bb == null) return null;
            var min = bb.Transform.OfPoint(bb.Min);
            var max = bb.Transform.OfPoint(bb.Max);
            return new Extent(
                Math.Min(min.X, max.X), Math.Min(min.Y, max.Y), Math.Min(min.Z, max.Z),
                Math.Max(min.X, max.X), Math.Max(min.Y, max.Y), Math.Max(min.Z, max.Z));
        }
        catch { return null; }
    }

    private sealed class Extent
    {
        public readonly double MinX, MinY, MinZ, MaxX, MaxY, MaxZ;

        public Extent(double minX, double minY, double minZ, double maxX, double maxY, double maxZ)
        {
            MinX = minX; MinY = minY; MinZ = minZ; MaxX = maxX; MaxY = maxY; MaxZ = maxZ;
        }

        public double Along(string axis) => axis switch
        {
            "X" => MaxX - MinX,
            "Y" => MaxY - MinY,
            _   => MaxZ - MinZ,
        };

        public static Extent? Union(Extent? a, Extent? b)
        {
            if (a == null) return b;
            if (b == null) return a;
            return new Extent(
                Math.Min(a.MinX, b.MinX), Math.Min(a.MinY, b.MinY), Math.Min(a.MinZ, b.MinZ),
                Math.Max(a.MaxX, b.MaxX), Math.Max(a.MaxY, b.MaxY), Math.Max(a.MaxZ, b.MaxZ));
        }
    }
}
