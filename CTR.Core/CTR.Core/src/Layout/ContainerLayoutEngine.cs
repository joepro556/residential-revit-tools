// =============================================================================
// CTR.Core — Container Layout Engine
// =============================================================================
// Top-level entry point. Three layout algorithms in order of priority:
//
//   1) Directional — primary algorithm. Uses each Option's Location tag
//      (F/R/G/I) plus the model orientation (front-faces direction + garage
//      handing) to project containers off the Core in the correct cardinal
//      direction. This is what the pyRevit Generate Containers tool uses.
//
//   2) Graph-based — legacy fallback when callers explicitly opt out of the
//      directional algorithm. Mirrors the visualizer's grid placement.
//
//   3) Zone-based  — radial placement around a Core grouped by category.
//      Pure fallback for projects without orientation data or graph layout.
//
// All algorithms return the COMPLETE container set (existing preserved +
// any new). Callers diff against the existing set to identify which need
// new Revit views.
// =============================================================================

using System;
using System.Collections.Generic;
using CTR.Core.Common;
using CTR.Core.Containers;
using CTR.Core.Schema;

namespace CTR.Core.Layout;

public sealed class LayoutInput
{
    public required LogicGraphData                       Data                { get; init; }
    public required IReadOnlyList<LayoutOptionEntry>     Options             { get; init; }
    public required double                               ContainerWidthFeet  { get; init; }
    public required double                               ContainerHeightFeet { get; init; }
    public required double                               CoreCenterXFeet     { get; init; }
    public required double                               CoreCenterYFeet     { get; init; }
    public required IReadOnlyDictionary<string, ContainerData> ExistingContainers { get; init; }

    /// <summary>"N"/"S"/"E"/"W" — cardinal direction the home's front faces.</summary>
    public string FrontFaces { get; init; } = "N";

    /// <summary>"L"/"R" — side of the home the garage sits on.</summary>
    public string GarageSide { get; init; } = "R";
}

/// <summary>Identifies which layout algorithm produced a result.</summary>
public enum LayoutMode
{
    Directional,
    Graph,
    Zone
}

public static class ContainerLayoutEngine
{
    /// <summary>
    /// Compute container positions using the directional algorithm. Matches
    /// the current pyRevit GenerateContainers behaviour.
    /// </summary>
    public static Dictionary<string, ContainerData> Compute(LayoutInput input)
        => DirectionalLayout.Compute(input);

    /// <summary>
    /// Compute container positions and report which algorithm was used. The
    /// LayoutMode value flows into ContainerSettings.LayoutMode for audit.
    /// </summary>
    public static (Dictionary<string, ContainerData> Containers, LayoutMode Mode) ComputeWithMode(LayoutInput input)
        => (DirectionalLayout.Compute(input), LayoutMode.Directional);

    /// <summary>
    /// Flatten LogicGraphData's Options + SubOptions into the flat list the
    /// layout algorithms consume. Categories are normalised (or derived from
    /// the option code prefix when missing). Location is read from the
    /// option-level field, defaulting to "F" if missing or invalid.
    /// </summary>
    public static IReadOnlyList<LayoutOptionEntry> FlattenOptions(LogicGraphData data)
    {
        var entries = new List<LayoutOptionEntry>();

        foreach (var (optCode, opt) in data.Options)
        {
            if (opt.NoContainer) continue;   // "No Container" in the Logic Graph — no container for any value
            AppendOption(optCode, opt.Category, opt.Location, opt.OptionValues, entries);
        }

        foreach (var (optCode, opt) in data.SubOptions)
        {
            if (opt.NoContainer) continue;
            AppendOption(optCode, opt.Category, opt.Location, opt.OptionValues, entries);
        }

        return entries;
    }

    /// <summary>
    /// Option / sub-option codes flagged "No Container" in the Logic Graph,
    /// sorted. <see cref="FlattenOptions"/> skips these.
    /// </summary>
    public static IReadOnlyList<string> NoContainerOptionCodes(LogicGraphData data)
    {
        var codes = new List<string>();
        foreach (var (code, opt) in data.Options)    if (opt.NoContainer) codes.Add(code);
        foreach (var (code, opt) in data.SubOptions) if (opt.NoContainer) codes.Add(code);
        codes.Sort(StringComparer.Ordinal);
        return codes;
    }

    /// <summary>
    /// True when <paramref name="optionCode"/> names an option or sub-option
    /// flagged "No Container". Unknown codes return false.
    /// </summary>
    public static bool IsNoContainerOption(LogicGraphData data, string optionCode)
        => (data.Options.TryGetValue(optionCode, out var o) && o.NoContainer)
        || (data.SubOptions.TryGetValue(optionCode, out var s) && s.NoContainer);

    /// <summary>
    /// Existing container codes whose option is now flagged "No Container" —
    /// left over from a run before the flag was set. Generate Containers
    /// never deletes containers (they may hold groups), so these are reported
    /// for the user to remove by hand.
    /// </summary>
    public static IReadOnlyList<string> StaleNoContainerCodes(LogicGraphData data)
    {
        var codes = new List<string>();
        foreach (var (code, c) in data.Containers)
        {
            if (c == null || c.IsCore()) continue;
            string optionCode = !string.IsNullOrEmpty(c.OptionCode)
                ? c.OptionCode
                : ValueCodes.Parse(code).OptionCode;
            if (IsNoContainerOption(data, optionCode)) codes.Add(code);
        }
        codes.Sort(StringComparer.Ordinal);
        return codes;
    }

    private static void AppendOption(
        string optCode,
        string rawCategory,
        string rawLocation,
        IReadOnlyDictionary<string, OptionValue> values,
        List<LayoutOptionEntry> sink)
    {
        // Resolve to a canonical category code, falling back to the option
        // code prefix if the stored value is missing or unrecognised.
        string category = OptionCategories.Normalize(rawCategory);
        if (category == OptionCategories.Other && !string.IsNullOrEmpty(rawCategory))
        {
            // Stored value present but not in the catalogue — try the prefix.
            string fromPrefix = OptionCategories.FromOptionCode(optCode);
            if (fromPrefix != OptionCategories.Other)
                category = fromPrefix;
        }
        else if (category == OptionCategories.Other)
        {
            category = OptionCategories.FromOptionCode(optCode);
        }

        string location = NormaliseLocation(rawLocation);

        foreach (var (valueName, value) in values)
        {
            sink.Add(new LayoutOptionEntry
            {
                OptionCode  = optCode,
                ValueName   = valueName,
                Category    = category,
                IsDependent = value.Dependent,
                ParentValue = value.ParentValue,
                Depth       = value.Depth,
                Location    = location
            });
        }
    }

    private static string NormaliseLocation(string? raw)
        => raw is "F" or "R" or "G" or "I" ? raw : "F";
}
