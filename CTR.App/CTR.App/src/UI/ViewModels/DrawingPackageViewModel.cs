// =============================================================================
// CTR.App — Drawing Package: Root View-Model
// =============================================================================
// Owns the wizard step list, navigation, the planned-sheet collection, the
// per-view placement states (scale + cropped extent, shared by candidate
// cards / layout boxes / crop editor / generation specs), the active-view
// selection, and the summary/stats cards. Mirrors the Option Solver's split:
// the VM is pure UI state and raises events for everything that needs the
// Revit API, which the dialog code-behind services.
//
// SHEETS ARE PERSISTENT OBJECTS (since drag-and-drop landed): selecting a
// view APPENDS it to the last sheet of its discipline with room (per the
// "views/options per sheet" grouping) or opens a new sheet; deselecting
// REMOVES it wherever it sits (empty sheets are dropped); the user may drag
// views between sheets and reorder them freely. Only a grouping change (or
// switching a sheet type off/on) regroups a discipline from scratch — views
// from OTHER disciplines that were dragged onto the regrouped sheets are
// re-placed by their own rules instead of being lost.
// =============================================================================

using System.Collections.ObjectModel;
using System.Windows.Input;
using Autodesk.Revit.DB;
using CTR.App.DrawingPackage;

namespace CTR.App.UI.ViewModels;

public sealed class DrawingPackageViewModel : ViewModelBase
{
    private const string PlanNumberPrefix   = "A1";
    private const string ElevNumberPrefix   = "A2";
    private const string OptionNumberPrefix = "A5";
    private const string MepNumberPrefix    = "M1";

    private readonly List<SheetLayoutViewModel> _planSheets   = new();
    private readonly List<SheetLayoutViewModel> _elevSheets   = new();
    private readonly List<SheetLayoutViewModel> _optionSheets = new();
    private readonly List<SheetLayoutViewModel> _mepSheets    = new();

    // code → (display, ordered views for that option: plan first, then
    // sections). Filled by the code-behind as it creates PKG_ views.
    private readonly Dictionary<string, (string Display, List<(ElementId Id, string Label)> Views)>
        _optionViewMap = new(StringComparer.Ordinal);

    // option view id → option code (for sheet grouping + row highlighting).
    private readonly Dictionary<long, string> _viewOptionCode = new();

    // Per-view placement state, keyed by view id — survives everything.
    private readonly Dictionary<long, ViewPlacementState> _viewStates = new();

    // Sheet order pinned by "Arrange by Number" (sheet key → index).
    private readonly Dictionary<string, int> _pinnedOrder = new(StringComparer.Ordinal);

    private readonly SheetCanvasContext _ctx = new();
    private int _sheetCounter;

    public DrawingPackageViewModel(IReadOnlyList<TitleblockChoice> titleblocks, bool hasOptionData)
    {
        Intro      = new IntroStepViewModel(1);
        Setup      = new SetupStepViewModel(2, titleblocks, hasOptionData);
        PlansStep  = new ViewSelectStepViewModel(3, "Plan Views", SheetDiscipline.Plans, viewsPerSheet: 1);
        ElevStep   = new ViewSelectStepViewModel(4, "Elevation Views", SheetDiscipline.Elevations, viewsPerSheet: 4);
        OptionsStep = new OptionsStepViewModel(5) { IsEnabled = hasOptionData };
        MepStep    = new ViewSelectStepViewModel(6, "Isometric Views", SheetDiscipline.Mep, viewsPerSheet: 1);
        Review     = new ReviewStepViewModel(7, PackageSheets);

        Steps = new ObservableCollection<WizardStepViewModel>
        {
            Intro, Setup, PlansStep, ElevStep, OptionsStep, MepStep, Review,
        };

        Setup.IncludesChanged       += (_, _) => OnIncludesChanged();
        PlansStep.GroupingChanged   += (_, _) => Regroup(SheetDiscipline.Plans);
        ElevStep.GroupingChanged    += (_, _) => Regroup(SheetDiscipline.Elevations);
        OptionsStep.GroupingChanged += (_, _) => Regroup(SheetDiscipline.Options);
        MepStep.GroupingChanged     += (_, _) => Regroup(SheetDiscipline.Mep);

        _selectedStep = Intro;

        BackCommand     = new RelayCommand(GoBack,   () => FindStep(-1) != null);
        NextCommand     = new RelayCommand(GoNext,   () => FindStep(+1) != null);
        GenerateCommand = new RelayCommand(
            () => GenerateRequested?.Invoke(this, EventArgs.Empty),
            () => IsLastStep && PackageSheets.Count > 0);
        CancelCommand   = new RelayCommand(() => CancelRequested?.Invoke(this, EventArgs.Empty));
        SortSheetsCommand = new RelayCommand(SortSheetsByNumber, () => PackageSheets.Count > 1);

        OnIncludesChanged();
    }

    // -------------------------------------------------------------------------
    // Steps & navigation
    // -------------------------------------------------------------------------

    public ObservableCollection<WizardStepViewModel> Steps { get; }

    public IntroStepViewModel       Intro       { get; }
    public SetupStepViewModel       Setup       { get; }
    public ViewSelectStepViewModel  PlansStep   { get; }
    public ViewSelectStepViewModel  ElevStep    { get; }
    public OptionsStepViewModel     OptionsStep { get; }
    public ViewSelectStepViewModel  MepStep     { get; }
    public ReviewStepViewModel      Review      { get; }

    private WizardStepViewModel _selectedStep;
    public WizardStepViewModel? SelectedStep
    {
        get => _selectedStep;
        set
        {
            // Ignore the null the ListBox pushes during refreshes and clicks
            // on disabled rows.
            if (value == null || !value.IsEnabled) { Raise(); return; }
            if (!Set(ref _selectedStep!, value)) return;
            Raise(nameof(IsLastStep));
            Raise(nameof(NextVisible));
            StepEntered?.Invoke(this, value);
            RefreshCurrentStepSheets();
        }
    }

    public bool IsLastStep  => _selectedStep is ReviewStepViewModel;
    public bool NextVisible => !IsLastStep;

    public ICommand BackCommand       { get; }
    public ICommand NextCommand       { get; }
    public ICommand GenerateCommand   { get; }
    public ICommand CancelCommand     { get; }
    public ICommand SortSheetsCommand { get; }

    /// <summary>Raised when navigation lands on a step (code-behind populates lazily).</summary>
    public event EventHandler<WizardStepViewModel>? StepEntered;
    public event EventHandler? GenerateRequested;
    public event EventHandler? CancelRequested;

    /// <summary>Raised when the active (being-modified) view changes; the
    /// code-behind loads its thumbnail into the crop editor. Null = cleared.</summary>
    public event EventHandler<ViewPlacementState?>? ActiveViewChanged;

    private WizardStepViewModel? FindStep(int direction)
    {
        int i = Steps.IndexOf(_selectedStep);
        for (int j = i + direction; j >= 0 && j < Steps.Count; j += direction)
            if (Steps[j].IsEnabled) return Steps[j];
        return null;
    }

    private void GoBack() { if (FindStep(-1) is { } s) SelectedStep = s; }
    private void GoNext() { if (FindStep(+1) is { } s) SelectedStep = s; }

    private void OnIncludesChanged()
    {
        PlansStep.IsEnabled   = Setup.IncludePlans;
        ElevStep.IsEnabled    = Setup.IncludeElevations;
        OptionsStep.IsEnabled = Setup.IncludeOptions && Setup.HasOptionData;
        MepStep.IsEnabled     = Setup.IncludeMep;

        // Sheet size follows the titleblock choice.
        var tb = Setup.SelectedTitleblock;
        _ctx.SheetWidthFt  = tb is { SheetWidthFt:  > 0.1 } ? tb.SheetWidthFt  : 3.0;
        _ctx.SheetHeightFt = tb is { SheetHeightFt: > 0.1 } ? tb.SheetHeightFt : 2.0;
        Raise(nameof(LayoutCanvasWidth));
        Raise(nameof(LayoutCanvasHeight));

        // A discipline switched off loses its sheets; one switched on (with
        // none yet) is built from its current selections. Anything else —
        // e.g. a titleblock change — leaves the sheets alone.
        foreach (var d in new[] { SheetDiscipline.Plans, SheetDiscipline.Elevations, SheetDiscipline.Options, SheetDiscipline.Mep })
        {
            bool included = IsIncluded(d);
            bool hasSheets = SheetsOf(d).Count > 0;
            if (included != hasSheets) Regroup(d);
        }

        RefreshPackageSheets();
        foreach (var s in PackageSheets) s.RefreshGeometry();
    }

    private bool IsIncluded(SheetDiscipline d) => d switch
    {
        SheetDiscipline.Plans      => Setup.IncludePlans,
        SheetDiscipline.Elevations => Setup.IncludeElevations,
        SheetDiscipline.Options    => Setup.IncludeOptions && Setup.HasOptionData,
        SheetDiscipline.Mep        => Setup.IncludeMep,
        _                          => false,
    };

    // -------------------------------------------------------------------------
    // Per-view placement state
    // -------------------------------------------------------------------------

    /// <summary>Common architectural scales for the layout panel's dropdown.</summary>
    public IReadOnlyList<ScaleChoice> ScaleChoices { get; } = new[]
    {
        new ScaleChoice(12,  "1\" = 1'-0\""),
        new ScaleChoice(16,  "3/4\" = 1'-0\""),
        new ScaleChoice(24,  "1/2\" = 1'-0\""),
        new ScaleChoice(32,  "3/8\" = 1'-0\""),
        new ScaleChoice(48,  "1/4\" = 1'-0\""),
        new ScaleChoice(64,  "3/16\" = 1'-0\""),
        new ScaleChoice(96,  "1/8\" = 1'-0\""),
        new ScaleChoice(128, "3/32\" = 1'-0\""),
        new ScaleChoice(192, "1/16\" = 1'-0\""),
    };

    /// <summary>Record a view's measured base extent + current scale (called
    /// by the code-behind when it collects/creates views).</summary>
    public ViewPlacementState RegisterViewState(
        ElementId viewId, string label, double baseWidthFt, double baseHeightFt, int scale)
    {
        if (_viewStates.TryGetValue(viewId.Value, out var existing))
        {
            // Re-registration means the view's crop was just rebuilt (an
            // option view re-created with a new margin) — take the fresh
            // measurement so the layout box matches the real footprint.
            existing.SetBaseExtent(baseWidthFt, baseHeightFt);
            existing.ResetCrop();
            return existing;
        }

        var state = new ViewPlacementState(viewId, label, baseWidthFt, baseHeightFt, scale);
        state.PropertyChanged += (_, _) => RefreshStats();
        _viewStates[viewId.Value] = state;
        return state;
    }

    public ViewPlacementState? TryGetViewState(ElementId viewId) =>
        _viewStates.TryGetValue(viewId.Value, out var s) ? s : null;

    private ViewPlacementState GetOrCreateState(ElementId viewId, string label) =>
        _viewStates.TryGetValue(viewId.Value, out var s)
            ? s
            : RegisterViewState(viewId, label, 40, 30, 96);   // defensive fallback

    // -------------------------------------------------------------------------
    // Active view (three-state click cycle + canvas / list clicks)
    // -------------------------------------------------------------------------

    public CropEditorViewModel CropEditor { get; } = new();

    private ViewPlacementState? _activeViewState;
    /// <summary>The view currently being modified — drives the scale dropdown
    /// and the crop editor. Null when nothing is active.</summary>
    public ViewPlacementState? ActiveViewState
    {
        get => _activeViewState;
        private set
        {
            if (Set(ref _activeViewState, value))
                Raise(nameof(HasActiveView));
        }
    }

    public bool HasActiveView => _activeViewState != null;

    /// <summary>The card click cycle: unselected → selected → active → cleared.</summary>
    public void HandleCandidateClick(ViewCandidateViewModel candidate)
    {
        if (!candidate.IsSelected)
        {
            candidate.IsSelected = true;   // SelectionChanged wiring places it
        }
        else if (!candidate.IsActive)
        {
            ActivateView(candidate.ViewId);
        }
        else
        {
            ClearActiveView();
            candidate.IsSelected = false;  // SelectionChanged wiring removes it
        }
    }

    /// <summary>The option row click cycle: include → active → remove. The
    /// include/remove transitions fire the row's Toggled event, which the
    /// code-behind services (view creation / sheet removal).</summary>
    public void HandleOptionRowClick(OptionRowViewModel row)
    {
        if (!row.IsSelected)
        {
            row.IsSelected = true;
            return;
        }

        if (!row.IsActive)
        {
            if (_optionViewMap.TryGetValue(row.Code, out var entry) && entry.Views.Count > 0)
                ActivateView(entry.Views[0].Id);   // the plan view (always first)
            return;
        }

        ClearActiveView();
        row.IsSelected = false;
    }

    /// <summary>Make a view the active one (exclusive). Also selects the
    /// sheet holding it so the layout canvas shows its box.</summary>
    public void ActivateView(ElementId viewId)
    {
        foreach (var c in AllCandidates())
            c.IsActive = c.ViewId == viewId;

        foreach (var row in OptionsStep.Rows)
            row.IsActive = _optionViewMap.TryGetValue(row.Code, out var entry)
                           && entry.Views.Any(v => v.Id == viewId);

        SheetLayoutViewModel? owningSheet = null;
        foreach (var sheet in PackageSheets)
            foreach (var pv in sheet.PlacedViews)
            {
                pv.IsActive = pv.ViewId == viewId;
                if (pv.IsActive) owningSheet = sheet;
            }

        if (owningSheet != null) SelectedSheet = owningSheet;

        ActiveViewState = TryGetViewState(viewId);
        ActiveViewChanged?.Invoke(this, ActiveViewState);
    }

    public void ClearActiveView()
    {
        foreach (var c in AllCandidates()) c.IsActive = false;
        foreach (var row in OptionsStep.Rows) row.IsActive = false;
        foreach (var sheet in PackageSheets)
            foreach (var pv in sheet.PlacedViews)
                pv.IsActive = false;

        ActiveViewState = null;
        ActiveViewChanged?.Invoke(this, null);
    }

    private IEnumerable<ViewCandidateViewModel> AllCandidates() =>
        PlansStep.Candidates.Concat(ElevStep.Candidates).Concat(MepStep.Candidates);

    // -------------------------------------------------------------------------
    // Sheet bookkeeping
    // -------------------------------------------------------------------------

    /// <summary>All planned sheets, in package order.</summary>
    public ObservableCollection<SheetLayoutViewModel> PackageSheets { get; } = new();

    /// <summary>Sheets belonging to the currently visible step (the layout
    /// panel's sheet dropdown). On Review this is every sheet.</summary>
    public ObservableCollection<SheetLayoutViewModel> CurrentStepSheets { get; } = new();

    private SheetLayoutViewModel? _selectedSheet;
    public SheetLayoutViewModel? SelectedSheet
    {
        get => _selectedSheet;
        set => Set(ref _selectedSheet, value);
    }

    private bool _isLayoutExpanded;
    public bool IsLayoutExpanded
    {
        get => _isLayoutExpanded;
        set => Set(ref _isLayoutExpanded, value);
    }

    // Canvas dimensions for the XAML (aspect follows the titleblock).
    public double LayoutCanvasWidth  => SheetCanvasContext.CanvasWidth;
    public double LayoutCanvasHeight => _ctx.CanvasHeight;

    private List<SheetLayoutViewModel> SheetsOf(SheetDiscipline d) => d switch
    {
        SheetDiscipline.Plans      => _planSheets,
        SheetDiscipline.Elevations => _elevSheets,
        SheetDiscipline.Mep        => _mepSheets,
        _                          => _optionSheets,
    };

    private static string PrefixOf(SheetDiscipline d) => d switch
    {
        SheetDiscipline.Plans      => PlanNumberPrefix,
        SheetDiscipline.Elevations => ElevNumberPrefix,
        SheetDiscipline.Mep        => MepNumberPrefix,
        _                          => OptionNumberPrefix,
    };

    private ViewSelectStepViewModel StepOf(SheetDiscipline d) => d switch
    {
        SheetDiscipline.Plans      => PlansStep,
        SheetDiscipline.Elevations => ElevStep,
        _                          => MepStep,
    };

    private IEnumerable<SheetLayoutViewModel> AllSheets() =>
        _planSheets.Concat(_elevSheets).Concat(_optionSheets).Concat(_mepSheets);

    private SheetLayoutViewModel NewSheet(SheetDiscipline d, string name)
    {
        var list = SheetsOf(d);
        string prefix = PrefixOf(d);
        int next = list.Select(s => NumberIndex(s.Number, prefix)).DefaultIfEmpty(0).Max() + 1;

        var sheet = new SheetLayoutViewModel($"{d}-{++_sheetCounter}", d, _ctx)
        {
            Number = $"{prefix}{next:00}",
            Name   = name,
        };
        list.Add(sheet);
        return sheet;
    }

    /// <summary>"A103" with prefix "A1" → 3; anything else → 0.</summary>
    private static int NumberIndex(string number, string prefix) =>
        number.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && int.TryParse(number.AsSpan(prefix.Length), out int v)
            ? v : 0;

    private void DropSheet(SheetLayoutViewModel sheet)
    {
        SheetsOf(sheet.Discipline).Remove(sheet);
        _pinnedOrder.Remove(sheet.Key);
    }

    private bool IsPlaced(ElementId viewId) =>
        AllSheets().Any(s => s.PlacedViews.Any(pv => pv.ViewId == viewId));

    public SheetLayoutViewModel? FindSheetContaining(PlacedViewViewModel pv) =>
        AllSheets().FirstOrDefault(s => s.PlacedViews.Contains(pv));

    private void RemoveViewEverywhere(ElementId viewId)
    {
        foreach (var sheet in AllSheets().ToList())
        {
            var pv = sheet.PlacedViews.FirstOrDefault(p => p.ViewId == viewId);
            if (pv == null) continue;
            sheet.RemovePlaced(pv);
            if (sheet.PlacedViews.Count == 0) DropSheet(sheet);
        }
    }

    private SheetDiscipline DisciplineOf(ElementId viewId)
    {
        if (_viewOptionCode.ContainsKey(viewId.Value)) return SheetDiscipline.Options;
        if (ElevStep.Candidates.Any(c => c.ViewId == viewId)) return SheetDiscipline.Elevations;
        if (MepStep.Candidates.Any(c => c.ViewId == viewId))  return SheetDiscipline.Mep;
        return SheetDiscipline.Plans;
    }

    // -------------------------------------------------------------------------
    // Default placement rules
    // -------------------------------------------------------------------------

    /// <summary>Plans/elevations: last sheet of the discipline with room per
    /// "views per sheet", else a new sheet.</summary>
    private void PlaceByGrouping(SheetDiscipline d, ViewPlacementState state)
    {
        var step = StepOf(d);
        int per  = Math.Max(1, step.ViewsPerSheet);
        var list = SheetsOf(d);

        var target = list.LastOrDefault(s => s.PlacedViews.Count < per);
        if (target == null)
        {
            string name = per == 1
                ? state.Label.ToUpperInvariant()
                : $"{step.Title.ToUpperInvariant()} {list.Count + 1}";
            target = NewSheet(d, name);
        }
        target.AddView(state);
    }

    /// <summary>Options: alongside the option's other views if any are
    /// placed, else the last options sheet with room per "options per
    /// sheet", else a new sheet.</summary>
    private void PlaceOptionView(string code, ViewPlacementState state)
    {
        var host = AllSheets().FirstOrDefault(s => s.PlacedViews.Any(pv =>
            _viewOptionCode.TryGetValue(pv.ViewId.Value, out var c) && c == code));

        if (host == null)
        {
            int per = OptionsStep.OptionsPerSheet;   // 0 = unlimited
            host = _optionSheets.LastOrDefault(s => per <= 0 || OptionCountOnSheet(s) < per);
            if (host == null)
            {
                string display = _optionViewMap.TryGetValue(code, out var e) ? e.Display : code;
                host = NewSheet(SheetDiscipline.Options, per == 1
                    ? $"OPTION — {display.ToUpperInvariant()}"
                    : $"OPTIONS {_optionSheets.Count + 1}");
            }
        }
        host.AddView(state);
    }

    private int OptionCountOnSheet(SheetLayoutViewModel sheet) =>
        sheet.PlacedViews
            .Select(pv => _viewOptionCode.TryGetValue(pv.ViewId.Value, out var c) ? c : null)
            .Where(c => c != null)
            .Distinct()
            .Count();

    private void PlaceByOwnDiscipline(ViewPlacementState state)
    {
        var d = DisciplineOf(state.ViewId);
        if (!IsIncluded(d)) return;

        if (d == SheetDiscipline.Options)
        {
            if (_viewOptionCode.TryGetValue(state.ViewId.Value, out var code))
                PlaceOptionView(code, state);
        }
        else
        {
            PlaceByGrouping(d, state);
        }
    }

    /// <summary>
    /// Rebuild one discipline's sheets from its selections (grouping changed,
    /// or the sheet type was switched off/on). Views of OTHER disciplines
    /// that had been dragged onto these sheets are re-placed by their own
    /// rules rather than lost.
    /// </summary>
    private void Regroup(SheetDiscipline d)
    {
        var list = SheetsOf(d);
        var foreign = list.SelectMany(s => s.PlacedViews)
            .Where(pv => DisciplineOf(pv.ViewId) != d)
            .Select(pv => pv.State)
            .ToList();

        foreach (var s in list) _pinnedOrder.Remove(s.Key);
        list.Clear();

        if (IsIncluded(d))
        {
            if (d == SheetDiscipline.Options)
            {
                foreach (var (code, entry) in _optionViewMap.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    foreach (var (id, label) in entry.Views)
                        if (!IsPlaced(id)) PlaceOptionView(code, GetOrCreateState(id, label));
            }
            else
            {
                foreach (var c in StepOf(d).Selected)
                    if (!IsPlaced(c.ViewId)) PlaceByGrouping(d, GetOrCreateState(c.ViewId, c.Name));
            }
        }

        foreach (var st in foreign)
            if (!IsPlaced(st.ViewId)) PlaceByOwnDiscipline(st);

        RefreshPackageSheets();
    }

    // -------------------------------------------------------------------------
    // Selection → placement
    // -------------------------------------------------------------------------

    /// <summary>Hook a view candidate into placement (called by the
    /// code-behind after it populates a view-selection step).</summary>
    public void WireCandidate(ViewCandidateViewModel candidate, SheetDiscipline discipline)
    {
        candidate.SelectionChanged += (_, _) => OnCandidateSelectionChanged(candidate);
    }

    private void OnCandidateSelectionChanged(ViewCandidateViewModel c)
    {
        if (c.IsSelected)
        {
            if (IsIncluded(c.Discipline) && !IsPlaced(c.ViewId))
                PlaceByGrouping(c.Discipline, GetOrCreateState(c.ViewId, c.Name));
        }
        else
        {
            RemoveViewEverywhere(c.ViewId);
        }
        RefreshPackageSheets();
    }

    /// <summary>
    /// Replace the recorded views for one option (empty list removes it).
    /// Newly listed views are placed (plan first, then sections, kept with
    /// the option's other views); views no longer listed are removed. Called
    /// by the code-behind whenever it creates/deletes PKG_ views for a row.
    /// </summary>
    public void SetOptionViews(string code, string display, IReadOnlyList<(ElementId Id, string Label)>? views)
    {
        var newViews = views?.ToList() ?? new List<(ElementId Id, string Label)>();
        var oldIds = _optionViewMap.TryGetValue(code, out var old)
            ? old.Views.Select(v => v.Id).ToHashSet()
            : new HashSet<ElementId>();
        var newIds = newViews.Select(v => v.Id).ToHashSet();

        foreach (var id in oldIds.Where(id => !newIds.Contains(id)))
        {
            RemoveViewEverywhere(id);
            _viewOptionCode.Remove(id.Value);
        }

        if (newViews.Count == 0) _optionViewMap.Remove(code);
        else                     _optionViewMap[code] = (display, newViews);

        foreach (var (id, label) in newViews)
        {
            _viewOptionCode[id.Value] = code;
            if (IsIncluded(SheetDiscipline.Options) && !IsPlaced(id))
                PlaceOptionView(code, GetOrCreateState(id, label));
        }

        RefreshPackageSheets();
    }

    // -------------------------------------------------------------------------
    // Manual rearrangement (Package Sheets drag & drop)
    // -------------------------------------------------------------------------

    /// <summary>Move a placed view to <paramref name="target"/> at
    /// <paramref name="index"/> (reorder when it's the same sheet). A sheet
    /// left empty is dropped. Positions on the canvas are kept.</summary>
    public void MoveView(PlacedViewViewModel pv, SheetLayoutViewModel target, int index)
    {
        var source = FindSheetContaining(pv);
        if (source == null) return;

        if (ReferenceEquals(source, target))
        {
            int oldIndex = source.PlacedViews.IndexOf(pv);
            if (index > oldIndex) index--;
            index = Math.Clamp(index, 0, source.PlacedViews.Count - 1);
            if (index != oldIndex) source.PlacedViews.Move(oldIndex, index);
            source.RaiseViewCount();
            return;
        }

        source.RemovePlaced(pv);
        target.InsertPlaced(index, pv);
        if (source.PlacedViews.Count == 0) DropSheet(source);

        RefreshPackageSheets();
        SelectedSheet = target;
    }

    // -------------------------------------------------------------------------
    // Package list refresh
    // -------------------------------------------------------------------------

    private void RefreshPackageSheets()
    {
        PackageSheets.Clear();

        IEnumerable<SheetLayoutViewModel> ordered = AllSheets();

        if (_pinnedOrder.Count > 0)
        {
            ordered = ordered
                .Select((s, i) => (Sheet: s, Fallback: i))
                .OrderBy(x => _pinnedOrder.TryGetValue(x.Sheet.Key, out int idx) ? idx : int.MaxValue)
                .ThenBy(x => x.Fallback)
                .Select(x => x.Sheet);
        }

        foreach (var s in ordered) PackageSheets.Add(s);

        // Re-apply the active highlight, and clear the active view entirely
        // if it no longer appears anywhere.
        bool activeStillPlaced = false;
        foreach (var sheet in PackageSheets)
            foreach (var pv in sheet.PlacedViews)
            {
                pv.IsActive = _activeViewState != null && pv.ViewId == _activeViewState.ViewId;
                activeStillPlaced |= pv.IsActive;
            }
        if (_activeViewState != null && !activeStillPlaced)
            ClearActiveView();

        RefreshCurrentStepSheets();
        RefreshStats();
    }

    private void RefreshCurrentStepSheets()
    {
        // Clear() makes the bound ComboBox push null into SelectedSheet before
        // the list is refilled — remember the selection up front.
        var keep = SelectedSheet;

        CurrentStepSheets.Clear();
        IEnumerable<SheetLayoutViewModel> source = _selectedStep switch
        {
            ViewSelectStepViewModel v => PackageSheets.Where(s => s.Discipline == v.Discipline),
            OptionsStepViewModel      => PackageSheets.Where(s => s.Discipline == SheetDiscipline.Options),
            _                         => PackageSheets,
        };
        foreach (var s in source) CurrentStepSheets.Add(s);

        SelectedSheet = keep != null && CurrentStepSheets.Contains(keep)
            ? keep
            : CurrentStepSheets.FirstOrDefault();
    }

    /// <summary>"Arrange by Number" on Review: reorder the package by the
    /// user-entered sheet numbers (natural order, so A9 precedes A10) and pin
    /// that order across rebuilds.</summary>
    private void SortSheetsByNumber()
    {
        var sorted = PackageSheets
            .OrderBy(s => s.Number, NaturalStringComparer.Instance)
            .ToList();

        _pinnedOrder.Clear();
        for (int i = 0; i < sorted.Count; i++)
            _pinnedOrder[sorted[i].Key] = i;

        RefreshPackageSheets();
    }

    // -------------------------------------------------------------------------
    // Long-operation progress (footer bar)
    // -------------------------------------------------------------------------

    private bool _progressVisible;
    public bool ProgressVisible { get => _progressVisible; private set => Set(ref _progressVisible, value); }

    private string _progressText = string.Empty;
    public string ProgressText { get => _progressText; private set => Set(ref _progressText, value); }

    private double _progressValue;
    public double ProgressValue { get => _progressValue; private set => Set(ref _progressValue, value); }

    private double _progressMax = 1;
    public double ProgressMax { get => _progressMax; private set => Set(ref _progressMax, value); }

    public void SetProgress(string text, double value, double max)
    {
        ProgressMax     = Math.Max(1, max);
        ProgressValue   = Math.Clamp(value, 0, ProgressMax);
        ProgressText    = text;
        ProgressVisible = true;
    }

    public void ClearProgress()
    {
        ProgressVisible = false;
        ProgressText    = string.Empty;
        ProgressValue   = 0;
    }

    // -------------------------------------------------------------------------
    // Stats
    // -------------------------------------------------------------------------

    public DrawingPackageStats Stats { get; } = new();

    private void RefreshStats()
    {
        Stats.TitleblockName  = Setup.SelectedTitleblock?.Name ?? "—";
        Stats.PlanSheets      = _planSheets.Count;
        Stats.ElevationSheets = _elevSheets.Count;
        Stats.OptionSheets    = _optionSheets.Count;
        Stats.MepSheets       = _mepSheets.Count;
        Stats.TotalSheets     = PackageSheets.Count;
        Stats.TotalViews      = PackageSheets.Sum(s => s.PlacedViews.Count);
    }

    // -------------------------------------------------------------------------
    // Generation support
    // -------------------------------------------------------------------------

    public List<SheetSpec> BuildSpecs() => PackageSheets.Select(s => s.ToSpec()).ToList();

    public ElementId SelectedTitleblockId =>
        Setup.SelectedTitleblock?.Id ?? ElementId.InvalidElementId;

    /// <summary>Option codes that currently contribute sheets (used to decide
    /// which wizard-created views to keep at generation time). Empty when the
    /// Options sheet type is switched off, so its views get pruned too.</summary>
    public IReadOnlyCollection<string> ActiveOptionCodes =>
        Setup.IncludeOptions && Setup.HasOptionData
            ? _optionViewMap.Keys
            : Array.Empty<string>();
}

/// <summary>Alphanumeric comparison that orders embedded digit runs by value
/// (A2 &lt; A10), case-insensitive elsewhere.</summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x == null) return -1;
        if (y == null) return 1;

        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;
                string nx = x[si..i].TrimStart('0'), ny = y[sj..j].TrimStart('0');
                int c = nx.Length != ny.Length
                    ? nx.Length.CompareTo(ny.Length)
                    : string.CompareOrdinal(nx, ny);
                if (c != 0) return c;
            }
            else
            {
                int c = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                if (c != 0) return c;
                i++; j++;
            }
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}
