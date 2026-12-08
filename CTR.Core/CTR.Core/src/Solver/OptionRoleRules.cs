// =============================================================================
// CTR.Core — Option Role Rules
// =============================================================================
// Pure rules for the three option roles (OptionRoles: Choice / Drawing /
// Fixed), used by the Option Solver to decide which drawings a selection
// places:
//
//   • Fixed options are always selected (their base value, else their first
//     value) and never picked by the user.
//   • Drawing options are never picked either: a drawing value is placed when
//     every item in its Conditions is selected. A condition on a Fixed
//     option's fixed value always holds; a condition on another Drawing value
//     is replaced by that drawing's own conditions. A drawing value with no
//     conditions at all, or with a condition that can never hold (an unknown
//     value, another value of a Fixed option, a drawing that is never placed,
//     a cycle), is never placed.
//
// Conditions and selections use the "OPT:Value" / OptionValueKey forms. No
// document access; deterministic over (allOptions, selection).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using CTR.Core.Schema;

namespace CTR.Core.Solver;

public static class OptionRoleRules
{
    /// <summary>The option's role (null option = Choice).</summary>
    public static string RoleOf(OptionData? option) => OptionRoles.Normalize(option?.Role);

    public static bool IsDrawing(OptionData? option) => RoleOf(option) == OptionRoles.Drawing;
    public static bool IsFixed(OptionData? option)   => RoleOf(option) == OptionRoles.Fixed;
    public static bool IsChoice(OptionData? option)  => RoleOf(option) == OptionRoles.Choice;

    /// <summary>The role of the option an "OPT:Value" / key belongs to (unknown option = Choice).</summary>
    public static string RoleOf(IReadOnlyDictionary<string, OptionData> allOptions, string optionCode)
        => RoleOf(allOptions.TryGetValue(optionCode, out var o) ? o : null);

    /// <summary>"OPT:Value" → key, split at the first ':'; null when malformed.</summary>
    public static OptionValueKey? ParseKey(string? optValue)
    {
        if (string.IsNullOrEmpty(optValue)) return null;
        int colon = optValue.IndexOf(':');
        if (colon <= 0 || colon >= optValue.Length - 1) return null;
        return new OptionValueKey(optValue[..colon], optValue[(colon + 1)..]);
    }

    /// <summary>
    /// The value a Fixed option contributes to every selection: its base
    /// value, else its first declared value; null when it has no values.
    /// </summary>
    public static OptionValueKey? FixedValueOf(string optionCode, OptionData option)
    {
        if (option.OptionValues.Count == 0) return null;
        foreach (var kv in option.OptionValues)
            if (kv.Value.IsBase) return new OptionValueKey(optionCode, kv.Key);
        return new OptionValueKey(optionCode, option.OptionValues.Keys.First());
    }

    /// <summary>Every Fixed option's contribution (see <see cref="FixedValueOf"/>).</summary>
    public static HashSet<OptionValueKey> FixedSelection(IReadOnlyDictionary<string, OptionData> allOptions)
    {
        var set = new HashSet<OptionValueKey>();
        foreach (var (code, option) in allOptions)
        {
            if (!IsFixed(option)) continue;
            var key = FixedValueOf(code, option);
            if (key is { } k) set.Add(k);
        }
        return set;
    }

    /// <summary>
    /// True when <paramref name="key"/> is the value its Fixed option
    /// contributes to every selection (<see cref="FixedValueOf"/>).
    /// </summary>
    public static bool IsFixedValue(IReadOnlyDictionary<string, OptionData> allOptions, OptionValueKey key)
        => allOptions.TryGetValue(key.OptionCode, out var o) && IsFixed(o)
           && FixedValueOf(key.OptionCode, o) is { } f && f == key;

    /// <summary>
    /// True when <paramref name="key"/> belongs to a Fixed option but is not
    /// the value it contributes — nothing can ever select it.
    /// </summary>
    public static bool IsNeverSelected(IReadOnlyDictionary<string, OptionData> allOptions, OptionValueKey key)
        => allOptions.TryGetValue(key.OptionCode, out var o) && IsFixed(o)
           && !(FixedValueOf(key.OptionCode, o) is { } f && f == key);

    /// <summary>Result of flattening one drawing value's conditions.</summary>
    public sealed class ResolvedConditions
    {
        /// <summary>Choice values that must all be selected (deduplicated, in wire order).</summary>
        public List<OptionValueKey> Choices { get; } = new();

        /// <summary>True when the value has no conditions at all (never placed).</summary>
        public bool None { get; set; }

        /// <summary>
        /// True when a condition can never hold, so the value is never placed:
        /// a condition naming a value that does not exist, a value of a Fixed
        /// option other than the one it contributes, a Drawing that is itself
        /// never placed, or a condition cycle. <see cref="Notes"/> says which.
        /// </summary>
        public bool Never { get; set; }

        /// <summary>The drawing can be placed by some selection.</summary>
        public bool CanBePlaced => !None && !Never;

        /// <summary>Problems found while flattening (unknown values, cycles), for reports.</summary>
        public List<string> Notes { get; } = new();
    }

    /// <summary>
    /// Flatten a Drawing value's <see cref="OptionValue.Conditions"/> into the
    /// Choice values it needs: a condition on a Fixed option's fixed value is
    /// dropped (it always holds); a Drawing condition is replaced by that
    /// drawing's own conditions. Anything that can never hold (see
    /// <see cref="ResolvedConditions.Never"/>) marks the whole value as never
    /// placed and is noted.
    /// </summary>
    public static ResolvedConditions ResolveConditions(
        IReadOnlyDictionary<string, OptionData> allOptions,
        OptionValueKey drawing)
    {
        var result = new ResolvedConditions();
        var seen = new HashSet<OptionValueKey>();
        result.None = !Walk(drawing, new HashSet<OptionValueKey> { drawing });
        if (result.None) result.Never = false;
        return result;

        // Flattens one level; returns whether the value has any parsable condition.
        bool Walk(OptionValueKey key, HashSet<OptionValueKey> path)
        {
            if (!allOptions.TryGetValue(key.OptionCode, out var option)) return false;
            if (!option.OptionValues.TryGetValue(key.ValueName, out var value)) return false;
            bool any = false;
            foreach (var raw in value.Conditions ?? new List<string>())
            {
                var parsed = ParseKey(raw);
                if (parsed is not { } c)
                {
                    result.Notes.Add($"{key.OptionCode}:{key.ValueName}: condition \"{raw}\" is not OPT:Value.");
                    continue;
                }
                any = true;
                if (!allOptions.TryGetValue(c.OptionCode, out var cOpt) || !cOpt.OptionValues.ContainsKey(c.ValueName))
                {
                    result.Notes.Add($"{key.OptionCode}:{key.ValueName}: condition {raw} does not exist in the Logic Graph.");
                    result.Never = true;
                    continue;
                }
                if (IsFixed(cOpt))
                {
                    if (!IsFixedValue(allOptions, c))
                    {
                        result.Notes.Add($"{key.OptionCode}:{key.ValueName}: condition {raw} is a value of the Fixed option "
                                       + $"{c.OptionCode} that is never selected (a Fixed option contributes only its base value, else its first).");
                        result.Never = true;
                    }
                    continue;
                }
                if (IsDrawing(cOpt))
                {
                    if (!path.Add(c))
                    {
                        result.Notes.Add($"{key.OptionCode}:{key.ValueName}: condition cycle through {raw}.");
                        result.Never = true;
                        continue;
                    }
                    if (!Walk(c, path))
                    {
                        result.Notes.Add($"{key.OptionCode}:{key.ValueName}: condition {raw} is a Drawing value with no conditions, which is never placed.");
                        result.Never = true;
                    }
                    path.Remove(c);
                    continue;
                }
                if (seen.Add(c)) result.Choices.Add(c);
            }
            return any;
        }
    }

    /// <summary>
    /// Drawing values placed by <paramref name="selection"/>: every Drawing
    /// value that can be placed at all and whose flattened conditions are all
    /// in the selection (a drawing whose conditions are all fixed values is
    /// always placed; one with no conditions, or one that can never be
    /// placed, never is).
    /// </summary>
    public static HashSet<OptionValueKey> PlacedDrawings(
        IReadOnlyDictionary<string, OptionData> allOptions,
        IReadOnlySet<OptionValueKey> selection)
    {
        var placed = new HashSet<OptionValueKey>();
        foreach (var (code, option) in allOptions)
        {
            if (!IsDrawing(option)) continue;
            foreach (var name in option.OptionValues.Keys)
            {
                var key = new OptionValueKey(code, name);
                var resolved = ResolveConditions(allOptions, key);
                if (!resolved.CanBePlaced) continue;
                if (resolved.Choices.All(selection.Contains)) placed.Add(key);
            }
        }
        return placed;
    }

    /// <summary>
    /// The selection with Drawing and Fixed keys removed — what a user may
    /// legitimately pick. Used to sanitise selections coming from UIs.
    /// </summary>
    public static HashSet<OptionValueKey> ChoicesOnly(
        IReadOnlyDictionary<string, OptionData> allOptions,
        IEnumerable<OptionValueKey> selection)
        => selection.Where(k => RoleOf(allOptions, k.OptionCode) == OptionRoles.Choice).ToHashSet();
}
