// =============================================================================
// CTR.Core — Unit Conversion Helpers
// =============================================================================
// Revit's internal unit for length is decimal feet. The CT | Revit JSON document
// stores container dimensions in millimetres for portability. These helpers
// keep the magic factor 304.8 in exactly one place.
// =============================================================================

namespace CTR.Core.Common;

public static class Units
{
    public const double MmPerFoot = 304.8;

    public static double MmToFeet(double mm) => mm / MmPerFoot;
    public static double FeetToMm(double feet) => feet * MmPerFoot;

    public static int FeetToMmInt(double feet) => (int)System.Math.Round(feet * MmPerFoot);
    public static double MmToFeet(int mm) => mm / MmPerFoot;
}
