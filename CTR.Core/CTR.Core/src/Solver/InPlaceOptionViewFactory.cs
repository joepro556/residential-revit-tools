// =============================================================================
// CTR.Core — Option 3D Views (in place)
// =============================================================================
// User request 2026-09-21: the office's DX_ 3D views — one per option value,
// showing ONLY that value's groups — built where the groups already are:
// inside their containers. Nothing moves, nothing is halftoned, no state is
// persisted, and the views stay until the user deletes them. (Originally the
// in-place twin of the Solve All toggle's views; Solve All was removed the
// same day and this is now the only DX_ view creator.)
//
//   "DX_Core"                  everything except the option groups (optional)
//   "DX_{OPT} - {Value}"       only the groups sitting in that value's
//                              container; the Core and every other value
//                              are hidden, so the option stands alone at its
//                              container location.
//
// Membership is the container rule every other tool uses: a TOP-LEVEL group
// whose centre lies inside the container rectangle belongs to that value
// (GroupGeometry.IsTopLevelGroup / GetCenterPoint, ContainerLookup.ContainsXY).
// Groups, their members and nested groups are hidden together;
// DxViewBuilder's helpers do the view work.
//
// Two-phase API so the command can confirm before touching the model:
//   Prepare — read containers + groups, resolve names, find existing views
//             with the same names (a previous run); nothing is modified.
//   Create  — inside the caller's Transaction: delete the views the caller
//             chose to replace, create the new ones, hide.
//
// The command refuses to run while Base House is on: the base groups are
// then in the Core, not at their container locations.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Common;
using CTR.Core.Containers;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.Core.Solver;

public static class InPlaceOptionViewFactory
{
    private const string Tag = "OptionViews";

    /// <summary>One option value with a container holding groups.</summary>
    public sealed class ValuePlan
    {
        public string ValueCode  { get; init; } = "";
        public string OptionCode { get; init; } = "";
        public string ValueName  { get; init; } = "";
        public bool   IsBase     { get; init; }
        /// <summary>Final view name (prefix + sanitised, before uniquifying).</summary>
        public string ViewName   { get; init; } = "";
        /// <summary>Top-level groups inside the container.</summary>
        public List<ElementId> GroupIds   { get; init; } = new();
        /// <summary>Group ids + every member id, nested groups expanded.</summary>
        public List<ElementId> ElementIds { get; init; } = new();
    }

    /// <summary>Result of <see cref="Prepare"/> — what a run would create.</summary>
    public sealed class Plan
    {
        public bool IncludeCore { get; init; }
        public List<ValuePlan> Values { get; } = new();
        /// <summary>Value codes whose container holds no group (skipped).</summary>
        public List<string> EmptyContainers { get; } = new();
        /// <summary>Existing views whose names collide with the planned ones (name, view id).</summary>
        public List<(string Name, ElementId ViewId)> ExistingViews { get; } = new();

        public string CoreViewName => DxViewBuilder.CoreViewName;

        /// <summary>Every view name this plan wants, Core first.</summary>
        public IEnumerable<string> WantedNames
        {
            get
            {
                if (IncludeCore) yield return CoreViewName;
                foreach (var v in Values) yield return v.ViewName;
            }
        }

        public int ViewCount => Values.Count + (IncludeCore ? 1 : 0);
    }

    // -------------------------------------------------------------------------
    // Prepare (read-only)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Resolve every non-Core container's groups into a <see cref="Plan"/>.
    /// Reads only. Problems that stop a run go to <paramref name="result"/>.Errors
    /// and leave <c>Values</c> empty.
    /// </summary>
    public static Plan Prepare(Document doc, ILogicGraphStorage storage, bool includeCore, SolverResult result)
    {
        var plan = new Plan { IncludeCore = includeCore };

        IReadOnlyDictionary<string, ContainerData> containers;
        IReadOnlyDictionary<string, OptionData>    options;
        try { containers = storage.GetContainers(doc); }
        catch (Exception ex)
        {
            result.Errors.Add($"Could not read the container data: {ex.Message}");
            return plan;
        }
        try { options = storage.GetAllOptions(doc); }
        catch { options = new Dictionary<string, OptionData>(); }

        var codes = containers
            .Where(kv => kv.Value != null && !kv.Value.IsCore())
            .Select(kv => kv.Key)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();
        if (codes.Count == 0)
        {
            result.Errors.Add("No option containers found — run Generate Containers first.");
            return plan;
        }

        var groupCenters = SnapshotGroupCenters(doc);

        foreach (var code in codes)
        {
            var c = containers[code];

            var inside = groupCenters
                .Where(g => c.ContainsXY(g.Center.X, g.Center.Y))
                .Select(g => g.Id)
                .ToList();
            if (inside.Count == 0)
            {
                plan.EmptyContainers.Add(code);
                result.Logs.Add($"[{Tag}] Container '{code}' holds no groups — skipped.");
                continue;
            }

            string optionCode = c.OptionCode, valueName = c.ValueName;
            if (string.IsNullOrEmpty(optionCode))
            {
                var (parsedOption, parsedValue) = ValueCodes.Parse(code);
                optionCode = parsedOption;
                valueName  = parsedValue ?? "";
            }

            var value  = DxViewBuilder.FindOptionValue(options, optionCode, valueName);
            if (value == null)
                result.Logs.Add($"[{Tag}] Option value for '{code}' not found in the schema — treated as a non-base value.");

            var elementIds = DxViewBuilder.ExpandGroups(doc, inside);
            if (elementIds.Count == 0)
            {
                plan.EmptyContainers.Add(code);
                continue;
            }

            plan.Values.Add(new ValuePlan
            {
                ValueCode  = code,
                OptionCode = optionCode,
                ValueName  = valueName,
                IsBase     = value?.IsBase ?? false,
                ViewName   = DxViewBuilder.ViewPrefix
                           + DxViewBuilder.SafeViewName($"{optionCode} - {valueName}"),
                GroupIds   = inside,
                ElementIds = elementIds
            });
        }

        if (plan.Values.Count == 0)
        {
            result.Errors.Add(
                "The option containers hold no groups — assign options (Assign Option / Assign All) first.");
            return plan;
        }

        // Existing views with the same names (a previous run of this tool).
        // The command decides whether to replace them or create alongside.
        var wanted = new HashSet<string>(plan.WantedNames, StringComparer.OrdinalIgnoreCase);
        foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)))
        {
            try
            {
                if (v.IsTemplate) continue;
                if (wanted.Contains(v.Name))
                    plan.ExistingViews.Add((v.Name, v.Id));
            }
            catch { /* skip unreadable views */ }
        }

        result.Logs.Add(
            $"[{Tag}] Planned {plan.Values.Count} option view(s)"
          + (includeCore ? " + Core" : "")
          + $"; {plan.EmptyContainers.Count} empty container(s); {plan.ExistingViews.Count} existing view(s) with the same name.");
        return plan;
    }

    // -------------------------------------------------------------------------
    // Create (inside the caller's Transaction)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Delete <paramref name="replaceViewIds"/> (best effort — a view Revit
    /// refuses to delete, e.g. the active one, is kept and the new view gets
    /// a "(2)" suffix), then create every planned view. Returns the ids of
    /// the views created; per-view failures are reported and never abort the
    /// run.
    /// </summary>
    public static List<long> Create(
        Document doc,
        Plan plan,
        IReadOnlyCollection<ElementId> replaceViewIds,
        SolverResult result)
    {
        var created = new List<long>();
        DxViewBuilder.ResetViewGroupFlags();

        if (plan.Values.Count == 0)
        {
            result.Errors.Add("Nothing to create — no option container holds groups.");
            return created;
        }

        var vft = DxViewBuilder.FindThreeDViewFamilyType(doc);
        if (vft == null)
        {
            result.Errors.Add("No 3D view family type found in this project — no views were created.");
            return created;
        }

        int replaced = 0;
        foreach (var id in replaceViewIds)
        {
            if (doc.GetElement(id) is not View old) continue;
            string name = old.Name;
            try
            {
                doc.Delete(id);
                replaced++;
            }
            catch (Exception ex)
            {
                result.Results.Add($"Existing view '{name}' could not be deleted (it is probably the active view) — the new view was created alongside it.");
                result.Logs.Add($"[{Tag}] Delete of '{name}' failed: {ex.Message}");
            }
        }
        if (replaced > 0)
            result.Logs.Add($"[{Tag}] Deleted {replaced} existing view(s) before recreating them.");

        var takenNames = DxViewBuilder.TakenViewNames(doc);
        var allValueIds = new HashSet<ElementId>(plan.Values.SelectMany(v => v.ElementIds));

        // "The Core" = everything a fresh 3D view shows that no option value
        // owns. Taken once from the first view created, before it is touched.
        List<ElementId>? coreIds = null;

        if (plan.IncludeCore)
        {
            var coreView = DxViewBuilder.NewView(doc, vft.Id, plan.CoreViewName, takenNames, result, Tag);
            if (coreView != null)
            {
                created.Add(coreView.Id.Value);
                coreIds = DxViewBuilder.CollectCoreIds(doc, coreView, allValueIds, result, Tag);
                DxViewBuilder.Hide(coreView, allValueIds, result, $"all {plan.Values.Count} option value(s)", Tag);
            }
        }

        int optionViews = 0;
        foreach (var v in plan.Values)
        {
            var view = DxViewBuilder.NewView(doc, vft.Id, v.ViewName, takenNames, result, Tag);
            if (view == null) continue;
            created.Add(view.Id.Value);
            optionViews++;

            coreIds ??= DxViewBuilder.CollectCoreIds(doc, view, allValueIds, result, Tag);

            var own  = new HashSet<ElementId>(v.ElementIds);
            var hide = coreIds.Concat(allValueIds.Where(id => !own.Contains(id)));
            DxViewBuilder.Hide(view, hide, result, $"the Core + {plan.Values.Count - 1} other value(s)", Tag);
        }

        if (created.Count > 0)
        {
            result.Results.Add(
                $"Created {created.Count} 3D view(s): "
              + (plan.IncludeCore ? $"'{plan.CoreViewName}' (option groups hidden) + " : "")
              + $"{optionViews} option view(s), each showing only that value's groups at its container location"
              + (DxViewBuilder.ViewGroupStamped ? $"; View.Group = {DxViewBuilder.ViewGroupValue}." : "."));
            if (replaced > 0)
                result.Results.Add($"Replaced {replaced} existing view(s) with the same name.");
        }

        return created;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>Top-level groups with a resolvable centre (same census as BaseHousePipeline).</summary>
    private static List<(ElementId Id, XYZ Center)> SnapshotGroupCenters(Document doc)
    {
        var list = new List<(ElementId, XYZ)>();
        foreach (Group g in new FilteredElementCollector(doc).OfClass(typeof(Group)))
        {
            if (!GroupGeometry.IsTopLevelGroup(g)) continue;
            var center = GroupGeometry.GetCenterPoint(g);
            if (center == null) continue;
            list.Add((g.Id, center));
        }
        return list;
    }
}
