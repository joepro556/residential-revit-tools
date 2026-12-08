// =============================================================================
// CTR.App — Option Sets Browser — External Event Handler
// =============================================================================
// Queues container operations from the dockable pane and executes them on
// Revit's main thread. The pane never touches Revit directly — it sets
// (Operation, Container) and calls .Raise(), then waits for the
// OperationCompleted event to update its status text / refresh the tree.
//
// Supported operations (mirror the Python original):
//   - NavigateView   — open the container's OPT_* plan view (creates one if
//                       it doesn't exist yet)
//   - UpdateGroup    — replace the container's group with the user-selected
//                       group (asks which one if multiple are present)
//   - AddGroup       — place a copy of the user-selected group into the
//                       container without removing any existing group
//   - MoveToCore     — move EVERYTHING inside the container (model groups
//                       and loose model elements) back to Core. Never
//                       prompts — results are reported via the pane's
//                       status bar.
//   - IsolateIn3D    — temporarily isolate the container's contents in the
//                       reusable "OPT_3D Preview" 3D view. A preview view
//                       that is open in a tab is never hijacked — if every
//                       preview view is open, a new numbered one is created.
//
// All operations use copy-then-delete instead of MoveElement so MEP
// connections that crossed the group boundary are broken on transfer
// (matches the pyRevit behaviour and avoids dragging external geometry).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Containers;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.App.DockablePanes;

public enum OptionSetOperation
{
    None,
    NavigateView,
    UpdateGroup,
    AddGroup,
    MoveToCore,
    IsolateIn3D
}

public sealed class OptionSetOperationHandler : IExternalEventHandler
{
    public OptionSetOperation Operation     { get; set; } = OptionSetOperation.None;
    public string?            ContainerCode { get; set; }
    public ContainerData?     ContainerData { get; set; }

    /// <summary>
    /// Fires once the operation completes with (error, info). error is null
    /// on success; non-null when something failed (caller shows it to the
    /// user). info is an optional success summary for the status bar.
    /// </summary>
    public event Action<string?, string?>? OperationCompleted;

    public string GetName() => nameof(OptionSetOperationHandler);

    public void Execute(UIApplication app)
    {
        try
        {
            var uiDoc = app.ActiveUIDocument;
            var doc   = uiDoc?.Document;
            if (doc == null)
            {
                Complete("No active document.");
                return;
            }

            if (ContainerData == null || ContainerCode == null)
            {
                Complete("No container selected.");
                return;
            }

            switch (Operation)
            {
                case OptionSetOperation.NavigateView: ExecuteNavigateView(uiDoc!, doc); break;
                case OptionSetOperation.UpdateGroup:  ExecuteUpdateGroup (uiDoc!, doc); break;
                case OptionSetOperation.AddGroup:     ExecuteAddGroup    (uiDoc!, doc); break;
                case OptionSetOperation.MoveToCore:   ExecuteMoveToCore  (uiDoc!, doc); break;
                case OptionSetOperation.IsolateIn3D:  ExecuteIsolateIn3D (uiDoc!, doc); break;
                default:                              Complete("Unknown operation.");   break;
            }
        }
        catch (Exception ex)
        {
            Complete("Error: " + ex.Message);
        }
    }

    private void Complete(string? error, string? info = null) => OperationCompleted?.Invoke(error, info);

    // -------------------------------------------------------------------------
    // Navigate View
    // -------------------------------------------------------------------------

    private void ExecuteNavigateView(UIDocument uiDoc, Document doc)
    {
        string viewName = ContainerNames.OptViewPrefix + ContainerCode;

        var target = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.Name == viewName);

        if (target == null)
        {
            // Create on-the-fly if missing (matches the Python fallback).
            var created = CreateContainerView(doc, ContainerCode!, ContainerData!);
            if (created == null)
            {
                Complete($"View not found and could not be created: {viewName}");
                return;
            }
            target = created;
        }

        try
        {
            uiDoc.ActiveView = target;
            Complete(null);
        }
        catch (Exception ex)
        {
            Complete("Error switching view: " + ex.Message);
        }
    }

    private static ViewPlan? CreateContainerView(Document doc, string valueCode, ContainerData container)
    {
        var vft = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .FirstOrDefault(v => v.ViewFamily == ViewFamily.FloorPlan);
        if (vft == null) return null;

        var level = new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .FirstOrDefault();
        if (level == null) return null;

        using var t = new Transaction(doc, "CT | Revit: Create Container View");
        t.Start();
        try
        {
            var view = ViewPlan.Create(doc, vft.Id, level.Id);
            view.Name           = ContainerNames.OptViewPrefix + valueCode;
            view.CropBoxActive  = true;
            view.CropBoxVisible = true;

            var (minX, minY, maxX, maxY) = container.BoundsFeet();
            var crop = view.CropBox;
            crop.Min = new XYZ(minX, minY, -100);
            crop.Max = new XYZ(maxX, maxY,  100);
            view.CropBox = crop;

            var p = view.LookupParameter("System Type");
            if (p != null && p.StorageType == StorageType.String && !p.IsReadOnly)
                p.Set(ContainerNames.ViewSystemType);

            t.Commit();
            return view;
        }
        catch
        {
            if (t.HasStarted()) t.RollBack();
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Update Group / Add Group
    // -------------------------------------------------------------------------

    private void ExecuteUpdateGroup(UIDocument uiDoc, Document doc)
    {
        if (!TryGetSelectedGroup(uiDoc, doc, out var source, out string? selErr))
        {
            Complete(selErr);
            return;
        }

        var existing = GroupsInContainer(doc, ContainerData!);
        Group? toDelete = null;

        if (existing.Count == 1)
        {
            toDelete = existing[0];
        }
        else if (existing.Count > 1)
        {
            var labels = existing.Select(g => $"{g.Name} (ID: {g.Id.Value})").ToList();
            var picker = new ListPickerDialog(
                "Select Group to Replace",
                "Container has multiple groups. Select which one to replace:",
                labels);
            picker.ShowAsRevitDialog();
            if (picker.SelectedLabel == null)
            {
                Complete("Operation cancelled.");
                return;
            }

            int idx = labels.IndexOf(picker.SelectedLabel);
            if (idx >= 0) toDelete = existing[idx];
        }

        using var t = new Transaction(doc, "CT | Revit: Update Container Group");
        t.Start();
        try
        {
            if (toDelete != null)
                doc.Delete(toDelete.Id);

            var newGroup = CopyGroupToContainer(doc, source!, ContainerData!);
            if (newGroup == null)
            {
                t.RollBack();
                Complete("Failed to copy group to container.");
                return;
            }

            t.Commit();
            Complete(null);
            ShowInfo("Update Complete",
                $"Updated group in container '{ContainerCode}'.\nGroup: {source!.Name}");
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            Complete("Error: " + ex.Message);
        }
    }

    private void ExecuteAddGroup(UIDocument uiDoc, Document doc)
    {
        if (!TryGetSelectedGroup(uiDoc, doc, out var source, out string? selErr))
        {
            Complete(selErr);
            return;
        }

        using var t = new Transaction(doc, "CT | Revit: Add Group to Container");
        t.Start();
        try
        {
            var newGroup = CopyGroupToContainer(doc, source!, ContainerData!);
            if (newGroup == null)
            {
                t.RollBack();
                Complete("Failed to copy group to container.");
                return;
            }

            t.Commit();
            Complete(null);
            ShowInfo("Add Complete",
                $"Added group to container '{ContainerCode}'.\nGroup: {source!.Name}");
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            Complete("Error: " + ex.Message);
        }
    }

    // -------------------------------------------------------------------------
    // Move To Core
    // -------------------------------------------------------------------------

    private void ExecuteMoveToCore(UIDocument uiDoc, Document doc)
    {
        var storage = new LogicGraphStorage();
        var data    = storage.Load(doc);
        if (data == null || !data.Containers.TryGetValue(ContainerNames.CoreCode, out var coreContainer))
        {
            Complete("Core container not found. Run 'Generate Containers' first.");
            return;
        }

        var toMove = CollectContainerContents(doc, ContainerData!);
        if (toMove.Count == 0)
        {
            Complete($"Nothing to move in container '{ContainerCode}'.");
            return;
        }

        // Translate from this container's min-point to Core's min-point.
        var move = coreContainer.MinPoint() - ContainerData!.MinPoint();

        using var t = new Transaction(doc, "CT | Revit: Move Container Contents to Core");
        t.Start();
        try
        {
            var newIds     = new List<ElementId>();
            var copiedSrc  = new List<ElementId>();

            // Copy everything in ONE call so relationships inside the set
            // (host walls + inserts, group membership, connected MEP runs)
            // survive the transfer. Connections to elements outside the set
            // are broken — that's the point of copy-then-delete.
            try
            {
                var copied = ElementTransformUtils.CopyElements(
                    doc, toMove, doc,
                    Transform.CreateTranslation(move),
                    new CopyPasteOptions());
                newIds.AddRange(copied);
                copiedSrc.AddRange(toMove);
            }
            catch
            {
                // Something in the set refuses to copy as a batch (e.g. a
                // hosted element whose host stays behind). Retry one element
                // at a time and skip the failures.
                foreach (var id in toMove)
                {
                    try
                    {
                        var copied = ElementTransformUtils.CopyElements(
                            doc, new List<ElementId> { id }, doc,
                            Transform.CreateTranslation(move),
                            new CopyPasteOptions());
                        if (copied != null && copied.Count > 0)
                        {
                            newIds.AddRange(copied);
                            copiedSrc.Add(id);
                        }
                    }
                    catch { /* skip elements that can't be copied standalone */ }
                }
            }

            if (copiedSrc.Count == 0)
            {
                t.RollBack();
                Complete($"None of the {toMove.Count} element(s) in '{ContainerCode}' could be copied to Core.");
                return;
            }

            doc.Delete(copiedSrc);
            t.Commit();

            try { uiDoc.Selection.SetElementIds(newIds); }
            catch { /* selection is best-effort */ }

            int skipped = toMove.Count - copiedSrc.Count;
            Complete(null,
                $"Moved {copiedSrc.Count} element(s) from '{ContainerCode}' to Core."
              + (skipped > 0 ? $" Skipped {skipped} that could not be copied." : ""));
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            Complete("Error moving container contents: " + ex.Message);
        }
    }

    /// <summary>
    /// Everything in the container that should travel to Core: model groups
    /// plus loose (ungrouped) model elements whose location falls inside the
    /// container footprint. Group members, nested family components,
    /// view-specific elements, and datum/link categories are excluded — they
    /// either travel with their parent or don't belong to a container.
    /// </summary>
    private static List<ElementId> CollectContainerContents(Document doc, ContainerData container)
    {
        var ids = new List<ElementId>();

        foreach (Element e in new FilteredElementCollector(doc).WhereElementIsNotElementType())
        {
            // Attached detail groups and all annotation live here.
            if (e.ViewSpecific) continue;

            // Group members travel with their group. (A Group reports its own
            // id as GroupId, so exempt self-references.)
            if (e.GroupId != ElementId.InvalidElementId && e.GroupId != e.Id) continue;

            if (e is not Group)
            {
                var cat = e.Category;
                if (cat == null || cat.CategoryType != CategoryType.Model) continue;

                switch (cat.BuiltInCategory)
                {
                    case BuiltInCategory.OST_Levels:
                    case BuiltInCategory.OST_Grids:
                    case BuiltInCategory.OST_RvtLinks:
                    case BuiltInCategory.OST_Cameras:
                    case BuiltInCategory.OST_VolumeOfInterest:
                        continue;
                }

                // Nested/shared family components travel with their parent.
                if (e is FamilyInstance fi && fi.SuperComponent != null) continue;
            }

            // Shared point/curve-midpoint/bbox location logic (CTR.Core).
            var center = GroupGeometry.GetCenterPoint(e);
            if (center == null) continue;
            if (!container.ContainsXY(center.X, center.Y)) continue;

            ids.Add(e.Id);
        }

        return ids;
    }

    // -------------------------------------------------------------------------
    // Isolate in 3D
    // -------------------------------------------------------------------------

    /// <summary>Base name of the reusable isolation view ("OPT_3D Preview").</summary>
    private static readonly string Preview3DViewName = ContainerNames.OptViewPrefix + "3D Preview";

    private void ExecuteIsolateIn3D(UIDocument uiDoc, Document doc)
    {
        var contents = CollectContainerContents(doc, ContainerData!);
        if (contents.Count == 0)
        {
            Complete($"Nothing to isolate in container '{ContainerCode}'.");
            return;
        }

        // Isolating a Group already shows its members, but include them
        // explicitly (recursively, for nested groups) so nothing inside is
        // left hidden by the temporary mode.
        var isolateIds = new HashSet<ElementId>(contents);
        var queue      = new Queue<ElementId>(contents);
        while (queue.Count > 0)
        {
            if (doc.GetElement(queue.Dequeue()) is Group g)
                foreach (var memberId in g.GetMemberIds())
                    if (isolateIds.Add(memberId))
                        queue.Enqueue(memberId);
        }

        // Reuse a preview view only if it isn't open in a tab — changing a
        // view the user is looking at would yank it out from under them. If
        // every preview view is open (or none exists), create a new one.
        var openViewIds = uiDoc.GetOpenUIViews().Select(v => v.ViewId).ToHashSet();

        var previews = new FilteredElementCollector(doc)
            .OfClass(typeof(View3D))
            .Cast<View3D>()
            .Where(v => !v.IsTemplate && IsPreviewViewName(v.Name))
            .OrderBy(v => v.Name, StringComparer.Ordinal)
            .ToList();

        var target = previews.FirstOrDefault(v => !openViewIds.Contains(v.Id));

        using var t = new Transaction(doc, "CT | Revit: Isolate Container in 3D");
        t.Start();
        try
        {
            if (target == null)
            {
                var vft = new FilteredElementCollector(doc)
                    .OfClass(typeof(ViewFamilyType))
                    .Cast<ViewFamilyType>()
                    .FirstOrDefault(v => v.ViewFamily == ViewFamily.ThreeDimensional);
                if (vft == null)
                {
                    t.RollBack();
                    Complete("No 3D view family type found in this project.");
                    return;
                }

                target      = View3D.CreateIsometric(doc, vft.Id);
                target.Name = NextFreePreviewName(previews);

                var p = target.LookupParameter("System Type");
                if (p != null && p.StorageType == StorageType.String && !p.IsReadOnly)
                    p.Set(ContainerNames.ViewSystemType);
            }
            else if (target.IsInTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate))
            {
                // Clear the previous container's isolation before applying ours.
                target.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate);
            }

            target.IsolateElementsTemporary(isolateIds.ToList());
            t.Commit();
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            Complete("Error isolating container: " + ex.Message);
            return;
        }

        try
        {
            uiDoc.ActiveView = target;
            uiDoc.GetOpenUIViews().FirstOrDefault(v => v.ViewId == target.Id)?.ZoomToFit();
        }
        catch (Exception ex)
        {
            Complete("Error switching to 3D view: " + ex.Message);
            return;
        }

        Complete(null,
            $"Isolated {isolateIds.Count} element(s) from '{ContainerCode}' in '{target.Name}'.");
    }

    private static bool IsPreviewViewName(string name)
    {
        if (!name.StartsWith(Preview3DViewName, StringComparison.Ordinal)) return false;
        string tail = name.Substring(Preview3DViewName.Length);
        return tail.Length == 0
            || (tail.StartsWith(" ", StringComparison.Ordinal) && int.TryParse(tail.Trim(), out _));
    }

    private static string NextFreePreviewName(List<View3D> existing)
    {
        var taken = existing.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        if (!taken.Contains(Preview3DViewName)) return Preview3DViewName;
        for (int i = 2; ; i++)
        {
            string candidate = $"{Preview3DViewName} {i}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static bool TryGetSelectedGroup(UIDocument uiDoc, Document doc, out Group? group, out string? error)
    {
        group = null;
        var ids = uiDoc.Selection.GetElementIds();
        if (ids == null || ids.Count == 0)
        {
            error = "No group selected. Please select a group first.";
            return false;
        }

        var elem = doc.GetElement(ids.First());
        if (elem is not Group g)
        {
            error = "Selected element is not a group. Please select a group.";
            return false;
        }

        group = g;
        error = null;
        return true;
    }

    private static List<Group> GroupsInContainer(Document doc, ContainerData container)
    {
        var hits = new List<Group>();
        foreach (Group g in new FilteredElementCollector(doc).OfClass(typeof(Group)))
        {
            var center = GroupGeometry.GetCenterPoint(g);
            if (center == null) continue;
            if (container.ContainsXY(center.X, center.Y))
                hits.Add(g);
        }
        return hits;
    }

    private static Group? CopyGroupToContainer(Document doc, Group source, ContainerData destContainer)
    {
        var current = GroupGeometry.GetCenterPoint(source);
        if (current == null) return null;

        // Translate from Core's min-point (source frame for groups not yet
        // assigned) to the destination container's min-point.
        var storage     = new LogicGraphStorage();
        var data        = storage.Load(doc);
        XYZ destPoint;
        if (data != null && data.Containers.TryGetValue(ContainerNames.CoreCode, out var coreContainer))
        {
            var coreMin = coreContainer.MinPoint();
            var destMin = destContainer.MinPoint();
            destPoint   = new XYZ(
                destMin.X + (current.X - coreMin.X),
                destMin.Y + (current.Y - coreMin.Y),
                current.Z);
        }
        else
        {
            destPoint = destContainer.CenterPoint();
        }

        var move = destPoint - current;
        var copied = ElementTransformUtils.CopyElements(
            doc,
            new List<ElementId> { source.Id },
            doc,
            Transform.CreateTranslation(move),
            new CopyPasteOptions());

        if (copied == null || copied.Count == 0) return null;

        var newGroup = doc.GetElement(copied.First()) as Group;
        doc.Delete(source.Id);
        return newGroup;
    }

    private static void ShowInfo(string title, string text)
    {
        // Shown synchronously inside Execute() — we're in Revit's API context
        // on its UI thread, so the TaskDialog parents to the Revit main window
        // correctly. Deferring it to the WPF dispatcher runs it outside API
        // context and risks it appearing unowned behind Revit.
        TaskDialog.Show(title, text);
    }
}
