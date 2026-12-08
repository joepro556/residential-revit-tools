// =============================================================================
// CTR.Core — Container Reconciler (box ↔ record)
// =============================================================================
// A container's authoritative position is the ContainerData record in the
// CT | Revit storage blob; every downstream tool (Solver, Base House, Assign
// Option, Drawing Package, SVG export) translates by core.MinPoint() -
// container.MinPoint() from that record and decides membership by "group
// centre inside the rectangle". The OptBox family instance is the user's
// HANDLE on that rectangle: with the model-based (Generic Model) OptBox there
// is exactly one box per container, keyed by the value code stamped on it
// (ContainerBoundaryDrawer.WriteKey / ReadKey).
//
// This class is the shared engine behind
//   • ContainerMoveUpdater  — DMU: the user moves / resizes a box with the
//                             native tools, the record follows in the SAME
//                             transaction (one undo step);
//   • Sync Containers       — the manual fallback (updater declined, model
//                             edited without the add-in, box placed by hand);
//   • Generate Containers   — reports moved boxes instead of "up to date".
//
// RULES
//   • Drift = the box's LocationPoint / Size.X / Size.Y differ from the record
//     by more than ToleranceFeet.
//   • Groups are carried along ONLY when their centre was inside the OLD
//     rectangle and is NOT inside the new one — so a user who moved the box
//     and its groups together is not double-moved, and one who moved only
//     the box gets the groups brought with it. Un-grouped elements are never
//     touched (the container workflow groups everything it places).
//   • The CORE is locked (its position anchors every translation and the
//     house itself is not a group): a moved Core box is SNAPPED BACK to the
//     record instead of the record following the box.
//   • Order inside Apply: groups first, record last. If a later step throws
//     (e.g. a workshared borrow), the groups already sit inside the new
//     rectangle and the next reconcile just updates the record — the
//     operation is self-healing rather than half-applied.
//
// Apply REQUIRES an open transaction and does NOT save the storage blob —
// the caller owns both, so the updater and the command can each save once.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using CTR.Core.Schema;
using Units = CTR.Core.Common.Units;

namespace CTR.Core.Containers;

/// <summary>One OptBox instance whose geometry no longer matches its record.</summary>
public sealed class ContainerDrift
{
    public required string         Code   { get; init; }
    public required ContainerData  Stored { get; init; }
    public required FamilyInstance Box    { get; init; }

    /// <summary>Measured from the box (feet).</summary>
    public double CenterXFeet { get; init; }
    public double CenterYFeet { get; init; }
    public double WidthFeet   { get; init; }
    public double HeightFeet  { get; init; }

    public double DxFeet => CenterXFeet - Stored.CenterXFeet();
    public double DyFeet => CenterYFeet - Stored.CenterYFeet();

    public bool Moved   => Math.Abs(DxFeet) > ContainerReconciler.ToleranceFeet
                        || Math.Abs(DyFeet) > ContainerReconciler.ToleranceFeet;
    public bool Resized => Math.Abs(WidthFeet  - Stored.WidthFeet())  > ContainerReconciler.ToleranceFeet
                        || Math.Abs(HeightFeet - Stored.HeightFeet()) > ContainerReconciler.ToleranceFeet;
    public bool IsCore  => Stored.IsCore();

    public string Describe()
    {
        var parts = new List<string>();
        if (Moved)   parts.Add($"moved {DxFeet:+0.0;-0.0} ft, {DyFeet:+0.0;-0.0} ft");
        if (Resized) parts.Add($"resized to {WidthFeet:0.0} × {HeightFeet:0.0} ft");
        return $"{Code}: {string.Join("; ", parts)}";
    }
}

public sealed class ContainerReconcileResult
{
    public int ContainersUpdated { get; set; }
    public int GroupsMoved       { get; set; }
    public int ViewsRecropped    { get; set; }
    public int CoreSnappedBack   { get; set; }
    public List<string> UpdatedCodes { get; } = new();
    public List<string> Notes        { get; } = new();

    public bool Changed => ContainersUpdated > 0 || CoreSnappedBack > 0;
}

public static class ContainerReconciler
{
    /// <summary>~1.5 mm — below Revit's own placement precision, above float noise.</summary>
    public const double ToleranceFeet = 0.005;

    // -------------------------------------------------------------------------
    // Discovery
    // -------------------------------------------------------------------------

    /// <summary>
    /// Every OptBox instance in the model carrying a container key, keyed by
    /// that code. The first instance per code wins; further ones are listed
    /// in <paramref name="duplicates"/> (a legacy per-view family, or a
    /// copy-pasted box).
    /// </summary>
    public static Dictionary<string, FamilyInstance> FindBoxes(
        Document doc, out List<string> duplicates)
    {
        var boxes = new Dictionary<string, FamilyInstance>(StringComparer.Ordinal);
        duplicates = new List<string>();

        foreach (FamilyInstance fi in new FilteredElementCollector(doc)
                     .OfClass(typeof(FamilyInstance))
                     .WhereElementIsNotElementType())
        {
            if (!OptBoxFamilyLoader.IsOptBoxInstance(fi)) continue;
            string? code = ContainerBoundaryDrawer.ReadKey(fi);
            if (code == null) continue;

            if (boxes.ContainsKey(code)) duplicates.Add(code);
            else boxes[code] = fi;
        }
        return boxes;
    }

    /// <summary>
    /// Compare one box with its record. Null when the box has no key, the
    /// code has no record, the box has no point location, or nothing drifted.
    /// </summary>
    public static ContainerDrift? Measure(
        FamilyInstance box, IReadOnlyDictionary<string, ContainerData> containers)
    {
        string? code = ContainerBoundaryDrawer.ReadKey(box);
        if (code == null) return null;
        if (!containers.TryGetValue(code, out var stored) || stored == null) return null;

        XYZ point;
        try
        {
            if (box.Location is not LocationPoint lp) return null;
            point = lp.Point;
        }
        catch { return null; }

        double w = ContainerBoundaryDrawer.ReadLength(box, ContainerBoundaryDrawer.ParamSizeX) ?? stored.WidthFeet();
        double h = ContainerBoundaryDrawer.ReadLength(box, ContainerBoundaryDrawer.ParamSizeY) ?? stored.HeightFeet();
        if (w <= ToleranceFeet) w = stored.WidthFeet();
        if (h <= ToleranceFeet) h = stored.HeightFeet();

        var drift = new ContainerDrift
        {
            Code        = code,
            Stored      = stored,
            Box         = box,
            CenterXFeet = point.X,
            CenterYFeet = point.Y,
            WidthFeet   = w,
            HeightFeet  = h
        };
        return drift.Moved || drift.Resized ? drift : null;
    }

    /// <summary>Every drifted box in the model (read-only; no transaction needed).</summary>
    public static List<ContainerDrift> FindDrift(Document doc, LogicGraphData data)
    {
        var drifts = new List<ContainerDrift>();
        if (data.Containers.Count == 0) return drifts;

        foreach (var (_, box) in FindBoxes(doc, out _))
        {
            var d = Measure(box, data.Containers);
            if (d != null) drifts.Add(d);
        }
        return drifts;
    }

    /// <summary>Container codes that have a record but no keyed OptBox in the model.</summary>
    public static List<string> MissingBoxes(Document doc, LogicGraphData data)
    {
        var boxes = FindBoxes(doc, out _);
        return data.Containers.Keys
            .Where(code => !boxes.ContainsKey(code))
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();
    }

    // -------------------------------------------------------------------------
    // Apply
    // -------------------------------------------------------------------------

    /// <summary>
    /// Bring the records (and the groups / views that depend on them) in line
    /// with the drifted boxes. Mutates <paramref name="data"/>.Containers in
    /// place; the caller saves the blob and owns the open transaction.
    /// </summary>
    public static ContainerReconcileResult Apply(
        Document doc, LogicGraphData data,
        IReadOnlyList<ContainerDrift> drifts, bool moveGroups)
    {
        var result = new ContainerReconcileResult();
        if (drifts.Count == 0) return result;

        var groups     = moveGroups ? SnapshotTopLevelGroups(doc) : new List<(ElementId, XYZ)>();
        var movedGroup = new HashSet<ElementId>();

        foreach (var d in drifts)
        {
            if (d.IsCore)
            {
                if (SnapBack(doc, d)) result.CoreSnappedBack++;
                result.Notes.Add("The Core box is locked — it was moved back to the stored Core position.");
                continue;
            }

            var stored = d.Stored;
            var (oMinX, oMinY, oMaxX, oMaxY) = stored.BoundsFeet();

            double nMinX = d.CenterXFeet - d.WidthFeet  / 2.0;
            double nMaxX = d.CenterXFeet + d.WidthFeet  / 2.0;
            double nMinY = d.CenterYFeet - d.HeightFeet / 2.0;
            double nMaxY = d.CenterYFeet + d.HeightFeet / 2.0;

            // 1. Groups first (see the header: self-healing order).
            if (moveGroups && d.Moved)
            {
                var ids = new List<ElementId>();
                foreach (var (id, c) in groups)
                {
                    if (movedGroup.Contains(id)) continue;
                    bool inOld = Inside(c, oMinX, oMinY, oMaxX, oMaxY);
                    bool inNew = Inside(c, nMinX, nMinY, nMaxX, nMaxY);
                    if (inOld && !inNew) ids.Add(id);
                }

                if (ids.Count > 0)
                {
                    int moved = MoveGroups(doc, ids, new XYZ(d.DxFeet, d.DyFeet, 0), result.Notes);
                    result.GroupsMoved += moved;
                    foreach (var id in ids) movedGroup.Add(id);
                }
            }

            // 2. Record.
            stored.X      = Units.FeetToMm(d.CenterXFeet);
            stored.Y      = Units.FeetToMm(d.CenterYFeet);
            stored.Width  = Units.FeetToMm(d.WidthFeet);
            stored.Height = Units.FeetToMm(d.HeightFeet);
            data.Containers[d.Code] = stored;
            result.ContainersUpdated++;
            result.UpdatedCodes.Add(d.Code);

            // 3. The container's own OPT_ view follows.
            try
            {
                var view = ContainerViewBuilder.FindContainerView(doc, d.Code)
                        ?? (stored.ViewId is int vid && vid > 0
                                ? doc.GetElement(new ElementId((long)vid)) as ViewPlan
                                : null);
                if (view != null && !view.IsTemplate)
                {
                    ContainerViewBuilder.ApplyContainerCropBox(view, stored);
                    result.ViewsRecropped++;
                }
            }
            catch (Exception ex)
            {
                result.Notes.Add($"{d.Code}: OPT_ view crop not updated ({ex.Message}).");
            }
        }

        if (result.ContainersUpdated > 0)
        {
            try
            {
                var master = ContainerViewBuilder.FindMasterView(doc);
                if (master != null)
                    ContainerViewBuilder.UpdateMasterCropBox(master, data.Containers);
            }
            catch (Exception ex)
            {
                result.Notes.Add($"_OptionSets crop not updated ({ex.Message}).");
            }

            if (data.ContainerSettings != null)
                data.ContainerSettings.LastUpdated = DateTime.UtcNow.ToString("o");
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    private static bool Inside(XYZ p, double minX, double minY, double maxX, double maxY)
        => p.X >= minX && p.X <= maxX && p.Y >= minY && p.Y <= maxY;

    /// <summary>
    /// Top-level groups only (nested groups ride with their parent; attached
    /// detail groups ride with their model group), with their plan centre.
    /// </summary>
    private static List<(ElementId Id, XYZ Center)> SnapshotTopLevelGroups(Document doc)
    {
        var list = new List<(ElementId, XYZ)>();
        foreach (Group g in new FilteredElementCollector(doc).OfClass(typeof(Group)))
        {
            if (!GroupGeometry.IsTopLevelGroup(g)) continue;

            var c = GroupGeometry.GetCenterPoint(g);
            if (c != null) list.Add((g.Id, c));
        }
        return list;
    }

    private static int MoveGroups(Document doc, List<ElementId> ids, XYZ delta, List<string> notes)
    {
        try
        {
            ElementTransformUtils.MoveElements(doc, ids, delta);
            return ids.Count;
        }
        catch
        {
            // One refusing element (pinned, not editable) must not strand the
            // rest — retry one by one and report the leftovers.
            int moved = 0;
            var failed = new List<string>();
            foreach (var id in ids)
            {
                try { ElementTransformUtils.MoveElement(doc, id, delta); moved++; }
                catch { failed.Add(id.Value.ToString()); }
            }
            if (failed.Count > 0)
                notes.Add($"{failed.Count} group(s) could not be moved (ids {string.Join(", ", failed)}).");
            return moved;
        }
    }

    /// <summary>Move a drifted Core box back onto its record and restore its size.</summary>
    private static bool SnapBack(Document doc, ContainerDrift d)
    {
        try
        {
            var box = d.Box;
            bool wasPinned = box.Pinned;
            if (wasPinned) box.Pinned = false;

            if (d.Moved)
                ElementTransformUtils.MoveElement(doc, box.Id, new XYZ(-d.DxFeet, -d.DyFeet, 0));
            if (d.Resized)
            {
                ContainerBoundaryDrawer.SetParam(box, ContainerBoundaryDrawer.ParamSizeX, d.Stored.WidthFeet());
                ContainerBoundaryDrawer.SetParam(box, ContainerBoundaryDrawer.ParamSizeY, d.Stored.HeightFeet());
            }

            box.Pinned = true;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
