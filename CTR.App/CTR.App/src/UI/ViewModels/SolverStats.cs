// =============================================================================
// CTR.App — SolverStats
// =============================================================================
// Read-only metadata card displayed in the Option Solver dialog's bottom-right
// pane. Fields are placeholders today (default "—"); the data sources will be
// wired up later — Model Name / Number from Project Information; Bedrooms /
// Baths computed from the Revit room schedule; Sq. Footage from room areas;
// Build Cost from a costing parameter or external calculator.
//
// Implements INotifyPropertyChanged so future wiring can swap real values in
// without rebinding the UI.
// =============================================================================

namespace CTR.App.UI.ViewModels;

public sealed class SolverStats : ViewModelBase
{
    private const string Placeholder = "—";

    private string _modelName       = Placeholder;
    private string _modelNumber     = Placeholder;
    private string _bedrooms        = Placeholder;
    private string _baths           = Placeholder;
    private string _totalSqFootage  = Placeholder;
    private string _totalBuildCost  = Placeholder;

    public string ModelName       { get => _modelName;      set => Set(ref _modelName, value); }
    public string ModelNumber     { get => _modelNumber;    set => Set(ref _modelNumber, value); }

    /// <summary>Bedroom count.</summary>
    public string Bedrooms        { get => _bedrooms;       set => Set(ref _bedrooms, value); }

    /// <summary>Bath count formatted "Half / Full" (e.g. "1 / 2.5").</summary>
    public string Baths           { get => _baths;          set => Set(ref _baths, value); }

    public string TotalSqFootage  { get => _totalSqFootage; set => Set(ref _totalSqFootage, value); }
    public string TotalBuildCost  { get => _totalBuildCost; set => Set(ref _totalBuildCost, value); }
}
