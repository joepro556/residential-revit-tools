// =============================================================================
// CTR.App — Family Check: capture a standard from a golden family
// =============================================================================
// Turns the snapshot of a family the user considers correct into a standard:
// every non-built-in parameter becomes a required parameter rule (formula
// exact when the golden family has one), every named reference plane a plane
// rule (locks required when the golden family locks something to it), every
// labelled dimension a dimension rule (between the named planes it measures),
// every nested family a required nested rule with its parameter links, the
// material parameters and subcategories in use become the allowed lists, and
// filled identity fields become required. Length parameters that label a
// dimension between two planes of one axis get a flex test along that axis.
//
// Pure (no Revit types) — the harness captures from synthetic snapshots.
// The user trims the result in the JSON afterwards; nothing here is final.
// =============================================================================

namespace CTR.App.FamilyCheck;

public static class FamilyStandardCapture
{
    public const double DefaultFlexInches = 6;

    public static FamilyStandard FromSnapshot(FamilySnapshot snap, string name, double flexInches = DefaultFlexInches)
    {
        var s = new FamilyStandard
        {
            Name            = name,
            AppliesCategory = string.IsNullOrWhiteSpace(snap.Category) ? null : snap.Category,
            CapturedFrom    = snap.FamilyName,
            CapturedUtc     = DateTime.UtcNow,
            Category        = string.IsNullOrWhiteSpace(snap.Category) ? null : snap.Category,
            PlacementType   = string.IsNullOrWhiteSpace(snap.PlacementType) ? null : snap.PlacementType,
        };

        foreach (var (k, v) in snap.Settings) s.Settings[k] = v;

        // Parameters -----------------------------------------------------------
        foreach (var p in snap.Parameters)
        {
            if (p.IsBuiltIn) continue;
            s.Parameters.Add(new ParameterRule
            {
                Name          = p.Name,
                IsShared      = p.IsShared,
                Guid          = p.IsShared ? p.Guid : Guid.Empty,
                DataTypeId    = p.DataTypeId,
                DataTypeLabel = p.DataTypeLabel,
                GroupId       = p.GroupId,
                GroupLabel    = p.GroupLabel,
                IsInstance    = p.IsInstance,
                Formula       = p.HasFormula ? p.Formula!.Trim() : null,
                FormulaRule   = p.HasFormula ? FormulaRule.Exact : FormulaRule.Ignore,
                IsReporting   = p.IsReporting,
                Required      = true,
            });
        }

        // Reference planes -----------------------------------------------------
        foreach (var pl in snap.ReferencePlanes)
        {
            if (string.IsNullOrWhiteSpace(pl.Name)) continue;
            if (pl.IsLevel) continue;
            if (s.ReferencePlanes.Any(r => string.Equals(r.Name, pl.Name, StringComparison.OrdinalIgnoreCase))) continue;
            s.ReferencePlanes.Add(new ReferencePlaneRule
            {
                Name          = pl.Name,
                IsReference   = pl.IsReference,
                DefinesOrigin = pl.DefinesOrigin,
                RequireLocks  = pl.LockCount > 0,
            });
        }

        // Dimensions -----------------------------------------------------------
        foreach (var d in snap.Dimensions)
        {
            if (d.Label == null || d.IsConstraint) continue;
            var param = snap.FindParameter(d.Label);
            if (param != null && param.IsBuiltIn) continue;

            var planes = d.References
                .Where(r => snap.FindPlane(r) != null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var between = planes.Count >= 2 ? planes : null;

            bool dup = s.Dimensions.Any(x =>
                string.Equals(x.Parameter, d.Label, StringComparison.OrdinalIgnoreCase)
                && SameSet(x.Between, between));
            if (dup) continue;

            s.Dimensions.Add(new DimensionRule { Parameter = d.Label, Between = between });
        }

        // Nested families --------------------------------------------------------
        foreach (var nf in snap.NestedFamilies)
        {
            var rule = new NestedFamilyRule
            {
                Name     = nf.Name,
                Category = nf.Category,
                IsShared = nf.IsShared,
                Required = true,
            };
            foreach (var l in nf.Links)
            {
                bool dup = rule.Links.Any(x =>
                    string.Equals(x.NestedParameter, l.NestedParameter, StringComparison.OrdinalIgnoreCase)
                    && x.IsTypeParameter == l.IsTypeParameter);
                if (dup) continue;
                rule.Links.Add(new ParameterLinkRule
                {
                    NestedParameter = l.NestedParameter,
                    HostParameter   = l.HostParameter,
                    IsTypeParameter = l.IsTypeParameter,
                });
            }
            s.NestedFamilies.Add(rule);
        }

        // Geometry ---------------------------------------------------------------
        var solids = snap.Solids.Where(x => x.IsSolid).ToList();
        foreach (var m in solids.Select(x => x.MaterialParameter).Where(x => !string.IsNullOrEmpty(x)))
        {
            if (!s.MaterialParameters.Contains(m!, StringComparer.OrdinalIgnoreCase)) s.MaterialParameters.Add(m!);
        }
        s.RequireMaterialByParameter = solids.Count > 0 && solids.All(x => x.MaterialParameter != null);

        foreach (var c in solids.Select(x => x.Subcategory).Where(x => !string.IsNullOrEmpty(x)))
        {
            if (!s.Subcategories.Contains(c!, StringComparer.OrdinalIgnoreCase)) s.Subcategories.Add(c!);
        }
        s.RequireSubcategory = solids.Count > 0 && solids.All(x => x.Subcategory != null);

        // Types + identity -------------------------------------------------------
        s.MinimumTypes = 1;
        foreach (var (label, value) in snap.Identity)
        {
            if (!string.IsNullOrWhiteSpace(value)) s.Identity.Add(label);
        }

        // Flex tests -------------------------------------------------------------
        foreach (var d in s.Dimensions)
        {
            if (d.Between == null || d.Between.Count != 2) continue;
            if (s.FlexTests.Any(f => string.Equals(f.Parameter, d.Parameter, StringComparison.OrdinalIgnoreCase))) continue;

            var p = snap.FindParameter(d.Parameter);
            if (p == null || p.HasFormula || !p.IsLength || p.IsReporting) continue;

            var a = snap.FindPlane(d.Between[0]);
            var b = snap.FindPlane(d.Between[1]);
            if (a == null || b == null) continue;
            if (string.IsNullOrEmpty(a.Axis) || !string.Equals(a.Axis, b.Axis, StringComparison.OrdinalIgnoreCase)) continue;

            s.FlexTests.Add(new FlexTestRule
            {
                Parameter   = d.Parameter,
                Axis        = a.Axis.ToUpperInvariant(),
                DeltaInches = flexInches,
            });
        }

        return s;
    }

    private static bool SameSet(List<string>? a, List<string>? b)
    {
        if (a == null || b == null) return a == null && b == null;
        if (a.Count != b.Count) return false;
        return a.All(x => b.Contains(x, StringComparer.OrdinalIgnoreCase));
    }
}
