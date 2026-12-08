// =============================================================================
// CTR.App — Family Swap Engine
// =============================================================================
// Replaces a whole source Family with a whole target Family: every type inside
// the source, and every instance of every one of those types, model-wide.
//
// Only source types that are actually PLACED take part. An unused type has no
// instances to swap, so it neither maps nor influences the plan.
//
// Used types are paired by NAME (case-insensitive). A source type with no
// same-named counterpart in the target family is "unmatched", and the swap
// always proceeds — it never asks and never aborts:
//
//   - exactly ONE unmatched used type → it maps to the target's first type.
//     There's only one used type, so nothing is being collapsed together and
//     a new type would just clutter the target family.
//
//   - MORE THAN ONE unmatched used type → each gets its own new type created
//     in the target family, named "Swap_<source type name>", duplicated from
//     the target's first type. Collapsing several distinct types onto one
//     would silently erase the distinction between them.
//
// Type creation happens inside the swap transaction, so BuildTypeMap only
// plans; Swap() resolves.
//
// Per instance, two strategies:
//
//   1. Re-type (preferred) — Element.IsValidType(targetId) says the instance
//      will accept the new symbol (same category, compatible placement). We
//      call ChangeTypeId, which keeps the ElementId. Tags, dimensions,
//      schedules and joins that reference the instance all survive.
//
//   2. Recreate (fallback) — cross-category swaps, or anything Revit refuses
//      to re-type. We read the old instance's placement, build a new one with
//      Document.Create.NewFamilyInstance, replay rotation + flips, copy over
//      instance parameters by name, then delete the original. References to
//      the old ElementId are lost; that is inherent to the operation.
//
// Everything runs inside ONE caller-owned transaction so a mid-run failure
// leaves the model untouched. Per-instance failures are collected, not thrown.
// =============================================================================

using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace CTR.App.FamilySwap;

/// <summary>A used source type with no same-named type in the target family.</summary>
public readonly record struct UnmatchedType(ElementId SourceSymbolId, string TypeName);

/// <summary>
/// The plan: how each USED type of the source family maps onto the target
/// family. Matched types resolve here; unmatched ones are resolved by Swap(),
/// which may have to create types (a transaction-only operation).
/// </summary>
public sealed class TypeMap
{
    /// <summary>Source FamilySymbol id → target FamilySymbol id, for name-matched types.</summary>
    public required IReadOnlyDictionary<ElementId, ElementId> MatchedPairs { get; init; }

    /// <summary>Used source types with no same-named type in the target family.</summary>
    public required IReadOnlyList<UnmatchedType> Unmatched { get; init; }

    /// <summary>The target family — where new types get created when needed.</summary>
    public required ElementId TargetFamilyId { get; init; }

    /// <summary>Target's first type by name: the fallback, and the template for new types.</summary>
    public required ElementId FallbackTypeId   { get; init; }
    public required string    FallbackTypeName { get; init; }

    public bool HasUnmatched => Unmatched.Count > 0;

    /// <summary>
    /// True when unmatched types get their own new "Swap_*" types rather than
    /// all collapsing onto the fallback. See the file header.
    /// </summary>
    public bool CreatesTypes => Unmatched.Count > 1;
}

/// <summary>Outcome of a swap run, for reporting back to the user.</summary>
public sealed class FamilySwapResult
{
    public int Retyped   { get; set; }
    public int Recreated { get; set; }
    public List<string> Failures { get; } = new();

    /// <summary>Types created in the target family, e.g. "Swap_6in Can".</summary>
    public List<string> CreatedTypeNames { get; } = new();

    /// <summary>Set when a single unmatched type fell back to the target's first type.</summary>
    public string? FellBackTo { get; set; }

    public int Total => Retyped + Recreated;
}

public static class FamilySwapEngine
{
    // -------------------------------------------------------------------------
    // Planning
    // -------------------------------------------------------------------------

    /// <summary>
    /// Plan the swap: pair each USED type of <paramref name="source"/> with a
    /// same-named type of <paramref name="target"/>, and set aside the ones
    /// that don't pair. Read-only — no transaction needed.
    ///
    /// Source types with zero instances are skipped entirely. They have nothing
    /// to swap, so mapping them is busywork — and, worse, an unused type with
    /// no name match would drag a type-creation decision out of a type that
    /// isn't in the model. A family with 3 types but only 1 placed is judged on
    /// that 1. (The unused types stay in the project, untouched, as they were.)
    /// </summary>
    public static TypeMap BuildTypeMap(Document doc, Family source, Family target)
    {
        var sourceSymbols = FamilyCatalog.SymbolsOf(doc, source)
            .Where(s => CountInstancesOf(doc, s.Id) > 0)
            .ToList();
        var targetSymbols = FamilyCatalog.SymbolsOf(doc, target);

        if (targetSymbols.Count == 0)
            throw new InvalidOperationException($"Family \"{target.Name}\" has no types to swap to.");

        var byName = new Dictionary<string, ElementId>(StringComparer.OrdinalIgnoreCase);
        foreach (var ts in targetSymbols)
            byName[ts.Name] = ts.Id;   // duplicate names can't exist within a family

        var fallback  = targetSymbols[0];
        var matched   = new Dictionary<ElementId, ElementId>();
        var unmatched = new List<UnmatchedType>();

        foreach (var ss in sourceSymbols)
        {
            if (byName.TryGetValue(ss.Name, out var matchId))
                matched[ss.Id] = matchId;
            else
                unmatched.Add(new UnmatchedType(ss.Id, ss.Name));
        }

        return new TypeMap
        {
            MatchedPairs     = matched,
            Unmatched        = unmatched,
            TargetFamilyId   = target.Id,
            FallbackTypeId   = fallback.Id,
            FallbackTypeName = fallback.Name,
        };
    }

    /// <summary>
    /// Every FamilyInstance in <paramref name="doc"/> whose type is
    /// <paramref name="symbolId"/>. FamilyInstanceFilter is the indexed
    /// lookup — far cheaper than collecting all instances and comparing
    /// GetTypeId() on each.
    /// </summary>
    public static IList<FamilyInstance> InstancesOf(Document doc, ElementId symbolId)
        => new FilteredElementCollector(doc)
            .WherePasses(new FamilyInstanceFilter(doc, symbolId))
            .OfClass(typeof(FamilyInstance))
            .Cast<FamilyInstance>()
            .ToList();

    /// <summary>Instances of a single family type, model-wide.</summary>
    public static int CountInstancesOf(Document doc, ElementId symbolId)
        => new FilteredElementCollector(doc)
            .WherePasses(new FamilyInstanceFilter(doc, symbolId))
            .OfClass(typeof(FamilyInstance))
            .GetElementCount();

    // -------------------------------------------------------------------------
    // Execution
    // -------------------------------------------------------------------------

    /// <summary>
    /// Resolve the plan (creating target types if the plan calls for it) and
    /// swap every instance of every used source type onto its target type.
    /// MUST be called inside an open transaction on <paramref name="doc"/> —
    /// type creation and instance re-typing both need one.
    /// </summary>
    public static FamilySwapResult Swap(Document doc, TypeMap map)
    {
        var result = new FamilySwapResult();
        var pairs  = ResolveUnmatched(doc, map, result);

        // An inactive symbol can't be assigned or placed. Activate the distinct
        // targets once up front rather than per instance.
        bool activatedAny = false;
        foreach (var targetId in pairs.Values.Distinct())
        {
            if (doc.GetElement(targetId) is FamilySymbol { IsActive: false } symbol)
            {
                symbol.Activate();
                activatedAny = true;
            }
        }
        if (activatedAny) doc.Regenerate();

        foreach (var (sourceId, targetId) in pairs)
        {
            if (doc.GetElement(targetId) is not FamilySymbol target)
            {
                result.Failures.Add($"Target type {targetId} no longer exists.");
                continue;
            }

            foreach (var fi in InstancesOf(doc, sourceId))
                SwapOne(doc, fi, target, result);
        }

        return result;
    }

    /// <summary>
    /// Turn the plan into a total source→target map. Matched types pass
    /// through; unmatched ones either fall back to the target's first type
    /// (when there's only one of them) or get a freshly created "Swap_*" type
    /// each. Requires an open transaction.
    /// </summary>
    private static Dictionary<ElementId, ElementId> ResolveUnmatched(
        Document doc, TypeMap map, FamilySwapResult result)
    {
        var pairs = new Dictionary<ElementId, ElementId>(map.MatchedPairs);
        if (!map.HasUnmatched)
            return pairs;

        if (!map.CreatesTypes)
        {
            // Exactly one unmatched used type: collapse it onto the fallback.
            // Nothing is lost — there is no sibling type to be confused with.
            pairs[map.Unmatched[0].SourceSymbolId] = map.FallbackTypeId;
            result.FellBackTo = map.FallbackTypeName;
            return pairs;
        }

        if (doc.GetElement(map.FallbackTypeId) is not FamilySymbol template)
            throw new InvalidOperationException("The target family's first type no longer exists.");

        // Existing names in the target family — a rerun of the same swap should
        // reuse the Swap_* types it created last time, not fail on the name.
        var existing = new Dictionary<string, ElementId>(StringComparer.OrdinalIgnoreCase);
        if (doc.GetElement(map.TargetFamilyId) is Family targetFamily)
        {
            foreach (var s in FamilyCatalog.SymbolsOf(doc, targetFamily))
                existing[s.Name] = s.Id;
        }

        foreach (var (sourceSymbolId, typeName) in map.Unmatched)
        {
            string newName = "Swap_" + typeName;

            if (existing.TryGetValue(newName, out var reuseId))
            {
                pairs[sourceSymbolId] = reuseId;
                continue;
            }

            // Duplicate carries the template's parameter values; the instances
            // then overwrite whatever they carry themselves.
            var created = (FamilySymbol)template.Duplicate(newName);
            existing[newName] = created.Id;
            pairs[sourceSymbolId] = created.Id;
            result.CreatedTypeNames.Add(newName);
        }

        return pairs;
    }

    private static void SwapOne(Document doc, FamilyInstance fi, FamilySymbol target,
                                FamilySwapResult result)
    {
        // The collector snapshot was taken before any edits; an instance may
        // have been deleted since (nested in something we recreated).
        if (doc.GetElement(fi.Id) == null)
            return;

        string label = Describe(fi);
        try
        {
            if (fi.IsValidType(target.Id))
            {
                fi.ChangeTypeId(target.Id);
                result.Retyped++;
            }
            else if (Recreate(doc, fi, target, out string? why))
            {
                result.Recreated++;
            }
            else
            {
                result.Failures.Add($"{label}: {why}");
            }
        }
        catch (Exception ex)
        {
            result.Failures.Add($"{label}: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // Recreate path
    // -------------------------------------------------------------------------

    private static bool Recreate(Document doc, FamilyInstance old, FamilySymbol target,
                                 out string? failure)
    {
        failure = null;

        // Group members can't be individually replaced — Revit rejects both
        // the delete and the placement. Bail with an actionable message.
        if (old.GroupId != ElementId.InvalidElementId)
        {
            failure = "instance is inside a group; ungroup before swapping";
            return false;
        }

        var level = ResolveLevel(doc, old);

        FamilyInstance? created = null;

        if (old.Location is LocationPoint lp)
        {
            created = old.Host != null
                ? doc.Create.NewFamilyInstance(lp.Point, target, old.Host, level,
                                               StructuralType.NonStructural)
                : level != null
                    ? doc.Create.NewFamilyInstance(lp.Point, target, level,
                                                   StructuralType.NonStructural)
                    : doc.Create.NewFamilyInstance(lp.Point, target,
                                                   StructuralType.NonStructural);
        }
        else if (old.Location is LocationCurve lc && lc.Curve != null)
        {
            created = doc.Create.NewFamilyInstance(lc.Curve, target, level,
                                                   old.StructuralType);
        }
        else
        {
            failure = "unsupported placement (no point or curve location)";
            return false;
        }

        if (created == null)
        {
            failure = "Revit declined to place the replacement instance";
            return false;
        }

        // Regenerate so the new instance has real geometry before we query or
        // flip it — flipHand/flipFacing on an unregenerated instance throws.
        doc.Regenerate();

        ReplayRotation(doc, old, created);
        ReplayFlips(old, created);
        CopyInstanceParameters(old, created);

        doc.Delete(old.Id);
        return true;
    }

    /// <summary>
    /// Point-hosted instances carry their own rotation about the vertical axis.
    /// NewFamilyInstance always places at rotation 0, so rotate the difference.
    /// Hosted (face/wall) instances derive rotation from the host — skip them.
    /// </summary>
    private static void ReplayRotation(Document doc, FamilyInstance old, FamilyInstance created)
    {
        if (old.Host != null) return;
        if (old.Location is not LocationPoint oldLp) return;
        if (created.Location is not LocationPoint newLp) return;

        double delta = oldLp.Rotation - newLp.Rotation;
        if (Math.Abs(delta) < 1e-9) return;

        var axis = Line.CreateBound(newLp.Point, newLp.Point + XYZ.BasisZ);
        ElementTransformUtils.RotateElement(doc, created.Id, axis, delta);
    }

    private static void ReplayFlips(FamilyInstance old, FamilyInstance created)
    {
        // CanFlipFacing/CanFlipHand guard families that expose no flip control
        // (calling flipFacing on those throws InvalidOperationException).
        if (created.CanFlipFacing && old.FacingFlipped != created.FacingFlipped)
            created.flipFacing();

        if (created.CanFlipHand && old.HandFlipped != created.HandFlipped)
            created.flipHand();
    }

    /// <summary>
    /// Copy instance parameter values by parameter name. Skips read-only params
    /// and any whose StorageType differs — a same-named param can mean something
    /// entirely different across families, so a type mismatch is a signal to
    /// leave the target's default alone rather than force a conversion.
    /// ElementId params are skipped too: an id valid for the old family (a
    /// material, a level, a nested symbol) may be meaningless for the new one.
    /// </summary>
    private static void CopyInstanceParameters(FamilyInstance old, FamilyInstance created)
    {
        foreach (Parameter src in old.Parameters)
        {
            if (src.StorageType == StorageType.None || src.StorageType == StorageType.ElementId)
                continue;

            var dst = created.LookupParameter(src.Definition.Name);
            if (dst == null || dst.IsReadOnly || dst.StorageType != src.StorageType)
                continue;

            try
            {
                switch (src.StorageType)
                {
                    case StorageType.Double:  dst.Set(src.AsDouble());  break;
                    case StorageType.Integer: dst.Set(src.AsInteger()); break;
                    case StorageType.String:  dst.Set(src.AsString() ?? string.Empty); break;
                }
            }
            catch
            {
                // A constrained or formula-driven param on the target — the
                // target's own value is the right answer. Not worth reporting.
            }
        }
    }

    private static Level? ResolveLevel(Document doc, FamilyInstance fi)
    {
        if (fi.LevelId != ElementId.InvalidElementId)
        {
            if (doc.GetElement(fi.LevelId) is Level direct)
                return direct;
        }

        // Hosted instances (doors in walls) often report InvalidElementId for
        // LevelId and carry the level on FAMILY_LEVEL_PARAM instead.
        var p = fi.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM);
        if (p != null && doc.GetElement(p.AsElementId()) is Level fromParam)
            return fromParam;

        if (fi.Host is Element host && doc.GetElement(host.LevelId) is Level fromHost)
            return fromHost;

        return null;
    }

    private static string Describe(FamilyInstance fi)
    {
        try   { return $"{fi.Category?.Name ?? "Element"} {fi.Id}"; }
        catch { return "Element"; }
    }
}
