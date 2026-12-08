// =============================================================================
// CTR.App — Drawing Package: Option View Factory
// =============================================================================
// Creates the cropped plan views the wizard places on Option sheets, one per
// selected option value ("PKG_{value_code}").
//
// THE CONTEXT PROBLEM: option containers sit far away from the Core container,
// so a view cropped to the option's group shows the option floating in empty
// space. The fix exploits the Solver's own geometry contract: the solve
// translation for a container is exactly
//
//     T = core.MinPoint() - container.MinPoint()      (ContainerPipeline)
//
// which means we know precisely where in Core the option's footprint will
// land. This factory takes the Core elements around that future footprint and
// copies them BACK into the container space with the inverse translation (-T),
// so the option view shows the option in its real surroundings. The copies:
//
//   • are stamped Comments = "CTR.PackageContext" for later discovery,
//   • are halftoned in the option view (context reads as background),
//   • are tracked in the PackageWorkspace so Cancel deletes them.
//
// KNOWN LIMIT (first pass): where Core has base-condition geometry inside the
// option footprint itself (e.g. the standard wall an option replaces), that
// geometry is copied too and overlaps the option. Copies also persist in the
// model after Finish (the sheets need them); the Solver ignores them (it only
// moves/deletes Groups), so a later solve leaves them stranded in container
// space — a cleanup pass can find them via the Comments tag.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Containers;
using CTR.Core.Schema;

namespace CTR.App.DrawingPackage;

public static class OptionViewFactory
{
    /// <summary>Prefix for wizard-created views, distinct from the container
    /// workflow's "OPT_" views (those crop to the whole container).</summary>
    public const string ViewPrefix = "PKG_";

    private const double CropZMin = -100.0;
    private const double CropZMax =  100.0;

    /// <summary>
    /// Union of the bounding boxes of every model Group whose center lies in
    /// the container. Null when the container holds no groups.
    /// </summary>
    public static BoundingBoxXYZ? GetOptionBounds(Document doc, ContainerData container)
    {
        BoundingBoxXYZ? union = null;
        foreach (Group g in new FilteredElementCollector(doc).OfClass(typeof(Group)))
        {
            var center = GroupGeometry.GetCenterPoint(g);
            if (center == null || !container.ContainsXY(center.X, center.Y)) continue;

            var bb = g.get_BoundingBox(null);
            if (bb == null) continue;

            if (union == null)
            {
                union = new BoundingBoxXYZ { Min = bb.Min, Max = bb.Max };
            }
            else
            {
                union.Min = new XYZ(Math.Min(union.Min.X, bb.Min.X),
                                    Math.Min(union.Min.Y, bb.Min.Y),
                                    Math.Min(union.Min.Z, bb.Min.Z));
                union.Max = new XYZ(Math.Max(union.Max.X, bb.Max.X),
                                    Math.Max(union.Max.Y, bb.Max.Y),
                                    Math.Max(union.Max.Z, bb.Max.Z));
            }
        }
        return union;
    }

    /// <summary>
    /// Create (or reuse) the "PKG_{code}" plan view cropped to the option's
    /// groups plus a margin, optionally copying halftoned Core context around
    /// it. Requires an active transaction. Returns null when the document has
    /// no floor-plan view type or no levels.
    /// </summary>
    public static ViewPlan? CreateOptionPlanView(
        Document doc,
        string code,
        ContainerData container,
        ContainerData core,
        double marginFeet,
        bool copyContext,
        PackageWorkspace workspace)
    {
        var bounds = GetOptionBounds(doc, container);
        if (bounds == null)
        {
            // Empty container — fall back to its full footprint so the user
            // still gets a view (it will just be an empty crop).
            var (minX, minY, maxX, maxY) = container.BoundsFeet();
            bounds = new BoundingBoxXYZ
            {
                Min = new XYZ(minX, minY, 0),
                Max = new XYZ(maxX, maxY, 10),
            };
        }

        string viewName = ViewPrefix + code;

        ViewPlan? view = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.Name == viewName);

        if (view == null)
        {
            var viewType = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewFamilyType))
                .Cast<ViewFamilyType>()
                .FirstOrDefault(t => t.ViewFamily == ViewFamily.FloorPlan);
            var level = FindLevelFor(doc, bounds.Min.Z);
            if (viewType == null || level == null) return null;

            view = ViewPlan.Create(doc, viewType.Id, level.Id);
            try   { view.Name = viewName; }
            catch { view.Name = $"{viewName}_{view.Id.Value}"; }

            ContainerViewBuilder.SetSystemType(view, ContainerNames.ViewSystemType);
            workspace.OptionPlanViews[code] = view.Id;
        }
        else
        {
            // Left by an earlier wizard run (possibly already on one of its
            // sheets): it joins this package, but cleanup must never delete it.
            workspace.OptionPlanViews[code] = view.Id;
            workspace.PreExistingIds.Add(view.Id);
        }

        // Crop to the option bounds + margin.
        view.CropBoxActive  = true;
        view.CropBoxVisible = false;
        var crop = view.CropBox;
        crop.Min = new XYZ(bounds.Min.X - marginFeet, bounds.Min.Y - marginFeet, CropZMin);
        crop.Max = new XYZ(bounds.Max.X + marginFeet, bounds.Max.Y + marginFeet, CropZMax);
        view.CropBox = crop;

        // Annotation Crop keeps the sheet footprint honest — without it the
        // viewport grows to any annotation outside the crop region.
        ViewCropUtil.SetAnnotationCropActive(view, true);

        // Skip when this session already copied context for the option, or an
        // earlier run's tagged copies still sit in the container footprint —
        // otherwise every session would stack another set on top.
        if (copyContext
            && !workspace.OptionContextElements.ContainsKey(code)
            && !HasExistingContext(doc, container))
        {
            CopyCoreContext(doc, code, container, core, bounds, marginFeet, view, workspace);
        }

        return view;
    }

    /// <summary>True when elements stamped with the context tag already lie
    /// inside the container's footprint (left by a previous wizard run) — the
    /// CTR tag or the one written before the rename.</summary>
    private static bool HasExistingContext(Document doc, ContainerData container)
    {
        try
        {
            var (minX, minY, maxX, maxY) = container.BoundsFeet();
            var outline = new Outline(new XYZ(minX, minY, -1000), new XYZ(maxX, maxY, 1000));
            var comments = new ElementId(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
            var tagged = new LogicalOrFilter(
                new ElementParameterFilter(ParameterFilterRuleFactory.CreateEqualsRule(
                    comments, PackageWorkspace.ContextTag)),
                new ElementParameterFilter(ParameterFilterRuleFactory.CreateEqualsRule(
                    comments, CTR.Core.Compat.LegacyNames.Stamp(PackageWorkspace.ContextTag))));

            return new FilteredElementCollector(doc)
                .WhereElementIsNotElementType()
                .WherePasses(new BoundingBoxIntersectsFilter(outline))
                .WherePasses(tagged)
                .Any();
        }
        catch
        {
            return false;   // detection is best effort; worst case = a duplicate copy
        }
    }

    // -------------------------------------------------------------------------
    // Core context copy
    // -------------------------------------------------------------------------

    private static void CopyCoreContext(
        Document doc,
        string code,
        ContainerData container,
        ContainerData core,
        BoundingBoxXYZ optionBounds,
        double marginFeet,
        ViewPlan view,
        PackageWorkspace workspace)
    {
        // Same translation the Solver will use to move this option into Core.
        XYZ toCore = core.MinPoint() - container.MinPoint();

        // The option's future footprint in Core space, expanded by the margin.
        var coreMin = new XYZ(optionBounds.Min.X - marginFeet, optionBounds.Min.Y - marginFeet, optionBounds.Min.Z - 2.0) + toCore;
        var coreMax = new XYZ(optionBounds.Max.X + marginFeet, optionBounds.Max.Y + marginFeet, optionBounds.Max.Z + 2.0) + toCore;

        var candidates = new FilteredElementCollector(doc)
            .WhereElementIsNotElementType()
            .WherePasses(new BoundingBoxIntersectsFilter(new Outline(coreMin, coreMax)))
            .ToElements();

        var idsToCopy = new HashSet<ElementId>();
        foreach (var e in candidates)
        {
            if (e is Group g)
            {
                // Whole groups copy cleanly; individual group members don't.
                idsToCopy.Add(g.Id);
                continue;
            }
            if (e.GroupId != ElementId.InvalidElementId) continue;   // member — parent group handles it
            if (e.ViewSpecific) continue;
            if (e is Level || e is Autodesk.Revit.DB.View || e is Autodesk.Revit.DB.Grid) continue;
            if (e.Category == null || e.Category.CategoryType != CategoryType.Model) continue;

            // Rooms/spaces/areas would duplicate spatial data — never copy.
            var bic = (BuiltInCategory)e.Category.Id.Value;
            if (bic is BuiltInCategory.OST_Rooms or BuiltInCategory.OST_MEPSpaces or BuiltInCategory.OST_Areas)
                continue;

            idsToCopy.Add(e.Id);
        }

        if (idsToCopy.Count == 0) return;

        ICollection<ElementId> copies;
        try
        {
            copies = ElementTransformUtils.CopyElements(doc, idsToCopy, -toCore);
        }
        catch
        {
            // Context is best-effort — a failed copy must not kill the view.
            return;
        }

        var halftone = new OverrideGraphicSettings().SetHalftone(true);
        var tracked  = new List<ElementId>();
        foreach (var id in copies)
        {
            tracked.Add(id);
            var el = doc.GetElement(id);
            if (el == null) continue;

            try
            {
                var p = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (p != null && !p.IsReadOnly) p.Set(PackageWorkspace.ContextTag);
            }
            catch { /* tag is best effort */ }

            try { view.SetElementOverrides(id, halftone); }
            catch { /* some element kinds refuse overrides */ }
        }

        workspace.OptionContextElements[code] = tracked;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>Highest level at or below the given elevation, else the lowest level.</summary>
    private static Level? FindLevelFor(Document doc, double elevation)
    {
        var levels = new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .OrderBy(l => l.Elevation)
            .ToList();
        if (levels.Count == 0) return null;

        Level? best = null;
        foreach (var l in levels)
        {
            if (l.Elevation <= elevation + 0.5) best = l;
            else break;
        }
        return best ?? levels[0];
    }
}
