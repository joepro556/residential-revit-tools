// =============================================================================
// CTR.App — Drawing Package: Wizard Step View-Models
// =============================================================================
// One view-model per wizard page, all deriving from WizardStepViewModel so
// the sidebar can list them like the Option Solver lists categories. Step
// content is rendered by per-type DataTemplates in DrawingPackageDialog.xaml.
//
// The step VMs are pure UI state. Anything that needs the Revit API (view
// collection, thumbnail export, option-view creation) is raised as an event
// on the root DrawingPackageViewModel and handled by the dialog code-behind,
// mirroring the Option Solver's VM/code-behind split.
// =============================================================================

using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using CTR.App.DrawingPackage;

namespace CTR.App.UI.ViewModels;

// -----------------------------------------------------------------------------
// Base
// -----------------------------------------------------------------------------

public abstract class WizardStepViewModel : ViewModelBase
{
    protected WizardStepViewModel(int index, string title)
    {
        Index = index;
        Title = title;
    }

    public int    Index { get; }
    public string Title { get; }
    public string SidebarLabel => $"{Index}.  {Title}";

    private bool _isEnabled = true;
    /// <summary>Steps for unchecked sheet types gray out and Next skips them.</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set => Set(ref _isEnabled, value);
    }

    /// <summary>Set by the code-behind after lazy population on first entry.</summary>
    public bool IsPopulated { get; set; }
}

// -----------------------------------------------------------------------------
// Step 1 — Introduction
// -----------------------------------------------------------------------------

public sealed class IntroStepViewModel : WizardStepViewModel
{
    public IntroStepViewModel(int index) : base(index, "Introduction") { }
}

// -----------------------------------------------------------------------------
// Step 2 — Package Setup (sheet types + titleblock)
// -----------------------------------------------------------------------------

/// <summary>SheetWidthFt/SheetHeightFt come from the titleblock type's
/// SHEET_WIDTH / SHEET_HEIGHT parameters (fallback: ARCH D 36"×24") and
/// drive the layout canvas aspect + box sizing.</summary>
public sealed record TitleblockChoice(string Name, ElementId Id, double SheetWidthFt, double SheetHeightFt)
{
    public override string ToString() => Name;
}

public sealed class SetupStepViewModel : WizardStepViewModel
{
    public SetupStepViewModel(int index, IReadOnlyList<TitleblockChoice> titleblocks, bool hasOptionData)
        : base(index, "Package Setup")
    {
        Titleblocks = titleblocks;
        HasOptionData = hasOptionData;
        _selectedTitleblock = titleblocks.FirstOrDefault(t => t.Id != ElementId.InvalidElementId)
                              ?? titleblocks.FirstOrDefault();
        _includeOptions = hasOptionData;
    }

    public IReadOnlyList<TitleblockChoice> Titleblocks { get; }

    /// <summary>False when the model has no CT | Revit container data — the
    /// Options checkbox and step are disabled with an explanatory hint.</summary>
    public bool HasOptionData { get; }

    private TitleblockChoice? _selectedTitleblock;
    public TitleblockChoice? SelectedTitleblock
    {
        get => _selectedTitleblock;
        set { if (Set(ref _selectedTitleblock, value)) IncludesChanged?.Invoke(this, EventArgs.Empty); }
    }

    private bool _includePlans = true;
    public bool IncludePlans
    {
        get => _includePlans;
        set { if (Set(ref _includePlans, value)) IncludesChanged?.Invoke(this, EventArgs.Empty); }
    }

    private bool _includeElevations = true;
    public bool IncludeElevations
    {
        get => _includeElevations;
        set { if (Set(ref _includeElevations, value)) IncludesChanged?.Invoke(this, EventArgs.Empty); }
    }

    private bool _includeOptions;
    public bool IncludeOptions
    {
        get => _includeOptions;
        set { if (Set(ref _includeOptions, value)) IncludesChanged?.Invoke(this, EventArgs.Empty); }
    }

    private bool _includeMep;
    /// <summary>MEP sheets: isometric / 3D views placed on their own sheets.</summary>
    public bool IncludeMep
    {
        get => _includeMep;
        set { if (Set(ref _includeMep, value)) IncludesChanged?.Invoke(this, EventArgs.Empty); }
    }

    /// <summary>Raised whenever a checkbox or the titleblock changes so the
    /// root can re-enable steps and refresh the stats card.</summary>
    public event EventHandler? IncludesChanged;
}

// -----------------------------------------------------------------------------
// Steps 3 & 4 — View selection (plans / elevations)
// -----------------------------------------------------------------------------

/// <summary>
/// One selectable view with a thumbnail preview. Selection is a three-state
/// click cycle on the card itself (no checkbox): unselected → selected
/// (included in the package, highlighted) → active (also the view being
/// modified — darker border, shown in the crop editor / scale dropdown;
/// exclusive across all candidates) → unselected again.
/// </summary>
public sealed class ViewCandidateViewModel : ViewModelBase
{
    public ViewCandidateViewModel(ElementId viewId, string name, string typeLabel, SheetDiscipline discipline)
    {
        ViewId = viewId;
        Name = name;
        TypeLabel = typeLabel;
        Discipline = discipline;
    }

    public ElementId ViewId { get; }
    public string Name { get; }
    public string TypeLabel { get; }
    public SheetDiscipline Discipline { get; }

    private bool _isSelected;
    /// <summary>Included in the package (first click).</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set { if (Set(ref _isSelected, value)) SelectionChanged?.Invoke(this, EventArgs.Empty); }
    }

    private bool _isActive;
    /// <summary>The single view currently being modified (second click).</summary>
    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    public event EventHandler? SelectionChanged;

    private ImageSource? _thumbnail;
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        private set => Set(ref _thumbnail, value);
    }

    public bool HasThumbnail => _thumbnail != null;

    /// <summary>Load a PNG from disk without locking the file.</summary>
    public void SetThumbnailPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Thumbnail = null;
        }
        else
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption   = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                bmp.UriSource     = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                Thumbnail = bmp;
            }
            catch
            {
                Thumbnail = null;
            }
        }
        Raise(nameof(HasThumbnail));
    }
}

public sealed class ViewSelectStepViewModel : WizardStepViewModel
{
    public ViewSelectStepViewModel(int index, string title, SheetDiscipline discipline, int viewsPerSheet)
        : base(index, title)
    {
        Discipline = discipline;
        _viewsPerSheet = viewsPerSheet;
    }

    public SheetDiscipline Discipline { get; }

    public ObservableCollection<ViewCandidateViewModel> Candidates { get; } = new();

    public IReadOnlyList<int> ViewsPerSheetChoices { get; } = new[] { 1, 2, 4, 6 };

    private int _viewsPerSheet;
    /// <summary>How many selected views are grouped onto each generated sheet.</summary>
    public int ViewsPerSheet
    {
        get => _viewsPerSheet;
        set { if (Set(ref _viewsPerSheet, value)) GroupingChanged?.Invoke(this, EventArgs.Empty); }
    }

    public event EventHandler? GroupingChanged;

    private string _statusText = string.Empty;
    public string StatusText
    {
        get => _statusText;
        set => Set(ref _statusText, value);
    }

    public IEnumerable<ViewCandidateViewModel> Selected => Candidates.Where(c => c.IsSelected);
}

// -----------------------------------------------------------------------------
// Step 5 — Option views
// -----------------------------------------------------------------------------

/// <summary>A labelled integer for grouping dropdowns (0 = "All").</summary>
public sealed record CountChoice(int Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// One option value (container) row. Same three-state click cycle as the
/// view cards: first click includes it (creates the cropped "PKG_" plan view
/// plus core context and adds it to a sheet), second makes its plan view the
/// active one (crop editor / scale), third removes it. Add Section opens the
/// sub-dialog for extra views on top of the plan.
/// </summary>
public sealed class OptionRowViewModel : ViewModelBase
{
    public OptionRowViewModel(string code, string display)
    {
        Code = code;
        Display = display;
        AddSectionCommand = new RelayCommand(RequestSection, () => IsSelected);
    }

    /// <summary>Ask the code-behind for a section view of this option.</summary>
    public void RequestSection() => SectionRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Container value code, e.g. "str-grg-config__2-car-garage".</summary>
    public string Code { get; }
    public string Display { get; }

    private bool _isSelected;
    private bool _suppressToggle;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!Set(ref _isSelected, value)) return;
            Raise(nameof(SectionSummary));
            if (!_suppressToggle) Toggled?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Revert the selection without re-firing Toggled (creation failed).</summary>
    public void SetSelectedSilently(bool value)
    {
        _suppressToggle = true;
        try { IsSelected = value; }
        finally { _suppressToggle = false; }
    }

    private bool _isActive;
    /// <summary>One of this option's views is the active (being-modified) view.</summary>
    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    public event EventHandler? Toggled;
    public event EventHandler? SectionRequested;

    public ICommand AddSectionCommand { get; }

    /// <summary>Names of section views generated for this option.</summary>
    public ObservableCollection<string> SectionNames { get; } = new();

    public string SectionSummary => SectionNames.Count == 0
        ? string.Empty
        : $"{SectionNames.Count} section{(SectionNames.Count == 1 ? "" : "s")}";

    public void RefreshSectionSummary() => Raise(nameof(SectionSummary));

    private ImageSource? _thumbnail;
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        private set => Set(ref _thumbnail, value);
    }

    public void SetThumbnailPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) { Thumbnail = null; return; }
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption   = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource     = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            Thumbnail = bmp;
        }
        catch { Thumbnail = null; }
    }
}

public sealed class OptionsStepViewModel : WizardStepViewModel
{
    public OptionsStepViewModel(int index) : base(index, "Option Views")
    {
        AddSectionCommand = new RelayCommand(
            () => ActiveRow?.RequestSection(),
            () => ActiveRow != null);
    }

    public ObservableCollection<OptionRowViewModel> Rows { get; } = new();

    /// <summary>The option currently in the "active" (second-click) state.</summary>
    public OptionRowViewModel? ActiveRow => Rows.FirstOrDefault(r => r.IsActive);

    /// <summary>Header button: generate a section of the active option.</summary>
    public ICommand AddSectionCommand { get; }

    public IReadOnlyList<CountChoice> OptionsPerSheetChoices { get; } = new[]
    {
        new CountChoice(1, "1"),
        new CountChoice(2, "2"),
        new CountChoice(3, "3"),
        new CountChoice(4, "4"),
        new CountChoice(6, "6"),
        new CountChoice(8, "8"),
        new CountChoice(0, "All"),
    };

    private int _optionsPerSheet = 4;
    /// <summary>How many options (each = plan + its sections) share one
    /// sheet. 0 = everything on a single sheet.</summary>
    public int OptionsPerSheet
    {
        get => _optionsPerSheet;
        set { if (Set(ref _optionsPerSheet, value)) GroupingChanged?.Invoke(this, EventArgs.Empty); }
    }

    public event EventHandler? GroupingChanged;

    private bool _includeContext = true;
    /// <summary>Copy halftoned Core surroundings next to each option so its
    /// view has real context. Applies to views created after the change.</summary>
    public bool IncludeContext
    {
        get => _includeContext;
        set => Set(ref _includeContext, value);
    }

    private string _contextMarginText = "10";
    public string ContextMarginText
    {
        get => _contextMarginText;
        set => Set(ref _contextMarginText, value);
    }

    public double ContextMarginFeet =>
        double.TryParse(ContextMarginText, out double v) && v >= 0 && v <= 200 ? v : 10.0;

    private string _statusText = string.Empty;
    public string StatusText
    {
        get => _statusText;
        set => Set(ref _statusText, value);
    }
}

// -----------------------------------------------------------------------------
// Step 6 — Review
// -----------------------------------------------------------------------------

public sealed class ReviewStepViewModel : WizardStepViewModel
{
    public ReviewStepViewModel(int index, ObservableCollection<SheetLayoutViewModel> packageSheets)
        : base(index, "Review & Generate")
    {
        PackageSheets = packageSheets;
    }

    /// <summary>The root VM's live planned-sheet list (shared reference).</summary>
    public ObservableCollection<SheetLayoutViewModel> PackageSheets { get; }
}

// -----------------------------------------------------------------------------
// Stats card (bottom-right)
// -----------------------------------------------------------------------------

public sealed class DrawingPackageStats : ViewModelBase
{
    private int _mepSheets;
    public int MepSheets { get => _mepSheets; set => Set(ref _mepSheets, value); }

    private string _modelName = "—";
    public string ModelName { get => _modelName; set => Set(ref _modelName, value); }

    private string _modelNumber = "—";
    public string ModelNumber { get => _modelNumber; set => Set(ref _modelNumber, value); }

    private string _titleblockName = "—";
    public string TitleblockName { get => _titleblockName; set => Set(ref _titleblockName, value); }

    private int _planSheets;
    public int PlanSheets { get => _planSheets; set => Set(ref _planSheets, value); }

    private int _elevationSheets;
    public int ElevationSheets { get => _elevationSheets; set => Set(ref _elevationSheets, value); }

    private int _optionSheets;
    public int OptionSheets { get => _optionSheets; set => Set(ref _optionSheets, value); }

    private int _totalSheets;
    public int TotalSheets { get => _totalSheets; set => Set(ref _totalSheets, value); }

    private int _totalViews;
    public int TotalViews { get => _totalViews; set => Set(ref _totalViews, value); }
}
