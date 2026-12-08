// =============================================================================
// CTR.Core — Container Geometry Extensions
// =============================================================================
// Shared geometric helpers over ContainerData. Containers are stored in mm
// (for portability across machines and Revit's unit settings) but every
// Revit API call needs feet, so these extensions handle the conversion in
// one place.
//
// Used by every Container-aware tool: GenerateContainers, ContainerBoxes,
// AssignAll, AssignOption, OptionSolver, etc.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Schema;
using Units = CTR.Core.Common.Units;

namespace CTR.Core.Containers;

public static class ContainerExtensions
{
    // -------------------------------------------------------------------------
    // Single-coordinate accessors (mm → feet)
    // -------------------------------------------------------------------------

    public static double CenterXFeet(this ContainerData c) => Units.MmToFeet(c.X);
    public static double CenterYFeet(this ContainerData c) => Units.MmToFeet(c.Y);
    public static double WidthFeet (this ContainerData c) => Units.MmToFeet(c.Width);
    public static double HeightFeet(this ContainerData c) => Units.MmToFeet(c.Height);

    public static double HalfWidthFeet (this ContainerData c) => c.WidthFeet()  / 2.0;
    public static double HalfHeightFeet(this ContainerData c) => c.HeightFeet() / 2.0;

    // -------------------------------------------------------------------------
    // Bounds and points (in feet)
    // -------------------------------------------------------------------------

    /// <summary>Center point at Z=0 in Revit feet.</summary>
    public static XYZ CenterPoint(this ContainerData c)
        => new(c.CenterXFeet(), c.CenterYFeet(), 0);

    /// <summary>Bottom-left corner at Z=0 in Revit feet.</summary>
    public static XYZ MinPoint(this ContainerData c)
        => new(c.CenterXFeet() - c.HalfWidthFeet(),
               c.CenterYFeet() - c.HalfHeightFeet(),
               0);

    /// <summary>Axis-aligned bounding rectangle in feet.</summary>
    public static (double MinX, double MinY, double MaxX, double MaxY) BoundsFeet(this ContainerData c)
    {
        double cx = c.CenterXFeet(), cy = c.CenterYFeet();
        double hw = c.HalfWidthFeet(), hh = c.HalfHeightFeet();
        return (cx - hw, cy - hh, cx + hw, cy + hh);
    }

    /// <summary>True if the container is the reserved Core container.</summary>
    public static bool IsCore(this ContainerData c)
        => c.OptionCode == ContainerNames.CoreCode;
}
