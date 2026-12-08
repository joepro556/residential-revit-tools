// =============================================================================
// CTR.App — Flex Duct Skin updater (skins follow their ducts)
// =============================================================================
// Dynamic Model Update hook: when a flex duct that has a skin is changed
// (dragged, re-routed, resized — anything), the skin is rebuilt in the same
// transaction with the user's last settings; when a flex duct is deleted its
// skin goes with it. Flex ducts without a skin are left alone (run the
// command to skin them).
//
// Design notes (mirror CrownMoldingUpdater):
//   • Optional registration — no nag for users without the add-in.
//   • Runs FIRST in the DMU cycle (GridsLevelsReferencePlanes priority) so the
//     DirectShapes it writes may still trigger later updaters.
//   • Its own changes do not retrigger it (DirectShapes aren't flex ducts).
//   • Never throws — Revit disables an updater that does. A skin owned by
//     another user (worksharing) is logged and skipped.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;

namespace CTR.App.FlexSkin;

public sealed class FlexSkinUpdater : IUpdater
{
    /// <summary>NEVER change — Revit records it in documents the updater has modified.</summary>
    private static readonly Guid UpdaterGuid = new("7d2c4e9a-5b61-4f08-a3d7-9e1c6b2f8a53");

    private static FlexSkinUpdater? _instance;
    private readonly UpdaterId _id;

    private FlexSkinUpdater(AddInId addInId) => _id = new UpdaterId(addInId, UpdaterGuid);

    public static void Register(Autodesk.Revit.UI.UIControlledApplication application)
    {
        if (_instance != null) return;
        _instance = new FlexSkinUpdater(application.ActiveAddInId);
        UpdaterRegistry.RegisterUpdater(_instance, isOptional: true);
        UpdaterRegistry.AddTrigger(_instance._id,
            new ElementCategoryFilter(BuiltInCategory.OST_FlexDuctCurves),
            Element.GetChangeTypeAny());
    }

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
            ICollection<ElementId> modified = data.GetModifiedElementIds();
            ICollection<ElementId> deleted  = data.GetDeletedElementIds();
            if (modified.Count == 0 && deleted.Count == 0) return;

            Dictionary<string, DirectShape>? skins = null;
            FlexSkinOptions? options = null;
            var stylesByCategory = new Dictionary<long, FlexSkinStyles>();
            var log = new StringBuilder();

            foreach (var id in modified)
            {
                try
                {
                    if (doc.GetElement(id) is not FlexDuct flex) continue;
                    skins ??= FlexSkinBuilder.ExistingSkins(doc);
                    if (!skins.TryGetValue(flex.UniqueId, out var skin)) continue;

                    options ??= FlexSkinOptions.From(FlexSkinSettings.Load(), doc, null);
                    var catId = skin.Category?.Id ?? options.CategoryId;
                    if (!stylesByCategory.TryGetValue(catId.Value, out var styles))
                        stylesByCategory[catId.Value] = styles = FlexSkinBuilder.Styles(doc, catId, log);
                    options.CategoryId = catId;

                    var r = new FlexSkinResult(flex.Id.Value);
                    FlexSkinBuilder.Build(doc, flex, skin, options, styles, log, r);
                }
                catch (Exception ex)
                {
                    log.AppendLine($"  #{id.Value}: not rebuilt — {ex.Message}");
                }
            }

            if (deleted.Count > 0)
            {
                try
                {
                    skins ??= FlexSkinBuilder.ExistingSkins(doc);
                    var orphans = skins.Where(kv => doc.GetElement(kv.Key) == null).Select(kv => kv.Value).ToList();
                    if (orphans.Count > 0)
                    {
                        int n = FlexSkinBuilder.DeleteSkins(doc, orphans);
                        log.AppendLine($"  removed {n} skin(s) whose flex duct was deleted");
                    }
                }
                catch (Exception ex)
                {
                    log.AppendLine($"  orphan sweep failed — {ex.Message}");
                }
            }

            if (log.Length > 0)
                FlexSkinBuilder.AppendLog($"[updater {DateTime.Now:yyyy-MM-dd HH:mm:ss}]{Environment.NewLine}{log}");
        }
        catch
        {
            // Never throw out of an updater.
        }
    }

    public UpdaterId GetUpdaterId() => _id;
    public string GetUpdaterName() => "CT | Revit Flex Duct Skins";
    public string GetAdditionalInformation() =>
        "Rebuilds a flex duct's pleated skin when the duct changes and removes it when the duct is deleted.";
    public ChangePriority GetChangePriority() => ChangePriority.GridsLevelsReferencePlanes;
}
