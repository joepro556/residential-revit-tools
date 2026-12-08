// =============================================================================
// CTR.App — Root View-Model for the Option Solver Dialog
// =============================================================================
// Owns the Category → Option → Value tree and runs the UI's dependency
// cascade whenever the user changes a selection. Exposes the four toolbar
// commands as events so the hosting Window owns Revit-side concerns
// (transactions, dialogs, document mutations) and the VM stays UI-only.
//
// Cascade algorithm (matches the Python original):
//   1. Group dependent values by Depth.
//   2. Walk depths ascending, re-snapshotting the selection between passes
//      so deeper levels react to resets from shallower ones.
//   3. For each dependent value:
//        • parents satisfied → enable + queue for auto-select
//        • not satisfied      → disable + reset owner to "None" if selected
//   4. After each depth, auto-select queued values whose owner is still on
//      "None" (preserving any explicit user picks).
//   5. Finally, apply RequiredByParent expansion: for every selected value,
//      any required child option that's still on "None" gets its required
//      value filled in, so the UI matches what the solver will do anyway.
//
// Option roles (OptionRoleRules): only Choice options get radio rows. Fixed
// options are always selected — their values join every cascade snapshot,
// so a value that depends on a plan location is enabled without ticking
// anything — and Drawing options are placed by the Solver from their
// Conditions. Neither ever appears in GetSelectedKeys(); the Solve
// Selections list shows them as read-only "Drawing:" / "Fixed:" lines
// computed with SolverEngine.ResolveEffective, exactly what a Solve applies.
// =============================================================================

using System.Collections.ObjectModel;
using System.Windows.Input;
using CTR.Core.Schema;
using CTR.Core.Solver;

namespace CTR.App.UI.ViewModels;

public sealed class OptionSolverViewModel : ViewModelBase
{
    private readonly IReadOnlyDictionary<string, OptionData> _allOptions;
    private readonly Dictionary<OptionValueKey, OptionValueViewModel> _valueLookup = new();
    private bool _isCascading;

    /// <summary>Every Fixed option's value (always selected; never a radio row).</summary>
    private readonly HashSet<OptionValueKey> _fixedSelection;

    /// <summary>Line prefix for a drawing the current selection places (Solve Selections list).</summary>
    public const string DrawingLinePrefix = "Drawing: ";

    /// <summary>Line prefix for a Fixed value (Solve Selections list).</summary>
    public const string FixedLinePrefix = "Fixed: ";

    public ObservableCollection<CategoryViewModel> Categories { get; } = new();

    /// <summary>
    /// Live "OPT-CODE: Value" list mirroring every current selection, followed
    /// by read-only "Drawing: OPT: Value" lines for the drawings that selection
    /// places and "Fixed: OPT: Value" lines for the always-selected values.
    /// </summary>
    public ObservableCollection<string> Selections { get; } = new();

    /// <summary>The option graph the dialog was built from (Options + SubOptions).</summary>
    public IReadOnlyDictionary<string, OptionData> AllOptions => _allOptions;

    /// <summary>Project metadata card shown bottom-right (placeholder values today).</summary>
    public SolverStats Stats { get; } = new();

    private CategoryViewModel? _selectedCategory;
    /// <summary>Two-way bound to the sidebar ListBox; drives the Option Values pane.</summary>
    public CategoryViewModel? SelectedCategory
    {
        get => _selectedCategory;
        set => Set(ref _selectedCategory, value);
    }

    private int _selectedCount;
    public int SelectedCount { get => _selectedCount; private set => Set(ref _selectedCount, value); }

    private int _requiredCount;
    /// <summary>Total number of options flagged Required across all categories.</summary>
    public int RequiredCount { get => _requiredCount; private set => Set(ref _requiredCount, value); }

    public ICommand ValidateCommand { get; }
    public ICommand PreviewCommand  { get; }
    public ICommand SolveCommand    { get; }
    public ICommand CancelCommand   { get; }

    public event EventHandler? ValidateRequested;
    public event EventHandler? PreviewRequested;
    public event EventHandler? SolveRequested;
    public event EventHandler? CancelRequested;

    public OptionSolverViewModel(IReadOnlyDictionary<string, OptionData> allOptions)
    {
        _allOptions     = allOptions;
        _fixedSelection = OptionRoleRules.FixedSelection(allOptions);

        BuildTree();

        // RequiredCount is constant for the lifetime of the dialog — compute once.
        int req = 0;
        foreach (var c in Categories)
            foreach (var o in c.Options)
                if (o.IsRequired) req++;
        RequiredCount = req;

        // Default selection: first category in alphabetical order.
        SelectedCategory = Categories.FirstOrDefault();

        RecomputeCascade();

        ValidateCommand = new RelayCommand(() => ValidateRequested?.Invoke(this, EventArgs.Empty));
        PreviewCommand  = new RelayCommand(() => PreviewRequested ?.Invoke(this, EventArgs.Empty));
        SolveCommand    = new RelayCommand(() => SolveRequested   ?.Invoke(this, EventArgs.Empty));
        CancelCommand   = new RelayCommand(() => CancelRequested  ?.Invoke(this, EventArgs.Empty));
    }

    // -------------------------------------------------------------------------
    // Public surface used by the hosting Window
    // -------------------------------------------------------------------------

    /// <summary>
    /// Snapshot of currently selected (option, value) pairs (excludes "None").
    /// Choice values only: Drawing and Fixed options have no radio rows, so
    /// their values can never end up here (the Solver adds them itself).
    /// </summary>
    public HashSet<OptionValueKey> GetSelectedKeys()
    {
        var set = new HashSet<OptionValueKey>();
        foreach (var cat in Categories)
            foreach (var opt in cat.Options)
                if (opt.GetSelectedKey() is { } k) set.Add(k);
        return set;
    }

    /// <summary>
    /// What a Solve with the current picks applies: the picks, every Fixed
    /// value, required children, minus orphans, plus the placed drawings
    /// (<see cref="SolverEngine.ResolveEffective"/>; pure, no document).
    /// </summary>
    public IReadOnlySet<OptionValueKey> GetEffectiveKeys(List<string>? logs = null)
        => SolverEngine.ResolveEffective(_allOptions, GetSelectedKeys(), logs);

    /// <summary>Required options that currently have no selection (Choice options only — a
    /// Required Fixed option is always selected and a Drawing is never picked).</summary>
    public List<string> GetMissingRequiredOptions()
    {
        var missing = new List<string>();
        foreach (var cat in Categories)
            foreach (var opt in cat.Options)
                if (opt.IsRequired && opt.SelectedValueName is null)
                    missing.Add(opt.OptionCode);
        return missing;
    }

    // -------------------------------------------------------------------------
    // Tree construction
    // -------------------------------------------------------------------------

    private void BuildTree()
    {
        var byCategory = new SortedDictionary<string, List<(string Code, OptionData Data)>>(StringComparer.Ordinal);
        foreach (var (code, opt) in _allOptions)
        {
            // Drawing and Fixed options are never picked by the user — no
            // radio rows (and no Required check, which only walks the tree).
            if (!OptionRoleRules.IsChoice(opt)) continue;

            if (!byCategory.TryGetValue(opt.Category, out var bucket))
                byCategory[opt.Category] = bucket = new();
            bucket.Add((code, opt));
        }

        var depthMemo = new Dictionary<OptionValueKey, int>();

        foreach (var (catName, options) in byCategory)
        {
            var catVM = new CategoryViewModel(catName);

            // Root options (depth 0) render first, then children by depth ascending.
            var sorted = options
                .OrderBy(o => MaxValueDepth(o.Code, o.Data, depthMemo))
                .ThenBy (o => o.Code, StringComparer.Ordinal)
                .ToList();

            foreach (var (code, data) in sorted)
            {
                int depth = MaxValueDepth(code, data, depthMemo);
                var optVM = new OptionViewModel(code, data.Category, data.Required, depth);
                optVM.SelectionChanged += OnOptionSelectionChanged;

                // "None" pseudo-value at index 0 — always enabled, always available.
                optVM.Values.Add(new OptionValueViewModel(
                    owner: optVM,
                    valueName: "",
                    containerCode: "",
                    isNone: true,
                    isDependent: false,
                    dependencyTooltip: null));

                foreach (var (valueName, value) in data.OptionValues)
                {
                    string containerCode = CTR.Core.Common.ValueCodes.Make(code, valueName);
                    string? tooltip = value.Dependent ? BuildDependencyTooltip(value) : null;

                    var valueVM = new OptionValueViewModel(
                        owner: optVM,
                        valueName: valueName,
                        containerCode: containerCode,
                        isNone: false,
                        isDependent: value.Dependent,
                        dependencyTooltip: tooltip,
                        noContainer: data.NoContainer);

                    optVM.Values.Add(valueVM);
                    _valueLookup[new OptionValueKey(code, valueName)] = valueVM;
                }

                catVM.Options.Add(optVM);
            }

            // Initialise every option to "None".
            foreach (var optVM in catVM.Options)
                optVM.SelectedValueName = null;

            Categories.Add(catVM);
        }
    }

    private int MaxValueDepth(string code, OptionData opt, Dictionary<OptionValueKey, int> memo)
    {
        int max = 0;
        foreach (var name in opt.OptionValues.Keys)
        {
            int d = DisplayDepth(new OptionValueKey(code, name), memo, new HashSet<OptionValueKey>());
            if (d > max) max = d;
        }
        return max;
    }

    /// <summary>
    /// Indent depth of a value in the Option Values pane: one level below
    /// its deepest SHOWN parent. A Fixed parent is not shown (no radio
    /// rows), so a value that depends only on a plan location sits at the
    /// root instead of under an invisible header. Without Fixed options this
    /// is the parent-chain length, i.e. the stored Depth of a consistent
    /// graph; values with no resolvable parent fall back to Depth /
    /// AncestorChain length as before.
    /// </summary>
    private int DisplayDepth(OptionValueKey key, Dictionary<OptionValueKey, int> memo, HashSet<OptionValueKey> path)
    {
        if (memo.TryGetValue(key, out int known)) return known;
        if (!_allOptions.TryGetValue(key.OptionCode, out var opt)
         || !opt.OptionValues.TryGetValue(key.ValueName, out var v)) return 0;
        if (!v.Dependent) return memo[key] = 0;

        var parents = DependencyResolver.CollectParentKeys(v);
        if (parents.Count == 0)
            return memo[key] = v.Depth > 0 ? v.Depth : (v.AncestorChain.Count > 0 ? v.AncestorChain.Count : 1);
        if (!path.Add(key)) return 0;   // dependency cycle — stop here

        int deepestParent = -1;   // -1 = every parent is Fixed (hidden)
        foreach (var p in parents)
        {
            int pd = OptionRoleRules.IsFixed(_allOptions.TryGetValue(p.OptionCode, out var po) ? po : null)
                ? -1
                : DisplayDepth(p, memo, path);
            if (pd > deepestParent) deepestParent = pd;
        }
        path.Remove(key);
        return memo[key] = deepestParent + 1;
    }

    private string BuildDependencyTooltip(OptionValue value)
    {
        var parents = DependencyResolver.CollectParentKeys(value);
        if (parents.Count == 0) return "This value has a dependency but no parent was resolved.";
        var lines = parents.Select(p => $"• {p.OptionCode} = {p.ValueName}"
            + (_fixedSelection.Contains(p) ? "  (Fixed — always selected)" : ""));
        string rule = parents.Count > 1 ? (value.HasAnd ? "All of:\n" : "Any of:\n") : "";
        return "Depends on:\n" + rule + string.Join("\n", lines) +
               "\n\nWill be auto-selected when the parent is chosen.";
    }

    // -------------------------------------------------------------------------
    // Dependency cascade
    // -------------------------------------------------------------------------

    private void OnOptionSelectionChanged(object? sender, EventArgs e)
    {
        if (_isCascading) return;
        RecomputeCascade();
    }

    private bool IsBaseValue(OptionValueKey key)
        => _allOptions.TryGetValue(key.OptionCode, out var o)
           && o.OptionValues.TryGetValue(key.ValueName, out var v)
           && v.IsBase;

    private void RecomputeCascade()
    {
        _isCascading = true;
        try
        {
            // 1) Dependency-based enable/disable + per-depth auto-select.
            //    Group dependent values by depth.
            var byDepth = new SortedDictionary<int, List<(OptionValueKey Key, OptionValue Value)>>();
            foreach (var (key, vm) in _valueLookup)
            {
                if (!vm.IsDependent) continue;
                if (!_allOptions.TryGetValue(key.OptionCode, out var opt)) continue;
                if (!opt.OptionValues.TryGetValue(key.ValueName, out var v)) continue;

                int depth = v.Depth > 0 ? v.Depth : (v.AncestorChain.Count > 0 ? v.AncestorChain.Count : 1);
                if (!byDepth.TryGetValue(depth, out var bucket))
                    byDepth[depth] = bucket = new();
                bucket.Add((key, v));
            }

            foreach (var (_, bucket) in byDepth)
            {
                // Fixed values count as selected: a dependency on a plan
                // location always holds.
                var snapshot = GetSelectedKeys();
                snapshot.UnionWith(_fixedSelection);
                var toAutoSelect = new List<(OptionValueKey Key, OptionValueViewModel VM)>();

                foreach (var (key, value) in bucket)
                {
                    var vm = _valueLookup[key];
                    bool satisfied = DependencyResolver.IsSatisfied(value, snapshot);
                    vm.IsEnabled = satisfied;

                    if (satisfied)
                    {
                        toAutoSelect.Add((key, vm));
                    }
                    else if (vm.IsSelected)
                    {
                        vm.Owner.SelectedValueName = null;
                    }
                }

                // Base values first (stable order otherwise), so an option whose
                // parent holds from the start — e.g. under a Fixed location —
                // opens on its base value rather than its first one.
                foreach (var (key, vm) in toAutoSelect.OrderByDescending(t => IsBaseValue(t.Key)))
                {
                    if (vm.Owner.SelectedValueName is null)
                        vm.Owner.SelectedValueName = key.ValueName;
                }
            }

            // 2) RequiredByParent expansion: when a parent is selected, fill in
            //    any required child option that's still on "None". This keeps
            //    the UI in sync with what SolverEngine.Solve() will do anyway
            //    (Fixed values are parents too; they have no rows to fill).
            var afterDeps = GetSelectedKeys();
            afterDeps.UnionWith(_fixedSelection);
            var withRequired = DependencyResolver.ExpandRequiredChildren(_allOptions, afterDeps);
            foreach (var key in withRequired)
            {
                if (afterDeps.Contains(key)) continue;
                if (!_valueLookup.TryGetValue(key, out var vm)) continue;
                if (vm.Owner.SelectedValueName is null)
                    vm.Owner.SelectedValueName = key.ValueName;
            }

            // 3) Update the live summary panes (Solve Selections list + counts
            //    + per-category sidebar badges). All happen in one place after
            //    cascade settles so we don't refresh mid-update.
            RefreshSummary();
        }
        finally
        {
            _isCascading = false;
        }
    }

    /// <summary>
    /// Rebuild the Selections list, recompute SelectedCount, and refresh the
    /// per-category badges shown in the sidebar. Called at the end of every
    /// cascade pass so the right pane always mirrors the actual selections.
    /// The picks are followed by the drawings a Solve would place for them
    /// and the Fixed values (read-only lines; not counted in SelectedCount).
    /// </summary>
    private void RefreshSummary()
    {
        Selections.Clear();

        int total = 0;
        var sorted = Categories
            .SelectMany(c => c.Options.Select(o => (Category: c.Name, Option: o)))
            .Where(x => x.Option.SelectedValueName != null)
            .OrderBy(x => x.Category, StringComparer.Ordinal)
            .ThenBy (x => x.Option.OptionCode, StringComparer.Ordinal);

        foreach (var (_, opt) in sorted)
        {
            Selections.Add($"{opt.OptionCode}: {opt.SelectedValueName}");
            total++;
        }
        SelectedCount = total;

        var effective = GetEffectiveKeys();
        foreach (var key in effective
                     .Where(k => OptionRoleRules.IsDrawing(_allOptions.TryGetValue(k.OptionCode, out var o) ? o : null))
                     .OrderBy(k => k.OptionCode, StringComparer.Ordinal)
                     .ThenBy (k => k.ValueName,  StringComparer.Ordinal))
            Selections.Add($"{DrawingLinePrefix}{key.OptionCode}: {key.ValueName}");

        foreach (var key in _fixedSelection
                     .OrderBy(k => k.OptionCode, StringComparer.Ordinal)
                     .ThenBy (k => k.ValueName,  StringComparer.Ordinal))
            Selections.Add($"{FixedLinePrefix}{key.OptionCode}: {key.ValueName}");

        foreach (var c in Categories)
            c.RefreshSelectedCount();
    }
}
