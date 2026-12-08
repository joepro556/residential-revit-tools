// =============================================================================
// CTR.App — Shared "always overwrite" IFamilyLoadOptions
// =============================================================================
// LoadFamily policy that always reloads the family and overwrites parameter
// values, keeping FamilySource.Family for shared families. Consolidated
// 2026-07-29 from four byte-identical private copies (FontMatchCommand,
// PipeSystemsCommand, FamilySwapDialog, FamilyOperationHandler).
//
// NOT the same as Cad2Revit's SilentFamilyLoadOptions, which deliberately
// differs on the shared-family overwrite flag.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.UI;

internal sealed class OverwriteFamilyLoadOptions : IFamilyLoadOptions
{
    public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
    {
        overwriteParameterValues = true;
        return true;
    }

    public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse,
                                    out FamilySource source,
                                    out bool overwriteParameterValues)
    {
        source = FamilySource.Family;
        overwriteParameterValues = true;
        return true;
    }
}
