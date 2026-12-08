// =============================================================================
// CTR.Core — Container View Builder
// =============================================================================
// Creates the Revit views that CT | Revit's container workflow depends on:
//
//   - The master "_OptionSets" floor plan with a crop box encompassing
//     every container, used as the overview canvas.
//   - One "OPT_{value_code}" floor plan per container with a crop box
//     matching the container's bounds.
//
// All view operations are idempotent: re-running this on a project that
// already has views updates their crop boxes rather than producing
// duplicates.
//
// All methods that mutate views REQUIRE an active transaction. Callers own
// the transaction lifecycle.
// =============================================================================

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using CTR.Core.Common;
using CTR.Core.Schema;

namespace CTR.Core.Containers;

public static class ContainerViewBuilder
{
    /// <summary>Z extents used on all container crop boxes.</summary>
    private const double CropZMin = -100.0;
    private const double CropZMax =  100.0;

    /// <summary>Default feet of margin around the master view's crop box.</summary>
    public const double MasterViewMarginFeet = 50.0;

    // -------------------------------------------------------------------------
    // Master view
    // -------------------------------------------------------------------------

    /// <summary>
    /// Find or create the "_OptionSets" master floor plan and update its
    /// crop box to encompass every container. Returns (view, isNew); a true
    /// IsNew flag tells callers to draw boundaries for ALL containers
    /// rather than just the new ones.
    /// </summary>
    public static (ViewPlan? View, bool IsNew) GetOrCreateMasterView(
        Document doc,
        IReadOnlyDictionary<string, ContainerData> containers)
    {
        foreach (ViewPlan v in new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)))
        {
            if (v.Name == ContainerNames.MasterViewName && !v.IsTemplate)
            {
                UpdateMasterCropBox(v, containers);
                return (v, false);
            }
        }

        var viewType = FindFloorPlanViewType(doc);
        var level    = FindLowestLevel(doc);
        if (viewType == null || level == null)
            return (null, false);

        var newView = ViewPlan.Create(doc, viewType.Id, level.Id);
        // TrySetUniqueName, not a bare assignment: if a non-ViewPlan view
        // (schedule, drafting) already owns the name, the search loop above
        // can't see it and a bare rename would throw and fail the whole
        // Generate Containers transaction.
        TrySetUniqueName(newView, ContainerNames.MasterViewName);

        UpdateMasterCropBox(newView, containers);
        SetSystemType(newView, ContainerNames.ViewSystemType);

        return (newView, true);
    }

    /// <summary>
    /// Set the master view's crop box to the bounding rectangle of every
    /// container plus a margin. Disables the crop if there are no containers.
    /// Transaction required.
    /// </summary>
    public static void UpdateMasterCropBox(
        View view,
        IReadOnlyDictionary<string, ContainerData> containers,
        double marginFeet = MasterViewMarginFeet)
    {
        if (containers.Count == 0)
        {
            view.CropBoxActive = false;
            return;
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;

        foreach (var c in containers.Values)
        {
            var (cMinX, cMinY, cMaxX, cMaxY) = c.BoundsFeet();
            if (cMinX < minX) minX = cMinX;
            if (cMinY < minY) minY = cMinY;
            if (cMaxX > maxX) maxX = cMaxX;
            if (cMaxY > maxY) maxY = cMaxY;
        }

        minX -= marginFeet; minY -= marginFeet;
        maxX += marginFeet; maxY += marginFeet;

        view.CropBoxActive  = true;
        view.CropBoxVisible = true;

        var crop = view.CropBox;
        crop.Min = new XYZ(minX, minY, CropZMin);
        crop.Max = new XYZ(maxX, maxY, CropZMax);
        view.CropBox = crop;
    }

    // -------------------------------------------------------------------------
    // Per-container view
    // -------------------------------------------------------------------------

    /// <summary>
    /// Find or create an "OPT_{valueCode}" floor plan with a crop box
    /// matching the container's bounds. Returns null if no Level or
    /// FloorPlan ViewFamilyType is available. Transaction required.
    /// </summary>
    public static ViewPlan? GetOrCreateContainerView(
        Document doc, string valueCode, ContainerData container)
    {
        string viewName = ContainerNames.OptViewPrefix + valueCode;

        foreach (ViewPlan v in new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)))
        {
            if (v.Name == viewName && !v.IsTemplate)
            {
                ApplyContainerCropBox(v, container);
                return v;
            }
        }

        var viewType = FindFloorPlanViewType(doc);
        var level    = FindLowestLevel(doc);
        if (viewType == null || level == null)
            return null;

        var newView = ViewPlan.Create(doc, viewType.Id, level.Id);
        TrySetUniqueName(newView, viewName);

        ApplyContainerCropBox(newView, container);
        SetSystemType(newView, ContainerNames.ViewSystemType);

        return newView;
    }

    /// <summary>The existing "OPT_{valueCode}" floor plan, or null. No mutation.</summary>
    public static ViewPlan? FindContainerView(Document doc, string valueCode)
    {
        string viewName = ContainerNames.OptViewPrefix + valueCode;
        foreach (ViewPlan v in new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)))
        {
            if (v.Name == viewName && !v.IsTemplate)
                return v;
        }
        return null;
    }

    /// <summary>The existing "_OptionSets" master floor plan, or null. No mutation.</summary>
    public static ViewPlan? FindMasterView(Document doc)
    {
        foreach (ViewPlan v in new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)))
        {
            if (v.Name == ContainerNames.MasterViewName && !v.IsTemplate)
                return v;
        }
        return null;
    }

    /// <summary>
    /// Set a view's crop box to the container's bounds (Z ±100 ft).
    /// Transaction required.
    /// </summary>
    public static void ApplyContainerCropBox(View view, ContainerData container)
    {
        var (minX, minY, maxX, maxY) = container.BoundsFeet();
        view.CropBoxActive  = true;
        view.CropBoxVisible = true;

        var crop = view.CropBox;
        crop.Min = new XYZ(minX, minY, CropZMin);
        crop.Max = new XYZ(maxX, maxY, CropZMax);
        view.CropBox = crop;
    }

    private static void TrySetUniqueName(View view, string desiredName)
    {
        try
        {
            view.Name = desiredName;
        }
        catch
        {
            // Name collision (rare, but possible if a non-ViewPlan owns the
            // name). Fall back to a suffix that's guaranteed unique.
            view.Name = $"{desiredName}_{view.Id.Value}";
        }
    }

    // -------------------------------------------------------------------------
    // Project Browser organisation
    // -------------------------------------------------------------------------

    /// <summary>
    /// Set the "System Type" parameter on a view so the Project Browser
    /// groups it under the CT | Revit ("_OPT") section. Best-effort: silently
    /// no-ops if the parameter is missing or read-only.
    /// </summary>
    public static bool SetSystemType(View view, string systemType)
    {
        try
        {
            var param = view.LookupParameter("System Type");
            if (param != null
                && param.StorageType == StorageType.String
                && !param.IsReadOnly)
            {
                param.Set(systemType);
                return true;
            }
        }
        catch
        {
            // Best effort.
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    private static ViewFamilyType? FindFloorPlanViewType(Document doc)
    {
        foreach (ViewFamilyType vft in new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)))
        {
            if (vft.ViewFamily == ViewFamily.FloorPlan)
                return vft;
        }
        return null;
    }

    private static Level? FindLowestLevel(Document doc)
    {
        return new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .OrderBy(l => l.Elevation)
            .FirstOrDefault();
    }
}
