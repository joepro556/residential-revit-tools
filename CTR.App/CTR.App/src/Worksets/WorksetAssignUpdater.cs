// =============================================================================
// CTR.App — Workset Assign Updater (live "default workset per category")
// =============================================================================
// Dynamic Model Update hook that moves newly created elements onto their
// mapped workset the moment they're modeled — regardless of which workset is
// active. Runs INSIDE the triggering transaction, so there's no extra undo
// step and no flicker.
//
// Design notes:
//   • Registered as OPTIONAL, so teammates opening the model without this
//     add-in installed get no "missing updater" warnings.
//   • Triggered on element ADDITION only — a user who later moves an element
//     to a different workset by hand is never fought; the override sticks.
//   • Broad trigger filter (every non-type element), cheap Execute: the
//     office configuration is cached (WorksetStandards.GetCached re-stats the
//     shared JSON at most every ~2s), and the first checks are the off-switch
//     and "is this doc even workshared".
//   • Worksets missing from the project are NOT created here — silently
//     creating worksets mid-edit would be surprising. The Worksets ribbon
//     button / the "Assign Existing Elements" sweep create them.
//   • Everything is try/caught: an updater that throws gets disabled by
//     Revit for the session, so failure must always mean "skip", not "crash".
// =============================================================================

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using CTR.App.DockablePanes;

namespace CTR.App.Worksets;

public sealed class WorksetAssignUpdater : IUpdater
{
    /// <summary>
    /// Persistent GUID identifying this updater. NEVER change it — Revit
    /// records it in documents the updater has modified.
    /// </summary>
    private static readonly Guid UpdaterGuid =
        new("c7b91e46-3a58-4f0d-b2c9-6e14d8a75f23");

    private static WorksetAssignUpdater? _instance;

    private readonly UpdaterId _id;

    private WorksetAssignUpdater(AddInId addInId) =>
        _id = new UpdaterId(addInId, UpdaterGuid);

    /// <summary>Register at startup (idempotent per session).</summary>
    public static void Register(Autodesk.Revit.UI.UIControlledApplication application)
    {
        if (_instance != null) return;

        _instance = new WorksetAssignUpdater(application.ActiveAddInId);

        // Optional ⇒ no nag dialogs for users without the add-in.
        UpdaterRegistry.RegisterUpdater(_instance, isOptional: true);

        // All documents, every added non-type element; Execute filters by the
        // category map. Re-registering narrower triggers whenever the map
        // changes isn't worth the churn — the Execute fast-path is cheap.
        UpdaterRegistry.AddTrigger(
            _instance._id,
            new ElementIsElementTypeFilter(inverted: true),
            Element.GetChangeTypeElementAddition());
    }

    /// <summary>Unregister at shutdown (best-effort).</summary>
    public static void Unregister()
    {
        if (_instance == null) return;
        try { UpdaterRegistry.UnregisterUpdater(_instance._id); } catch { }
        _instance = null;
    }

    // -------------------------------------------------------------------------
    // IUpdater
    // -------------------------------------------------------------------------

    public void Execute(UpdaterData data)
    {
        try
        {
            var doc = data.GetDocument();
            if (!doc.IsWorkshared || doc.IsFamilyDocument) return;

            var config = WorksetStandards.GetCached(FamilyBrowserConfig.GetLibraryPath());
            if (!config.AutoAssignByCategory || config.CategoryWorksets.Count == 0) return;

            ICollection<ElementId> added = data.GetAddedElementIds();
            if (added.Count == 0) return;

            var map    = WorksetAssigner.ParseCategoryMap(config.CategoryWorksets);
            if (map.Count == 0) return;
            var byName = WorksetAssigner.UserWorksetsByName(doc);

            foreach (var id in added)
            {
                try
                {
                    var element = doc.GetElement(id);
                    if (element == null) continue;

                    var bic = element.Category?.BuiltInCategory ?? BuiltInCategory.INVALID;
                    if (!map.TryGetValue(bic, out var wsName)
                        || !byName.TryGetValue(wsName, out var target))
                        continue;

                    WorksetAssigner.TryAssign(element, target);
                }
                catch
                {
                    // Skip the element — never let one bad element (or a
                    // mid-update API quirk) take the updater down.
                }
            }
        }
        catch
        {
            // Never throw out of an updater — Revit would disable it.
        }
    }

    public UpdaterId GetUpdaterId() => _id;

    public string GetUpdaterName() => "CT | Revit Workset Assigner";

    public string GetAdditionalInformation() =>
        "Places newly created elements on the office-standard workset mapped "
      + "to their category (Settings → Project Standards → Category Worksets).";

    public ChangePriority GetChangePriority() => ChangePriority.FreeStandingComponents;
}
