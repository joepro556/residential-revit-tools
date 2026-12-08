// =============================================================================
// CTR.Core — Solver Engine
// =============================================================================
// Orchestrates the full Option Solver pipeline. Pure-logic stages
// (ExpandRequiredChildren, ValidateAncestorChain) run first to compute the
// effective selection; document-mutating stages (ContainerPipeline,
// HostElementSizer, ActionExecutor) then apply the change to the model.
//
// Order matters: ExpandRequiredChildren runs BEFORE ValidateAncestorChain
// so that required children are added to the set BEFORE the orphan check
// looks for missing ancestors. The Python reference does it this way.
//
// Option roles (OptionRoleRules) wrap that core: only Choice values are
// taken from the user, every Fixed value is added before the cascade (so a
// dependency on a plan location always holds and survives the orphan check),
// and the Drawing values the result satisfies are placed last. The whole
// resolution is the pure ResolveEffective, shared by Solve, PreviewSolve,
// the solver dialog and the tests.
//
// Transaction ownership stays with the caller:
//   • Solve         → wrap in a single Transaction
//   • PreviewSolve  → wrap in TransactionGroup + inner Transaction, then
//                     RollBack() the group after the preview UI closes.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Common;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.Core.Solver;

public sealed class SolverEngine : ISolver
{
    private readonly ILogicGraphStorage _storage;
    private readonly ICtrLogger _log;

    public SolverEngine(ILogicGraphStorage storage, ICtrLogger? log = null)
    {
        _storage = storage;
        _log = log ?? NullLogger.Instance;
    }

    // -------------------------------------------------------------------------
    // Public entry points
    // -------------------------------------------------------------------------

    public SolverResult Solve(Document doc, IReadOnlySet<OptionValueKey> selected)
    {
        var result = new SolverResult();
        DeactivateBaseHouse(doc, result);
        var effective = ResolveEffectiveSelection(doc, selected, result);

        new ContainerPipeline(doc, _storage, _log).Run(effective, result);
        new HostElementSizer(doc, _storage, _log).Apply(effective, result);
        new WallTypeMapper(doc, _storage, _log).Apply(effective, result);
        new ActionExecutor(doc, _storage, _log).ExecuteForSelectedInto(effective, result);

        doc.Regenerate();
        return result;
    }

    public SolverResult PreviewSolve(Document doc, IReadOnlySet<OptionValueKey> selected)
    {
        var result = new SolverResult();
        DeactivateBaseHouse(doc, result);
        var effective = ResolveEffectiveSelection(doc, selected, result);

        new ContainerPipeline(doc, _storage, _log).RunPreview(effective, result);
        new HostElementSizer(doc, _storage, _log).Apply(effective, result);
        new WallTypeMapper(doc, _storage, _log).Apply(effective, result);
        new ActionExecutor(doc, _storage, _log).ExecuteForSelectedInto(effective, result);

        doc.Regenerate();
        return result;
    }

    /// <summary>
    /// Return Base House groups to their containers before any
    /// solve so an unselected value's geometry never lingers in the Core (the
    /// delete phase only looks inside containers and could never remove it).
    /// Cheap no-op when the mode is off. In PreviewSolve the caller's
    /// TransactionGroup rollback restores the mode automatically; in Solve
    /// the document is already a SaveAs'd copy, so the original model keeps
    /// its toggle state.
    /// </summary>
    private void DeactivateBaseHouse(Document doc, SolverResult result)
    {
        var pipeline = new BaseHousePipeline(doc, _storage, _log);
        if (!pipeline.IsActive()) return;

        result.Logs.Add($"[BaseHouse] {BaseHousePipeline.Label} active — returning its groups to their containers before solving.");
        pipeline.Deactivate(result);
    }

    /// <summary>
    /// Read-only resolution of <paramref name="userSelected"/> to its
    /// post-cascade effective selection. Useful for the confirmation UI
    /// ("here's what will actually move / delete") without touching the model.
    /// </summary>
    public IReadOnlySet<OptionValueKey> ResolveEffectiveSelection(
        Document doc,
        IReadOnlySet<OptionValueKey> userSelected)
    {
        return ResolveEffectiveSelection(doc, userSelected, result: null);
    }

    // -------------------------------------------------------------------------
    // Selection resolution (pure)
    // -------------------------------------------------------------------------

    private IReadOnlySet<OptionValueKey> ResolveEffectiveSelection(
        Document doc,
        IReadOnlySet<OptionValueKey> userSelected,
        SolverResult? result)
    {
        var allOptions = _storage.GetAllOptions(doc);
        return ResolveEffective(allOptions, userSelected, result?.Logs);
    }

    /// <summary>
    /// The selection a Solve applies for <paramref name="userSelected"/>
    /// (pure — no document):
    /// <list type="number">
    ///   <item>only Choice values are kept from the user's picks
    ///         (<see cref="OptionRoleRules.ChoicesOnly"/>);</item>
    ///   <item>every Fixed value is added (<see cref="OptionRoleRules.FixedSelection"/>);</item>
    ///   <item>RequiredByParent children are added
    ///         (<see cref="DependencyResolver.ExpandRequiredChildren"/>);</item>
    ///   <item>orphans are dropped (<see cref="ValidateAncestorChain"/>) —
    ///         Fixed values always survive;</item>
    ///   <item>every Drawing value whose conditions that selection satisfies
    ///         is added (<see cref="OptionRoleRules.PlacedDrawings"/>).</item>
    /// </list>
    /// When <paramref name="logs"/> is given, each step appends "[Deps] …"
    /// lines (ignored picks, Fixed values, auto-selected, force-deselected,
    /// placed drawings with what they needed, drawings that can never be
    /// placed), in a deterministic order.
    /// </summary>
    public static IReadOnlySet<OptionValueKey> ResolveEffective(
        IReadOnlyDictionary<string, OptionData> allOptions,
        IEnumerable<OptionValueKey> userSelected,
        List<string>? logs = null)
    {
        var picks = new HashSet<OptionValueKey>(userSelected);

        // 1) Users pick Choice values only. A Drawing / Fixed key arriving
        //    here (an old caller, a stale UI) is ignored, not trusted.
        var choices = OptionRoleRules.ChoicesOnly(allOptions, picks);

        // 2) Fixed values are always selected.
        var fixedSelection = OptionRoleRules.FixedSelection(allOptions);
        var seeded = new HashSet<OptionValueKey>(choices);
        seeded.UnionWith(fixedSelection);

        // 3) Auto-add children forced by RequiredByParent.
        var expanded = DependencyResolver.ExpandRequiredChildren(allOptions, seeded);

        // 4) Validate ancestor chains — drop orphaned descendants. A Fixed
        //    value is never an orphan (it does not depend on the user).
        var validated = ValidateAncestorChain(allOptions, expanded, fixedSelection);

        // 5) Place the drawings the validated selection satisfies.
        var placed = OptionRoleRules.PlacedDrawings(allOptions, validated);
        var effective = new HashSet<OptionValueKey>(validated);
        effective.UnionWith(placed);

        if (logs != null)
        {
            foreach (var ignored in Sorted(picks.Except(choices)))
                logs.Add($"[Deps] Ignored {Key(ignored)} — {OptionRoleRules.RoleOf(allOptions, ignored.OptionCode)} options are never picked.");
            foreach (var fixedKey in Sorted(fixedSelection))
                logs.Add($"[Deps] Fixed: {Key(fixedKey)} (always selected).");
            foreach (var added in Sorted(expanded.Except(seeded)))
                logs.Add($"[Deps] Auto-selected {Key(added)} (required by parent).");
            foreach (var dropped in Sorted(expanded.Except(validated)))
                logs.Add($"[Deps] Force-deselected {Key(dropped)} (ancestor not selected).");
            LogDrawings(allOptions, placed, logs);
        }

        return effective;
    }

    /// <summary>
    /// One "[Deps]" line per placed drawing ("needs …"), per drawing value
    /// with no conditions (never placed) and per flattening note (unknown
    /// condition, cycle). Drawing values that are simply not satisfied are
    /// not logged — that is the normal case for every unpicked variant.
    /// </summary>
    private static void LogDrawings(
        IReadOnlyDictionary<string, OptionData> allOptions,
        IReadOnlySet<OptionValueKey> placed,
        List<string> logs)
    {
        var notes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (code, option) in allOptions.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!OptionRoleRules.IsDrawing(option)) continue;
            foreach (var name in option.OptionValues.Keys)
            {
                var key = new OptionValueKey(code, name);
                var resolved = OptionRoleRules.ResolveConditions(allOptions, key);
                foreach (var note in resolved.Notes)
                    if (notes.Add(note)) logs.Add($"[Deps] Drawing condition problem: {note}");

                if (resolved.None)
                {
                    logs.Add($"[Deps] Drawing {Key(key)} has no conditions — it is never placed.");
                    continue;
                }
                if (resolved.Never)
                {
                    logs.Add($"[Deps] Drawing {Key(key)} has a condition that can never hold — it is never placed.");
                    continue;
                }
                if (!placed.Contains(key)) continue;

                string needs = resolved.Choices.Count == 0
                    ? "every condition is a Fixed value"
                    : "needs " + string.Join(" + ", resolved.Choices.Select(Key));
                logs.Add($"[Deps] Drawing placed: {Key(key)} ({needs}).");
            }
        }
    }

    private static string Key(OptionValueKey key) => $"{key.OptionCode}:{key.ValueName}";

    private static IEnumerable<OptionValueKey> Sorted(IEnumerable<OptionValueKey> keys)
        => keys.OrderBy(k => k.OptionCode, StringComparer.Ordinal)
               .ThenBy(k => k.ValueName, StringComparer.Ordinal);

    /// <summary>
    /// Drop any selected (Code, Value) whose parent rule isn't satisfied by
    /// the remaining selection — the same rule the Option Solver dialog
    /// applies (<see cref="DependencyResolver.IsSatisfied"/>: every parent in
    /// ParentValues / ParentValue, OR by default, AND with HasAnd), so a value
    /// the dialog offers under its second parent is not dropped here. Values
    /// with neither (legacy data) fall back to "any AncestorChain entry is
    /// selected". Iterates to a fixed point so that dropping an ancestor
    /// cascades to its descendants. Keys in <paramref name="keepAlways"/>
    /// (the Fixed values) are never dropped.
    /// </summary>
    public static IReadOnlySet<OptionValueKey> ValidateAncestorChain(
        IReadOnlyDictionary<string, OptionData> allOptions,
        IReadOnlySet<OptionValueKey> selected,
        IReadOnlySet<OptionValueKey>? keepAlways = null)
    {
        var keep = new HashSet<OptionValueKey>(selected);

        bool changed;
        do
        {
            changed = false;
            foreach (var key in keep.ToArray())
            {
                if (keepAlways != null && keepAlways.Contains(key)) continue;
                if (!allOptions.TryGetValue(key.OptionCode, out var opt)) continue;
                if (!opt.OptionValues.TryGetValue(key.ValueName, out var val)) continue;

                bool hasDirectParents = (val.ParentValues?.Count ?? 0) > 0 || !string.IsNullOrEmpty(val.ParentValue);
                if (val.Dependent && hasDirectParents)
                {
                    if (!DependencyResolver.IsSatisfied(val, keep))
                    {
                        keep.Remove(key);
                        changed = true;
                    }
                    continue;
                }

                if (val.AncestorChain.Count == 0) continue;
                if (!AncestorsSatisfied(val.AncestorChain, keep))
                {
                    keep.Remove(key);
                    changed = true;
                }
            }
        } while (changed);

        return keep;
    }

    /// <summary>
    /// Multi-parent OR semantics: a value is kept if ANY entry in its
    /// ancestor chain remains selected. Matches the Python solver's behaviour
    /// for shared SubOptions.
    /// </summary>
    private static bool AncestorsSatisfied(List<string> chain, HashSet<OptionValueKey> selected)
    {
        foreach (var entry in chain)
        {
            int colon = entry.IndexOf(':');
            if (colon <= 0) continue;
            var key = new OptionValueKey(entry[..colon], entry[(colon + 1)..]);
            if (selected.Contains(key))
                return true;
        }
        return false;
    }
}

internal static class SolverSetExtensions
{
    public static T[] ToArray<T>(this HashSet<T> set)
    {
        var arr = new T[set.Count];
        set.CopyTo(arr);
        return arr;
    }
}
