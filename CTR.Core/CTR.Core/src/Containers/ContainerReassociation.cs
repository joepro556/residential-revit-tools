// =============================================================================
// CTR.Core — Container Reassociation (renamed option → its old container)
// =============================================================================
// User, 2026-10-15: the Logic Graph lost its association with the primary
// suite containers. Diagnosed with the Logic Graph's Container Outlines report
// on TM_Alder_8035: the options were RENAMED in the graph
// (STR-PRIMARYSUITELAYOUT-PC1[-EXPPBA|-EXPWIC|-RET] → primarysuitelayout-*,
// value names unchanged), Generate Containers made NEW records for the new
// codes at fresh grid slots, and the OLD records — the rectangles the suite's
// groups, OptBoxes and OPT_ views sit in — stayed behind as ORPHANS that no
// graph value matches. Box-drift sync alone cannot fix that: it only follows a
// keyed box to its OWN record. Sync Containers runs this first (user request:
// "build this into the Sync Containers tool so we can perform this
// automatically").
//
// ORPHAN = a non-Core record no graph value matches with the census rule
// ("OptionCode:ValueName" exactly, else the record key == ValueCodes.Make).
// Its TARGET = the graph value (No Container options excluded) with the SAME
// VALUE NAME — a rename keeps the value; several → the option code sharing the
// most tokens. The MODE comes from where the groups are (top-level groups
// whose centre lies in the rectangle, the membership rule every tool uses):
//   TakeOldPlace — old rectangle holds groups, the target's container holds
//                  none (or does not exist): the target's record takes the old
//                  rectangle. NOTHING in the model moves but tool boxes.
//   RemoveOld    — the old rectangle holds no groups: drop the orphan.
//   Skip         — no target, or both rectangles hold groups: a person decides.
// APPLY (per orphan, Skip ignored):
//   • OptBoxes keyed with the old code or labelled with the old label are
//     re-keyed (only when they carried a key) and relabelled to the target
//     (TakeOldPlace) or deleted (RemoveOld). A box of the TARGET in the same
//     family + owner view as a converted old box is a duplicate and deleted;
//     any other target box is moved onto the old rectangle and resized.
//   • OPT_ views: the target's view is re-cropped to its (new) rectangle; when
//     the target has none, the old view is RENAMED to it (keeps sheets and
//     settings). A leftover old view is never deleted — reported instead.
//   • Recorded Actions on the old value move to the target when the target has
//     none of its own (else reported).
//   • The orphan record is removed; _OptionSets is re-cropped.
// Apply REQUIRES an open transaction, does NOT save the blob, and the caller
// must suppress the ContainerMoveUpdater (boxes are re-keyed and moved).
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Schema;
using ValueCodes = CTR.Core.Common.ValueCodes;

namespace CTR.Core.Containers;

public enum ReassociateMode { Skip, TakeOldPlace, RemoveOld }

/// <summary>A graph value an orphan can be re-associated to.</summary>
public sealed class ReassociateTarget
{
    public required string OptionCode { get; init; }
    public required string ValueName  { get; init; }
    /// <summary>The target's record key (its existing record's key, else ValueCodes.Make).</summary>
    public required string Key        { get; init; }
    public ContainerData? Record      { get; init; }
    public int GroupsInRecord         { get; init; }
    public int ActionCount            { get; init; }
    public string Label => $"{OptionCode} : {ValueName}";
}

/// <summary>One orphan record and what Sync proposes for it.</summary>
public sealed class ReassociateOrphan
{
    public required string Code          { get; init; }
    public required ContainerData Record { get; init; }
    public int GroupsInRecord            { get; init; }
    public int ActionCount               { get; init; }
    public int BoxCount                  { get; init; }
    public ReassociateTarget? Target     { get; init; }
    public ReassociateMode Mode          { get; init; }
    /// <summary>Why the mode was chosen (or why nothing happens).</summary>
    public string Reason                 { get; init; } = string.Empty;
    public string Label => ContainerBoundaryDrawer.LabelFor(Record);

    public string Describe() => Mode switch
    {
        ReassociateMode.TakeOldPlace =>
            $"{Code} → {Target!.Key}: {Target.Label} takes the old container's place ({GroupsInRecord} group(s) stay put)",
        ReassociateMode.RemoveOld =>
            $"{Code}: old record removed — it holds no groups; {Target!.Label} keeps its own container",
        _ => $"{Code} ({Label}): {Reason}",
    };
}

public sealed class ReassociatePlan
{
    public List<ReassociateOrphan> Orphans { get; } = new();
    public IEnumerable<ReassociateOrphan> Actionable => Orphans.Where(o => o.Mode != ReassociateMode.Skip);
    public IEnumerable<ReassociateOrphan> Undecided  => Orphans.Where(o => o.Mode == ReassociateMode.Skip);
}

public sealed class ReassociateResult
{
    public int Reassociated   { get; set; }
    public int RecordsRemoved { get; set; }
    public int BoxesRekeyed   { get; set; }
    public int BoxesRelabeled { get; set; }
    public int BoxesMoved     { get; set; }
    public int BoxesDeleted   { get; set; }
    public int ViewsRecropped { get; set; }
    public int ViewsRenamed   { get; set; }
    public int ActionsMoved   { get; set; }
    public List<string> Done  { get; } = new();
    public List<string> Notes { get; } = new();

    public bool Changed => Reassociated > 0 || RecordsRemoved > 0;
}

public static class ContainerReassociation
{
    // -------------------------------------------------------------------------
    // Plan (read-only)
    // -------------------------------------------------------------------------

    public static ReassociatePlan Plan(Document doc, LogicGraphData data)
    {
        var plan = new ReassociatePlan();
        if (data.Containers.Count == 0) return plan;

        // Every graph value (orphan test) and the ones that may own a container (targets).
        var all = new List<(string Option, string Value, bool NoContainer)>();
        foreach (var (code, o) in data.Options)
            foreach (var v in o.OptionValues.Keys) all.Add((code, v, o.NoContainer));
        foreach (var (code, s) in data.SubOptions)
            foreach (var v in s.OptionValues.Keys) all.Add((code, v, s.NoContainer));

        var keys  = new HashSet<string>(all.Select(a => Key(a.Option, a.Value)), StringComparer.Ordinal);
        var codes = new HashSet<string>(all.Select(a => Make(a.Option, a.Value)).OfType<string>(), StringComparer.Ordinal);

        var groups = SnapshotGroups(doc);
        var boxes  = InventoryBoxes(doc);

        var targets = new List<ReassociateTarget>();
        foreach (var (option, value, noContainer) in all)
        {
            if (noContainer) continue;
            var (key, record) = FindRecord(data.Containers, option, value);
            targets.Add(new ReassociateTarget
            {
                OptionCode     = option,
                ValueName      = value,
                Key            = key ?? Make(option, value) ?? $"{option}{ValueCodes.Separator}{value}",
                Record         = record,
                GroupsInRecord = record == null ? 0 : CountGroups(groups, record),
                ActionCount    = CountActions(data, option, value, key),
            });
        }

        var claimed = new HashSet<ReassociateTarget>();
        foreach (var (code, record) in data.Containers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (record == null || record.IsCore() || code == ContainerNames.CoreCode) continue;
            var (option, value) = Identity(code, record);
            if (keys.Contains(Key(option, value)) || codes.Contains(code)) continue;

            int inOld = CountGroups(groups, record);
            string label = ContainerBoundaryDrawer.LabelFor(record);

            var candidates = targets
                .Where(t => !claimed.Contains(t)
                         && string.Equals(t.ValueName.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase)
                         && !string.Equals(t.Key, code, StringComparison.Ordinal))
                .OrderByDescending(t => SharedTokens(option, t.OptionCode))
                .ThenBy(t => t.OptionCode, StringComparer.Ordinal)
                .ToList();
            var target = candidates.FirstOrDefault();

            ReassociateMode mode;
            string reason;
            if (target == null)
            {
                mode = ReassociateMode.Skip;
                var flagged = all.FirstOrDefault(a => a.NoContainer
                    && string.Equals(a.Value.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase));
                reason = flagged.Option != null
                    ? $"the graph value {flagged.Option} : {flagged.Value} has that name but its option is marked No Container — not touched"
                    : $"no graph value is named \"{value}\" — not touched";
            }
            else if (inOld == 0)
            {
                mode = ReassociateMode.RemoveOld;
                reason = "the old rectangle holds no groups";
            }
            else if (target.Record == null || target.GroupsInRecord == 0)
            {
                mode = ReassociateMode.TakeOldPlace;
                reason = target.Record == null
                    ? $"the old rectangle holds {inOld} group(s); {target.Label} has no container yet"
                    : $"the old rectangle holds {inOld} group(s); {target.Label}'s container is empty";
            }
            else
            {
                mode = ReassociateMode.Skip;
                reason = $"both hold groups (old {inOld}, {target.Label} {target.GroupsInRecord}) — not touched";
            }
            if (mode != ReassociateMode.Skip && candidates.Count > 1)
                reason += $"; {candidates.Count} values are named \"{value}\", picked {target!.OptionCode}";
            if (mode != ReassociateMode.Skip) claimed.Add(target!);

            plan.Orphans.Add(new ReassociateOrphan
            {
                Code           = code,
                Record         = record,
                GroupsInRecord = inOld,
                ActionCount    = CountActions(data, option, value, code),
                BoxCount       = boxes.Count(b => b.Key == code || SameLabel(b.Label, label)),
                Target         = target,
                Mode           = mode,
                Reason         = reason,
            });
        }
        return plan;
    }

    // -------------------------------------------------------------------------
    // Apply (caller: open transaction, updater suppressed, saves the blob)
    // -------------------------------------------------------------------------

    public static ReassociateResult Apply(Document doc, LogicGraphData data, IEnumerable<ReassociateOrphan> orphans)
    {
        var result = new ReassociateResult();
        var boxes = InventoryBoxes(doc);

        foreach (var orphan in orphans)
        {
            if (orphan.Mode == ReassociateMode.Skip || orphan.Target == null) continue;
            string oldCode = orphan.Code;
            if (!data.Containers.TryGetValue(oldCode, out var old) || old == null)
            {
                result.Notes.Add($"{oldCode}: the record is already gone.");
                continue;
            }

            var target = orphan.Target;
            string oldLabel = ContainerBoundaryDrawer.LabelFor(old);
            var oldBoxes = boxes.Where(b => b.Alive && (b.Key == oldCode || SameLabel(b.Label, oldLabel))).ToList();

            if (orphan.Mode == ReassociateMode.RemoveOld)
            {
                foreach (var b in oldBoxes) Delete(doc, b, result);
                LeftoverView(doc, oldCode, result);
                MoveActions(data, old, oldCode, target, result);
                data.Containers.Remove(oldCode);
                result.RecordsRemoved++;
                result.Done.Add(orphan.Describe());
                continue;
            }

            // TakeOldPlace: the target's record takes the old rectangle.
            string newKey = target.Key;
            if (!data.Containers.TryGetValue(newKey, out var record) || record == null)
            {
                record = new ContainerData
                {
                    X = old.X, Y = old.Y, Width = old.Width, Height = old.Height,
                    Zone = old.Zone, OptionCode = target.OptionCode, ValueName = target.ValueName,
                    Dependent = old.Dependent, Location = old.Location, ParentValue = old.ParentValue,
                    Depth = old.Depth, LevelName = old.LevelName,
                };
                data.Containers[newKey] = record;
                result.Notes.Add($"{newKey}: had no container — made one from {oldCode} (run Generate Containers to refresh its parent / depth fields).");
            }
            else
            {
                record.X = old.X; record.Y = old.Y; record.Width = old.Width; record.Height = old.Height;
            }

            string newLabel = ContainerBoundaryDrawer.LabelFor(record);
            var targetBoxes = boxes.Where(b => b.Alive && !oldBoxes.Contains(b)
                                            && (b.Key == newKey || SameLabel(b.Label, newLabel))).ToList();

            foreach (var b in oldBoxes)
            {
                if (b.Key != null)
                {
                    ContainerBoundaryDrawer.WriteKey(b.Box, newKey);
                    b.Key = newKey;
                    result.BoxesRekeyed++;
                }
                if (SetLabel(b.Box, newLabel)) { b.Label = newLabel; result.BoxesRelabeled++; }
            }
            foreach (var b in targetBoxes)
            {
                // One box per family + view: a converted old box already covers this slot.
                if (oldBoxes.Any(o => o.SameSlot(b))) Delete(doc, b, result);
                else if (MoveBoxTo(doc, b.Box, record)) result.BoxesMoved++;
                else result.Notes.Add($"OptBox {b.Box.Id.Value} ({newKey}) could not be moved onto the old rectangle.");
            }

            FollowViews(doc, oldCode, newKey, record, result);
            MoveActions(data, old, oldCode, target, result);
            data.Containers.Remove(oldCode);
            result.Reassociated++;
            result.Done.Add(orphan.Describe());
        }

        if (result.Changed)
        {
            try
            {
                var master = ContainerViewBuilder.FindMasterView(doc);
                if (master != null) ContainerViewBuilder.UpdateMasterCropBox(master, data.Containers);
            }
            catch (Exception ex) { result.Notes.Add($"_OptionSets crop not updated ({ex.Message})."); }

            if (data.ContainerSettings != null)
                data.ContainerSettings.LastUpdated = DateTime.UtcNow.ToString("o");
        }
        return result;
    }

    // -------------------------------------------------------------------------
    // Boxes
    // -------------------------------------------------------------------------

    private sealed class BoxRef
    {
        public required FamilyInstance Box { get; init; }
        public string? Key   { get; set; }
        public string? Label { get; set; }
        public string Family { get; init; } = string.Empty;
        public ElementId OwnerView { get; init; } = ElementId.InvalidElementId;
        public bool Alive { get; set; } = true;

        public bool SameSlot(BoxRef other)
            => Family == other.Family && OwnerView.Equals(other.OwnerView);
    }

    private static List<BoxRef> InventoryBoxes(Document doc)
    {
        var list = new List<BoxRef>();
        foreach (FamilyInstance fi in new FilteredElementCollector(doc)
                     .OfClass(typeof(FamilyInstance))
                     .WhereElementIsNotElementType())
        {
            if (!OptBoxFamilyLoader.IsOptBoxInstance(fi)) continue;
            string? label = null;
            try { label = fi.LookupParameter(ContainerBoundaryDrawer.ParamLabel)?.AsString(); } catch { /* none */ }
            string family = string.Empty;
            try { family = fi.Symbol?.FamilyName ?? string.Empty; } catch { /* none */ }
            list.Add(new BoxRef
            {
                Box = fi,
                Key = ContainerBoundaryDrawer.ReadKey(fi),
                Label = label,
                Family = family,
                OwnerView = fi.OwnerViewId,
            });
        }
        return list;
    }

    private static bool SameLabel(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        static string N(string s) => string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return string.Equals(N(a), N(b), StringComparison.OrdinalIgnoreCase);
    }

    private static bool SetLabel(FamilyInstance box, string label)
    {
        try
        {
            var p = box.LookupParameter(ContainerBoundaryDrawer.ParamLabel);
            if (p == null || p.IsReadOnly || p.StorageType != StorageType.String) return false;
            if (p.AsString() == label) return false;
            p.Set(label);
            return true;
        }
        catch { return false; }
    }

    private static bool MoveBoxTo(Document doc, FamilyInstance box, ContainerData record)
    {
        try
        {
            if (box.Location is not LocationPoint lp) return false;
            bool pinned = box.Pinned;
            if (pinned) box.Pinned = false;
            var delta = new XYZ(record.CenterXFeet() - lp.Point.X, record.CenterYFeet() - lp.Point.Y, 0);
            if (!delta.IsZeroLength()) ElementTransformUtils.MoveElement(doc, box.Id, delta);
            ContainerBoundaryDrawer.SetParam(box, ContainerBoundaryDrawer.ParamSizeX, record.WidthFeet());
            ContainerBoundaryDrawer.SetParam(box, ContainerBoundaryDrawer.ParamSizeY, record.HeightFeet());
            if (pinned) box.Pinned = true;
            return true;
        }
        catch { return false; }
    }

    private static void Delete(Document doc, BoxRef b, ReassociateResult result)
    {
        try
        {
            if (b.Box.Pinned) b.Box.Pinned = false;
            doc.Delete(b.Box.Id);
            b.Alive = false;
            result.BoxesDeleted++;
        }
        catch (Exception ex)
        {
            result.Notes.Add($"OptBox {b.Box.Id.Value} could not be deleted ({ex.Message}).");
        }
    }

    // -------------------------------------------------------------------------
    // Views, actions
    // -------------------------------------------------------------------------

    private static void FollowViews(Document doc, string oldCode, string newKey, ContainerData record, ReassociateResult result)
    {
        var oldView = ContainerViewBuilder.FindContainerView(doc, oldCode);
        var newView = ContainerViewBuilder.FindContainerView(doc, newKey);

        if (newView == null && oldView != null)
        {
            try
            {
                oldView.Name = ContainerNames.OptViewPrefix + newKey;
                newView = oldView;
                oldView = null;
                result.ViewsRenamed++;
            }
            catch (Exception ex)
            {
                result.Notes.Add($"{ContainerNames.OptViewPrefix}{oldCode} could not be renamed ({ex.Message}).");
            }
        }
        if (newView != null)
        {
            try
            {
                ContainerViewBuilder.ApplyContainerCropBox(newView, record);
                record.ViewId = (int)newView.Id.Value;
                result.ViewsRecropped++;
            }
            catch (Exception ex)
            {
                result.Notes.Add($"{newView.Name}: crop not updated ({ex.Message}).");
            }
        }
        if (oldView != null) LeftoverView(doc, oldCode, result);
    }

    /// <summary>Old OPT_ views are never deleted here — named so the user can.</summary>
    private static void LeftoverView(Document doc, string oldCode, ReassociateResult result)
    {
        var view = ContainerViewBuilder.FindContainerView(doc, oldCode);
        if (view == null) return;
        bool onSheet = false;
        try
        {
            onSheet = new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>()
                .Any(vp => vp.ViewId.Equals(view.Id));
        }
        catch { /* unknown */ }
        result.Notes.Add($"{view.Name} is left in place{(onSheet ? " (it is placed on a sheet)" : "")} — delete it when it is no longer needed.");
    }

    private static void MoveActions(LogicGraphData data, ContainerData old, string oldCode,
                                    ReassociateTarget target, ReassociateResult result)
    {
        var (option, value) = Identity(oldCode, old);
        var mine = data.Actions.Where(a => Matches(a, option, value, oldCode)).ToList();
        if (mine.Count == 0) return;
        if (target.ActionCount > 0)
        {
            result.Notes.Add($"{mine.Count} recorded action(s) stay on {option} : {value} — {target.Label} already has {target.ActionCount} of its own.");
            return;
        }
        foreach (var a in mine)
        {
            a.OptionCode = target.OptionCode;
            a.ValueName = target.ValueName;
        }
        result.ActionsMoved += mine.Count;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static (string Option, string Value) Identity(string code, ContainerData record)
    {
        if (!string.IsNullOrEmpty(record.OptionCode)) return (record.OptionCode, record.ValueName ?? string.Empty);
        var (option, value) = ValueCodes.Parse(code);
        return (option ?? string.Empty, value ?? string.Empty);
    }

    /// <summary>The record the census would give this value: key = value code, else identity match.</summary>
    private static (string? Key, ContainerData? Record) FindRecord(
        IReadOnlyDictionary<string, ContainerData> containers, string option, string value)
    {
        string? made = Make(option, value);
        if (made != null && containers.TryGetValue(made, out var hit) && hit != null) return (made, hit);
        foreach (var (key, c) in containers)
        {
            if (c == null || c.IsCore()) continue;
            var (o, v) = Identity(key, c);
            if (o == option && v == value) return (key, c);
        }
        return (null, null);
    }

    private static bool Matches(ActionData a, string option, string value, string? code)
        => (a.OptionCode == option && a.ValueName == value)
        || (code != null && Make(a.OptionCode, a.ValueName) == code);

    private static int CountActions(LogicGraphData data, string option, string value, string? code)
        => data.Actions.Count(a => Matches(a, option, value, code));

    private static List<XYZ> SnapshotGroups(Document doc)
    {
        var list = new List<XYZ>();
        try
        {
            foreach (Group g in new FilteredElementCollector(doc).OfClass(typeof(Group)))
            {
                if (!GroupGeometry.IsTopLevelGroup(g)) continue;
                var c = GroupGeometry.GetCenterPoint(g);
                if (c != null) list.Add(c);
            }
        }
        catch { /* no groups → counts 0 */ }
        return list;
    }

    private static int CountGroups(List<XYZ> groups, ContainerData record)
        => groups.Count(c => record.ContainsXY(c.X, c.Y));

    private static int SharedTokens(string a, string b)
    {
        static HashSet<string> T(string s) => new(
            s.ToLowerInvariant().Split(new[] { '-', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries),
            StringComparer.Ordinal);
        var ta = T(a);
        return T(b).Count(ta.Contains);
    }

    private static string Key(string option, string value) => option + ":" + value;

    private static string? Make(string option, string value)
    {
        try { return ValueCodes.Make(option, value); }
        catch { return null; }
    }
}
