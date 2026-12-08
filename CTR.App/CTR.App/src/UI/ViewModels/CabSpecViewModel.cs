// =============================================================================
// CTR.App — CabSpec wizard view-model
// =============================================================================
// TYPE → STYLE → SIZE → OVERRIDES → REVIEW → GENERATE. Holds the choices,
// validates each step (NEXT stays off until the step is complete, and a tab
// can only be opened once every step before it is), builds the
// CabSpecRequest / GenerationPlan, and checks the plan against the master's
// real parameters (read through the delegate the command passes in, so this
// class never opens a document itself). Lengths typed by the user go through
// LengthText: a bare number is inches.
// =============================================================================

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using Autodesk.Revit.DB;
using CTR.App.CabSpec;
using CTR.App.Trim;

namespace CTR.App.UI.ViewModels;

public enum CabSpecStep { Type, Style, Size, Overrides, Review, Generate }

public sealed class CabSpecStepVm : ViewModelBase
{
    public CabSpecStep Step  { get; init; }
    public string      Title { get; init; } = "";
    private bool _isCurrent, _canVisit;
    public bool IsCurrent { get => _isCurrent; set => Set(ref _isCurrent, value); }
    public bool CanVisit  { get => _canVisit;  set => Set(ref _canVisit, value); }
}

public sealed class CabTypeTileVm : ViewModelBase
{
    public CabTypeDef?     Def         { get; init; }
    public string          Name        { get; init; } = "";
    public string          ShortName   { get; init; } = "";
    public CabCategory     Category    { get; init; }
    public IList<FrontRow> Layout      { get; init; } = new List<FrontRow>();
    public double          SketchWidth { get; init; }
    public double          SketchHeight { get; init; }
    public double          TileWidth   => Math.Max(64, SketchWidth * CabSpecViewModel.TileScale + 2);
    /// <summary>Drawn as the dashed "OTHER TYPE" box.</summary>
    public bool            IsDashed    { get; init; }
    public bool            IsAvailable { get; init; }
    public string          MasterPath  { get; init; } = "";
    public string          Tooltip     { get; init; } = "";
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class StyleTileVm : ViewModelBase
{
    public StyleDef? Def         { get; init; }
    public string    Name        { get; init; } = "";
    public StyleLook Look        { get; init; }
    public PullLook  Pull        { get; init; }
    public string    Description { get; init; } = "";
    public bool      IsCustom    => Def == null;
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class WidthItemVm : ViewModelBase
{
    public double Inches { get; init; }
    public string Label  => CabSpecPlanner.Num(Inches);
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class SizePresetVm : ViewModelBase
{
    public string Name   { get; init; } = "";
    public double Inches { get; init; }
    public string Label  => $"{Name}  [ {CabSpecPlanner.Num(Inches)}\" ]";
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class DrawerHeightVm : ViewModelBase
{
    public string Label { get; init; } = "";
    private string _text = "";
    public string Text { get => _text; set => Set(ref _text, value); }
}

public sealed class CatalogParamVm : ViewModelBase
{
    public string Name { get; init; } = "";
    private bool _include;
    public bool Include { get => _include; set => Set(ref _include, value); }
}

public sealed class ReviewRowVm
{
    public string Parameter { get; init; } = "";
    public string Value     { get; init; } = "";
    public string Applies   { get; init; } = "";
    public string Source    { get; init; } = "";
    public string Note      { get; init; } = "";
    public Brush  Brush     { get; init; } = Brushes.Gray;
}

public sealed class ReviewTypeVm
{
    public string Name { get; init; } = "";
    public string Size { get; init; } = "";
    public string Spec { get; init; } = "";
}

public sealed class CabSpecViewModel : ViewModelBase
{
    public const double TileScale = 3.4;

    private readonly Units? _units;
    private readonly Func<string, MasterInventory>? _readInventory;
    private CabSpecCatalog _catalog;
    private MasterInventory? _inventory;

    public CabSpecSettings Settings { get; }

    public CabSpecViewModel(CabSpecSettings settings, Units? units, IReadOnlyList<string> projects,
                            string? activeProject, Func<string, MasterInventory>? readInventory)
    {
        Settings = settings;
        _units = units;
        _readInventory = readInventory;
        _mastersFolder = settings.MastersFolder ?? "";
        _catalog = CabSpecCatalog.Load(_mastersFolder);

        Steps = new[]
        {
            new CabSpecStepVm { Step = CabSpecStep.Type,      Title = "TYPE" },
            new CabSpecStepVm { Step = CabSpecStep.Style,     Title = "STYLE" },
            new CabSpecStepVm { Step = CabSpecStep.Size,      Title = "SIZE" },
            new CabSpecStepVm { Step = CabSpecStep.Overrides, Title = "OVERRIDES" },
            new CabSpecStepVm { Step = CabSpecStep.Review,    Title = "REVIEW" },
            new CabSpecStepVm { Step = CabSpecStep.Generate,  Title = "GENERATE" },
        };

        Projects = projects.ToList();
        _selectedProject = activeProject != null && Projects.Contains(activeProject) ? activeProject : Projects.FirstOrDefault();
        _outputFolder = settings.OutputFolder ?? "";
        _createTypeCatalog = settings.TypeCatalog;
        _generateInProject = settings.Output == CabSpecOutput.Project && Projects.Count > 0;
        _drawersEqual = settings.DrawersEqual;
        _shelf = settings.Shelf;
        _drawerBoxes = settings.DrawerBoxes;
        _topDrawerHeightText = CabSpecPlanner.Num(settings.TopDrawerHeight ?? 8);

        PropertyChanged += OnAnyChange;
        BuildTiles();
        BuildStyles();
        var remembered = AllTypeTiles.FirstOrDefault(t => t.Def?.Id == settings.TypeId && t.IsAvailable);
        if (remembered != null) SelectType(remembered, restoring: true);
        var style = StyleTiles.FirstOrDefault(t => (t.Def?.Id ?? "custom") == (settings.StyleId ?? "")) ;
        if (style != null) SelectStyle(style);
        RefreshSteps();
    }

    // =========================================================================
    // Steps
    // =========================================================================

    public IReadOnlyList<CabSpecStepVm> Steps { get; }
    public CabSpecStepVm StepType      => Steps[0];
    public CabSpecStepVm StepStyle     => Steps[1];
    public CabSpecStepVm StepSize      => Steps[2];
    public CabSpecStepVm StepOverrides => Steps[3];
    public CabSpecStepVm StepReview    => Steps[4];
    public CabSpecStepVm StepGenerate  => Steps[5];

    private CabSpecStep _step = CabSpecStep.Type;
    public CabSpecStep Step
    {
        get => _step;
        private set
        {
            if (!Set(ref _step, value)) return;
            Raise(nameof(IsTypeStep)); Raise(nameof(IsStyleStep)); Raise(nameof(IsSizeStep));
            Raise(nameof(IsOverridesStep)); Raise(nameof(IsReviewStep)); Raise(nameof(IsGenerateStep));
            Raise(nameof(NextText)); Raise(nameof(CanGoBack));
        }
    }
    public bool IsTypeStep      => Step == CabSpecStep.Type;
    public bool IsStyleStep     => Step == CabSpecStep.Style;
    public bool IsSizeStep      => Step == CabSpecStep.Size;
    public bool IsOverridesStep => Step == CabSpecStep.Overrides;
    public bool IsReviewStep    => Step == CabSpecStep.Review;
    public bool IsGenerateStep  => Step == CabSpecStep.Generate;
    public string NextText  => Step == CabSpecStep.Generate ? "GENERATE" : "NEXT >";
    public bool   CanGoBack => Step != CabSpecStep.Type;

    private string _hint = "";
    public string Hint { get => _hint; private set => Set(ref _hint, value); }
    private string _stepError = "";
    public string StepError { get => _stepError; private set { if (Set(ref _stepError, value)) Raise(nameof(HasStepError)); } }
    public bool HasStepError => StepError.Length > 0;
    private bool _canGoNext;
    public bool CanGoNext { get => _canGoNext; private set => Set(ref _canGoNext, value); }

    private bool _refreshing;

    /// <summary>Re-validate after any edit so NEXT, the tabs and the hint follow the choices.
    /// A tab can be opened once every step before it is complete.</summary>
    public void RefreshSteps()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            bool before = true;
            foreach (var s in Steps)
            {
                s.CanVisit  = before || s.Step == Step;
                s.IsCurrent = s.Step == Step;
                before = before && Validate(s.Step) == null;
            }
            string? err = Validate(Step);
            StepError = err ?? "";
            CanGoNext = err == null;
            Hint = HintFor(Step);
        }
        finally { _refreshing = false; }
    }

    /// <summary>Edits that change no step's validity don't need a refresh.</summary>
    private static readonly HashSet<string> Quiet = new(StringComparer.Ordinal)
    {
        nameof(Hint), nameof(StepError), nameof(HasStepError), nameof(CanGoNext), nameof(CheckNote),
        nameof(FamilyNameText), nameof(OverwriteNote), nameof(MasterFileName),
    };

    private void OnAnyChange(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_refreshing || (e.PropertyName != null && Quiet.Contains(e.PropertyName))) return;
        RefreshSteps();
    }

    private T Watch<T>(T item) where T : ViewModelBase
    {
        item.PropertyChanged += OnAnyChange;
        return item;
    }

    public bool GoTo(CabSpecStep step)
    {
        if (step == Step) return true;
        if (step > Step)
        {
            for (var s = CabSpecStep.Type; s < step; s++)
                if (Validate(s) != null) { Step = s; RefreshSteps(); return false; }
        }
        Step = step;
        OnEnter(step);
        RefreshSteps();
        return true;
    }

    public void Back()
    {
        if (Step > CabSpecStep.Type) GoTo(Step - 1);
    }

    /// <summary>NEXT; returns true when the last step is complete (the window closes with OK).</summary>
    public bool Next()
    {
        RefreshSteps();
        if (!CanGoNext) return false;
        if (Step == CabSpecStep.Generate) return true;
        GoTo(Step + 1);
        return false;
    }

    private void OnEnter(CabSpecStep step)
    {
        switch (step)
        {
            case CabSpecStep.Size:      ApplyCategoryPresets(); break;
            case CabSpecStep.Overrides: EnsureInventory(); RefreshOverrides(); break;
            case CabSpecStep.Review:    EnsureInventory(); BuildReview(); break;
            case CabSpecStep.Generate:  BuildReview(); BuildCatalogParams(); break;
        }
    }

    private string? Validate(CabSpecStep step)
    {
        switch (step)
        {
            case CabSpecStep.Type:
                if (SelectedType == null) return "Pick a cabinet type.";
                if (!SelectedType.IsAvailable) return SelectedType.Tooltip;
                return null;
            case CabSpecStep.Style:
                return SelectedStyle == null ? "Pick a style (or Custom)." : null;
            case CabSpecStep.Size:
                if (!Widths.Any(w => w.IsSelected)) return "Pick at least one width.";
                if (ReadHeight() is not double h || h <= 0) return "Enter the cabinet height.";
                if (ReadDepth() is not double d || d <= 0) return "Enter the cabinet depth.";
                if (ShowTopDrawer && (ParseInches(TopDrawerHeightText) is not double dh || dh <= 0)) return "Enter the drawer height.";
                return null;
            case CabSpecStep.Overrides:
                if (StileOn && ParseInches(StileText) is not > 0) return "Enter the stile width.";
                if (RailOn && ParseInches(RailText) is not > 0)   return "Enter the rail width.";
                if (PullOn && SelectedPull == null)                return "Pick a pull type.";
                if (ShowDrawerHeights)
                    foreach (var row in DrawerHeights)
                        if (ParseInches(row.Text) is not > 0) return $"Enter the {row.Label.ToLowerInvariant()} height.";
                return null;
            case CabSpecStep.Review:
                if (Validate(CabSpecStep.Size) != null) return Validate(CabSpecStep.Size);
                var plan = BuildPlan();
                if (plan.Errors.Count > 0) return plan.Errors[0];
                if (_inventory?.Error != null) return _inventory.Error;
                return HasBlocking ? "The master can't take some of these values — see the red rows." : null;
            case CabSpecStep.Generate:
                if (GenerateInProject)
                    return string.IsNullOrEmpty(SelectedProject) ? "Open a project to generate into, or pick Generate Loadable Family." : null;
                if (string.IsNullOrWhiteSpace(OutputFolder)) return "Browse to the folder the family is saved in.";
                if (!Directory.Exists(OutputFolder)) return "That folder does not exist.";
                return null;
        }
        return null;
    }

    private string HintFor(CabSpecStep step) => step switch
    {
        CabSpecStep.Type      => "Click on a cabinet to select it",
        CabSpecStep.Style     => "Click on a style to select it",
        CabSpecStep.Size      => "Each width becomes a family type",
        CabSpecStep.Overrides => "Ticked values replace the master's",
        CabSpecStep.Review    => CheckNote,
        CabSpecStep.Generate  => OverwriteNote,
        _ => "",
    };

    // =========================================================================
    // Masters folder + catalog
    // =========================================================================

    private string _mastersFolder;
    public string MastersFolder
    {
        get => _mastersFolder;
        set
        {
            if (!Set(ref _mastersFolder, value ?? "")) return;
            Settings.MastersFolder = _mastersFolder;
            _catalog = CabSpecCatalog.Load(_mastersFolder);
            _inventory = null;
            string? keepType = SelectedType?.Def?.Id, keepStyle = SelectedStyle?.Def?.Id ?? (SelectedStyle != null ? "custom" : null);
            BuildTiles();
            BuildStyles();
            var t = AllTypeTiles.FirstOrDefault(x => x.Def?.Id == keepType);
            if (t != null) SelectType(t, restoring: true); else { SelectedType = null; }
            var st = StyleTiles.FirstOrDefault(x => (x.Def?.Id ?? "custom") == keepStyle);
            if (st != null) SelectStyle(st);
            Raise(nameof(CatalogNote));
            RefreshSteps();
        }
    }

    public CabSpecCatalog Catalog => _catalog;

    public string CatalogNote =>
        string.IsNullOrWhiteSpace(MastersFolder) ? "Pick the folder that holds the master families."
      : _catalog.LoadError ?? (_catalog.Source == "built-in" ? "Built-in catalog" : "Catalog: " + Path.GetFileName(_catalog.Source));

    // =========================================================================
    // TYPE
    // =========================================================================

    public ObservableCollection<CabTypeTileVm> TallTiles { get; } = new();
    public ObservableCollection<CabTypeTileVm> WallTiles { get; } = new();
    public ObservableCollection<CabTypeTileVm> BaseTiles { get; } = new();
    private IEnumerable<CabTypeTileVm> AllTypeTiles => TallTiles.Concat(WallTiles).Concat(BaseTiles);

    private CabTypeTileVm? _selectedType;
    public CabTypeTileVm? SelectedType
    {
        get => _selectedType;
        private set
        {
            if (!Set(ref _selectedType, value)) return;
            Raise(nameof(SelectedTypeName)); Raise(nameof(SelectedTypeLayout)); Raise(nameof(SelectedCategory));
            Raise(nameof(SelectedSketchWidth)); Raise(nameof(SelectedSketchHeight));
            RaiseComponents();
        }
    }
    public string SelectedTypeName => SelectedType?.Name ?? "";
    public IList<FrontRow>? SelectedTypeLayout => SelectedType == null ? null : LayoutFor(SelectedType.Def);
    public CabCategory SelectedCategory => SelectedType?.Category ?? CabCategory.Base;
    public double SelectedSketchWidth  => SelectedType?.SketchWidth ?? 18;
    public double SelectedSketchHeight => SelectedType?.SketchHeight ?? 34.5;

    private void BuildTiles()
    {
        TallTiles.Clear(); WallTiles.Clear(); BaseTiles.Clear();
        foreach (var def in _catalog.Types)
        {
            var tile = MakeTile(def);
            (def.Category switch { CabCategory.Tall => TallTiles, CabCategory.Wall => WallTiles, _ => BaseTiles }).Add(tile);
        }
        // Rows without a custom type still show the dashed tile, as on the mock-up.
        if (!_catalog.Types.Any(t => t.Category == CabCategory.Wall && t.Custom))
            WallTiles.Add(new CabTypeTileVm
            {
                Name = "Other wall", ShortName = "Other", Category = CabCategory.Wall, IsDashed = true, SketchWidth = 18,
                SketchHeight = 30, IsAvailable = false,
                Tooltip = "No custom wall type in the catalog yet — add one to CabSpec.json once a wall master exists.",
            });
    }

    private CabTypeTileVm MakeTile(CabTypeDef def)
    {
        string path = CabSpecPlanner.ResolveMaster(MastersFolder, def.Master);
        bool exists = !string.IsNullOrWhiteSpace(MastersFolder) && path.Length > 0 && File.Exists(path);
        string tip = def.Name;
        if (!exists)
            tip += string.IsNullOrWhiteSpace(MastersFolder)
                ? "\nPick the masters folder first."
                : $"\nNo master family yet: {def.Master} is not in the masters folder.";
        else
            tip += $"\nMaster: {def.Master}" + (def.Note != null ? "\n" + def.Note : "");
        string shortName = def.Name.Contains('·') ? def.Name[(def.Name.IndexOf('·') + 1)..].Trim() : def.Name;
        shortName = shortName.Replace(" over ", " / ");
        return new CabTypeTileVm
        {
            Def = def, Name = def.Name, ShortName = def.Custom ? "Other" : shortName, Category = def.Category,
            Layout = LayoutFor(def), SketchWidth = def.SketchWidth, SketchHeight = NominalHeight(def.Category),
            IsDashed = def.Custom, IsAvailable = exists, MasterPath = path, Tooltip = tip,
        };
    }

    private IList<FrontRow> LayoutFor(CabTypeDef? def)
    {
        if (def == null) return new List<FrontRow>();
        if (!def.Custom) return def.Layout;
        int n = Math.Max(0, DrawerCount);
        var rows = new List<FrontRow>();
        for (int i = 0; i < n; i++) rows.Add(new FrontRow(FrontKind.Drawer));
        if (rows.Count == 0) rows.Add(new FrontRow(FrontKind.FalseFront));
        return rows;
    }

    private static double NominalHeight(CabCategory c) => c switch
    {
        CabCategory.Wall => 30,
        CabCategory.Tall => 84,
        _                => 34.5,
    };

    public void SelectType(CabTypeTileVm tile, bool restoring = false)
    {
        if (!tile.IsAvailable && !restoring) { SelectedType = tile; foreach (var t in AllTypeTiles) t.IsSelected = t == tile; RefreshSteps(); return; }
        var oldCategory = SelectedType?.Category;
        foreach (var t in AllTypeTiles) t.IsSelected = t == tile;
        SelectedType = tile;
        _inventory = null;
        if (tile.Def?.Custom == true && DrawerCount < 0) DrawerCount = 0;
        if (oldCategory != tile.Category || Widths.Count == 0) BuildSizeLists(restoring);
        RefreshSteps();
    }

    // =========================================================================
    // STYLE
    // =========================================================================

    public ObservableCollection<StyleTileVm> StyleTiles { get; } = new();
    private StyleTileVm? _selectedStyle;
    public StyleTileVm? SelectedStyle
    {
        get => _selectedStyle;
        private set { if (Set(ref _selectedStyle, value)) { Raise(nameof(SelectedStyleName)); Raise(nameof(SelectedLook)); Raise(nameof(SelectedPullLook)); } }
    }
    public string SelectedStyleName => SelectedStyle?.Name ?? "";
    public StyleLook SelectedLook   => SelectedStyle?.Def?.Look ?? StyleLook.OverlayShaker;
    public PullLook SelectedPullLook => SelectedStyle?.Def?.PullLook ?? PullLook.Bar;
    /// <summary>The layout the STYLE tiles are drawn on.</summary>
    public IList<FrontRow> StyleLayout { get; } = new List<FrontRow> { new(FrontKind.Drawer, 1, 6), new(FrontKind.Door) };

    private void BuildStyles()
    {
        StyleTiles.Clear();
        foreach (var s in _catalog.Styles)
            StyleTiles.Add(new StyleTileVm { Def = s, Name = s.Name, Look = s.Look, Pull = s.PullLook, Description = s.Description ?? "" });
        StyleTiles.Add(new StyleTileVm { Def = null, Name = "Custom", Description = "Keep the master's own style; set values in Overrides." });
        SelectedStyle = null;
    }

    public void SelectStyle(StyleTileVm tile)
    {
        foreach (var t in StyleTiles) t.IsSelected = t == tile;
        SelectedStyle = tile;
        RefreshSteps();
    }

    // =========================================================================
    // SIZE
    // =========================================================================

    public ObservableCollection<WidthItemVm>  Widths  { get; } = new();
    public ObservableCollection<SizePresetVm> Heights { get; } = new();
    public ObservableCollection<SizePresetVm> Depths  { get; } = new();

    private bool _heightOther, _depthOther;
    private string _heightOtherText = "", _depthOtherText = "", _addWidthText = "";
    public bool   HeightOther     { get => _heightOther;     set => Set(ref _heightOther, value); }
    public string HeightOtherText { get => _heightOtherText; set { if (Set(ref _heightOtherText, value) && value.Length > 0) HeightOther = true; } }
    public bool   DepthOther      { get => _depthOther;      set => Set(ref _depthOther, value); }
    public string DepthOtherText  { get => _depthOtherText;  set { if (Set(ref _depthOtherText, value) && value.Length > 0) DepthOther = true; } }
    public string AddWidthText    { get => _addWidthText;    set => Set(ref _addWidthText, value); }

    private void BuildSizeLists(bool restoring)
    {
        var cat = _catalog.CategoryFor(SelectedCategory);
        var keep = restoring ? Settings.Widths : new List<double>();
        Widths.Clear();
        foreach (var w in cat.Widths.Concat(keep).Distinct().OrderBy(x => x))
            Widths.Add(Watch(new WidthItemVm { Inches = w, IsSelected = keep.Any(k => Math.Abs(k - w) < 1e-6) }));

        Heights.Clear();
        foreach (var p in cat.Heights) Heights.Add(Watch(new SizePresetVm { Name = p.Name, Inches = p.Inches }));
        Depths.Clear();
        foreach (var p in cat.Depths) Depths.Add(Watch(new SizePresetVm { Name = p.Name, Inches = p.Inches }));
        HeightOther = false;
        DepthOther  = false;
        PickPreset(Heights, restoring ? Settings.Height : null, v => { HeightOther = true; HeightOtherText = CabSpecPlanner.Num(v); });
        PickPreset(Depths,  restoring ? Settings.Depth  : null, v => { DepthOther = true;  DepthOtherText  = CabSpecPlanner.Num(v); });
    }

    private void ApplyCategoryPresets()
    {
        if (Widths.Count == 0) BuildSizeLists(restoring: false);
    }

    private void PickPreset(ObservableCollection<SizePresetVm> list, double? remembered, Action<double> other)
    {
        foreach (var p in list) p.IsSelected = false;
        if (remembered is double r)
        {
            var hit = list.FirstOrDefault(p => Math.Abs(p.Inches - r) < 1e-6);
            if (hit != null) { hit.IsSelected = true; return; }
            other(r);
            return;
        }
        if (list.Count > 0) list[0].IsSelected = true;
        else other(0);
    }

    public bool AddWidth()
    {
        if (ParseInches(AddWidthText) is not double w || w <= 0) return false;
        var hit = Widths.FirstOrDefault(x => Math.Abs(x.Inches - w) < 1e-6);
        if (hit == null)
        {
            hit = Watch(new WidthItemVm { Inches = w });
            int i = 0;
            while (i < Widths.Count && Widths[i].Inches < w) i++;
            Widths.Insert(i, hit);
        }
        hit.IsSelected = true;
        AddWidthText = "";
        RefreshSteps();
        return true;
    }

    public double? ReadHeight() => HeightOther ? ParseInches(HeightOtherText) : Heights.FirstOrDefault(p => p.IsSelected)?.Inches;
    public double? ReadDepth()  => DepthOther  ? ParseInches(DepthOtherText)  : Depths.FirstOrDefault(p => p.IsSelected)?.Inches;

    // ---- components ----------------------------------------------------------------

    private int _drawerCount = -1;
    private bool _drawersEqual, _shelf, _drawerBoxes;
    private string _topDrawerHeightText;

    public bool ShowDrawerCount => SelectedType?.Def?.Custom == true;
    public int  DrawerCount
    {
        get => _drawerCount;
        set
        {
            if (!Set(ref _drawerCount, Math.Clamp(value, 0, Math.Max(1, _catalog.Params.DrawerHeights.Count + 1)))) return;
            RaiseComponents();
            Raise(nameof(SelectedTypeLayout));
        }
    }
    public IReadOnlyList<int> DrawerCounts => Enumerable.Range(0, Math.Max(1, _catalog.Params.DrawerHeights.Count + 1) + 1).ToList();

    private int EffectiveDrawers => SelectedType?.Def == null ? 0 : SelectedType.Def.Custom ? Math.Max(0, DrawerCount) : SelectedType.Def.Drawers;
    public bool ShowDrawersEqual => EffectiveDrawers > 1 && !string.IsNullOrEmpty(_catalog.Params.DrawersEqual);
    public bool DrawersEqual
    {
        get => _drawersEqual;
        set { if (Set(ref _drawersEqual, value)) { RaiseComponents(); RebuildDrawerHeights(); } }
    }
    public bool   ShowTopDrawer => SelectedType?.Def?.TopDrawer == true && !string.IsNullOrEmpty(_catalog.Params.TopDrawerHeight);
    public string TopDrawerHeightText { get => _topDrawerHeightText; set => Set(ref _topDrawerHeightText, value); }
    public bool ShowShelf => SelectedType?.Def?.Shelf == true && !string.IsNullOrEmpty(_catalog.Params.Shelf);
    public bool Shelf { get => _shelf; set => Set(ref _shelf, value); }
    public bool ShowDrawerBoxes => (EffectiveDrawers > 0 || SelectedType?.Def?.TopDrawer == true) && !string.IsNullOrEmpty(_catalog.Params.DrawerBoxes);
    public bool DrawerBoxes { get => _drawerBoxes; set => Set(ref _drawerBoxes, value); }
    public bool ShowNoComponents => !ShowDrawerCount && !ShowDrawersEqual && !ShowTopDrawer && !ShowShelf && !ShowDrawerBoxes;

    private void RaiseComponents()
    {
        Raise(nameof(ShowDrawerCount)); Raise(nameof(ShowDrawersEqual)); Raise(nameof(ShowTopDrawer));
        Raise(nameof(ShowShelf)); Raise(nameof(ShowDrawerBoxes)); Raise(nameof(ShowNoComponents));
        Raise(nameof(ShowDrawerHeights)); Raise(nameof(DrawerCounts));
        RebuildDrawerHeights();
    }

    // =========================================================================
    // OVERRIDES
    // =========================================================================

    private bool _stileOn, _railOn, _pullOn, _pullsOn = true, _hingesOn, _infillOn;
    private string _stileText = "", _railText = "";
    private PullDef? _selectedPull;
    private string? _selectedInfill;

    public bool   StileOn   { get => _stileOn;   set => Set(ref _stileOn, value); }
    public string StileText { get => _stileText; set { if (Set(ref _stileText, value) && value.Length > 0) StileOn = true; } }
    public bool   RailOn    { get => _railOn;    set => Set(ref _railOn, value); }
    public string RailText  { get => _railText;  set { if (Set(ref _railText, value) && value.Length > 0) RailOn = true; } }
    public bool   PullOn    { get => _pullOn;    set => Set(ref _pullOn, value); }
    public IReadOnlyList<PullDef> Pulls => _catalog.Pulls;
    public PullDef? SelectedPull { get => _selectedPull; set { if (Set(ref _selectedPull, value) && value != null) PullOn = true; } }
    public bool PullsOn  { get => _pullsOn;  set => Set(ref _pullsOn, value); }
    public bool HingesOn { get => _hingesOn; set => Set(ref _hingesOn, value); }
    public bool InfillOn { get => _infillOn; set => Set(ref _infillOn, value); }
    public IReadOnlyList<string> Infills => _catalog.DoorInfills;
    public string? SelectedInfill { get => _selectedInfill; set { if (Set(ref _selectedInfill, value) && value != null) InfillOn = true; } }

    public bool StileEnabled  => !string.IsNullOrEmpty(_catalog.Params.StileWidth);
    public bool RailEnabled   => !string.IsNullOrEmpty(_catalog.Params.RailWidth);
    public bool PullEnabled   => !string.IsNullOrEmpty(_catalog.Params.PullType) && Pulls.Count > 0;
    public bool PullsEnabled  => !string.IsNullOrEmpty(_catalog.Params.Pulls);
    public bool HingesEnabled => !string.IsNullOrEmpty(_catalog.Params.Hinges) && SelectedType?.Def?.HasDoors == true;
    public bool InfillEnabled => !string.IsNullOrEmpty(_catalog.Params.DoorInfill) && SelectedType?.Def?.HasDoors == true;
    public string DisabledTip => "The catalog names no parameter for this (or the type has no doors).";

    public string StileMaster => MasterValue(_catalog.Params.StileWidth);
    public string RailMaster  => MasterValue(_catalog.Params.RailWidth);
    public string PullMaster  => MasterValue(_catalog.Params.PullType);

    private string MasterValue(string? name) =>
        name != null && _inventory?.Params.TryGetValue(name, out var p) == true ? (p.Value ?? "") : "";

    public ObservableCollection<string> SizeRows { get; } = new();
    public ObservableCollection<DrawerHeightVm> DrawerHeights { get; } = new();
    public bool ShowDrawerHeights => ShowDrawersEqual && !DrawersEqual;

    private void RebuildDrawerHeights()
    {
        int n = ShowDrawerHeights ? EffectiveDrawers - 1 : 0;
        n = Math.Min(n, _catalog.Params.DrawerHeights.Count);
        string[] labels = { "Top drawer", "Second drawer", "Third drawer", "Fourth drawer", "Fifth drawer" };
        while (DrawerHeights.Count > n) DrawerHeights.RemoveAt(DrawerHeights.Count - 1);
        while (DrawerHeights.Count < n)
            DrawerHeights.Add(Watch(new DrawerHeightVm { Label = labels[Math.Min(DrawerHeights.Count, labels.Length - 1)], Text = "6" }));
        Raise(nameof(ShowDrawerHeights));
    }

    private void RefreshOverrides()
    {
        SizeRows.Clear();
        double? d = ReadDepth(), h = ReadHeight();
        foreach (var w in Widths.Where(w => w.IsSelected))
            SizeRows.Add($"{CabSpecPlanner.Num(w.Inches)} x {(d is double dd ? CabSpecPlanner.Num(dd) : "?")} x {(h is double hh ? CabSpecPlanner.Num(hh) : "?")}");
        if (_inventory?.Error == null && _inventory != null)
        {
            if (!StileOn && StileText.Length == 0) _stileText = StileMaster.TrimEnd('"');
            if (!RailOn && RailText.Length == 0)   _railText  = RailMaster.TrimEnd('"');
            Raise(nameof(StileText)); Raise(nameof(RailText));
        }
        Raise(nameof(StileMaster)); Raise(nameof(RailMaster)); Raise(nameof(PullMaster));
        Raise(nameof(HingesEnabled)); Raise(nameof(InfillEnabled)); Raise(nameof(PullEnabled));
        Raise(nameof(StileEnabled)); Raise(nameof(RailEnabled)); Raise(nameof(PullsEnabled));
        RebuildDrawerHeights();
    }

    // =========================================================================
    // Master inventory
    // =========================================================================

    public string MasterPath => SelectedType?.MasterPath ?? "";

    private void EnsureInventory()
    {
        if (_readInventory == null || string.IsNullOrEmpty(MasterPath)) return;
        if (_inventory != null && string.Equals(_inventory.Path, MasterPath, StringComparison.OrdinalIgnoreCase) && _inventory.Error == null) return;
        try { _inventory = _readInventory(MasterPath); }
        catch (Exception ex) { _inventory = new MasterInventory { Path = MasterPath, Error = "The master could not be read: " + ex.Message }; }
    }

    // =========================================================================
    // REVIEW
    // =========================================================================

    public ObservableCollection<ReviewRowVm>  ReviewRows  { get; } = new();
    public ObservableCollection<ReviewTypeVm> ReviewTypes { get; } = new();
    private string _familyNameText = "", _checkNote = "";
    private bool _hasBlocking;
    public string FamilyNameText { get => _familyNameText; private set => Set(ref _familyNameText, value); }
    public string CheckNote      { get => _checkNote;      private set => Set(ref _checkNote, value); }
    public bool   HasBlocking    { get => _hasBlocking;    private set => Set(ref _hasBlocking, value); }
    public string MasterFileName => Path.GetFileName(MasterPath);

    private static readonly Brush Green = Frozen(0x2E, 0x7D, 0x32), Blue = Frozen(0x02, 0x77, 0xBD),
                                  Amber = Frozen(0xB2, 0x6A, 0x00), Red = Frozen(0xC6, 0x28, 0x28), Grey = Frozen(0x75, 0x75, 0x75);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public CabSpecRequest BuildRequest()
    {
        var def = SelectedType?.Def ?? new CabTypeDef();
        var r = new CabSpecRequest
        {
            Type   = def,
            Style  = SelectedStyle?.Def,
            Widths = Widths.Where(w => w.IsSelected).Select(w => w.Inches).ToList(),
            Depth  = ReadDepth() ?? 0,
            Height = ReadHeight() ?? 0,
        };
        if (def.Custom) r.DrawerCount = Math.Max(0, DrawerCount);
        if (ShowDrawersEqual) r.DrawersEqual = DrawersEqual;
        if (ShowDrawerHeights) r.DrawerHeights = DrawerHeights.Select(x => ParseInches(x.Text) ?? 0).ToList();
        if (ShowTopDrawer) r.TopDrawerHeight = ParseInches(TopDrawerHeightText);
        if (ShowShelf) r.Shelf = Shelf;
        if (ShowDrawerBoxes) r.DrawerBoxes = DrawerBoxes;
        if (StileEnabled && StileOn) r.StileWidth = ParseInches(StileText);
        if (RailEnabled && RailOn)   r.RailWidth  = ParseInches(RailText);
        if (PullEnabled && PullOn)   r.PullType   = SelectedPull?.Value;
        if (PullsEnabled)            r.Pulls      = PullsOn;
        if (HingesEnabled)           r.Hinges     = HingesOn;
        if (InfillEnabled && InfillOn) r.DoorInfill = SelectedInfill;

        r.Output        = GenerateInProject ? CabSpecOutput.Project : CabSpecOutput.LoadableFamily;
        r.OutputFolder  = OutputFolder;
        r.TypeCatalog   = CreateTypeCatalog;
        r.TargetProject = SelectedProject;
        r.CatalogParams = new HashSet<string>(CatalogParams.Where(c => c.Include).Select(c => c.Name), StringComparer.Ordinal);
        return r;
    }

    public GenerationPlan BuildPlan() => CabSpecPlanner.Build(_catalog, BuildRequest(), MastersFolder);

    private void BuildReview()
    {
        var plan = BuildPlan();
        FamilyNameText = plan.FamilyName;
        Raise(nameof(MasterFileName));
        ReviewTypes.Clear();
        foreach (var t in plan.Types)
            ReviewTypes.Add(new ReviewTypeVm
            {
                Name = t.Name,
                Size = $"{CabSpecPlanner.Num(t.Width)} x {CabSpecPlanner.Num(ReadDepth() ?? 0)} x {CabSpecPlanner.Num(ReadHeight() ?? 0)}",
                Spec = t.Spec ?? "",
            });

        ReviewRows.Clear();
        var checks = CabSpecPlanner.Check(plan, _inventory);
        foreach (var c in checks)
        {
            string value = c.Value.PerType && c.Value.Name == _catalog.Params.Width
                ? string.Join(", ", plan.Types.Select(t => CabSpecPlanner.Num(t.Width)))
                : c.Value.PerType && c.Value.Name == _catalog.Params.Spec ? "per type" : Show(c.Value);
            ReviewRows.Add(new ReviewRowVm
            {
                Parameter = c.Value.Name,
                Value     = value,
                Applies   = c.Value.PerType ? "each type" : "all types",
                Source    = c.Value.Source,
                Note      = c.Note,
                Brush     = c.Status switch
                {
                    CheckStatus.Ok or CheckStatus.InstanceDefault => Green,
                    CheckStatus.BecomesType                       => Blue,
                    CheckStatus.MissingRequired or CheckStatus.WrongKind => Red,
                    CheckStatus.NotChecked                        => Grey,
                    _                                             => Amber,
                },
            });
        }
        HasBlocking = checks.Any(c => c.Blocking);
        int skipped = checks.Count(c => c.Status is CheckStatus.MissingOptional or CheckStatus.Formula or CheckStatus.Reporting);
        CheckNote = _inventory == null ? "Not checked against the master"
                  : _inventory.Error != null ? _inventory.Error
                  : HasBlocking ? $"Checked against {MasterFileName}: some values can't be set (red)"
                  : skipped > 0 ? $"Checked against {MasterFileName}: {skipped} value(s) not in the master will be skipped"
                  : $"Checked against {MasterFileName}: every value has a parameter";
        RefreshSteps();
    }

    private static string Show(PlannedValue v) => v.Kind switch
    {
        ValueKind.Length => v.Value + "\"",
        ValueKind.YesNo  => v.Value == "1" ? "Yes" : "No",
        _                => v.Value,
    };

    // =========================================================================
    // GENERATE
    // =========================================================================

    public IReadOnlyList<string> Projects { get; }
    public bool CanGenerateInProject => Projects.Count > 0;
    private bool _generateInProject, _createTypeCatalog;
    private string? _selectedProject;
    private string _outputFolder;

    public bool GenerateInProject
    {
        get => _generateInProject;
        set { if (Set(ref _generateInProject, value)) { Raise(nameof(GenerateLoadable)); Raise(nameof(OverwriteNote)); RefreshSteps(); } }
    }
    public bool GenerateLoadable
    {
        get => !_generateInProject;
        set => GenerateInProject = !value;
    }
    public string? SelectedProject { get => _selectedProject; set { if (Set(ref _selectedProject, value)) RefreshSteps(); } }
    public string OutputFolder
    {
        get => _outputFolder;
        set { if (Set(ref _outputFolder, value ?? "")) { Raise(nameof(OverwriteNote)); RefreshSteps(); } }
    }
    public bool CreateTypeCatalog { get => _createTypeCatalog; set => Set(ref _createTypeCatalog, value); }
    public ObservableCollection<CatalogParamVm> CatalogParams { get; } = new();

    public string OverwriteNote
    {
        get
        {
            if (GenerateInProject)
                return SelectedProject == null ? "" : $"{FamilyNameText} is loaded into {SelectedProject}; a family of that name there is updated";
            if (string.IsNullOrWhiteSpace(OutputFolder) || string.IsNullOrWhiteSpace(FamilyNameText)) return "";
            string path = Path.Combine(OutputFolder, FamilyNameText + ".rfa");
            return File.Exists(path) ? $"{FamilyNameText}.rfa already exists there and will be replaced" : $"Saves {FamilyNameText}.rfa";
        }
    }

    private void BuildCatalogParams()
    {
        var keep = CatalogParams.ToDictionary(c => c.Name, c => c.Include, StringComparer.Ordinal);
        CatalogParams.Clear();
        var plan = BuildPlan();
        var p = _catalog.Params;
        var defaults = new HashSet<string>(new[] { p.Width, p.Depth, p.Height, p.PullType ?? "", p.TopDrawerHeight ?? "" }, StringComparer.Ordinal);
        var names = (plan.Types.FirstOrDefault()?.Values.Select(v => v.Name) ?? Enumerable.Empty<string>())
                    .Concat(plan.Shared.Select(v => v.Name)).Distinct().ToList();
        var checks = CabSpecPlanner.Check(plan, _inventory).ToDictionary(c => c.Value.Name, c => c.Status, StringComparer.Ordinal);
        foreach (var n in names)
        {
            if (checks.TryGetValue(n, out var st) && st is CheckStatus.MissingOptional or CheckStatus.Formula or CheckStatus.Reporting) continue;
            CatalogParams.Add(new CatalogParamVm { Name = n, Include = keep.TryGetValue(n, out bool inc) ? inc : defaults.Contains(n) });
        }
        Raise(nameof(OverwriteNote));
    }

    // =========================================================================
    // Settings
    // =========================================================================

    public void Remember()
    {
        Settings.MastersFolder   = MastersFolder;
        Settings.OutputFolder    = OutputFolder;
        Settings.TypeId          = SelectedType?.Def?.Id;
        Settings.StyleId         = SelectedStyle == null ? null : SelectedStyle.Def?.Id ?? "custom";
        Settings.Widths          = Widths.Where(w => w.IsSelected).Select(w => w.Inches).ToList();
        Settings.Height          = ReadHeight();
        Settings.Depth           = ReadDepth();
        Settings.DrawersEqual    = DrawersEqual;
        Settings.TopDrawerHeight = ParseInches(TopDrawerHeightText);
        Settings.Shelf           = Shelf;
        Settings.DrawerBoxes     = DrawerBoxes;
        Settings.TypeCatalog     = CreateTypeCatalog;
        Settings.Output          = GenerateInProject ? CabSpecOutput.Project : CabSpecOutput.LoadableFamily;
    }

    // =========================================================================

    public double? ParseInches(string? text) =>
        LengthText.TryParse(_units, text, out double feet) ? Math.Round(feet * 12, 6) : null;
}
