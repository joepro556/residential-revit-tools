// =============================================================================
// CTR.App — profile / level combo items (snapshots for the trim dialogs)
// =============================================================================
// Shared by Auto Trim (WallTrimDialog) and Manual Trim (ManualTrimDialog). Both
// records are built inside an API context and hold no live Revit objects
// beyond an ElementId, so a modeless window can bind them freely. Lived in
// CrownMoldingDialog until that dialog was folded into Manual Trim (2026-10-08).
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.UI;

/// <summary>Combo entry: one Profile family type, "Family : Type".</summary>
public sealed record ProfileItem(ElementId Id, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Combo entry: one level (elevation in feet).</summary>
public sealed record LevelItem(ElementId Id, string Name, double Elevation)
{
    public override string ToString() => Name;
}

public static class ProfileCatalog
{
    /// <summary>Every Profile-category family type, sorted. API context only.</summary>
    public static List<ProfileItem> CollectProfiles(Document doc)
        => new FilteredElementCollector(doc)
            .OfCategory(BuiltInCategory.OST_ProfileFamilies)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .OrderBy(s => s.FamilyName, StringComparer.OrdinalIgnoreCase)
            .ThenBy (s => s.Name,       StringComparer.OrdinalIgnoreCase)
            .Select(s => new ProfileItem(s.Id, $"{s.FamilyName} : {s.Name}"))
            .ToList();

    /// <summary>Every level, lowest first. API context only.</summary>
    public static List<LevelItem> CollectLevels(Document doc)
        => new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
            .OrderBy(l => l.Elevation)
            .Select(l => new LevelItem(l.Id, l.Name, l.Elevation))
            .ToList();
}
