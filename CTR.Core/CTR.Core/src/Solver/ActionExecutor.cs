// =============================================================================
// CTR.Core — Action Executor
// =============================================================================
// Executes conditional element actions (Add, Move, Trim, Change, Swap,
// SetParam, Remove) during the Option Solver workflow. Ported from
// action_executor.py; SetParam (instance-parameter change) added 2026-09-01.
//
// Each action is tied to an OptionCode:ValueName pair. During solve, only
// actions matching the selected option values are executed — except Add
// actions, which run for ALL options:
//   selected   → move to Target / recreate-at-target (hosted)
//   unselected → move to Container / delete (hosted)
//
// Execution order: Add → Move/Trim → Change → Swap → SetParam → Remove.
//
// Caller is responsible for the surrounding Transaction.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CTR.Core.Common;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.Core.Solver;

public sealed class ActionExecutor
{
    private readonly Document _doc;
    private readonly ILogicGraphStorage _storage;
    private readonly ICtrLogger _log;

    private static readonly Dictionary<string, int> ActionOrder = new()
    {
        ["Add"]      = -1,
        ["Move"]     =  0,
        ["Trim"]     =  0,
        ["Change"]   =  1,
        ["Swap"]     =  2,
        ["SetParam"] =  3,   // after type changes — a Change/Swap may reshape the param set
        ["Remove"]   =  4
    };

    public ActionExecutor(Document doc, ILogicGraphStorage storage, ICtrLogger? log = null)
    {
        _doc     = doc;
        _storage = storage;
        _log     = log ?? NullLogger.Instance;
    }

    // -------------------------------------------------------------------------
    // Public entry point
    // -------------------------------------------------------------------------

    /// <summary>Execute every action that matches the current selection set.</summary>
    public SolverResult ExecuteForSelected(IReadOnlySet<OptionValueKey> selected)
    {
        var result = new SolverResult();
        ExecuteForSelectedInto(selected, result);
        return result;
    }

    /// <summary>
    /// Execute every action that matches the current selection set, writing
    /// results, errors, and logs into the caller's <paramref name="result"/>.
    /// Used by <see cref="SolverEngine"/> when the action executor is one
    /// stage in a larger pipeline whose output accumulates in a single result.
    /// </summary>
    public void ExecuteForSelectedInto(IReadOnlySet<OptionValueKey> selected, SolverResult result)
    {
        var actions = _storage.GetActions(_doc).ToList();

        if (actions.Count == 0)
        {
            result.Logs.Add("[Actions] No actions defined in model.");
            return;
        }

        var addActions   = actions.Where(a => a.ActionType == "Add").ToList();
        var otherActions = actions.Where(a => a.ActionType != "Add").ToList();

        // ---- Add actions run for every option (selected OR not) ------------
        if (addActions.Count > 0)
            result.Logs.Add($"[Actions] Processing {addActions.Count} Add action(s).");

        bool hostedTouched = false;
        foreach (var action in addActions)
        {
            var key = new OptionValueKey(action.OptionCode, action.ValueName);
            string desc = action.ElementDescription;
            bool isSelected = selected.Contains(key);

            try
            {
                ExecuteAdd(action, moveToTarget: isSelected);
                if (isSelected)
                {
                    result.Results.Add($"Added {desc} (for {key.OptionCode}:{key.ValueName})");
                    result.Logs.Add($"[Actions] Added (to target): {desc}");
                }
                else
                {
                    result.Logs.Add($"[Actions] Parked (in container): {desc}");
                }

                if (action.Params.GetBool("IsHosted"))
                    hostedTouched = true;
            }
            catch (Exception ex)
            {
                string err = $"Add action failed for {desc}: {ex.Message}";
                result.Errors.Add(err);
                result.Logs.Add($"[Actions] ERROR: {err}");
                _log.Error(err, ex);
            }
        }

        // ---- Other actions run only for selected options -------------------
        var matching = otherActions
            .Where(a => selected.Contains(new OptionValueKey(a.OptionCode, a.ValueName)))
            .OrderBy(a => ActionOrder.GetValueOrDefault(a.ActionType, 99))
            .ToList();

        if (matching.Count > 0)
            result.Logs.Add($"[Actions] Found {matching.Count} matching action(s).");

        foreach (var action in matching)
        {
            string desc = action.ElementDescription;
            string optionVal = $"{action.OptionCode}:{action.ValueName}";

            try
            {
                switch (action.ActionType)
                {
                    case "Move":
                        ExecuteMove(action);
                        result.Results.Add($"Moved {desc} (for {optionVal})");
                        result.Logs.Add($"[Actions] Moved: {desc}");
                        break;

                    case "Trim":
                        ExecuteTrim(action);
                        result.Results.Add($"Trimmed {desc} (for {optionVal})");
                        result.Logs.Add($"[Actions] Trimmed: {desc}");
                        break;

                    case "Change":
                    {
                        ExecuteChange(action);
                        string newType = action.Params.GetString("NewTypeName") ?? "?";
                        result.Results.Add($"Changed {desc} to {newType} (for {optionVal})");
                        result.Logs.Add($"[Actions] Changed type: {desc} -> {newType}");
                        break;
                    }

                    case "Swap":
                    {
                        ExecuteSwap(action);
                        string fam = action.Params.GetString("NewFamilyName") ?? string.Empty;
                        string newType = action.Params.GetString("NewTypeName") ?? "?";
                        string swapDesc = string.IsNullOrEmpty(fam) ? newType : $"{fam}:{newType}";
                        result.Results.Add($"Swapped {desc} with {swapDesc} (for {optionVal})");
                        result.Logs.Add($"[Actions] Swapped: {desc} -> {swapDesc}");
                        break;
                    }

                    case "SetParam":
                    {
                        ExecuteSetParam(action);
                        string pname = action.Params.GetString("ParamName") ?? "?";
                        string pval = action.Params.GetString("NewDisplay")
                                      ?? action.Params.GetString("NewValue") ?? "";
                        result.Results.Add($"Set {pname} on {desc} (for {optionVal})");
                        result.Logs.Add($"[Actions] Set param: {desc} {pname} -> {pval}");
                        break;
                    }

                    case "Remove":
                        ExecuteRemove(action);
                        result.Results.Add($"Removed {desc} (for {optionVal})");
                        result.Logs.Add($"[Actions] Removed: {desc}");
                        break;

                    default:
                        result.Errors.Add($"Unknown action type '{action.ActionType}' for {desc}");
                        break;
                }
            }
            catch (Exception ex)
            {
                string err = $"Action {action.ActionType} failed for {desc}: {ex.Message}";
                result.Errors.Add(err);
                result.Logs.Add($"[Actions] ERROR: {err}");
                _log.Error(err, ex);
            }
        }

        if (addActions.Count == 0 && matching.Count == 0)
            result.Logs.Add("[Actions] No actions match the selected option values.");

        // Persist any hosted-element reference updates back to storage so the
        // next solve can find/delete the recreated elements.
        if (hostedTouched)
        {
            try
            {
                _storage.SetActions(_doc, actions);
                result.Logs.Add("[Actions] Updated hosted element references.");
            }
            catch (Exception ex)
            {
                result.Logs.Add($"[Actions] WARNING: Could not save updated references: {ex.Message}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // Element resolution
    // -------------------------------------------------------------------------

    private Element ResolveElement(ActionData action)
    {
        if (!string.IsNullOrEmpty(action.ElementUniqueId))
        {
            var byUid = _doc.GetElement(action.ElementUniqueId);
            if (byUid != null) return byUid;
        }

        if (action.ElementId >= 0)
        {
            var byId = _doc.GetElement(new ElementId((long)action.ElementId));
            if (byId != null) return byId;
        }

        throw new InvalidOperationException(
            $"Element not found (UniqueId={action.ElementUniqueId}, ElementId={action.ElementId}).");
    }

    // -------------------------------------------------------------------------
    // Action implementations
    // -------------------------------------------------------------------------

    private void ExecuteMove(ActionData action)
    {
        var elem = ResolveElement(action);
        var p = action.Params;

        var translation = new XYZ(
            p.GetDouble("EndX") - p.GetDouble("StartX"),
            p.GetDouble("EndY") - p.GetDouble("StartY"),
            p.GetDouble("EndZ") - p.GetDouble("StartZ"));

        if (translation.GetLength() > 0.001)
        {
            var ids = new List<ElementId> { elem.Id };
            ElementTransformUtils.MoveElements(_doc, ids, translation);
        }

        if (p.GetBool("HasRotation") && elem.Location is LocationPoint locPt)
        {
            double diff = p.GetDouble("NewRotation") - p.GetDouble("OriginalRotation");
            if (Math.Abs(diff) > 0.001)
            {
                var origin = locPt.Point;
                var axis = Line.CreateBound(origin, origin + XYZ.BasisZ);
                locPt.Rotate(axis, diff);
            }
        }
    }

    private void ExecuteTrim(ActionData action)
    {
        var elem = ResolveElement(action);
        if (elem.Location is not LocationCurve loc)
            throw new InvalidOperationException(
                $"Trim action requires a LocationCurve element, got {elem.Location?.GetType().Name ?? "null"}.");

        var p = action.Params;
        var newStart = new XYZ(p.GetDouble("NewStartX"), p.GetDouble("NewStartY"), p.GetDouble("NewStartZ"));
        var newEnd   = new XYZ(p.GetDouble("NewEndX"),   p.GetDouble("NewEndY"),   p.GetDouble("NewEndZ"));

        // Walls reject curve changes while joined; disjoin then re-join.
        bool isWall = elem is Wall;
        if (isWall)
        {
            WallUtils.DisallowWallJoinAtEnd((Wall)elem, 0);
            WallUtils.DisallowWallJoinAtEnd((Wall)elem, 1);
        }

        try
        {
            loc.Curve = Line.CreateBound(newStart, newEnd);
        }
        finally
        {
            if (isWall)
            {
                try
                {
                    WallUtils.AllowWallJoinAtEnd((Wall)elem, 0);
                    WallUtils.AllowWallJoinAtEnd((Wall)elem, 1);
                }
                catch { /* best effort */ }
            }
        }
    }

    private void ExecuteChange(ActionData action)
    {
        var elem = ResolveElement(action);
        int? newTypeId = action.Params.GetInt("NewTypeId");
        if (newTypeId == null)
            throw new InvalidOperationException("No NewTypeId specified for Change action.");
        elem.ChangeTypeId(new ElementId((long)newTypeId.Value));
    }

    private void ExecuteSwap(ActionData action)
    {
        var elem = ResolveElement(action);
        int? newTypeId = action.Params.GetInt("NewTypeId");
        if (newTypeId == null)
            throw new InvalidOperationException("No NewTypeId specified for Swap action.");

        try
        {
            elem.ChangeTypeId(new ElementId((long)newTypeId.Value));
        }
        catch (Exception ex)
        {
            string label = action.Params.GetString("NewTypeName") ?? newTypeId.Value.ToString();
            // Keep the original as InnerException and surface its message —
            // a bare "not compatible" hid the real cause (deleted element,
            // invalid type id, workset lock, ...).
            throw new InvalidOperationException(
                $"Cannot swap to type {label}: {ex.Message} " +
                "(If the types are incompatible, use Change for compatible " +
                "types within the same family.)", ex);
        }
    }

    private void ExecuteRemove(ActionData action)
    {
        var elem = ResolveElement(action);
        _doc.Delete(elem.Id);
    }

    /// <summary>
    /// Applies a recorded instance-parameter change (Action Recorder 2026-09-01).
    /// Param identity resolves GUID (shared) → BuiltInParameter → name; the
    /// value is written per the recorded storage type in Revit internal units.
    /// </summary>
    private void ExecuteSetParam(ActionData action)
    {
        var elem = ResolveElement(action);
        var p = action.Params;
        string name = p.GetString("ParamName") ?? "?";

        Parameter? param = null;

        string? guidStr = p.GetString("ParamGuid");
        if (!string.IsNullOrEmpty(guidStr) && Guid.TryParse(guidStr, out var guid))
            param = elem.get_Parameter(guid);

        if (param == null)
        {
            long? bip = p.GetLong("ParamBuiltIn");
            if (bip is { } b && b != -1)
                param = elem.get_Parameter((BuiltInParameter)b);
        }

        param ??= elem.LookupParameter(name);

        if (param == null)
            throw new InvalidOperationException($"Parameter '{name}' not found on element.");
        if (param.IsReadOnly)
            throw new InvalidOperationException($"Parameter '{name}' is read-only on this element.");

        switch (p.GetString("Storage"))
        {
            case "Double":
                param.Set(p.GetDouble("NewValue"));
                break;
            case "Integer":
                param.Set((int)(p.GetLong("NewValue") ?? 0));
                break;
            case "String":
                param.Set(p.GetString("NewValue") ?? string.Empty);
                break;
            case "ElementId":
                param.Set(new ElementId(p.GetLong("NewValue") ?? -1));
                break;
            default:
                throw new InvalidOperationException(
                    $"Unknown storage type for parameter '{name}'.");
        }
    }

    private void ExecuteAdd(ActionData action, bool moveToTarget)
    {
        if (action.Params.GetBool("IsHosted"))
        {
            ExecuteAddHosted(action, moveToTarget);
            return;
        }

        var elem = ResolveElement(action);
        var p = action.Params;

        XYZ dest = moveToTarget
            ? new XYZ(p.GetDouble("TargetX"),    p.GetDouble("TargetY"),    p.GetDouble("TargetZ"))
            : new XYZ(p.GetDouble("ContainerX"), p.GetDouble("ContainerY"), p.GetDouble("ContainerZ"));

        var current = GetElementLocation(elem)
            ?? throw new InvalidOperationException("Element has no location — cannot move.");

        var translation = dest - current;
        if (translation.GetLength() < 0.001)
            return;

        var ids = new List<ElementId> { elem.Id };
        ElementTransformUtils.MoveElements(_doc, ids, translation);
    }

    private void ExecuteAddHosted(ActionData action, bool moveToTarget)
    {
        if (moveToTarget)
        {
            try
            {
                ResolveElement(action);
                return; // Already exists → nothing to do.
            }
            catch (InvalidOperationException) { }
            RecreateHostedElement(action);
        }
        else
        {
            try
            {
                var existing = ResolveElement(action);
                _doc.Delete(existing.Id);
                action.ElementUniqueId = string.Empty;
                action.ElementId = -1;
            }
            catch (InvalidOperationException) { /* already gone */ }
        }
    }

    private void RecreateHostedElement(ActionData action)
    {
        var p = action.Params;

        Element? host = null;
        string hostUid = p.GetString("HostUniqueId") ?? string.Empty;
        if (!string.IsNullOrEmpty(hostUid))
            host = _doc.GetElement(hostUid);

        if (host == null)
        {
            int? hostId = p.GetInt("HostElementId");
            if (hostId is { } id and >= 0)
                host = _doc.GetElement(new ElementId((long)id));
        }

        if (host == null)
            throw new InvalidOperationException("Host element not found for hosted Add action.");

        int? typeId = p.GetInt("TypeId")
            ?? throw new InvalidOperationException("No TypeId for hosted element recreation.");

        if (_doc.GetElement(new ElementId((long)typeId.Value)) is not FamilySymbol symbol)
            throw new InvalidOperationException($"FamilySymbol not found (TypeId={typeId.Value}).");

        if (!symbol.IsActive)
        {
            symbol.Activate();
            _doc.Regenerate();
        }

        var target = new XYZ(p.GetDouble("TargetX"), p.GetDouble("TargetY"), p.GetDouble("TargetZ"));

        Level? level = null;
        int? levelId = p.GetInt("LevelId");
        if (levelId is { } lid and >= 0)
            level = _doc.GetElement(new ElementId((long)lid)) as Level;

        FamilyInstance newElem = level != null
            ? _doc.Create.NewFamilyInstance(target, symbol, host, level, StructuralType.NonStructural)
            : _doc.Create.NewFamilyInstance(target, symbol, host, StructuralType.NonStructural);

        action.ElementUniqueId = newElem.UniqueId;
        action.ElementId = newElem.Id.Value;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static XYZ? GetElementLocation(Element elem)
    {
        if (elem.Location is LocationPoint lp && lp.Point != null)
            return lp.Point;

        if (elem.Location is LocationCurve lc && lc.Curve != null)
        {
            var s = lc.Curve.GetEndPoint(0);
            var e = lc.Curve.GetEndPoint(1);
            return new XYZ((s.X + e.X) / 2.0, (s.Y + e.Y) / 2.0, (s.Z + e.Z) / 2.0);
        }

        var bb = elem.get_BoundingBox(null);
        if (bb != null)
            return new XYZ(
                (bb.Min.X + bb.Max.X) / 2.0,
                (bb.Min.Y + bb.Max.Y) / 2.0,
                (bb.Min.Z + bb.Max.Z) / 2.0);

        return null;
    }
}

// -----------------------------------------------------------------------------
// Typed accessors over the heterogeneous Params dictionary
// -----------------------------------------------------------------------------

internal static class ActionParamsExtensions
{
    public static double GetDouble(this IReadOnlyDictionary<string, JsonNode?> p, string key, double @default = 0.0)
        => p.TryGetValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<double>(out var d) ? d : @default;

    public static int? GetInt(this IReadOnlyDictionary<string, JsonNode?> p, string key)
        => p.TryGetValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<int>(out var i) ? i : null;

    public static long? GetLong(this IReadOnlyDictionary<string, JsonNode?> p, string key)
        => p.TryGetValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<long>(out var l) ? l : null;

    public static bool GetBool(this IReadOnlyDictionary<string, JsonNode?> p, string key, bool @default = false)
        => p.TryGetValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<bool>(out var b) ? b : @default;

    public static string? GetString(this IReadOnlyDictionary<string, JsonNode?> p, string key)
        => p.TryGetValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
}
