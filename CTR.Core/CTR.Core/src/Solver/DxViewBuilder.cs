// =============================================================================
// CTR.Core — DX_ 3D view building blocks
// =============================================================================
// Shared helpers for the office's "DX_" 3D views — one isometric per option
// value showing ONLY that value's groups (everything else hidden with Revit's
// permanent per-view hide), plus "DX_Core". Used by InPlaceOptionViewFactory
// (Option 3D Views) and, for naming, by ContainerOffsets.
//
// HISTORY: this was SolveAllViewFactory, the view step of the Solve All
// toggle (2026-09-14 .. 2026-09-21). Solve All was removed on 2026-09-21
// (user decision — Option 3D Views + the baked container offsets replaced it);
// its Create() went with it. DeleteRecordedViews stays so a model saved while
// Solve All was ON still cleans up its recorded views when Base House's
// Deactivate replays that legacy record.
//
// Hiding is Revit's permanent per-view element hide (View.HideElements — not
// the temporary hide/isolate mode, which a user can clear with one click and
// which never prints). Group ids and their members (recursively, nested
// groups included) are hidden together because a hide on the Group element
// alone does not reliably reach the member geometry in every view state.
// "The Core" = every element visible in a fresh 3D view that belongs to no
// option value (CollectCoreIds, taken once from the first view created after
// a Regenerate and reused for every per-value view). A per-value view
// therefore stores one hidden-id entry per model element; on a large model
// with many options this is the cost of a permanent isolate, which Revit has
// no cheaper way to express.
//
// Every created view gets the office's "View.Group" text parameter (project
// or shared, looked up by name) set to "OPT-3D" so the Project Browser files
// them together (user request 2026-09-20); a project without that parameter
// just gets a log line — the views are still created.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Common;
using CTR.Core.Schema;

namespace CTR.Core.Solver;

public static class DxViewBuilder
{
    /// <summary>Every DX_ view starts with this prefix (office 3D-view convention).</summary>
    public const string ViewPrefix   = "DX_";
    /// <summary>Name of the Core-only view (every option value hidden).</summary>
    public const string CoreViewName = ViewPrefix + "Core";

    /// <summary>View parameter (looked up by name) stamped on every created view.</summary>
    public const string ViewGroupParameter = "View.Group";
    /// <summary>Value written to <see cref="ViewGroupParameter"/>.</summary>
    public const string ViewGroupValue     = "OPT-3D";

    private const string DefaultTag = "DxViews";

    // -------------------------------------------------------------------------
    // View creation
    // -------------------------------------------------------------------------

    /// <summary>The project's first 3D view family type, or null.</summary>
    public static ViewFamilyType? FindThreeDViewFamilyType(Document doc)
        => new FilteredElementCollector(doc)
            .OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .FirstOrDefault(v => v.ViewFamily == ViewFamily.ThreeDimensional);

    /// <summary>Every view name already in the document (case-insensitive).</summary>
    public static HashSet<string> TakenViewNames(Document doc)
        => new(new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name),
               StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Create an isometric 3D view named <paramref name="name"/> (uniquified
    /// against <paramref name="takenNames"/>) and stamp View.Group. Null +
    /// an error line on failure. Caller must be inside a Transaction.
    /// </summary>
    public static View3D? NewView(
        Document doc,
        ElementId viewFamilyTypeId,
        string name,
        HashSet<string> takenNames,
        SolverResult result,
        string tag = DefaultTag)
    {
        try
        {
            var view  = View3D.CreateIsometric(doc, viewFamilyTypeId);
            view.Name = UniqueName(name, takenNames);
            StampViewGroup(view, result, tag);
            return view;
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Could not create 3D view '{name}': {ex.Message}");
            return null;
        }
    }

    // Per-run flags (static builder; each run resets them. Revit API calls
    // are single-threaded, so no locking).
    private static bool _viewGroupStamped;
    private static bool _viewGroupWarned;

    /// <summary>Reset the per-run View.Group bookkeeping (call at the top of a run).</summary>
    public static void ResetViewGroupFlags()
    {
        _viewGroupStamped = false;
        _viewGroupWarned  = false;
    }

    /// <summary>True once at least one view of the current run took the View.Group value.</summary>
    public static bool ViewGroupStamped => _viewGroupStamped;

    /// <summary>
    /// Write <see cref="ViewGroupValue"/> into the view's <see cref="ViewGroupParameter"/>
    /// (project or shared parameter, matched by name). Missing / read-only /
    /// non-text → one log line per run, view still created.
    /// </summary>
    private static void StampViewGroup(View3D view, SolverResult result, string tag)
    {
        try
        {
            var p = view.LookupParameter(ViewGroupParameter);
            if (p == null)
            {
                if (!_viewGroupWarned)
                    result.Logs.Add($"[{tag}] Views have no '{ViewGroupParameter}' parameter in this project — not grouped as {ViewGroupValue}.");
                _viewGroupWarned = true;
                return;
            }
            if (p.IsReadOnly || p.StorageType != StorageType.String)
            {
                if (!_viewGroupWarned)
                    result.Logs.Add($"[{tag}] '{ViewGroupParameter}' is read-only or not a text parameter — not grouped as {ViewGroupValue}.");
                _viewGroupWarned = true;
                return;
            }
            if (p.Set(ViewGroupValue)) _viewGroupStamped = true;
        }
        catch (Exception ex)
        {
            if (!_viewGroupWarned)
                result.Logs.Add($"[{tag}] Could not set '{ViewGroupParameter}' on '{view.Name}': {ex.Message}");
            _viewGroupWarned = true;
        }
    }

    // -------------------------------------------------------------------------
    // Hiding
    // -------------------------------------------------------------------------

    /// <summary>
    /// Everything visible in the (fresh, untouched) 3D view that belongs to no
    /// option value (<paramref name="valueIds"/>) and can be hidden — i.e. the
    /// Core as this configuration sees it, groups in the Core included.
    /// Collected from the view itself (after a Regenerate so the new view is
    /// populated) so view-specific and never-visible elements don't inflate
    /// the hide lists; falls back to the document's view-independent elements
    /// if the view collector throws.
    /// </summary>
    public static List<ElementId> CollectCoreIds(
        Document doc, View3D view, HashSet<ElementId> valueIds, SolverResult result, string tag = DefaultTag)
    {
        IEnumerable<Element> candidates;
        try
        {
            doc.Regenerate();
            candidates = new FilteredElementCollector(doc, view.Id)
                .WhereElementIsNotElementType()
                .ToElements();
        }
        catch (Exception ex)
        {
            result.Logs.Add($"[{tag}] View collector failed ({ex.Message}) — using the document's view-independent elements.");
            candidates = new FilteredElementCollector(doc)
                .WhereElementIsNotElementType()
                .WhereElementIsViewIndependent()
                .ToElements();
        }

        var core = new List<ElementId>();
        foreach (var e in candidates)
        {
            if (e == null || valueIds.Contains(e.Id)) continue;
            bool hideable;
            try { hideable = e.CanBeHidden(view); } catch { hideable = false; }
            if (hideable) core.Add(e.Id);
        }

        result.Logs.Add($"[{tag}] Core census: {core.Count} hideable element(s) outside the option values.");
        return core;
    }

    /// <summary>Permanently hide <paramref name="ids"/> in <paramref name="view"/> (dedup'd, already-hidden and unhideable ids skipped).</summary>
    public static void Hide(View3D view, IEnumerable<ElementId> ids, SolverResult result, string what, string tag = DefaultTag)
    {
        try
        {
            var doc      = view.Document;
            var hideable = new HashSet<ElementId>(ids)
                .Select(id => doc.GetElement(id))
                .Where(e => e != null && !e.IsHidden(view))
                .Where(e => { try { return e.CanBeHidden(view); } catch { return false; } })
                .Select(e => e.Id)
                .ToList();

            if (hideable.Count > 0)
                view.HideElements(hideable);

            result.Logs.Add($"[{tag}] View '{view.Name}': hid {hideable.Count} element(s) ({what}).");
        }
        catch (Exception ex)
        {
            // The view exists and is recorded; a partial hide is better than
            // no view, but the user must know it isn't clean.
            result.Errors.Add($"3D view '{view.Name}' was created but hiding failed: {ex.Message}");
        }
    }

    // -------------------------------------------------------------------------
    // Legacy cleanup (Solve All records)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Delete views recorded by the removed Solve All toggle
    /// (BaseHouseStateData.SolveAllViewIds). Caller must be inside an active
    /// Transaction. A view Revit refuses to delete (the active view) is left in
    /// place with the moved groups unhidden, and reported. Returns the number
    /// of views deleted.
    /// </summary>
    public static int DeleteRecordedViews(
        Document doc,
        IReadOnlyList<long> viewIds,
        IReadOnlyList<BaseHouseMove> moves,
        SolverResult result)
    {
        if (viewIds.Count == 0) return 0;

        int deleted = 0;
        List<ElementId>? movedIds = null;   // resolved lazily, only on a failed delete

        foreach (long raw in viewIds)
        {
            var id = new ElementId(raw);
            if (doc.GetElement(id) is not View3D view) continue;

            try
            {
                doc.Delete(id);
                deleted++;
                continue;
            }
            catch (Exception ex)
            {
                result.Logs.Add($"[{DefaultTag}] Could not delete view '{view.Name}': {ex.Message}");
            }

            // Fallback: unhide everything the old toggle hid so the leftover
            // view is an ordinary 3D view of the whole model rather than a
            // stale slice.
            try
            {
                movedIds ??= ExpandGroups(doc, moves.SelectMany(m => m.GroupIds).Select(g => new ElementId(g)));
                var hidden = movedIds
                    .Select(eid => doc.GetElement(eid))
                    .Where(e => e != null && e.IsHidden(view))
                    .Select(e => e.Id)
                    .ToList();
                if (hidden.Count > 0) view.UnhideElements(hidden);
                result.Results.Add(
                    $"3D view '{view.Name}' could not be deleted (it is probably the active view) — "
                  + "its hidden elements were restored; delete the view by hand.");
            }
            catch (Exception ex)
            {
                result.Errors.Add($"3D view '{view.Name}' could not be deleted or cleaned: {ex.Message}");
            }
        }

        if (deleted > 0)
            result.Logs.Add($"[{DefaultTag}] Deleted {deleted} recorded Solve All view(s).");
        return deleted;
    }

    // -------------------------------------------------------------------------
    // Resolution helpers
    // -------------------------------------------------------------------------

    /// <summary>Look an option value up by option code + value name (case-insensitive, sanitised-code fallback).</summary>
    public static OptionValue? FindOptionValue(
        IReadOnlyDictionary<string, OptionData> options, string optionCode, string valueName)
    {
        if (string.IsNullOrEmpty(optionCode)) return null;

        OptionData? opt = null;
        if (!options.TryGetValue(optionCode, out opt))
        {
            foreach (var (code, o) in options)
            {
                if (string.Equals(code, optionCode, StringComparison.OrdinalIgnoreCase)) { opt = o; break; }
            }
        }
        if (opt == null) return null;

        if (opt.OptionValues.TryGetValue(valueName, out var v)) return v;
        foreach (var (name, val) in opt.OptionValues)
        {
            if (string.Equals(name, valueName, StringComparison.OrdinalIgnoreCase)) return val;
            // Containers built from an older schema may carry the sanitised
            // value part instead of the display name — match on that too.
            if (string.Equals(ValueCodes.Make(optionCode, name), ValueCodes.Make(optionCode, valueName), StringComparison.Ordinal))
                return val;
        }
        return null;
    }

    /// <summary>Group ids + all member ids, nested groups expanded, duplicates removed.</summary>
    public static List<ElementId> ExpandGroups(Document doc, IEnumerable<ElementId> groupIds)
    {
        var seen  = new HashSet<ElementId>();
        var queue = new Queue<ElementId>();
        foreach (var id in groupIds)
        {
            if (doc.GetElement(id) == null) continue;
            if (seen.Add(id)) queue.Enqueue(id);
        }
        while (queue.Count > 0)
        {
            if (doc.GetElement(queue.Dequeue()) is not Group g) continue;
            IList<ElementId> members;
            try { members = g.GetMemberIds(); } catch { continue; }
            foreach (var m in members)
                if (seen.Add(m)) queue.Enqueue(m);
        }
        return seen.ToList();
    }

    // -------------------------------------------------------------------------
    // Naming
    // -------------------------------------------------------------------------

    private static readonly char[] IllegalViewNameChars = { '\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~' };

    /// <summary>Replace the characters Revit refuses in view names.</summary>
    public static string SafeViewName(string name)
    {
        var chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (Array.IndexOf(IllegalViewNameChars, chars[i]) >= 0) chars[i] = '-';
        string s = new string(chars).Trim();
        return s.Length == 0 ? "Option" : s;
    }

    public static string UniqueName(string wanted, HashSet<string> taken)
    {
        string candidate = wanted;
        for (int i = 2; taken.Contains(candidate); i++)
            candidate = $"{wanted} ({i})";
        taken.Add(candidate);
        return candidate;
    }
}
