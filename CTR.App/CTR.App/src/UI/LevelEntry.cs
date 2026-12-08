// =============================================================================
// CTR.App — Level Entry (Level Manager dialog state)
// =============================================================================
// Mutable per-level state used by LevelManagerDialog. Mirrors LevelEntry in
// the Python original: each row in the sidebar binds to one of these. The
// Level reference is null when the row represents a not-yet-created level
// (entry typed in the UI but not committed to the model yet).
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.UI;

public sealed class LevelEntry
{
    public Level?      Level    { get; set; }
    public ElementId?  LevelId  { get; set; }

    public string  Name           { get; set; } = string.Empty;
    public double  Elevation      { get; set; }     // Revit feet
    public double  TopOffset      { get; set; } = 7.667;
    public double  CutOffset      { get; set; } = 4.0;
    public double  BottomOffset   { get; set; }

    /// <summary>True if a non-template ViewPlan already targets this level.</summary>
    public bool    HasView        { get; set; }

    /// <summary>Per-level toggle: create a plan view for this level on Apply.</summary>
    public bool    GenerateView   { get; set; }

    /// <summary>True once the user edited any view-range offset. Suppresses
    /// unnecessary writes for levels the user only renamed or moved.</summary>
    public bool    ViewRangeDirty { get; set; }

    public bool IsNew => Level == null;

    /// <summary>Empty entry — used for "Add Level" rows.</summary>
    public LevelEntry() { }

    /// <summary>Populate from an existing Revit Level. View-range offsets are
    /// only filled when an associated ViewPlan is found; otherwise the defaults
    /// (7.667 / 4.0 / 0.0) stand.</summary>
    public LevelEntry(Level level)
    {
        Level     = level;
        LevelId   = level.Id;
        Name      = level.Name;
        Elevation = level.Elevation;
    }
}
