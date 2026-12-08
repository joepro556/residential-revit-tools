// =============================================================================
// CTR.Core — Base House Pipeline
// =============================================================================
// Reversible "move-only solve" behind the Base House toggle: Activate moves
// every group sitting in a base-flagged option container (OptionValue.IsBase)
// into the Core by the same deterministic translation the real solver uses
// (core.MinPoint() - container.MinPoint()); Deactivate replays the exact
// inverse. Element IDs survive because ElementTransformUtils.MoveElements is
// used throughout — no copies, no deletes. The moved groups are HALFTONED
// (per-view element overrides, all graphical views) while the mode is on so
// they read as base options rather than actual Core geometry; Deactivate
// clears the overrides in the recorded views.
//
// Deliberately runs ONLY the container-move phase. HostElementSizer,
// WallTypeMapper and ActionExecutor are destructive (trim/swap/remove,
// wall re-typing) and cannot be undone by a toggle — Base House is for
// documenting the base configuration, not producing a solved model.
//
// The applied moves (group ids + translation in feet) are persisted to model
// storage (LogicGraphData.BaseHouse) at activation, so Deactivate stays
// correct even if containers are regenerated or edited while the mode is on,
// and the toggle state travels with the model across sessions and users.
//
// SolverEngine calls Deactivate() at the top of Solve/PreviewSolve so base
// groups never conflict with the user's chosen options: an unselected base
// value's geometry would otherwise sit in Core where the delete phase (which
// only looks inside containers) could never remove it. For Preview the
// deactivation happens inside the caller's TransactionGroup, so the rollback
// restores Base House mode automatically.
//
// HISTORY: from 2026-09-14 to 2026-09-21 the same engine had a second mode,
// Solve All (EVERY container stacked into the Core + per-value DX_ views),
// sharing this record via BaseHouseStateData.Mode. It was removed (user
// decision: Option 3D Views + baked container offsets replaced it). Deactivate
// still replays a legacy Solve All record exactly — every move is recorded
// per group — and deletes its recorded views (DxViewBuilder.DeleteRecordedViews).
//
// Caller is responsible for the surrounding Transaction (storage writes and
// element moves both require one).
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Common;
using CTR.Core.Containers;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.Core.Solver;

public sealed class BaseHousePipeline
{
    private readonly Document _doc;
    private readonly ILogicGraphStorage _storage;
    private readonly ICtrLogger _log;

    public BaseHousePipeline(Document doc, ILogicGraphStorage storage, ICtrLogger? log = null)
    {
        _doc = doc;
        _storage = storage;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>Human label used in results and dialogs.</summary>
    public const string Label = "Base House";

    /// <summary>True while Base House is on for this document (a legacy Solve All record counts as on).</summary>
    public bool IsActive()
    {
        try
        {
            var state = _storage.GetBaseHouse(_doc);
            return state != null && state.Active;
        }
        catch { return false; }
    }

    /// <summary>
    /// Every "{Code}_{Value}" whose OptionValue carries IsBase, plus the value
    /// of every Fixed option (always selected — its base value, else its first
    /// value: OptionRoleRules.FixedValueOf), so the base house shows what every
    /// Solve shows. Drawing options count by their IsBase flags like any
    /// option. Empty when nothing qualifies (Assign Option / Logic Graph editor
    /// set the flag).
    /// </summary>
    public IReadOnlyList<string> BaseValueCodes()
    {
        var codes = new List<string>();
        foreach (var (code, opt) in _storage.GetAllOptions(_doc))
        {
            if (opt.NoContainer) continue;
            if (OptionRoleRules.IsFixed(opt))
            {
                if (OptionRoleRules.FixedValueOf(code, opt) is { } fixedKey)
                    codes.Add(ValueCodes.Make(code, fixedKey.ValueName));
                continue;
            }
            foreach (var (valueName, value) in opt.OptionValues)
            {
                if (value.IsBase)
                    codes.Add(ValueCodes.Make(code, valueName));
            }
        }
        codes.Sort(StringComparer.Ordinal);
        return codes;
    }

    // -------------------------------------------------------------------------
    // Activate
    // -------------------------------------------------------------------------

    /// <summary>
    /// Move the base-flagged values' groups into the Core and persist the
    /// applied moves. Mutates the document — caller must be inside an active
    /// Transaction.
    /// </summary>
    public void Activate(SolverResult result)
    {
        string label = Label;
        if (IsActive())
        {
            result.Logs.Add($"[BaseHouse] {label} already active — nothing to do.");
            return;
        }

        var containers = _storage.GetContainers(_doc);
        if (!TryFindCore(containers, out var core))
        {
            result.Errors.Add("Core container not found — run Generate Containers first.");
            return;
        }

        var codes = BaseValueCodes();
        if (codes.Count == 0)
        {
            result.Errors.Add(
                "No base options are flagged. Mark a value as the base option in "
              + "Assign Option or the Logic Graph editor first.");
            return;
        }

        var groupCenters = SnapshotGroupCenters();
        var moves = new List<BaseHouseMove>();
        int totalMoved = 0, missingContainers = 0;

        foreach (var code in codes)
        {
            if (!containers.TryGetValue(code, out var source) || source.IsCore())
            {
                missingContainers++;
                result.Logs.Add($"[BaseHouse] No container for value '{code}' — skipped.");
                continue;
            }

            var translation = core.MinPoint() - source.MinPoint();
            var move = new BaseHouseMove
            {
                ValueCode    = code,
                TranslationX = translation.X,
                TranslationY = translation.Y
            };

            // Every top-level group inside this container moves in ONE call
            // (hosts and hosted elements travel together — see
            // GroupGeometry.MoveTogether); nested groups ride with their parent.
            var inside = groupCenters
                .Where(g => source.ContainsXY(g.Center.X, g.Center.Y))
                .ToList();
            var names = inside.ToDictionary(g => g.Id, g => g.Name);

            var movedIds = GroupGeometry.MoveTogether(_doc, inside.Select(g => g.Id).ToList(), translation,
                (id, msg) =>
                {
                    string err = $"Failed to move group {id.Value} from '{code}': {msg}";
                    result.Errors.Add(err);
                    _log.Error(err);
                });
            foreach (var id in movedIds)
            {
                move.GroupIds.Add(id.Value);
                totalMoved++;
                result.Logs.Add($"[BaseHouse] Moved '{names[id]}' from '{code}' → Core.");
            }

            moves.Add(move);
        }

        if (moves.Count == 0)
        {
            result.Errors.Add(
                "None of the flagged base options has a container — run Generate "
              + "Containers, or check the base flags.");
            return;
        }

        if (totalMoved == 0)
        {
            // Containers exist but hold no groups — nothing physically moved,
            // so don't record an empty session that would only confuse the
            // toggle state.
            result.Errors.Add(
                "The base option containers hold no groups — assign the base options first.");
            return;
        }

        // Halftone the moved groups in every graphical view so they read as
        // option geometry rather than actual Core geometry while the mode is on.
        var halftonedViews = ApplyHalftone(moves, result);

        _storage.SetBaseHouse(_doc, new BaseHouseStateData
        {
            Active           = true,
            ActivatedAt      = DateTime.UtcNow.ToString("o"),
            Mode             = BaseHouseStateData.BaseHouseMode,
            Moves            = moves,
            HalftonedViewIds = halftonedViews
        });

        result.Results.Add(
            $"{label} ON — moved {totalMoved} group(s) from "
          + $"{moves.Count} container(s) into the Core"
          + (missingContainers > 0 ? $" ({missingContainers} value(s) had no container)" : "")
          + ".");
    }

    // -------------------------------------------------------------------------
    // Deactivate
    // -------------------------------------------------------------------------

    /// <summary>
    /// Return base option groups from the Core to their containers by replaying
    /// the recorded moves in reverse, then clear the persisted state. Idempotent
    /// — a cheap no-op when the mode is not active. Mutates the document —
    /// caller must be inside an active Transaction.
    /// </summary>
    public void Deactivate(SolverResult result)
    {
        BaseHouseStateData? state;
        try { state = _storage.GetBaseHouse(_doc); }
        catch { state = null; }

        if (state == null || !state.Active)
            return;

        // Clear the halftone overrides first, while the groups still resolve
        // (member lists are re-queried live, so members added to a group
        // while the mode was on get cleaned up too).
        ClearHalftone(state, result);

        // Legacy: a record written by the removed Solve All toggle carries the
        // ids of its per-value 3D views — drop them before the groups go home.
        DxViewBuilder.DeleteRecordedViews(_doc, state.SolveAllViewIds, state.Moves, result);

        var returned = new HashSet<long>();
        int totalReturned = 0;

        foreach (var move in state.Moves)
        {
            var inverse = new XYZ(-move.TranslationX, -move.TranslationY, 0);

            var ids = new List<ElementId>();
            bool legacyRecord = false;
            foreach (long rawId in move.GroupIds)
            {
                var id = new ElementId(rawId);
                if (_doc.GetElement(id) is not Group g)
                {
                    result.Logs.Add($"[BaseHouse] Group {rawId} from '{move.ValueCode}' no longer exists — skipped.");
                    returned.Add(rawId);
                    continue;
                }
                // Records written before 2026-09-21 listed nested groups next
                // to their parents and moved each one separately; replay them
                // the same way so the inverse is exact.
                if (!GroupGeometry.IsTopLevelGroup(g)) legacyRecord = true;
                ids.Add(id);
            }

            void Fail(ElementId id, string msg)
            {
                string err = $"Failed to return group {id.Value} to '{move.ValueCode}': {msg}";
                result.Errors.Add(err);
                _log.Error(err);
            }

            List<ElementId> movedIds;
            if (legacyRecord)
            {
                movedIds = new List<ElementId>();
                foreach (var id in ids)
                    movedIds.AddRange(GroupGeometry.MoveTogether(_doc, new[] { id }, inverse, Fail));
            }
            else
            {
                movedIds = GroupGeometry.MoveTogether(_doc, ids, inverse, Fail);
            }

            foreach (var id in movedIds)
            {
                returned.Add(id.Value);
                totalReturned++;
                result.Logs.Add($"[BaseHouse] Returned group {id.Value} to '{move.ValueCode}'.");
            }
        }

        // Straggler pass: base-named groups sitting in the Core that the
        // state doesn't cover (partial activation, regrouping while active, ...).
        totalReturned += ReturnStragglers(returned, result);

        _storage.SetBaseHouse(_doc, null);
        result.Results.Add($"{Label} OFF — returned {totalReturned} group(s) to their containers.");
    }

    private int ReturnStragglers(HashSet<long> alreadyReturned, SolverResult result)
    {
        var containers = _storage.GetContainers(_doc);
        if (!TryFindCore(containers, out var core))
            return 0;

        // Longest codes first so "{Code}_{Value}" never matches a sibling
        // whose name is a prefix of it ("OPT_A" vs "OPT_A2").
        var baseCodes = BaseValueCodes()
            .OrderByDescending(c => c.Length)
            .ThenBy(c => c, StringComparer.Ordinal)
            .ToList();
        if (baseCodes.Count == 0)
            return 0;

        // Bucket the stragglers per destination container so each container's
        // groups return in one MoveElements call (hosts + hosted together).
        var perCode = new Dictionary<string, List<(ElementId Id, string Name)>>(StringComparer.Ordinal);
        foreach (var (id, name, center) in SnapshotGroupCenters())
        {
            if (alreadyReturned.Contains(id.Value)) continue;
            if (!core.ContainsXY(center.X, center.Y)) continue;

            // Group type names follow "{Code}_{Value}" or "{Code}_{Value}.NN"
            // (AssignOption's rename convention) — match against base codes.
            string? code = baseCodes.FirstOrDefault(c =>
                string.Equals(name, c, StringComparison.Ordinal)
             || name.StartsWith(c + ".", StringComparison.Ordinal));
            if (code == null) continue;
            if (!containers.TryGetValue(code, out var source) || source.IsCore()) continue;

            if (!perCode.TryGetValue(code, out var list))
                perCode[code] = list = new List<(ElementId, string)>();
            list.Add((id, name));
        }

        int moved = 0;
        foreach (var (code, list) in perCode)
        {
            var source  = containers[code];
            var inverse = source.MinPoint() - core.MinPoint();
            var names   = list.ToDictionary(g => g.Id, g => g.Name);

            var movedIds = GroupGeometry.MoveTogether(_doc, list.Select(g => g.Id).ToList(), inverse,
                (id, msg) =>
                {
                    result.Errors.Add($"Failed to return group '{names[id]}' to '{code}': {msg}");
                    _log.Error($"BaseHouse straggler move failed for {id.Value}: {msg}");
                });
            foreach (var id in movedIds)
            {
                moved++;
                result.Logs.Add($"[BaseHouse] Returned unrecorded group '{names[id]}' to '{code}'.");
            }
        }
        return moved;
    }

    // -------------------------------------------------------------------------
    // Halftone (same per-view override pattern as OptionViewFactory's
    // context copies)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Halftone every moved group (and its members — a view override on the
    /// Group element alone doesn't reliably reach the member geometry) in
    /// every non-template view that accepts overrides. Returns the ids of the
    /// views touched so Deactivate can clear exactly those.
    /// </summary>
    private List<long> ApplyHalftone(List<BaseHouseMove> moves, SolverResult result)
    {
        var touched = new List<long>();

        // Group id → group + member ids, resolved once (not per view).
        var targets = new List<(ElementId GroupId, IList<ElementId> MemberIds)>();
        foreach (var move in moves)
        {
            foreach (long rawId in move.GroupIds)
            {
                var id = new ElementId(rawId);
                if (_doc.GetElement(id) is not Group g) continue;
                IList<ElementId> members;
                try { members = g.GetMemberIds(); }
                catch { members = new List<ElementId>(); }
                targets.Add((id, members));
            }
        }
        if (targets.Count == 0) return touched;

        var halftone = new OverrideGraphicSettings().SetHalftone(true);
        foreach (View view in new FilteredElementCollector(_doc).OfClass(typeof(View)))
        {
            try
            {
                if (view.IsTemplate || !view.AreGraphicsOverridesAllowed()) continue;

                foreach (var (groupId, memberIds) in targets)
                {
                    try { view.SetElementOverrides(groupId, halftone); }
                    catch { /* some element kinds refuse overrides */ }
                    foreach (var mid in memberIds)
                    {
                        try { view.SetElementOverrides(mid, halftone); }
                        catch { /* ignore */ }
                    }
                }
                touched.Add(view.Id.Value);
            }
            catch
            {
                // A single hostile view must not kill activation.
            }
        }

        if (touched.Count > 0)
            result.Logs.Add($"[BaseHouse] Halftoned {targets.Count} group(s) in {touched.Count} view(s).");
        return touched;
    }

    /// <summary>
    /// Reset the overrides applied by <see cref="ApplyHalftone"/> to default
    /// in the recorded views. Member lists are re-queried live. Known limit:
    /// this resets to default OGS, so a user's own per-element override on a
    /// base group member in one of these views is wiped too; and a group
    /// UNGROUPED while the mode was on can leave halftoned orphans (its id
    /// no longer resolves).
    /// </summary>
    private void ClearHalftone(BaseHouseStateData state, SolverResult result)
    {
        if (state.HalftonedViewIds.Count == 0) return;

        var clear = new OverrideGraphicSettings();
        int cleared = 0;

        foreach (long rawViewId in state.HalftonedViewIds)
        {
            if (_doc.GetElement(new ElementId(rawViewId)) is not View view) continue;
            try
            {
                if (view.IsTemplate || !view.AreGraphicsOverridesAllowed()) continue;

                foreach (var move in state.Moves)
                {
                    foreach (long rawId in move.GroupIds)
                    {
                        var id = new ElementId(rawId);
                        if (_doc.GetElement(id) is not Group g) continue;

                        try { view.SetElementOverrides(id, clear); }
                        catch { /* ignore */ }
                        try
                        {
                            foreach (var mid in g.GetMemberIds())
                            {
                                try { view.SetElementOverrides(mid, clear); }
                                catch { /* ignore */ }
                            }
                        }
                        catch { /* ignore */ }
                    }
                }
                cleared++;
            }
            catch { /* ignore per-view failures */ }
        }

        if (cleared > 0)
            result.Logs.Add($"[BaseHouse] Cleared halftone overrides in {cleared} view(s).");
    }

    // -------------------------------------------------------------------------
    // Shared helpers (mirrors ContainerPipeline's private logic)
    // -------------------------------------------------------------------------

    /// <summary>
    /// TOP-LEVEL groups only (GroupGeometry.IsTopLevelGroup): a nested group
    /// moves with its parent, and moving it a second time on its own is what
    /// unhosted face-based members (field report 2026-09-21).
    /// </summary>
    private List<(ElementId Id, string Name, XYZ Center)> SnapshotGroupCenters()
    {
        var list = new List<(ElementId, string, XYZ)>();
        var collector = new FilteredElementCollector(_doc).OfClass(typeof(Group));
        foreach (Group g in collector)
        {
            if (!GroupGeometry.IsTopLevelGroup(g)) continue;
            var center = GroupGeometry.GetCenterPoint(g);
            if (center == null) continue;
            list.Add((g.Id, g.Name, center));
        }
        return list;
    }

    private static bool TryFindCore(
        IReadOnlyDictionary<string, ContainerData> containers,
        out ContainerData core)
    {
        if (containers.TryGetValue(ContainerNames.CoreCode, out var hit) && hit != null)
        {
            core = hit;
            return true;
        }
        foreach (var c in containers.Values)
        {
            if (c.IsCore())
            {
                core = c;
                return true;
            }
        }
        core = null!;
        return false;
    }
}
