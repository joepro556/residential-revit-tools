// =============================================================================
// CTR.Core — Wall Type Mapper
// =============================================================================
// Re-types placeholder walls during a Solve based on the user's effective
// option-value selection plus each wall's Opt.MaterialID instance parameter.
// Mirror of option_solver_logic.py.apply_wall_type_mappings — kept faithful so
// the Python and C# pipelines produce identical results on the same input.
//
// Rule shape (one row in WallTypeMappingsData.Mappings):
//   { OptionValue: "OPT:Value", MaterialID: int? , TargetWallType: "..." }
//
// Per OptionValue that's present in the selection, the rules collapse to:
//   • A "default target" — the first matching rule whose MaterialID is null.
//     Applied to placeholder walls that have NO Opt.MaterialID match.
//   • A "MaterialID -> target" lookup — applied to placeholder walls whose
//     Opt.MaterialID equals the rule's value.
//
// The mapper is a no-op when WallTypeMappingsData.Enabled is false. Caller
// owns the surrounding Transaction.
//
// Pipeline position: SolverEngine.Solve / .PreviewSolve insert this stage
// between HostElementSizer and ActionExecutor — so element resizes complete
// before retyping (Width/Height on a freshly-retyped wall would otherwise
// race against Revit's regen) and recorded actions still get the final wall
// types when they fire.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Common;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.Core.Solver;

public sealed class WallTypeMapper
{
    private readonly Document _doc;
    private readonly ILogicGraphStorage _storage;
    private readonly ICtrLogger _log;

    public WallTypeMapper(Document doc, ILogicGraphStorage storage, ICtrLogger? log = null)
    {
        _doc = doc;
        _storage = storage;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>
    /// Re-type every wall whose current type matches the configured
    /// PlaceholderWallType to the rule-resolved target. No-op when the
    /// feature is disabled or no rules match the selection. Mutates the
    /// document — caller owns the surrounding Transaction.
    /// </summary>
    public void Apply(IReadOnlySet<OptionValueKey> selected, SolverResult result)
    {
        var data = _storage.GetWallTypeMappings(_doc);
        if (!data.Enabled) return;

        if (data.Mappings.Count == 0)
        {
            result.Logs.Add("[WallTypes] No wall type mappings configured.");
            return;
        }

        // Build the "OPT:Value" gate set from the effective selection.
        var selectedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in selected)
            selectedKeys.Add($"{key.OptionCode}:{key.ValueName}");

        // Collapse matching rules into (default_target, mid_to_target).
        // First matching null-MaterialID rule wins as the default — mirrors
        // the Python "first match" behaviour.
        string? defaultTarget = null;
        var midToTarget = new Dictionary<int, string>();
        foreach (var m in data.Mappings)
        {
            if (!selectedKeys.Contains(m.OptionValue)) continue;
            if (string.IsNullOrWhiteSpace(m.TargetWallType)) continue;
            if (m.MaterialID is int mid)
                midToTarget[mid] = m.TargetWallType;
            defaultTarget ??= m.TargetWallType;
        }

        if (defaultTarget == null && midToTarget.Count == 0)
        {
            result.Logs.Add("[WallTypes] No wall type mappings match selected option values.");
            return;
        }

        if (defaultTarget != null)
            result.Logs.Add($"[WallTypes] Default target for untagged walls: '{defaultTarget}'.");
        if (midToTarget.Count > 0)
            result.Logs.Add(
                "[WallTypes] MaterialID-specific targets: " +
                string.Join(", ", midToTarget
                    .OrderBy(kv => kv.Key)
                    .Select(kv => $"ID {kv.Key} -> '{kv.Value}'")));

        // Build name -> ElementId lookup over WallTypes in the project.
        var wtByName = new Dictionary<string, ElementId>(StringComparer.Ordinal);
        foreach (WallType wt in new FilteredElementCollector(_doc).OfClass(typeof(WallType)))
        {
            string nm = wt.Name ?? string.Empty;
            if (nm.Length > 0) wtByName[nm] = wt.Id;
        }

        // Verify every named target actually exists in the project — surface
        // missing ones as errors so the user can fix the mapping or load the
        // wall type rather than silently skipping rows.
        var requiredTargets = new HashSet<string>(midToTarget.Values, StringComparer.Ordinal);
        if (defaultTarget != null) requiredTargets.Add(defaultTarget);
        foreach (var name in requiredTargets)
        {
            if (!wtByName.ContainsKey(name))
                result.Errors.Add($"Target wall type '{name}' not found in model.");
        }

        if (!wtByName.TryGetValue(data.PlaceholderWallType, out var placeholderId))
        {
            result.Logs.Add(
                $"[WallTypes] Placeholder wall type '{data.PlaceholderWallType}' not in model — no walls to retype.");
            return;
        }

        // Collect the placeholder walls in one pass — modifying ChangeTypeId
        // mid-iteration over a FilteredElementCollector is unsafe.
        var placeholderWalls = new List<Wall>();
        foreach (Wall w in new FilteredElementCollector(_doc).OfClass(typeof(Wall)))
        {
            if (w.WallType.Id == placeholderId) placeholderWalls.Add(w);
        }

        if (placeholderWalls.Count == 0)
        {
            result.Logs.Add("[WallTypes] No placeholder walls in the model.");
            return;
        }

        result.Logs.Add(
            $"[WallTypes] Found {placeholderWalls.Count} placeholder wall(s) of type '{data.PlaceholderWallType}'.");

        int changed = 0;
        foreach (var wall in placeholderWalls)
        {
            try
            {
                int? matId = ReadMaterialId(wall);

                string? targetName = null;
                if (matId.HasValue && midToTarget.TryGetValue(matId.Value, out var midTarget))
                    targetName = midTarget;
                else if (defaultTarget != null)
                    targetName = defaultTarget;

                if (targetName == null)
                {
                    result.Logs.Add(
                        $"[WallTypes] Wall {wall.Id.Value} (MaterialID={matId?.ToString() ?? "—"}) has no matching mapping, skipped.");
                    continue;
                }

                if (!wtByName.TryGetValue(targetName, out var targetId))
                    continue; // already reported above

                wall.ChangeTypeId(targetId);
                changed++;
                result.Logs.Add(
                    $"[WallTypes] Changed wall {wall.Id.Value} from '{data.PlaceholderWallType}' to '{targetName}' (MaterialID={matId?.ToString() ?? "—"}).");
            }
            catch (Exception ex)
            {
                string err = $"Error changing wall {wall.Id.Value}: {ex.Message}";
                result.Errors.Add(err);
                _log.Error(err, ex);
            }
        }

        if (changed > 0)
            result.Results.Add($"Re-typed {changed} placeholder wall(s)");
    }

    /// <summary>
    /// Read the wall's <c>Opt.MaterialID</c> instance parameter. Tries
    /// AsInteger first, falls back to AsString and AsDouble — matches the
    /// Python implementation (different stored types depending on how the
    /// parameter was originally authored). Returns null when missing or 0
    /// (Python convention: 0 = unset).
    /// </summary>
    private static int? ReadMaterialId(Wall wall)
    {
        Parameter? p;
        try { p = wall.LookupParameter("Opt.MaterialID"); }
        catch { return null; }
        if (p is null) return null;

        try
        {
            int v = p.AsInteger();
            if (v != 0) return v;
        }
        catch { /* fall through */ }

        try
        {
            string? s = p.AsString();
            if (!string.IsNullOrWhiteSpace(s) && int.TryParse(s, out int vs) && vs != 0)
                return vs;
        }
        catch { /* fall through */ }

        try
        {
            double d = p.AsDouble();
            int vd = (int)d;
            if (vd != 0) return vd;
        }
        catch { /* fall through */ }

        return null;
    }
}
