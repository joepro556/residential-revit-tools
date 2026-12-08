// =============================================================================
// CTR.Core — Dependency Resolver
// =============================================================================
// Pure-logic helpers over the typed option graph:
//
//   • ExpandRequiredChildren — walks RequiredByParent edges and auto-adds any
//     forced child values whenever their parent is selected. Cascades, so
//     required children of newly-added required children are also added.
//
//   • IsSatisfied — answers "given the current selection, does this dependent
//     value's parent rule (IS/OR/AND) hold?". Used by the UI cascade to
//     enable/disable radio buttons in topological order.
//
// Both operations are deterministic over an immutable snapshot of the
// (allOptions, selected) pair and never touch the document.
//
// Option roles (OptionRoleRules): a RequiredByParent edge into a Drawing or
// Fixed option is ignored (drawings are placed by their Conditions, Fixed
// values are always selected). A dependency on a Fixed value holds because
// callers put OptionRoleRules.FixedSelection into the selection they pass —
// nothing here special-cases it.
// =============================================================================

using System.Collections.Generic;
using CTR.Core.Schema;

namespace CTR.Core.Solver;

public static class DependencyResolver
{
    // -------------------------------------------------------------------------
    // ExpandRequiredChildren
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns <paramref name="selected"/> plus every child option value that
    /// is forced by a RequiredByParent edge from one of the selected values.
    /// Cascades until no new forcings are produced. Children whose option is
    /// a Drawing or Fixed option are never forced (see the header).
    /// </summary>
    public static IReadOnlySet<OptionValueKey> ExpandRequiredChildren(
        IReadOnlyDictionary<string, OptionData> allOptions,
        IReadOnlySet<OptionValueKey> selected)
    {
        // Reverse index: parent "OPT:Value" → list of (child option code, required value).
        // Built once per call; the resolver is stateless.
        var byParent = BuildReverseIndex(allOptions);

        var expanded = new HashSet<OptionValueKey>(selected);
        bool changed;
        do
        {
            changed = false;
            foreach (var sel in expanded.ToArray())
            {
                string parentKey = $"{sel.OptionCode}:{sel.ValueName}";
                if (!byParent.TryGetValue(parentKey, out var children)) continue;

                foreach (var (childOptionCode, requiredValue) in children)
                {
                    // Skip if the child option already has any selection.
                    bool alreadySelected = false;
                    foreach (var e in expanded)
                    {
                        if (e.OptionCode == childOptionCode) { alreadySelected = true; break; }
                    }
                    if (alreadySelected) continue;

                    string? target = ResolveTargetValueName(allOptions, childOptionCode, requiredValue);
                    if (target == null) continue;

                    expanded.Add(new OptionValueKey(childOptionCode, target));
                    changed = true;
                }
            }
        } while (changed);

        return expanded;
    }

    private static Dictionary<string, List<(string ChildOptionCode, string? RequiredValue)>> BuildReverseIndex(
        IReadOnlyDictionary<string, OptionData> allOptions)
    {
        var index = new Dictionary<string, List<(string, string?)>>(StringComparer.Ordinal);
        foreach (var (childCode, opt) in allOptions)
        {
            // Only Choice options can be forced: a Drawing is placed by its
            // Conditions and a Fixed value is always selected anyway.
            if (!OptionRoleRules.IsChoice(opt)) continue;

            foreach (var entry in opt.RequiredByParent)
            {
                if (string.IsNullOrEmpty(entry.Parent)) continue;
                if (!index.TryGetValue(entry.Parent, out var list))
                    index[entry.Parent] = list = new();
                list.Add((childCode, entry.RequiredValue));
            }
        }
        return index;
    }

    private static string? ResolveTargetValueName(
        IReadOnlyDictionary<string, OptionData> allOptions,
        string childOptionCode,
        string? requiredValue)
    {
        if (!allOptions.TryGetValue(childOptionCode, out var opt) || opt.OptionValues.Count == 0)
            return null;

        if (!string.IsNullOrEmpty(requiredValue) && opt.OptionValues.ContainsKey(requiredValue))
            return requiredValue;

        // Fallback: first declared value (matches Python behaviour). Dictionary
        // iteration in .NET preserves insertion order for Dictionary<,>, which
        // for System.Text.Json deserialisation matches the on-disk JSON.
        foreach (var key in opt.OptionValues.Keys)
            return key;
        return null;
    }

    // -------------------------------------------------------------------------
    // IsSatisfied — used by the UI cascade for per-value enable/disable.
    // -------------------------------------------------------------------------

    /// <summary>
    /// True if <paramref name="value"/>'s parent dependency holds against the
    /// current selection. Independent values (Dependent=false) always
    /// evaluate to true. The rule is IS for a single parent, OR for multiple
    /// parents or HasOr, AND when HasAnd is set.
    /// </summary>
    public static bool IsSatisfied(OptionValue value, IReadOnlySet<OptionValueKey> selected)
    {
        if (!value.Dependent) return true;

        // Collect parents from ParentValues (every dependent wire), else
        // ParentValue (single), else the AncestorChain fallback — see
        // CollectParentKeys.
        var parents = CollectParentKeys(value);
        if (parents.Count == 0) return false;

        if (value.HasAnd)
        {
            foreach (var p in parents)
                if (!selected.Contains(p)) return false;
            return true;
        }

        // HasOr or multi-parent → OR; default single parent → IS (which is
        // equivalent to OR over a one-element list).
        foreach (var p in parents)
            if (selected.Contains(p)) return true;
        return false;
    }

    /// <summary>
    /// Parents this value depends on, normalised into OptionValueKey form.
    /// Reads ParentValues (every incoming dependent wire, written by the
    /// Logic Graph) when it holds any well-formed entry; else ParentValue
    /// (single parent); else the immediate (depth-1) entries in AncestorChain.
    /// Duplicate ParentValues entries are dropped; wire order is kept.
    /// </summary>
    public static List<OptionValueKey> CollectParentKeys(OptionValue value)
    {
        var parents = new List<OptionValueKey>();

        if (value.ParentValues is { Count: > 0 } many)
        {
            foreach (var entry in many)
            {
                if (OptionRoleRules.ParseKey(entry) is { } key && !parents.Contains(key))
                    parents.Add(key);
            }
        }

        if (parents.Count == 0 && !string.IsNullOrEmpty(value.ParentValue))
        {
            int colon = value.ParentValue.IndexOf(':');
            if (colon > 0 && colon < value.ParentValue.Length - 1)
                parents.Add(new OptionValueKey(value.ParentValue[..colon], value.ParentValue[(colon + 1)..]));
        }

        if (parents.Count == 0)
        {
            // AncestorChain entries are also "OPT:Value". For depth=1 they
            // represent direct parents — pull all of them so multi-parent
            // SubOptions evaluate as OR by default.
            foreach (var entry in value.AncestorChain)
            {
                int colon = entry.IndexOf(':');
                if (colon > 0 && colon < entry.Length - 1)
                    parents.Add(new OptionValueKey(entry[..colon], entry[(colon + 1)..]));
            }
        }

        return parents;
    }
}
