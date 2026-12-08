// =============================================================================
// CTR.App — Viewport Aligner
// =============================================================================
// Moves viewports on any sheet so they line up with a REFERENCE viewport.
//
// Two modes:
//   ModelPosition (default) — the model point under the reference viewport's
//     centre lands at the same sheet coordinate on every target sheet. For
//     views at the same scale and orientation every model point then lines up
//     (plans stack exactly when flipping sheets), whatever their crops or
//     annotations — the box centre alone can't do that, because a viewport's
//     box grows with its crop and with annotations outside the crop.
//     Mapping: model → projection (View.GetModelToProjectionTransforms) →
//     sheet (Viewport.GetProjectionToSheetTransform), both Revit 2022+.
//   BoxCenter — the target's box centre is set to the reference's box centre.
//     Works for any view (legends, drafting views, schedules aside).
//
// Optional extras, applied BEFORE the move (they change the box):
//   CopyCrop   — the reference view's crop region (rectangular box, or its
//                non-rectangular shape shifted onto the target's crop plane).
//   MatchTitle — the reference viewport's title offset + line length.
//
// Everything runs inside the caller's transaction.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.App.UI.ViewModels;

namespace CTR.App.DrawingPackage;

public enum ViewportAlignMode { ModelPosition, BoxCenter }

public sealed class ViewportAlignOptions
{
    public ViewportAlignMode Mode { get; init; } = ViewportAlignMode.ModelPosition;
    public bool CopyCrop   { get; init; }
    public bool MatchTitle { get; init; }
}

/// <summary>One viewport the user may align, as listed in the dialog.</summary>
public sealed class ViewportAlignCandidate
{
    public ElementId ViewportId  { get; init; } = ElementId.InvalidElementId;
    public string    SheetNumber { get; init; } = "";
    public string    SheetName   { get; init; } = "";
    public string    ViewName    { get; init; } = "";
    public string    ViewKind    { get; init; } = "";
    public int       Scale       { get; init; }
    public bool      SameSheet   { get; init; }
    /// <summary>Same view type, scale and orientation as the reference —
    /// ticked by default.</summary>
    public bool      Matches     { get; init; }
    /// <summary>Why ModelPosition mode can't align it (null = it can).</summary>
    public string?   ModelBlock  { get; init; }
}

public sealed class ViewportAlignResult
{
    public int Moved;
    public int AlreadyAligned;
    public int CropsCopied;
    public int TitlesMatched;
    public List<string> Skipped { get; } = new();
    public List<string> Notes   { get; } = new();
}

public static class ViewportAligner
{
    private const double Tol = 1e-6;

    // -------------------------------------------------------------------------
    // Candidates
    // -------------------------------------------------------------------------

    public static List<ViewportAlignCandidate> Candidates(Document doc, Viewport reference)
    {
        var refView = doc.GetElement(reference.ViewId) as View;
        var list = new List<ViewportAlignCandidate>();

        foreach (Viewport vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>())
        {
            if (vp.Id == reference.Id) continue;
            if (doc.GetElement(vp.SheetId) is not ViewSheet sheet) continue;
            if (doc.GetElement(vp.ViewId) is not View view) continue;

            string? block = refView == null ? "the reference view could not be read"
                                            : ModelBlock(refView, reference, view, vp);
            bool sameSheet = vp.SheetId == reference.SheetId;

            list.Add(new ViewportAlignCandidate
            {
                ViewportId  = vp.Id,
                SheetNumber = sheet.SheetNumber,
                SheetName   = sheet.Name,
                ViewName    = view.Name,
                ViewKind    = KindLabel(view.ViewType),
                Scale       = SafeScale(view),
                SameSheet   = sameSheet,
                Matches     = refView != null
                              && !sameSheet
                              && block == null
                              && view.ViewType == refView.ViewType
                              && SafeScale(view) == SafeScale(refView),
                ModelBlock  = block,
            });
        }

        return list
            .OrderBy(c => c.SheetNumber, NaturalStringComparer.Instance)
            .ThenBy(c => c.ViewName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Why the target can't share the reference's model frame, or
    /// null when it can.</summary>
    private static string? ModelBlock(View refView, Viewport refVp, View view, Viewport vp)
    {
        if (!HasModelFrame(refView.ViewType))
            return $"the reference is a {KindLabel(refView.ViewType).ToLowerInvariant()} (no model position)";
        if (!HasModelFrame(view.ViewType))
            return $"{KindLabel(view.ViewType).ToLowerInvariant()} — no model position";

        if (!SameDirection(refView.ViewDirection, view.ViewDirection)
            || !SameDirection(refView.RightDirection, view.RightDirection))
            return "looks in a different direction";

        try
        {
            if (vp.Rotation != refVp.Rotation)
                return "rotated differently on its sheet";
        }
        catch { /* rotation unreadable — let the transform decide */ }

        try
        {
            if (view.GetModelToProjectionTransforms().Count != 1)
                return "its crop region is split";
        }
        catch { return "its model position could not be read"; }

        return null;
    }

    private static bool HasModelFrame(ViewType t) => t switch
    {
        ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.AreaPlan
            or ViewType.EngineeringPlan or ViewType.Elevation or ViewType.Section
            or ViewType.Detail or ViewType.ThreeD => true,
        _ => false,
    };

    private static bool SameDirection(XYZ a, XYZ b) => a.DotProduct(b) > 0.9999;

    // -------------------------------------------------------------------------
    // Run
    // -------------------------------------------------------------------------

    public static ViewportAlignResult Run(
        Document doc, Viewport reference, IReadOnlyList<ElementId> targetIds,
        ViewportAlignOptions options)
    {
        var result = new ViewportAlignResult();
        if (doc.GetElement(reference.ViewId) is not View refView)
        {
            result.Skipped.Add("The reference viewport's view could not be read — nothing changed.");
            return result;
        }

        var targets = targetIds
            .Select(id => doc.GetElement(id) as Viewport)
            .Where(vp => vp != null)
            .Cast<Viewport>()
            .ToList();

        // 1. Crops + titles first — both change the viewport box.
        bool changedBoxes = false;
        foreach (var vp in targets)
        {
            if (doc.GetElement(vp.ViewId) is not View view) continue;

            if (options.CopyCrop)
            {
                string? why = CopyCrop(refView, view);
                if (why == null) { result.CropsCopied++; changedBoxes = true; }
                else result.Notes.Add($"Crop not copied to {Label(doc, vp)}: {why}.");
            }

            if (options.MatchTitle)
            {
                try
                {
                    vp.LabelOffset     = reference.LabelOffset;
                    vp.LabelLineLength = reference.LabelLineLength;
                    result.TitlesMatched++;
                }
                catch (Exception ex)
                {
                    result.Notes.Add($"Title not matched on {Label(doc, vp)}: {ex.Message}");
                }
            }
        }
        if (changedBoxes) doc.Regenerate();

        // 2. The model point under the reference box centre.
        XYZ refCenter = reference.GetBoxCenter();
        XYZ? modelPoint = null;
        if (options.Mode == ViewportAlignMode.ModelPosition)
        {
            try
            {
                var refToSheet = ModelToSheet(refView, reference);
                modelPoint = refToSheet.Inverse.OfPoint(refCenter);
            }
            catch (Exception ex)
            {
                result.Skipped.Add($"The reference viewport's model position could not be read ({ex.Message}) — nothing was moved.");
                return result;
            }
        }

        // 3. Move.
        foreach (var vp in targets)
        {
            if (doc.GetElement(vp.ViewId) is not View view) continue;

            XYZ current = vp.GetBoxCenter();
            XYZ delta;
            if (modelPoint == null)
            {
                delta = refCenter - current;
            }
            else
            {
                string? block = ModelBlock(refView, reference, view, vp);
                if (block != null)
                {
                    result.Skipped.Add($"{Label(doc, vp)}: {block}.");
                    continue;
                }
                try
                {
                    XYZ there = ModelToSheet(view, vp).OfPoint(modelPoint);
                    delta = refCenter - there;
                }
                catch (Exception ex)
                {
                    result.Skipped.Add($"{Label(doc, vp)}: {ex.Message}");
                    continue;
                }
            }

            delta = new XYZ(delta.X, delta.Y, 0);
            if (delta.GetLength() < Tol) { result.AlreadyAligned++; continue; }

            try
            {
                vp.SetBoxCenter(current + delta);
                result.Moved++;
            }
            catch (Exception ex)
            {
                result.Skipped.Add($"{Label(doc, vp)}: Revit refused the move ({ex.Message}).");
            }
        }

        return result;
    }

    /// <summary>Model → sheet for a viewport whose view has ONE projection
    /// region (split crops are refused upstream).</summary>
    private static Transform ModelToSheet(View view, Viewport vp)
    {
        var regions = view.GetModelToProjectionTransforms();
        if (regions.Count != 1)
            throw new InvalidOperationException("its crop region is split");
        Transform modelToProjection = regions[0].GetModelToProjectionTransform();
        Transform projectionToSheet = vp.GetProjectionToSheetTransform();
        return projectionToSheet.Multiply(modelToProjection);
    }

    // -------------------------------------------------------------------------
    // Crop copy
    // -------------------------------------------------------------------------

    /// <summary>Copies the reference crop onto <paramref name="target"/>.
    /// Returns null on success, else the reason it was not copied.</summary>
    private static string? CopyCrop(View source, View target)
    {
        if (!source.CropBoxActive) return "the reference view has no active crop";
        if (!HasModelFrame(target.ViewType)) return "its view type has no crop region";
        if (!SameDirection(source.ViewDirection, target.ViewDirection)
            || !SameDirection(source.RightDirection, target.RightDirection))
            return "it looks in a different direction";

        var scopeBox = target.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
        if (scopeBox != null && scopeBox.AsElementId() != ElementId.InvalidElementId)
            return "its crop is controlled by a scope box";

        try
        {
            target.CropBoxActive = true;

            var srcShape = source.GetCropRegionShapeManager();
            var dstShape = target.GetCropRegionShapeManager();
            if (srcShape.ShapeSet)
            {
                // Non-rectangular: the loop is in model coordinates on the
                // source's crop plane — slide it along the view direction onto
                // the target's plane.
                var loop = srcShape.GetCropShape().FirstOrDefault();
                if (loop == null) return "the reference crop shape could not be read";
                XYZ dir   = target.ViewDirection;
                double dz = (target.CropBox.Transform.Origin - source.CropBox.Transform.Origin).DotProduct(dir);
                var moved = CurveLoop.CreateViaTransform(loop, Transform.CreateTranslation(dir * dz));
                dstShape.SetCropShape(moved);
            }
            else
            {
                if (dstShape.ShapeSet) dstShape.RemoveCropRegionShape();

                // Keep the target's own depth (plan view range / far clip):
                // copy only the in-plane extent of the reference box.
                BoundingBoxXYZ src = source.CropBox;
                BoundingBoxXYZ dst = target.CropBox;
                XYZ shift = src.Transform.Origin - dst.Transform.Origin;
                double sx = shift.DotProduct(dst.Transform.BasisX);
                double sy = shift.DotProduct(dst.Transform.BasisY);
                dst.Min = new XYZ(src.Min.X + sx, src.Min.Y + sy, dst.Min.Z);
                dst.Max = new XYZ(src.Max.X + sx, src.Max.Y + sy, dst.Max.Z);
                target.CropBox = dst;
            }
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message.TrimEnd('.');
        }
    }

    // -------------------------------------------------------------------------
    // Labels
    // -------------------------------------------------------------------------

    public static string Label(Document doc, Viewport vp)
    {
        string sheet = (doc.GetElement(vp.SheetId) as ViewSheet)?.SheetNumber ?? "?";
        string view  = (doc.GetElement(vp.ViewId) as View)?.Name ?? "?";
        return $"{sheet} · {view}";
    }

    public static string KindLabel(ViewType t) => t switch
    {
        ViewType.FloorPlan       => "Floor Plan",
        ViewType.CeilingPlan     => "Ceiling Plan",
        ViewType.AreaPlan        => "Area Plan",
        ViewType.EngineeringPlan => "Structural Plan",
        ViewType.Elevation       => "Elevation",
        ViewType.Section         => "Section",
        ViewType.Detail          => "Detail",
        ViewType.ThreeD          => "3D View",
        ViewType.DraftingView    => "Drafting View",
        ViewType.Legend          => "Legend",
        ViewType.Rendering       => "Rendering",
        _                        => t.ToString(),
    };

    private static int SafeScale(View v)
    {
        try { return v.Scale; } catch { return 0; }
    }
}
