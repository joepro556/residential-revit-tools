// =============================================================================
// CTR.Core — Container Pipeline
// =============================================================================
// The headline step of the Option Solver: for the resolved selection, move
// every model Group out of its option container into the Core container,
// then delete every group that remains inside an unselected option container.
//
// Element IDs are preserved via ElementTransformUtils.MoveElements (not
// CopyElements + Delete) so that downstream HostElementId references on
// hosted family instances inside moved groups stay valid.
//
// Caller is responsible for the surrounding Transaction.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Common;
using CTR.Core.Containers;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.Core.Solver;

public sealed class ContainerPipeline
{
    private readonly Document _doc;
    private readonly ILogicGraphStorage _storage;
    private readonly ICtrLogger _log;

    public ContainerPipeline(Document doc, ILogicGraphStorage storage, ICtrLogger? log = null)
    {
        _doc = doc;
        _storage = storage;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>
    /// Move selected option containers into Core, then delete groups inside
    /// every other (non-Core) container. Mutates the document — caller must
    /// be inside an active Transaction.
    /// </summary>
    public void Run(IReadOnlySet<OptionValueKey> selected, SolverResult result)
    {
        Execute(selected, result, deleteUnselected: true);
    }

    /// <summary>
    /// Preview variant: performs the move-to-Core step but skips the delete
    /// phase, so the caller can wrap the operation in a TransactionGroup and
    /// roll back after the user inspects the preview.
    /// </summary>
    public void RunPreview(IReadOnlySet<OptionValueKey> selected, SolverResult result)
    {
        Execute(selected, result, deleteUnselected: false);
    }

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    private void Execute(IReadOnlySet<OptionValueKey> selected, SolverResult result, bool deleteUnselected)
    {
        var containers = _storage.GetContainers(_doc);
        if (containers.Count == 0)
        {
            result.Logs.Add("[Containers] No container data — skipping move/delete phase.");
            return;
        }

        if (!TryFindCoreContainer(containers, out var coreCode, out var coreContainer))
        {
            result.Errors.Add("Core container not found — cannot move selected groups.");
            result.Logs.Add("[Containers] Aborted: no _CORE_ container in storage.");
            return;
        }

        // Two disjoint sets of container codes:
        //   selectedCodes — those whose option:value pair is selected
        //   unselectedCodes — every other option container (Core excluded)
        var selectedCodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sel in selected)
            selectedCodes.Add(ValueCodes.Make(sel.OptionCode, sel.ValueName));

        var unselectedCodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var code in containers.Keys)
        {
            if (string.Equals(code, coreCode, StringComparison.Ordinal)) continue;
            if (selectedCodes.Contains(code)) continue;
            unselectedCodes.Add(code);
        }

        result.Logs.Add($"[Containers] Selected: {Join(selectedCodes)}");
        result.Logs.Add($"[Containers] {(deleteUnselected ? "Unselected (will delete)" : "Unselected (deferred)")}: {Join(unselectedCodes)}");

        // Pre-collect every group's location once, so the per-container loops
        // don't repeatedly iterate the document collector.
        var groupCenters = SnapshotGroupCenters();

        // Phase 1: move selected containers to Core. A selected value with
        // no container is expected only when its option carries the Logic
        // Graph's "No Container" flag; otherwise Generate Containers was
        // never run for it and the user gets a warning line.
        var options = _storage.GetAllOptions(_doc);
        foreach (var code in selectedCodes.OrderBy(c => c, StringComparer.Ordinal))
        {
            if (!containers.TryGetValue(code, out var source))
            {
                var (optionCode, _) = ValueCodes.Parse(code);
                if (options.TryGetValue(optionCode, out var opt) && opt.NoContainer)
                    result.Logs.Add($"[Containers] '{code}' is marked No Container — nothing to move.");
                else
                    result.Results.Add($"Warning: no container found for selected value '{code}' — nothing moved (run Generate Containers).");
                continue;
            }
            int moved = MoveGroupsToCore(source, coreContainer, groupCenters, result, code);
            if (moved > 0) result.Results.Add($"Moved {moved} group(s) from '{code}'");
        }

        if (!deleteUnselected) return;

        // Phase 2: delete groups inside unselected containers. Re-snapshot
        // because Phase 1 may have moved groups into Core.
        var afterMoveCenters = SnapshotGroupCenters();
        foreach (var code in unselectedCodes.OrderBy(c => c, StringComparer.Ordinal))
        {
            if (!containers.TryGetValue(code, out var source)) continue;
            int deleted = DeleteGroupsIn(source, afterMoveCenters, result, code);
            if (deleted > 0) result.Results.Add($"Deleted {deleted} group(s) from '{code}'");
        }
    }

    private int MoveGroupsToCore(
        ContainerData source,
        ContainerData core,
        IReadOnlyList<(ElementId Id, string Name, XYZ Center)> groupCenters,
        SolverResult result,
        string sourceCode)
    {
        var translation = core.MinPoint() - source.MinPoint();
        var insideIds = SelectInside(source, groupCenters);
        if (insideIds.Count == 0)
        {
            result.Logs.Add($"[Containers] No groups in '{sourceCode}'.");
            return 0;
        }

        // One MoveElements call for the whole container so hosts and their
        // hosted elements travel together even when they sit in different
        // groups (moving group by group unhosted face-based families —
        // field report 2026-09-21); per-group retry on refusal.
        var names = insideIds.ToDictionary(g => g.Id, g => g.Name);
        var movedIds = GroupGeometry.MoveTogether(_doc, insideIds.Select(g => g.Id).ToList(), translation,
            (id, msg) =>
            {
                string err = $"Failed to move group {id.Value} from '{sourceCode}': {msg}";
                result.Errors.Add(err);
                _log.Error(err);
            });
        foreach (var id in movedIds)
            result.Logs.Add($"[Containers] Moved '{names[id]}' from '{sourceCode}' → Core.");
        return movedIds.Count;
    }

    private int DeleteGroupsIn(
        ContainerData source,
        IReadOnlyList<(ElementId Id, string Name, XYZ Center)> groupCenters,
        SolverResult result,
        string sourceCode)
    {
        var insideIds = SelectInside(source, groupCenters);
        if (insideIds.Count == 0)
        {
            result.Logs.Add($"[Containers] No groups in '{sourceCode}' to delete.");
            return 0;
        }

        int deleted = 0;
        foreach (var (id, name, _) in insideIds)
        {
            try
            {
                _doc.Delete(id);
                deleted++;
                result.Logs.Add($"[Containers] Deleted '{name}' from '{sourceCode}'.");
            }
            catch (Exception ex)
            {
                string err = $"Failed to delete group {id.Value} from '{sourceCode}': {ex.Message}";
                result.Errors.Add(err);
                _log.Error(err, ex);
            }
        }
        return deleted;
    }

    // -------------------------------------------------------------------------
    // Group enumeration
    // -------------------------------------------------------------------------

    /// <summary>
    /// TOP-LEVEL groups only: nested groups move (and delete) with their
    /// parent, and touching them a second time on their own dragged
    /// face-hosted members off their hosts (field report 2026-09-21).
    /// </summary>
    private List<(ElementId Id, string Name, XYZ Center)> SnapshotGroupCenters()
    {
        var list = new List<(ElementId, string, XYZ)>();
        var collector = new FilteredElementCollector(_doc).OfClass(typeof(Group));
        foreach (Group g in collector)
        {
            if (!GroupGeometry.IsTopLevelGroup(g)) continue;
            if (!TryGetGroupCenter(g, out var pt)) continue;
            list.Add((g.Id, g.Name, pt));
        }
        return list;
    }

    private static List<(ElementId Id, string Name, XYZ Center)> SelectInside(
        ContainerData source,
        IReadOnlyList<(ElementId Id, string Name, XYZ Center)> groups)
    {
        var inside = new List<(ElementId, string, XYZ)>();
        foreach (var g in groups)
        {
            if (source.ContainsXY(g.Center.X, g.Center.Y))
                inside.Add(g);
        }
        return inside;
    }

    // Consolidated 2026-07-29: the private Location.Point / bbox-centroid
    // dance this file used to carry is now the shared
    // GroupGeometry.GetCenterPoint (which all container tools use).
    private static bool TryGetGroupCenter(Group group, out XYZ point)
    {
        var center = GroupGeometry.GetCenterPoint(group);
        point = center ?? XYZ.Zero;
        return center != null;
    }

    // -------------------------------------------------------------------------
    // Core resolution
    // -------------------------------------------------------------------------

    private static bool TryFindCoreContainer(
        IReadOnlyDictionary<string, ContainerData> containers,
        out string code,
        out ContainerData container)
    {
        // The container store keys core entries by the literal "_CORE_" code,
        // but defensively check IsCore() too in case a future writer changes
        // the convention.
        if (containers.TryGetValue(ContainerNames.CoreCode, out var hit) && hit != null)
        {
            code = ContainerNames.CoreCode;
            container = hit;
            return true;
        }

        foreach (var (k, c) in containers)
        {
            if (c.IsCore())
            {
                code = k;
                container = c;
                return true;
            }
        }

        code = "";
        container = null!;
        return false;
    }

    private static string Join(IEnumerable<string> codes)
    {
        var sorted = codes.OrderBy(c => c, StringComparer.Ordinal).ToList();
        return sorted.Count == 0 ? "None" : string.Join(", ", sorted);
    }
}
