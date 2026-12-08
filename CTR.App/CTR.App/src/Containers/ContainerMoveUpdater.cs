// =============================================================================
// CTR.App — Container Move Updater (OptBox → container record)
// =============================================================================
// Dynamic Model Update hook that lets the user re-organise the container
// layout with Revit's OWN tools: move (or resize via Size.X / Size.Y) a
// model-based OptBox and, inside the same transaction,
//
//   • the stored ContainerData rectangle follows the box,
//   • the groups that were inside the old rectangle (and are not already
//     inside the new one) are carried along,
//   • the container's OPT_ view and the _OptionSets master are re-cropped,
//   • the storage blob is saved.
//
// One Ctrl+Z undoes all of it, because it is the user's Move transaction.
// The Core box is locked (snapped back) — see ContainerReconciler.
//
// Design (mirrors CrownMoldingUpdater / WallTrimUpdater):
//   • Optional registration — no nag for users without the add-in.
//   • Trigger = Generic Model family instances, any change. Execute keeps
//     only OptBox instances carrying a container key (one string compare per
//     modified Generic Model), so the fast path for everything else is cheap.
//   • Priority GridsLevelsReferencePlanes = runs FIRST in the DMU cycle
//     (RevitAPI.xml: "updaters associated to priority GridsLevelsReferencePlanes
//     will run first"). Required: moving a group modifies its member
//     DirectShapes, which trigger the crown / trim updaters — an updater may
//     only modify elements whose updaters have NOT already run.
//   • Its own changes do not retrigger it (Revit suppresses that).
//   • Suppress() scopes let Generate / Boxes / Sync place and snap boxes
//     without the updater re-measuring them mid-command.
//   • Never throws — Revit disables an updater that does.
// =============================================================================

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using CTR.Core.Containers;
using CTR.Core.Storage;

namespace CTR.App.Containers;

public sealed class ContainerMoveUpdater : IUpdater
{
    /// <summary>NEVER change — Revit records it in documents the updater has modified.</summary>
    private static readonly Guid UpdaterGuid = new("9c4e2b71-3d8f-4a65-b2e0-6f1d7c3a5e88");

    private static ContainerMoveUpdater? _instance;
    private static int _suppressDepth;
    private readonly UpdaterId _id;

    private ContainerMoveUpdater(AddInId addInId) => _id = new UpdaterId(addInId, UpdaterGuid);

    public static void Register(Autodesk.Revit.UI.UIControlledApplication application)
    {
        if (_instance != null) return;
        _instance = new ContainerMoveUpdater(application.ActiveAddInId);
        UpdaterRegistry.RegisterUpdater(_instance, isOptional: true);

        var filter = new LogicalAndFilter(
            new ElementClassFilter(typeof(FamilyInstance)),
            new ElementCategoryFilter(BuiltInCategory.OST_GenericModel));
        UpdaterRegistry.AddTrigger(_instance._id, filter, Element.GetChangeTypeAny());
    }

    public static void Unregister()
    {
        if (_instance == null) return;
        try { UpdaterRegistry.UnregisterUpdater(_instance._id); } catch { }
        _instance = null;
    }

    /// <summary>
    /// While the returned scope is alive the updater ignores every change.
    /// Used by the commands that place, delete or snap OptBox instances.
    /// </summary>
    public static IDisposable Suppress() => new SuppressScope();

    private sealed class SuppressScope : IDisposable
    {
        public SuppressScope() => _suppressDepth++;
        public void Dispose() { if (_suppressDepth > 0) _suppressDepth--; }
    }

    public void Execute(UpdaterData data)
    {
        try
        {
            if (_suppressDepth > 0) return;

            var doc = data.GetDocument();
            ICollection<ElementId> modified = data.GetModifiedElementIds();
            if (modified.Count == 0) return;

            // Fast path: only OptBox instances with a key are interesting.
            var boxes = new List<FamilyInstance>();
            foreach (var id in modified)
            {
                try
                {
                    if (doc.GetElement(id) is not FamilyInstance fi) continue;
                    if (!OptBoxFamilyLoader.IsOptBoxInstance(fi)) continue;
                    if (ContainerBoundaryDrawer.ReadKey(fi) == null) continue;
                    boxes.Add(fi);
                }
                catch { /* one unreadable element must not stop the sweep */ }
            }
            if (boxes.Count == 0) return;

            var storage = new LogicGraphStorage();
            var graph   = storage.Load(doc);
            if (graph == null || graph.Containers.Count == 0) return;

            var drifts = new List<ContainerDrift>();
            foreach (var box in boxes)
            {
                var d = ContainerReconciler.Measure(box, graph.Containers);
                if (d != null) drifts.Add(d);
            }
            if (drifts.Count == 0) return;

            var result = ContainerReconciler.Apply(doc, graph, drifts, moveGroups: true);
            if (result.ContainersUpdated > 0)
                storage.Save(doc, graph);
        }
        catch
        {
            // Never throw out of an updater.
        }
    }

    public UpdaterId GetUpdaterId() => _id;
    public string GetUpdaterName() => "CT | Revit Container Tracker";
    public string GetAdditionalInformation() =>
        "Keeps CT | Revit container records in step with their OptBox elements when a box is moved or resized.";
    public ChangePriority GetChangePriority() => ChangePriority.GridsLevelsReferencePlanes;
}
