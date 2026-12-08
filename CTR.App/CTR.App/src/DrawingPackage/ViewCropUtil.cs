// =============================================================================
// CTR.App — Drawing Package: View Crop Utilities
// =============================================================================
// Annotation Crop ("VIEWER_ANNOTATION_CROP_ACTIVE") is what makes a cropped
// view's sheet footprint actually shrink: with it off, a viewport (and an
// exported image) still extends to every annotation outside the crop region,
// so resizing the crop region barely changes the placed size. The wizard
// switches it on for every view it crops or creates, and restores the
// original state on Reset Crop / Cancel.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.DrawingPackage;

public static class ViewCropUtil
{
    public static bool IsAnnotationCropActive(View view)
    {
        try
        {
            return view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE)?.AsInteger() == 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Set Annotation Crop on/off. Requires an active transaction and
    /// (to take effect) an active crop box. Best effort: returns false when
    /// the view has no such parameter or it is read-only.</summary>
    public static bool SetAnnotationCropActive(View view, bool active)
    {
        try
        {
            var p = view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
            if (p == null || p.IsReadOnly) return false;
            if ((p.AsInteger() == 1) == active) return true;
            return p.Set(active ? 1 : 0);
        }
        catch
        {
            return false;
        }
    }
}
