// =============================================================================
// CTR.App — Drawing Package: Section View Factory
// =============================================================================
// Builds a section view of an option from the option's overall bounding box
// and a viewing direction. The section box is the classic Revit transform
// dance: BasisZ = view direction (into the screen), BasisX = right, BasisY =
// up, origin at the center of the face being looked AT, with the far clip
// spanning the box depth plus padding.
//
// Directions are model-cardinal: LookingNorth means the camera is south of
// the option looking north (i.e. you see the option's south face).
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.DrawingPackage;

public enum SectionDirection
{
    LookingNorth,
    LookingSouth,
    LookingEast,
    LookingWest,
}

public static class SectionViewFactory
{
    /// <summary>
    /// Create a section view of <paramref name="bounds"/> looking along
    /// <paramref name="direction"/>. Requires an active transaction.
    /// Returns null when the document has no Section view family type.
    /// </summary>
    public static ViewSection? CreateSection(
        Document doc,
        BoundingBoxXYZ bounds,
        SectionDirection direction,
        string viewName,
        double sideMarginFeet = 2.0,
        double depthPaddingFeet = 1.0)
    {
        var sectionType = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .FirstOrDefault(t => t.ViewFamily == ViewFamily.Section);
        if (sectionType == null) return null;

        XYZ center = (bounds.Min + bounds.Max) * 0.5;
        double sizeX = bounds.Max.X - bounds.Min.X;
        double sizeY = bounds.Max.Y - bounds.Min.Y;
        double sizeZ = bounds.Max.Z - bounds.Min.Z;

        // viewDir = BasisZ points INTO the screen (Revit section convention:
        // the view looks along -BasisZ... in practice CreateSection renders
        // what lies between Min.Z and Max.Z of the section box along +BasisZ
        // from the origin side; we set BasisZ opposite the look direction so
        // "LookingNorth" shows the south face with north beyond it).
        XYZ look = direction switch
        {
            SectionDirection.LookingNorth => XYZ.BasisY,
            SectionDirection.LookingSouth => -XYZ.BasisY,
            SectionDirection.LookingEast  => XYZ.BasisX,
            _                             => -XYZ.BasisX,
        };

        XYZ up    = XYZ.BasisZ;
        XYZ zDir  = -look;                    // section BasisZ points back at the viewer
        XYZ right = up.CrossProduct(zDir);    // right-handed: X = Y × Z

        // Extents in section-local axes: width along `right`, height along `up`,
        // depth along the look direction.
        double width = Math.Abs(right.X) > 0.5 ? sizeX : sizeY;
        double depth = Math.Abs(look.X)  > 0.5 ? sizeX : sizeY;

        var t = Transform.Identity;
        t.Origin = center;
        t.BasisX = right;
        t.BasisY = up;
        t.BasisZ = zDir;

        var sectionBox = new BoundingBoxXYZ
        {
            Transform = t,
            Min = new XYZ(-width / 2 - sideMarginFeet,
                          -sizeZ / 2 - sideMarginFeet,
                          -depth / 2 - depthPaddingFeet),
            Max = new XYZ( width / 2 + sideMarginFeet,
                           sizeZ / 2 + sideMarginFeet,
                           depth / 2 + depthPaddingFeet),
        };

        var view = ViewSection.CreateSection(doc, sectionType.Id, sectionBox);
        try   { view.Name = viewName; }
        catch { view.Name = $"{viewName}_{view.Id.Value}"; }

        // Sections go straight onto option sheets — clip annotations too.
        ViewCropUtil.SetAnnotationCropActive(view, true);

        return view;
    }

    public static string DirectionLabel(SectionDirection d) => d switch
    {
        SectionDirection.LookingNorth => "Looking North",
        SectionDirection.LookingSouth => "Looking South",
        SectionDirection.LookingEast  => "Looking East",
        _                             => "Looking West",
    };
}
