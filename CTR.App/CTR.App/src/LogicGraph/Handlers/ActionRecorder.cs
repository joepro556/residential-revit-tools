// =============================================================================
// CT | Revit Action Recorder — recording engine
// =============================================================================
// The snapshot → diff → revert engine behind the Action Builder, extracted from
// RevitInteropHandler when the Action Builder moved from the Logic Graph SPA to
// native WPF (now ActionBuilderPanel, hosted in LogicGraphWindow). Pure Revit-API code: every method
// that touches the model must be called from an ExternalEvent Execute (or any
// other valid API context). No WPF, no WebView2, no JSON messaging.
//
// Session flow (state lives across calls):
//   1. Begin(optionCode, valueName)         — set the recording context
//   2. Capture(app)   [API context]         — user picks elements; snapshots
//                                             taken; everything else halftoned
//   3. user edits the model with native Revit tools
//   4. Finish(app)    [API context]         — diff vs snapshots, revert the
//                                             edits, park new elements in the
//                                             option's container, restore view;
//                                             returns the detected actions
//      … or Cancel(app) — restore view, drop the session
//
// Finish failure deliberately KEEPS the session (snapshots + user edits stay)
// so the user can fix the model state and click Record again, or Cancel.
//
// ActionStore (bottom of file) is the surgical Actions-only persistence used by
// the WPF Action Builder: it replaces ONLY the "Actions" key of the stored
// blob, so nothing else (Options/Groups/GraphLayout/Containers) can be dropped
// or reshaped by an actions save. All JSON goes through JsonObject/JsonArray +
// JsonNodeText — never JsonSerializer (see the JsonNodeText note in CLAUDE.md).
// =============================================================================

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.App.LogicGraph.Handlers;

/// <summary>Outcome of a successful <see cref="ActionRecorder.Finish"/>.</summary>
public sealed class ActionRecordingResult
{
    /// <summary>Detected actions, each in the ActionData JSON envelope.</summary>
    public JsonArray Actions { get; init; } = new();
    public int RevertedCount { get; init; }
    public int DeletedCount { get; init; }
    public int AddedCount { get; init; }

    /// <summary>Reverts that FAILED (element left in its edited state). The
    /// old engine swallowed these silently, which left the model half-restored
    /// with no explanation — now the UI reports them.</summary>
    public List<string> RevertWarnings { get; init; } = new();
}

/// <summary>
/// One recording session: snapshot tracked elements, halftone the rest, then
/// diff/revert on finish. Create once and reuse; <see cref="HasSession"/> says
/// whether a capture is currently outstanding.
/// </summary>
public sealed class ActionRecorder
{
    private List<ElementSnapshot>? _trackedSnapshots;
    private List<ElementId>? _trackedElementIds;
    private List<ElementId>? _halftonedElementIds;  // Non-tracked elements dimmed during recording
    private ElementId? _isolatedViewId;

    private string _optionCode = "";
    private string _valueName = "";

    /// <summary>True between a successful Capture and Finish/Cancel.</summary>
    public bool HasSession => _trackedSnapshots != null;

    /// <summary>Sets the option:value context for the next capture.</summary>
    public void Begin(string optionCode, string valueName)
    {
        _optionCode = optionCode;
        _valueName = valueName;
    }

    // =========================================================================
    // CAPTURE
    // =========================================================================

    /// <summary>
    /// User picks elements → snapshot before-state → halftone everything else.
    /// Returns the tracked-element count, or 0 when the user finished the pick
    /// with nothing selected (any existing session is left untouched). Throws
    /// Autodesk's OperationCanceledException on ESC (session also untouched);
    /// other exceptions clean up the session before propagating.
    /// </summary>
    public int Capture(UIApplication app)
    {
        UIDocument uiDoc = app.ActiveUIDocument
            ?? throw new InvalidOperationException("No active document.");

        try
        {
            IList<Reference> picked = uiDoc.Selection.PickObjects(
                ObjectType.Element,
                "Select element(s) to track, then click Finish in the options bar");

            if (picked.Count == 0)
                return 0;   // Finish with empty selection — not an error

            Document doc = uiDoc.Document;

            _trackedSnapshots = new List<ElementSnapshot>();
            _trackedElementIds = new List<ElementId>();

            foreach (Reference r in picked)
            {
                Element? elem = doc.GetElement(r);
                if (elem == null) continue;

                _trackedElementIds.Add(elem.Id);
                _trackedSnapshots.Add(CaptureSnapshot(doc, elem));
            }

            // Halftone non-tracked elements so tracked elements stand out
            // (like Revit's Edit Group mode — other elements visible but dimmed)
            Autodesk.Revit.DB.View? activeView = uiDoc.ActiveGraphicalView;
            if (activeView != null && _trackedElementIds.Count > 0)
            {
                _isolatedViewId = activeView.Id;

                var allVisible = new FilteredElementCollector(doc, activeView.Id)
                    .WhereElementIsNotElementType()
                    .ToElementIds();

                var trackedSet = new HashSet<long>(
                    _trackedElementIds.Select(id => id.Value));

                _halftonedElementIds = new List<ElementId>();
                var halftoneSettings = new OverrideGraphicSettings();
                halftoneSettings.SetHalftone(true);

                // Halftoning is cosmetic — a view that refuses overrides (view
                // template locks, some view types) must not abort the recording.
                try
                {
                    using var haltTx = new Transaction(doc, "CT | Revit: Halftone Non-Tracked");
                    haltTx.Start();
                    SuppressWarnings(haltTx);
                    foreach (var eid in allVisible)
                    {
                        if (!trackedSet.Contains(eid.Value))
                        {
                            activeView.SetElementOverrides(eid, halftoneSettings);
                            _halftonedElementIds.Add(eid);
                        }
                    }
                    if (haltTx.Commit() != TransactionStatus.Committed)
                        _halftonedElementIds.Clear();
                }
                catch
                {
                    _halftonedElementIds.Clear();
                }
            }

            return _trackedSnapshots.Count;
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            throw; // user pressed ESC — session state untouched, caller re-enables Track
        }
        catch
        {
            Cleanup(uiDoc.Document);
            throw;
        }
    }

    // =========================================================================
    // FINISH
    // =========================================================================

    /// <summary>
    /// Diff before/after → revert changes → park new elements → restore view →
    /// return actions. On exception the session is KEPT (revert transaction was
    /// rolled back, snapshots still valid) so the caller can retry or cancel.
    /// </summary>
    public ActionRecordingResult Finish(UIApplication app)
    {
        Document doc = app.ActiveUIDocument?.Document
            ?? throw new InvalidOperationException("No active document.");
        if (_trackedSnapshots == null)
            throw new InvalidOperationException("No active recording session.");

        // Diffing happens INSIDE the revert transaction now (see below): type
        // and parameter changes are detected AND reverted first, the document
        // regenerates, and only then is geometry measured — so a location
        // shift caused by a resize (instance width 36"→48" moving the center)
        // is never misread as a user Move.
        var detectedActions = new JsonArray();
        var revertWarnings = new List<string>();

        // Detect new elements: visible now but NOT in tracked or halftoned sets
        // (halftoned = all non-tracked elements that existed before recording)
        var newElementIds = new List<ElementId>();
        if (_isolatedViewId != null && _trackedElementIds != null)
        {
            var knownSet = new HashSet<long>(
                _trackedElementIds.Select(id => id.Value));
            if (_halftonedElementIds != null)
                foreach (var hid in _halftonedElementIds)
                    knownSet.Add(hid.Value);

            var visibleIds = new FilteredElementCollector(doc, _isolatedViewId)
                .WhereElementIsNotElementType()
                .ToElementIds();

            foreach (var vid in visibleIds)
            {
                if (!knownSet.Contains(vid.Value))
                    newElementIds.Add(vid);
            }
        }

        // Look up container position once (used for all new elements)
        ContainerPosition? containerPos = null;
        if (newElementIds.Count > 0)
            containerPos = GetContainerForOptionValue(doc, _optionCode, _valueName);

        int revertedCount = 0;
        int deletedCount = 0;
        int addedCount = 0;

        using (var revertTx = new Transaction(doc, "CT | Revit: Revert Recording"))
        {
            revertTx.Start();
            // Wall-join / overlap warnings during the revert would otherwise
            // pop Revit's failure dialog (or escalate and kill the commit).
            var failures = SuppressWarnings(revertTx);

            // --- PASS 1: removes + type changes + instance-parameter changes ---
            // Detect AND revert non-geometric changes first. Reverting a size
            // parameter (or a type with different dimensions) moves the
            // element's reference point back where it started, so pass 2's
            // geometry measurement only sees genuine user moves.
            var revertedIds = new HashSet<long>();
            bool needRegen = false;

            foreach (var snap in _trackedSnapshots)
            {
                Element? elem = doc.GetElement(snap.Id);

                if (elem == null)
                {
                    detectedActions.Add(NewAction("Remove", snap.UniqueId, snap.Id.Value,
                        snap.Description, new JsonObject()));
                    deletedCount++;
                    continue;
                }

                if (DiffAndRevertType(doc, snap, elem, detectedActions, revertWarnings))
                {
                    revertedIds.Add(snap.Id.Value);
                    needRegen = true;
                }

                if (DiffAndRevertParams(snap, elem, detectedActions, revertWarnings))
                {
                    revertedIds.Add(snap.Id.Value);
                    needRegen = true;
                }
            }

            // Let reverted sizes/types settle before measuring geometry.
            if (needRegen)
            {
                try { doc.Regenerate(); }
                catch (Exception ex)
                {
                    revertWarnings.Add("Regeneration after revert failed: " + ex.Message);
                }
            }

            // --- PASS 2: geometry (measured AFTER pass-1 reverts) ---
            foreach (var snap in _trackedSnapshots)
            {
                Element? elem = doc.GetElement(snap.Id);
                if (elem == null) continue;   // handled in pass 1

                if (DiffAndRevertGeometry(doc, snap, elem, detectedActions, revertWarnings))
                    revertedIds.Add(snap.Id.Value);
            }

            revertedCount = revertedIds.Count;

            // --- Park new elements in their container ---
            foreach (var newId in newElementIds)
            {
                Element? newElem = doc.GetElement(newId);
                if (newElem == null) continue;

                XYZ? elemLoc = GetElementLocation(newElem);
                if (elemLoc == null) continue;

                // Record the target position (where user placed it)
                double targetX = elemLoc.X;
                double targetY = elemLoc.Y;
                double targetZ = elemLoc.Z;

                // Snapshot BEFORE any modifications (delete would invalidate element)
                var snap = CaptureSnapshot(doc, newElem);

                // Check if this is a hosted element (door, window, etc.)
                if (newElem is FamilyInstance fi && fi.Host != null)
                {
                    // Hosted elements can't be moved to containers — they need
                    // their host wall. Delete them now; the solver will recreate
                    // them using NewFamilyInstance when the option is selected.
                    string hostUniqueId = fi.Host.UniqueId;
                    long hostElementId = fi.Host.Id.Value;

                    // Get level from element or fall back to host's level
                    long levelId = -1;
                    ElementId elemLevelId = fi.LevelId;
                    if (elemLevelId != ElementId.InvalidElementId)
                        levelId = elemLevelId.Value;
                    else
                    {
                        ElementId hostLevelId = fi.Host.LevelId;
                        if (hostLevelId != ElementId.InvalidElementId)
                            levelId = hostLevelId.Value;
                    }

                    doc.Delete(newId);

                    detectedActions.Add(NewAction("Add", "", -1, snap.Description, new JsonObject
                    {
                        ["IsHosted"] = true,
                        ["HostUniqueId"] = hostUniqueId,
                        ["HostElementId"] = hostElementId,
                        ["TypeId"] = snap.TypeId.Value,
                        ["LevelId"] = levelId,
                        ["TargetX"] = targetX,
                        ["TargetY"] = targetY,
                        ["TargetZ"] = targetZ,
                        ["ContainerX"] = containerPos?.X ?? targetX,
                        ["ContainerY"] = containerPos?.Y ?? targetY,
                        ["ContainerZ"] = targetZ,
                        ["FamilyName"] = snap.FamilyName ?? "",
                        ["TypeName"] = snap.TypeName ?? ""
                    }));
                }
                else
                {
                    // Non-hosted: move to container
                    if (containerPos != null)
                    {
                        XYZ translation = new XYZ(
                            containerPos.Value.X - elemLoc.X,
                            containerPos.Value.Y - elemLoc.Y,
                            0); // preserve Z
                        ElementTransformUtils.MoveElement(doc, newId, translation);
                    }

                    detectedActions.Add(NewAction("Add", newElem.UniqueId, newId.Value,
                        snap.Description, new JsonObject
                    {
                        ["IsHosted"] = false,
                        ["TargetX"] = targetX,
                        ["TargetY"] = targetY,
                        ["TargetZ"] = targetZ,
                        ["ContainerX"] = containerPos?.X ?? targetX,
                        ["ContainerY"] = containerPos?.Y ?? targetY,
                        ["ContainerZ"] = targetZ,
                        ["FamilyName"] = snap.FamilyName ?? "",
                        ["TypeName"] = snap.TypeName ?? ""
                    }));
                }

                addedCount++;
            }

            if (revertTx.Commit() != TransactionStatus.Committed)
            {
                string detail = failures.Summary();
                throw new InvalidOperationException(
                    "Revit refused to commit the revert transaction. " +
                    (detail.Length > 0
                        ? "Revit reported: " + detail + " — "
                        : "(no failure detail available) — ") +
                    "nothing was changed; fix the reported issue and click Record again.");
            }
        }

        // Restore view (remove halftone overrides from non-tracked elements)
        RestoreHalftoneOverrides(doc);

        // Clean up session state — this recording is done.
        _trackedSnapshots = null;
        _trackedElementIds = null;
        _halftonedElementIds = null;
        _isolatedViewId = null;

        return new ActionRecordingResult
        {
            Actions = detectedActions,
            RevertedCount = revertedCount,
            DeletedCount = deletedCount,
            AddedCount = addedCount,
            RevertWarnings = revertWarnings
        };
    }

    // =========================================================================
    // CANCEL
    // =========================================================================

    /// <summary>Restores the view and drops the session. Never throws.</summary>
    public void Cancel(UIApplication app)
    {
        try { Cleanup(app.ActiveUIDocument?.Document); }
        catch { /* cleanup is best-effort */ }
    }

    private void Cleanup(Document? doc)
    {
        if (doc != null)
            RestoreHalftoneOverrides(doc);

        _trackedSnapshots = null;
        _trackedElementIds = null;
        _halftonedElementIds = null;
        _isolatedViewId = null;
    }

    /// <summary>
    /// Removes halftone overrides from non-tracked elements, restoring normal view.
    /// </summary>
    private void RestoreHalftoneOverrides(Document? doc)
    {
        if (doc == null || _halftonedElementIds == null || _halftonedElementIds.Count == 0)
            return;

        try
        {
            Autodesk.Revit.DB.View? view = null;
            if (_isolatedViewId != null)
                view = doc.GetElement(_isolatedViewId) as Autodesk.Revit.DB.View;
            view ??= doc.ActiveView;

            if (view != null)
            {
                var defaultSettings = new OverrideGraphicSettings();
                using var restoreTx = new Transaction(doc, "CT | Revit: Restore View");
                restoreTx.Start();
                foreach (var eid in _halftonedElementIds)
                {
                    // Only restore if element still exists
                    if (doc.GetElement(eid) != null)
                        view.SetElementOverrides(eid, defaultSettings);
                }
                restoreTx.Commit();
            }
        }
        catch { /* swallow cleanup errors */ }

        _halftonedElementIds = null;
    }

    // =========================================================================
    // DIFF + SNAPSHOT HELPERS
    // =========================================================================

    /// <summary>
    /// Builds one recorded action in the exact shape the Action Builder and
    /// <c>ActionData</c> expect. Centralised so every action type carries the
    /// same envelope (Id / OptionCode / ValueName / element identity).
    /// </summary>
    private JsonObject NewAction(string actionType, string elementUniqueId, long elementId,
                                 string description, JsonObject parameters) => new JsonObject
    {
        ["Id"] = Guid.NewGuid().ToString(),
        ["ActionType"] = actionType,
        ["OptionCode"] = _optionCode,
        ["ValueName"] = _valueName,
        ["ElementUniqueId"] = elementUniqueId,
        ["ElementId"] = elementId,
        ["ElementDescription"] = description,
        ["Params"] = parameters
    };

    /// <summary>
    /// Installs a failure preprocessor that deletes warnings (so no modal
    /// "walls overlap / can't keep joined" bubbles interrupt the recorder) and
    /// blocks modal escalation. Errors still fail the commit, which the caller
    /// detects via the returned <see cref="TransactionStatus"/> — the returned
    /// swallower collects those error descriptions so the caller can SAY what
    /// Revit refused (a bare "unresolved errors" was undiagnosable in the
    /// field, 2026-09-01).
    /// </summary>
    private static WarningSwallower SuppressWarnings(Transaction tx)
    {
        var swallower = new WarningSwallower();
        FailureHandlingOptions fho = tx.GetFailureHandlingOptions();
        fho.SetFailuresPreprocessor(swallower);
        fho.SetClearAfterRollback(true);
        fho.SetForcedModalHandling(false);
        tx.SetFailureHandlingOptions(fho);
        return swallower;
    }

    private sealed class WarningSwallower : IFailuresPreprocessor
    {
        /// <summary>Error-severity failure descriptions seen during the
        /// transaction (may repeat across Revit's resolution attempts).</summary>
        public List<string> Errors { get; } = new();

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            foreach (FailureMessageAccessor f in accessor.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning)
                {
                    accessor.DeleteWarning(f);
                }
                else
                {
                    try { Errors.Add(f.GetDescriptionText()); }
                    catch { Errors.Add("(failure with no description)"); }
                }
            }
            return FailureProcessingResult.Continue;
        }

        /// <summary>Deduped, capped, single-line summary for error messages.</summary>
        public string Summary(int max = 3)
        {
            var distinct = Errors.Distinct().ToList();
            if (distinct.Count == 0) return "";
            var shown = distinct.Take(max)
                .Select(e => e.Length > 220 ? e[..220] + "…" : e.Trim());
            string tail = distinct.Count > max ? $" (+{distinct.Count - max} more)" : "";
            return string.Join(" | ", shown) + tail;
        }
    }

    /// <summary>
    /// Captures the current state of an element for before/after diffing.
    /// </summary>
    private static ElementSnapshot CaptureSnapshot(Document doc, Element elem)
    {
        var snap = new ElementSnapshot
        {
            Id = elem.Id,
            UniqueId = elem.UniqueId,
            CategoryName = elem.Category?.Name ?? "Element",
            TypeId = elem.GetTypeId(),
            HasLocation = false
        };

        // Build description: "Category : Family : Type [ElementId]"
        var descParts = new List<string>();
        if (!string.IsNullOrEmpty(snap.CategoryName))
            descParts.Add(snap.CategoryName);

        // Get type/family info
        if (snap.TypeId != ElementId.InvalidElementId)
        {
            Element? typeElem = doc.GetElement(snap.TypeId);
            if (typeElem != null)
            {
                snap.TypeName = typeElem.Name ?? "";
                if (typeElem is FamilySymbol fs)
                {
                    snap.FamilyName = fs.FamilyName ?? "";
                    snap.FamilyId = fs.Family?.Id.Value ?? -1;
                    if (!string.IsNullOrEmpty(snap.FamilyName))
                        descParts.Add(snap.FamilyName);
                }
                else
                {
                    snap.FamilyId = -1;
                    snap.IsSystemFamily = true;
                }
                if (!string.IsNullOrEmpty(snap.TypeName))
                    descParts.Add(snap.TypeName);
            }
        }

        // For FamilyInstance, ensure family info is captured
        if (elem is FamilyInstance fi)
        {
            if (string.IsNullOrEmpty(snap.FamilyName))
                snap.FamilyName = fi.Symbol?.FamilyName ?? "";
            if (snap.FamilyId == 0)
                snap.FamilyId = fi.Symbol?.Family?.Id.Value ?? -1;
        }

        snap.Description = string.Join(" : ", descParts) + $" [{elem.Id.Value}]";

        // Instance parameters (see ParamSnapshot)
        snap.Params = CaptureParams(elem);

        // Get location
        if (elem.Location is LocationPoint lp)
        {
            snap.Location = lp.Point;
            snap.HasLocation = true;
            snap.Rotation = lp.Rotation;
            snap.HasRotation = true;
        }
        else if (elem.Location is LocationCurve lc)
        {
            XYZ start = lc.Curve.GetEndPoint(0);
            XYZ end = lc.Curve.GetEndPoint(1);
            snap.Location = new XYZ(
                (start.X + end.X) / 2.0,
                (start.Y + end.Y) / 2.0,
                (start.Z + end.Z) / 2.0);
            snap.HasLocation = true;
            snap.CurveStart = start;
            snap.CurveEnd = end;
            snap.HasCurve = true;
        }
        else
        {
            BoundingBoxXYZ? bbox = elem.get_BoundingBox(null);
            if (bbox != null)
            {
                snap.Location = new XYZ(
                    (bbox.Min.X + bbox.Max.X) / 2.0,
                    (bbox.Min.Y + bbox.Max.Y) / 2.0,
                    (bbox.Min.Z + bbox.Max.Z) / 2.0);
                snap.HasLocation = true;
                // Pure-bbox element (no LocationPoint/Curve — e.g. a sketch-
                // based Wall Opening). Remember the SIZE so a resize isn't
                // misread as a Move (the center shifts when one edge moves).
                snap.BBoxSize = bbox.Max - bbox.Min;
            }
        }

        return snap;
    }

    /// <summary>
    /// Gets the current location of an element.
    /// </summary>
    private static XYZ? GetElementLocation(Element elem)
    {
        if (elem.Location is LocationPoint lp)
            return lp.Point;

        if (elem.Location is LocationCurve lc)
        {
            XYZ start = lc.Curve.GetEndPoint(0);
            XYZ end = lc.Curve.GetEndPoint(1);
            return new XYZ(
                (start.X + end.X) / 2.0,
                (start.Y + end.Y) / 2.0,
                (start.Z + end.Z) / 2.0);
        }

        BoundingBoxXYZ? bbox = elem.get_BoundingBox(null);
        if (bbox != null)
        {
            return new XYZ(
                (bbox.Min.X + bbox.Max.X) / 2.0,
                (bbox.Min.Y + bbox.Max.Y) / 2.0,
                (bbox.Min.Z + bbox.Max.Z) / 2.0);
        }

        return null;
    }

    /// <summary>
    /// Gets the family ID for an element. Returns -1 for system families.
    /// </summary>
    private static long GetFamilyId(Element elem)
    {
        ElementId typeId = elem.GetTypeId();
        if (typeId == ElementId.InvalidElementId) return -1;

        Document doc = elem.Document;
        Element? typeElem = doc.GetElement(typeId);
        if (typeElem is FamilySymbol fs)
            return fs.Family?.Id.Value ?? -1;

        return -1;
    }

    /// <summary>
    /// Pass-1 helper: detect a type/family change → record Change/Swap →
    /// revert the type. Returns true when a revert was applied.
    /// </summary>
    private bool DiffAndRevertType(Document doc, ElementSnapshot snap, Element elem,
                                   JsonArray actions, List<string> warnings)
    {
        ElementId currentTypeId = elem.GetTypeId();
        if (currentTypeId == snap.TypeId)
            return false;

        XYZ? currentLoc = GetElementLocation(elem);
        long currentFamilyId = GetFamilyId(elem);
        bool familyChanged = currentFamilyId != snap.FamilyId;

        string newTypeName = "";
        string newFamilyName = "";
        if (currentTypeId != ElementId.InvalidElementId)
        {
            Element? newType = doc.GetElement(currentTypeId);
            if (newType != null)
            {
                newTypeName = newType.Name ?? "";
                if (newType is FamilySymbol nfs)
                    newFamilyName = nfs.FamilyName ?? "";
            }
        }

        if (!familyChanged || (snap.IsSystemFamily && currentFamilyId == -1))
        {
            // Same family, different type → Change
            actions.Add(NewAction("Change", snap.UniqueId, snap.Id.Value,
                snap.Description, new JsonObject
            {
                ["OriginalTypeId"] = snap.TypeId.Value,
                ["OriginalTypeName"] = snap.TypeName ?? "",
                ["OriginalFamilyName"] = snap.FamilyName ?? "",
                ["NewTypeId"] = currentTypeId.Value,
                ["NewTypeName"] = newTypeName,
                ["NewFamilyName"] = newFamilyName
            }));
        }
        else
        {
            // Different family → Swap
            actions.Add(NewAction("Swap", snap.UniqueId, snap.Id.Value,
                snap.Description, new JsonObject
            {
                ["OriginalTypeName"] = snap.TypeName ?? "",
                ["NewFamilyName"] = newFamilyName,
                ["NewTypeName"] = newTypeName,
                ["NewTypeId"] = currentTypeId.Value,
                ["LocationX"] = currentLoc?.X ?? 0,
                ["LocationY"] = currentLoc?.Y ?? 0,
                ["LocationZ"] = currentLoc?.Z ?? 0
            }));
        }

        // Revert
        if (snap.TypeId == ElementId.InvalidElementId)
            return false;
        try
        {
            elem.ChangeTypeId(snap.TypeId);
            return true;
        }
        catch (Exception ex)
        {
            warnings.Add($"Could not revert type of {snap.Description}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Pass-1 helper: diff writable instance parameters against the snapshot →
    /// record a SetParam action per changed parameter → write the old value
    /// back. Returns true when any revert was applied.
    /// </summary>
    private bool DiffAndRevertParams(ElementSnapshot snap, Element elem,
                                     JsonArray actions, List<string> warnings)
    {
        bool reverted = false;

        foreach (var ps in snap.Params)
        {
            Parameter? p = FindParam(elem, ps);
            if (p == null || p.IsReadOnly || p.StorageType != ps.Storage) continue;

            bool changed;
            JsonNode? oldVal, newVal;
            string? newDisplay = null;

            bool hasNow = p.HasValue;
            if (!hasNow && !ps.HasValue) continue;

            switch (ps.Storage)
            {
                case StorageType.Double:
                {
                    double cur = hasNow ? p.AsDouble() : 0;
                    changed = hasNow != ps.HasValue || Math.Abs(cur - ps.DblVal) > 1e-6;
                    oldVal = ps.HasValue ? JsonValue.Create(ps.DblVal) : null;
                    newVal = hasNow ? JsonValue.Create(cur) : null;
                    break;
                }
                case StorageType.Integer:
                {
                    int cur = hasNow ? p.AsInteger() : 0;
                    changed = hasNow != ps.HasValue || cur != ps.IntVal;
                    oldVal = ps.HasValue ? JsonValue.Create(ps.IntVal) : null;
                    newVal = hasNow ? JsonValue.Create(cur) : null;
                    break;
                }
                case StorageType.String:
                {
                    string? cur = hasNow ? p.AsString() : null;
                    changed = !string.Equals(cur ?? "", ps.StrVal ?? "", StringComparison.Ordinal);
                    oldVal = ps.StrVal != null ? JsonValue.Create(ps.StrVal) : null;
                    newVal = cur != null ? JsonValue.Create(cur) : null;
                    break;
                }
                case StorageType.ElementId:
                {
                    long cur = hasNow ? p.AsElementId().Value : -1;
                    changed = hasNow != ps.HasValue || cur != ps.IdVal;
                    oldVal = ps.HasValue ? JsonValue.Create(ps.IdVal) : null;
                    newVal = hasNow ? JsonValue.Create(cur) : null;
                    break;
                }
                default:
                    continue;
            }

            if (!changed) continue;

            newDisplay = TryValueString(p);

            var actionParams = new JsonObject
            {
                ["ParamName"] = ps.Name,
                ["Storage"] = ps.Storage.ToString(),
                ["OldValue"] = oldVal,
                ["NewValue"] = newVal,
                ["OldDisplay"] = ps.Display,
                ["NewDisplay"] = newDisplay
            };
            if (ps.Guid != null) actionParams["ParamGuid"] = ps.Guid;
            if (ps.BuiltIn != -1) actionParams["ParamBuiltIn"] = ps.BuiltIn;

            actions.Add(NewAction("SetParam", snap.UniqueId, snap.Id.Value,
                snap.Description, actionParams));

            // Revert to the captured value
            try
            {
                if (ps.HasValue && SetParamValue(p, ps))
                    reverted = true;
                else if (!ps.HasValue && ps.Storage == StorageType.String)
                {
                    p.Set(string.Empty);
                    reverted = true;
                }
                // Non-string params that HAD no value can't be blanked — leave.
            }
            catch (Exception ex)
            {
                warnings.Add($"Could not revert '{ps.Name}' on {snap.Description}: {ex.Message}");
            }
        }

        return reverted;
    }

    /// <summary>
    /// Pass-2 helper: diff geometry (measured AFTER type/param reverts) →
    /// record Move/Trim → revert. Returns true when a revert was applied.
    /// </summary>
    private bool DiffAndRevertGeometry(Document doc, ElementSnapshot snap, Element elem,
                                       JsonArray actions, List<string> warnings)
    {
        bool reverted = false;

        if (snap.HasCurve && elem.Location is LocationCurve lc)
        {
            // LocationCurve element (wall, beam, etc.) — compare endpoints
            XYZ curStart = lc.Curve.GetEndPoint(0);
            XYZ curEnd = lc.Curve.GetEndPoint(1);
            double startDist = snap.CurveStart!.DistanceTo(curStart);
            double endDist = snap.CurveEnd!.DistanceTo(curEnd);

            if (startDist <= 0.001 && endDist <= 0.001)
                return false;

            // Pure translation (both endpoints shifted by the same vector) vs
            // trim/reshape (endpoints changed independently)
            XYZ startDelta = curStart - snap.CurveStart;
            XYZ endDelta = curEnd - snap.CurveEnd;

            if (startDelta.DistanceTo(endDelta) < 0.001)
            {
                actions.Add(NewAction("Move", snap.UniqueId, snap.Id.Value,
                    snap.Description, new JsonObject
                {
                    ["StartX"] = snap.Location!.X,
                    ["StartY"] = snap.Location.Y,
                    ["StartZ"] = snap.Location.Z,
                    ["EndX"] = snap.Location.X + startDelta.X,
                    ["EndY"] = snap.Location.Y + startDelta.Y,
                    ["EndZ"] = snap.Location.Z + startDelta.Z
                }));
            }
            else
            {
                actions.Add(NewAction("Trim", snap.UniqueId, snap.Id.Value,
                    snap.Description, new JsonObject
                {
                    ["OrigStartX"] = snap.CurveStart.X,
                    ["OrigStartY"] = snap.CurveStart.Y,
                    ["OrigStartZ"] = snap.CurveStart.Z,
                    ["OrigEndX"] = snap.CurveEnd.X,
                    ["OrigEndY"] = snap.CurveEnd.Y,
                    ["OrigEndZ"] = snap.CurveEnd.Z,
                    ["NewStartX"] = curStart.X,
                    ["NewStartY"] = curStart.Y,
                    ["NewStartZ"] = curStart.Z,
                    ["NewEndX"] = curEnd.X,
                    ["NewEndY"] = curEnd.Y,
                    ["NewEndZ"] = curEnd.Z
                }));
            }

            // Revert: restore original curve endpoints directly (handles both
            // moves and trims correctly)
            try
            {
                // Disjoin wall ends first — joined walls prevent curve
                // modification (throws InvalidOperationException)
                if (elem is Wall wall)
                {
                    WallUtils.DisallowWallJoinAtEnd(wall, 0);
                    WallUtils.DisallowWallJoinAtEnd(wall, 1);
                }

                lc.Curve = Line.CreateBound(snap.CurveStart, snap.CurveEnd);
                reverted = true;

                if (elem is Wall wall2)
                {
                    WallUtils.AllowWallJoinAtEnd(wall2, 0);
                    WallUtils.AllowWallJoinAtEnd(wall2, 1);
                }
            }
            catch (Exception exCurve)
            {
                // Fallback: try MoveElement if curve reset fails
                try
                {
                    XYZ? cur = GetElementLocation(elem);
                    if (cur != null && snap.Location != null)
                    {
                        ElementTransformUtils.MoveElement(doc, elem.Id, snap.Location - cur);
                        reverted = true;
                    }
                    else
                    {
                        warnings.Add($"Could not revert geometry of {snap.Description}: {exCurve.Message}");
                    }
                }
                catch (Exception exMove)
                {
                    warnings.Add($"Could not revert geometry of {snap.Description}: {exMove.Message}");
                }
            }

            return reverted;
        }

        // Pure-bbox element (no LocationPoint/Curve, e.g. a sketch-based Wall
        // Opening): if its SIZE changed, this is a reshape — there is no
        // parameter to record and no safe way to revert a sketch, and
        // recording the center shift as a Move would relocate the still-
        // resized element (the exact mangle this rewrite fixes). Report it
        // honestly and leave the element alone.
        if (snap.BBoxSize != null && elem.Location is not LocationPoint)
        {
            BoundingBoxXYZ? bboxNow = elem.get_BoundingBox(null);
            if (bboxNow != null)
            {
                XYZ sizeNow = bboxNow.Max - bboxNow.Min;
                XYZ sizeDelta = sizeNow - snap.BBoxSize;
                if (Math.Abs(sizeDelta.X) > 0.01 || Math.Abs(sizeDelta.Y) > 0.01
                    || Math.Abs(sizeDelta.Z) > 0.01)
                {
                    warnings.Add(
                        $"{snap.Description}: size/shape change detected — sketch-based " +
                        "resizes can't be recorded or reverted yet. The element keeps its " +
                        "new size; undo it manually if unintended. (If this opening needs " +
                        "to vary per option, use an opening FAMILY with instance width/" +
                        "height parameters instead.)");
                    return false;
                }
            }
        }

        // Non-curve element (LocationPoint, BBox) — Move and/or Rotate
        XYZ? currentLoc = GetElementLocation(elem);

        double currentRotation = 0;
        bool hasRotationChange = false;
        if (snap.HasRotation && elem.Location is LocationPoint lpCheck)
        {
            currentRotation = lpCheck.Rotation;
            hasRotationChange = Math.Abs(snap.Rotation - currentRotation) > 0.001;
        }

        bool hasMoveChange = snap.HasLocation && currentLoc != null && snap.Location != null
                             && snap.Location.DistanceTo(currentLoc) > 0.001;

        if (!hasMoveChange && !hasRotationChange)
            return false;

        actions.Add(NewAction("Move", snap.UniqueId, snap.Id.Value,
            snap.Description, new JsonObject
        {
            ["StartX"] = snap.Location?.X ?? 0,
            ["StartY"] = snap.Location?.Y ?? 0,
            ["StartZ"] = snap.Location?.Z ?? 0,
            ["EndX"] = currentLoc?.X ?? snap.Location?.X ?? 0,
            ["EndY"] = currentLoc?.Y ?? snap.Location?.Y ?? 0,
            ["EndZ"] = currentLoc?.Z ?? snap.Location?.Z ?? 0,
            ["OriginalRotation"] = snap.Rotation,
            ["NewRotation"] = currentRotation,
            ["HasRotation"] = hasRotationChange
        }));

        if (hasMoveChange)
        {
            try
            {
                ElementTransformUtils.MoveElement(doc, elem.Id, snap.Location! - currentLoc!);
                reverted = true;
            }
            catch (Exception ex)
            {
                warnings.Add($"Could not revert move of {snap.Description}: {ex.Message}");
            }
        }

        if (hasRotationChange && elem.Location is LocationPoint lp)
        {
            try
            {
                var origin = lp.Point;
                lp.Rotate(Line.CreateBound(origin, origin + XYZ.BasisZ),
                          snap.Rotation - lp.Rotation);
                reverted = true;
            }
            catch (Exception ex)
            {
                warnings.Add($"Could not revert rotation of {snap.Description}: {ex.Message}");
            }
        }

        return reverted;
    }

    /// <summary>Finds an element's parameter by GUID → built-in id → name.</summary>
    private static Parameter? FindParam(Element elem, ParamSnapshot ps)
    {
        try
        {
            if (ps.Guid != null)
            {
                var byGuid = elem.get_Parameter(new Guid(ps.Guid));
                if (byGuid != null) return byGuid;
            }
            if (ps.BuiltIn != -1)
            {
                var byBip = elem.get_Parameter((BuiltInParameter)ps.BuiltIn);
                if (byBip != null) return byBip;
            }
            return elem.LookupParameter(ps.Name);
        }
        catch { return null; }
    }

    /// <summary>Writes a captured value back into a parameter.</summary>
    private static bool SetParamValue(Parameter p, ParamSnapshot ps) => ps.Storage switch
    {
        StorageType.Double => p.Set(ps.DblVal),
        StorageType.Integer => p.Set(ps.IntVal),
        StorageType.String => p.Set(ps.StrVal ?? string.Empty),
        StorageType.ElementId => p.Set(new ElementId(ps.IdVal)),
        _ => false
    };

    // =========================================================================
    // CONTAINER LOOKUP
    // =========================================================================

    /// <summary>
    /// Position of a container center in Revit internal units (feet).
    /// </summary>
    private record struct ContainerPosition(double X, double Y);

    /// <summary>
    /// Looks up a container's center position for a given OptionCode:ValueName pair.
    /// Reads the unified JSON from Extensible Storage and parses the Containers section.
    /// Container coordinates are stored in mm; this method converts to feet (÷ 304.8).
    /// </summary>
    private static ContainerPosition? GetContainerForOptionValue(
        Document doc, string optionCode, string? valueName)
    {
        string? json = ExtensibleStorageManager.LoadRaw(doc);
        if (json == null) return null;

        using var jsonDoc = JsonDocument.Parse(json);
        if (!jsonDoc.RootElement.TryGetProperty("Containers", out var containers))
            return null;

        // Build value code matching Python's generate_value_code():
        // "STR-BED-LOFT" + "Bedroom 6" → "str-bed-loft__bedroom-6"
        string valueCode;
        if (optionCode == "_CORE_")
        {
            valueCode = "_CORE_";
        }
        else
        {
            string sanitized = Regex.Replace(
                (valueName ?? "").ToLower(), @"[^a-zA-Z0-9]+", "-").Trim('-');
            valueCode = optionCode.ToLower() + "__" + sanitized;
        }

        if (!containers.TryGetProperty(valueCode, out var container))
            return null;

        double xMm = container.GetProperty("X").GetDouble();
        double yMm = container.GetProperty("Y").GetDouble();

        return new ContainerPosition(xMm / 304.8, yMm / 304.8); // mm → feet
    }

    // =========================================================================
    // INNER TYPES
    // =========================================================================

    private class ElementSnapshot
    {
        public ElementId Id { get; set; } = ElementId.InvalidElementId;
        public string UniqueId { get; set; } = "";
        public string Description { get; set; } = "";
        public string CategoryName { get; set; } = "";
        public ElementId TypeId { get; set; } = ElementId.InvalidElementId;
        public long FamilyId { get; set; }
        public string FamilyName { get; set; } = "";
        public string TypeName { get; set; } = "";
        public XYZ? Location { get; set; }
        public bool HasLocation { get; set; }
        public bool IsSystemFamily { get; set; }

        // Curve endpoints for LocationCurve elements (walls, beams, etc.)
        public XYZ? CurveStart { get; set; }
        public XYZ? CurveEnd { get; set; }
        public bool HasCurve { get; set; }

        // Rotation for LocationPoint elements (family instances)
        public double Rotation { get; set; }
        public bool HasRotation { get; set; }

        // Bounding-box extents, captured ONLY for pure-bbox elements (no
        // LocationPoint/Curve, e.g. sketch-based Wall Openings) — used to
        // tell a resize apart from a move.
        public XYZ? BBoxSize { get; set; }

        // Writable instance parameters at capture time (2026-09-01) — the
        // engine previously saw ONLY location/rotation/type, so an instance
        // size change (opening width 36"→48") was invisible to the diff AND
        // its side-effect location shift was misread as a Move, which the
        // revert then applied to the still-resized element.
        public List<ParamSnapshot> Params { get; set; } = new();
    }

    /// <summary>One writable instance parameter's identity + value.</summary>
    private sealed class ParamSnapshot
    {
        public string Name = "";
        public string? Guid;              // shared parameters
        public long BuiltIn = -1;         // (long)BuiltInParameter, or -1 (INVALID)
        public StorageType Storage;
        public bool HasValue;
        public double DblVal;
        public int IntVal;
        public string? StrVal;
        public long IdVal = -1;
        public string? Display;           // AsValueString at capture (UI only)

        /// <summary>Dedup / matching key: GUID beats builtin beats name.</summary>
        public string Key => Guid ?? (BuiltIn != -1 ? "b:" + BuiltIn : "n:" + Name);
    }

    /// <summary>
    /// Writable-instance-parameter capture filter. Excludes params that are
    /// side-band bookkeeping (workset, edited-by) and the type params (type
    /// changes are recorded as Change/Swap, not SetParam).
    /// </summary>
    private static readonly HashSet<long> ExcludedBuiltInParams = new()
    {
        (long)BuiltInParameter.ELEM_PARTITION_PARAM,        // workset
        (long)BuiltInParameter.EDITED_BY,
        (long)BuiltInParameter.ELEM_TYPE_PARAM,
        (long)BuiltInParameter.ELEM_FAMILY_PARAM,
        (long)BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
    };

    /// <summary>Captures every writable instance parameter with a storage type.</summary>
    private static List<ParamSnapshot> CaptureParams(Element elem)
    {
        var byKey = new Dictionary<string, ParamSnapshot>();

        foreach (Parameter p in elem.Parameters)
        {
            try
            {
                if (p.IsReadOnly || p.StorageType == StorageType.None) continue;

                var snap = new ParamSnapshot
                {
                    Name = p.Definition?.Name ?? "",
                    Storage = p.StorageType,
                    HasValue = p.HasValue,
                };
                if (snap.Name.Length == 0) continue;

                if (p.IsShared) snap.Guid = p.GUID.ToString();
                if (p.Definition is InternalDefinition idef
                    && idef.BuiltInParameter != BuiltInParameter.INVALID)
                    snap.BuiltIn = (long)idef.BuiltInParameter;

                if (ExcludedBuiltInParams.Contains(snap.BuiltIn)) continue;

                if (p.HasValue)
                {
                    switch (p.StorageType)
                    {
                        case StorageType.Double: snap.DblVal = p.AsDouble(); break;
                        case StorageType.Integer: snap.IntVal = p.AsInteger(); break;
                        case StorageType.String: snap.StrVal = p.AsString(); break;
                        case StorageType.ElementId: snap.IdVal = p.AsElementId().Value; break;
                    }
                    snap.Display = TryValueString(p);
                }

                byKey.TryAdd(snap.Key, snap);
            }
            catch { /* one hostile parameter must not kill the capture */ }
        }

        return byKey.Values.ToList();
    }

    private static string? TryValueString(Parameter p)
    {
        try { return p.AsValueString(); } catch { return null; }
    }
}

// =============================================================================
// ACTION STORE — surgical Actions persistence + registry read
// =============================================================================

/// <summary>
/// Reads the Logic Graph blob and writes the Actions section surgically.
/// All methods require a valid Revit API context.
/// </summary>
public static class ActionStore
{
    /// <summary>
    /// Parses the stored Logic Graph blob. Returns null when the model has no
    /// data; throws when the blob exists but cannot be parsed.
    /// </summary>
    public static JsonObject? LoadRegistry(Document doc)
    {
        string? raw = ExtensibleStorageManager.LoadRaw(doc);
        if (raw == null) return null;
        return JsonNode.Parse(raw) as JsonObject
            ?? throw new InvalidOperationException(
                "The Logic Graph data stored in this model is not a JSON object.");
    }

    /// <summary>
    /// Replaces ONLY the "Actions" array in the stored JSON blob. Works as a
    /// JsonNode merge (no typed POCO round-trip, no serializer) so nothing else
    /// in the blob can be dropped or reshaped. Creates the blob if the model
    /// has no Logic Graph data yet. Returns the saved action count.
    /// </summary>
    public static int SaveActions(Document doc, JsonArray actions)
    {
        string? raw = ExtensibleStorageManager.LoadRaw(doc);
        JsonObject root = new JsonObject();
        if (raw != null)
        {
            try { root = JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
            catch (JsonException ex)
            {
                // Refuse to overwrite a blob we can't parse — that would silently
                // destroy whatever the user has stored. Surface it instead.
                throw new InvalidOperationException(
                    "The Logic Graph data stored in this model could not be parsed; " +
                    "actions were NOT saved. Open the Graph tab and re-save the model first. " +
                    $"({ex.Message})", ex);
            }
        }

        root[SchemaConstants.SectionActions] = actions;

        using var tx = new Transaction(doc, "CT | Revit: Save Actions");
        tx.Start();
        try
        {
            ExtensibleStorageManager.SaveRaw(doc, root.ToCompactJson());
            if (tx.Commit() != TransactionStatus.Committed)
                throw new InvalidOperationException(
                    "Revit refused to commit the actions save.");
        }
        catch (Exception ex)
        {
            if (tx.HasStarted()) tx.RollBack();
            // The Logic Graph blob lives on one DataStorage element; in a
            // workshared (e.g. Autodesk Docs) model that element must be
            // borrowable — another user/session holding it fails the write.
            if (doc.IsWorkshared)
                throw new InvalidOperationException(
                    ex.Message + " (Workshared model: the CTR Logic Graph data " +
                    "element may be owned by another user or session — synchronize, " +
                    "or have them relinquish, then Retry Save.)", ex);
            throw;
        }

        return actions.Count;
    }
}
