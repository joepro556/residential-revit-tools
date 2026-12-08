// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — model census (Revit side)
// =============================================================================
// Read-only snapshot of what the Revit model holds for every option value:
// container record (ContainerOffsetTable — the same census Option 3D Views
// uses: top-level groups whose centre sits inside the
// container rect, members expanded), recorded actions per value, the OPT_
// plan view and the DX_ 3D view when they exist, and whether Base House /
// Solve All has the groups stacked in the Core. MUST run inside a Revit API
// context (a queued op); never throws — a failing part just leaves gaps.
// =============================================================================

using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using CTR.App.LogicGraph.Handlers;
using CTR.Core.Common;
using CTR.Core.Containers;
using CTR.Core.Solver;
using CTR.Core.Storage;

namespace CTR.App.LogicGraph.Native;

internal static class GraphModelCensusBuilder
{
    public static GraphModelCensus Build(Document doc)
    {
        ContainerOffsetTable table;
        try { table = ContainerOffsetTable.Build(doc, new LogicGraphStorage()); }
        catch { table = new ContainerOffsetTable(); }

        var census = new GraphModelCensus
        {
            StackedAtCore = table.StackedAtCore,
            StackedMode = table.StackedMode,
        };

        // Views by name (one collector, non-template).
        var viewsByName = new Dictionary<string, (long Id, bool Is3D)>(StringComparer.Ordinal);
        try
        {
            foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)))
            {
                if (v.IsTemplate) continue;
                viewsByName.TryAdd(v.Name, (v.Id.Value, v is View3D));
            }
        }
        catch { /* no view info */ }

        foreach (var e in table.Entries)
        {
            string optName = ContainerNames.OptViewPrefix + e.ValueCode;
            string dxName = DxViewBuilder.ViewPrefix + e.DxLabel;
            viewsByName.TryGetValue(optName, out var opt);
            viewsByName.TryGetValue(dxName, out var dx);

            var status = new ValueModelStatus
            {
                ValueCode = e.ValueCode,
                OptionCode = e.OptionCode,
                ValueName = e.ValueName,
                HasContainer = true,
                GroupCount = e.GroupCount,
                ElementCount = e.ElementCount,
                GroupIds = e.GroupIds,
                OptViewId = opt.Id != 0 ? opt.Id : null,
                OptViewName = opt.Id != 0 ? optName : null,
                DxViewId = dx.Id != 0 && dx.Is3D ? dx.Id : null,
                DxViewName = dx.Id != 0 && dx.Is3D ? dxName : null,
            };
            census.ByKey.TryAdd(GraphModelCensus.Key(e.OptionCode, e.ValueName), status);
            census.ByValueCode.TryAdd(e.ValueCode, status);
        }

        foreach (var (uid, code) in table.ElementValueCodes)
            census.ElementValueCodes.TryAdd(uid, code);

        // Recorded actions per value.
        try
        {
            if (ActionStore.LoadRegistry(doc)?["Actions"] is JsonArray actions)
            {
                foreach (var a in actions)
                {
                    if (a is not JsonObject o) continue;
                    string code = o["OptionCode"]?.GetValue<string>() ?? string.Empty;
                    string value = o["ValueName"]?.GetValue<string>() ?? string.Empty;
                    if (code.Length == 0) continue;
                    var status = census.Find(code, value);
                    if (status == null)
                    {
                        // Actions can exist for a value that has no container yet.
                        status = new ValueModelStatus { OptionCode = code, ValueName = value, HasContainer = false };
                        census.ByKey[GraphModelCensus.Key(code, value)] = status;
                    }
                    status.ActionCount++;
                }
            }
        }
        catch { /* no action counts */ }

        return census;
    }
}
