// =============================================================================
// CTR.Core — Container → Core offsets
// =============================================================================
// Per-container translation into the Core plus value membership, read by the
// native Logic Graph census. (Built 2026-09-21 for the Datasmith export, which
// was removed 2026-12-08.)
//
// The number is the one every mover in this codebase uses —
//     toCore = core.MinPoint() - container.MinPoint()          (feet, XY)
// (ContainerPipeline, BaseHousePipeline, OptionViewFactory). This
// table reads it once per container together with the value identity, the
// DX_ view label the container's option view carries ("{Opt} - {Value}",
// see DxViewBuilder / InPlaceOptionViewFactory naming) and the model
// elements that belong to the value (top-level groups whose centre lies
// inside the container, members + nested groups expanded — the membership
// rule every other tool uses).
//
// STACKED AT CORE: while Base House is on (or a legacy Solve All record is
// still active), the recorded groups are sitting in the Core already, so an
// export taken then must NOT apply the offset again. StackedAtCore /
// StackedMode say so; membership for the moved groups comes from the
// persisted moves (their centres are in the Core now, so the container test
// would miss them).
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Common;
using CTR.Core.Schema;
using CTR.Core.Solver;
using CTR.Core.Storage;

namespace CTR.Core.Containers;

/// <summary>One option-value container and its translation into the Core.</summary>
public sealed class ContainerOffsetEntry
{
    public string ValueCode  { get; init; } = "";
    public string OptionCode { get; init; } = "";
    public string ValueName  { get; init; } = "";
    public bool   IsBase     { get; init; }
    /// <summary>DX_ view label for this value (view name without the "DX_" prefix).</summary>
    public string DxLabel    { get; init; } = "";
    /// <summary>Container centre + size in feet (model coordinates).</summary>
    public double CenterX    { get; init; }
    public double CenterY    { get; init; }
    public double Width      { get; init; }
    public double Height     { get; init; }
    /// <summary>Translation that moves the container's contents into the Core (feet, XY; Z = 0).</summary>
    public double ToCoreX    { get; init; }
    public double ToCoreY    { get; init; }
    /// <summary>Top-level groups currently belonging to this value.</summary>
    public int    GroupCount { get; init; }
    /// <summary>Those groups' ElementId values (the native Logic Graph selects them in Revit).</summary>
    public List<long> GroupIds { get; init; } = new();
    /// <summary>Model elements (group members, nested groups expanded) belonging to this value.</summary>
    public int    ElementCount { get; init; }
}

/// <summary>Every option container's offset to the Core + element membership.</summary>
public sealed class ContainerOffsetTable
{
    public bool   HasCore   { get; init; }
    /// <summary>Core container bottom-left corner, feet.</summary>
    public double CoreMinX  { get; init; }
    public double CoreMinY  { get; init; }
    public double CoreCenterX { get; init; }
    public double CoreCenterY { get; init; }
    public double CoreWidth   { get; init; }
    public double CoreHeight  { get; init; }

    /// <summary>True while Base House is on (or a legacy Solve All record is active): the recorded groups are already in the Core.</summary>
    public bool    StackedAtCore { get; init; }
    /// <summary>"BaseHouse" (or "SolveAll" from a legacy record) when stacked, else null.</summary>
    public string? StackedMode   { get; init; }

    public List<ContainerOffsetEntry> Entries { get; } = new();

    /// <summary>Element UniqueId → value code of the container it belongs to.</summary>
    public Dictionary<string, string> ElementValueCodes { get; } = new(StringComparer.Ordinal);

    /// <summary>Entry by value code (ordinal), or null.</summary>
    public ContainerOffsetEntry? Find(string valueCode)
        => Entries.FirstOrDefault(e => string.Equals(e.ValueCode, valueCode, StringComparison.Ordinal));

    // -------------------------------------------------------------------------
    // Build (read-only)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Read the containers, the Base House state and the groups
    /// and build the table. Never throws: a model without container data
    /// yields an empty table with <see cref="HasCore"/> false.
    /// </summary>
    public static ContainerOffsetTable Build(Document doc, ILogicGraphStorage storage)
    {
        IReadOnlyDictionary<string, ContainerData> containers;
        try { containers = storage.GetContainers(doc); }
        catch { containers = new Dictionary<string, ContainerData>(); }

        IReadOnlyDictionary<string, OptionData> options;
        try { options = storage.GetAllOptions(doc); }
        catch { options = new Dictionary<string, OptionData>(); }

        BaseHouseStateData? state = null;
        try { state = storage.GetBaseHouse(doc); } catch { /* treated as off */ }
        bool stacked = state != null && state.Active;

        ContainerData? core = null;
        if (containers.TryGetValue(ContainerNames.CoreCode, out var hit) && hit != null) core = hit;
        core ??= containers.Values.FirstOrDefault(c => c != null && c.IsCore());

        var table = core == null
            ? new ContainerOffsetTable { StackedAtCore = stacked, StackedMode = stacked ? state!.Mode ?? BaseHouseStateData.BaseHouseMode : null }
            : new ContainerOffsetTable
            {
                HasCore       = true,
                CoreMinX      = core.MinPoint().X,
                CoreMinY      = core.MinPoint().Y,
                CoreCenterX   = core.CenterXFeet(),
                CoreCenterY   = core.CenterYFeet(),
                CoreWidth     = core.WidthFeet(),
                CoreHeight    = core.HeightFeet(),
                StackedAtCore = stacked,
                StackedMode   = stacked ? state!.Mode ?? BaseHouseStateData.BaseHouseMode : null
            };

        if (containers.Count == 0) return table;

        // Top-level groups with a centre, once (same census as the movers).
        var groupCenters = new List<(ElementId Id, XYZ Center)>();
        try
        {
            foreach (Group g in new FilteredElementCollector(doc).OfClass(typeof(Group)))
            {
                if (!GroupGeometry.IsTopLevelGroup(g)) continue;
                var c = GroupGeometry.GetCenterPoint(g);
                if (c != null) groupCenters.Add((g.Id, c));
            }
        }
        catch { /* no groups → empty membership, offsets still written */ }

        // Groups already moved into the Core by Base House, per value.
        var movedByCode = new Dictionary<string, List<ElementId>>(StringComparer.Ordinal);
        if (stacked)
        {
            foreach (var move in state!.Moves)
            {
                if (!movedByCode.TryGetValue(move.ValueCode, out var list))
                    movedByCode[move.ValueCode] = list = new List<ElementId>();
                list.AddRange(move.GroupIds.Select(id => new ElementId(id)));
            }
        }

        foreach (var (code, c) in containers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (c == null || c.IsCore()) continue;

            string optionCode = c.OptionCode, valueName = c.ValueName;
            if (string.IsNullOrEmpty(optionCode))
            {
                var (parsedOption, parsedValue) = ValueCodes.Parse(code);
                optionCode = parsedOption;
                valueName  = parsedValue ?? "";
            }

            var value = DxViewBuilder.FindOptionValue(options, optionCode, valueName);

            var groupIds = groupCenters
                .Where(g => c.ContainsXY(g.Center.X, g.Center.Y))
                .Select(g => g.Id)
                .ToList();
            if (movedByCode.TryGetValue(code, out var moved))
                foreach (var id in moved)
                    if (!groupIds.Contains(id)) groupIds.Add(id);

            var elementIds = DxViewBuilder.ExpandGroups(doc, groupIds);
            int elementCount = 0;
            foreach (var id in elementIds)
            {
                string? uid = null;
                try { uid = doc.GetElement(id)?.UniqueId; } catch { /* skip */ }
                if (string.IsNullOrEmpty(uid)) continue;
                // First container wins for an element claimed twice (overlapping rects).
                if (table.ElementValueCodes.TryAdd(uid, code)) elementCount++;
            }

            double toCoreX = 0, toCoreY = 0;
            if (core != null)
            {
                var t = core.MinPoint() - c.MinPoint();
                toCoreX = t.X;
                toCoreY = t.Y;
            }

            table.Entries.Add(new ContainerOffsetEntry
            {
                ValueCode    = code,
                OptionCode   = optionCode,
                ValueName    = valueName,
                IsBase       = value?.IsBase ?? false,
                DxLabel      = DxViewBuilder.SafeViewName($"{optionCode} - {valueName}"),
                CenterX      = c.CenterXFeet(),
                CenterY      = c.CenterYFeet(),
                Width        = c.WidthFeet(),
                Height       = c.HeightFeet(),
                ToCoreX      = toCoreX,
                ToCoreY      = toCoreY,
                GroupCount   = groupIds.Count,
                GroupIds     = groupIds.Select(id => id.Value).ToList(),
                ElementCount = elementCount
            });
        }

        return table;
    }
}
