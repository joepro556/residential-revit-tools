// =============================================================================
// CTR.App — Smart Filter Dialog (code-behind)
// =============================================================================
// Modal companion to SmartFilterCommand. The window only ever READS the
// Document (safe here: ShowDialog blocks inside the command's API context, so
// every handler below still runs on the API thread with a valid context).
//
// Flow: check categories → Pick gathers the working set from the active view
// (skipped when the command seeded a pre-existing selection) → the Type /
// Instance lists show the parameters found on that set → picking a parameter
// fills its value dropdown with the distinct values present → Filter counts
// the matches → Apply hands the matching ids back to the command, which sets
// them as the Revit selection.
//
// One parameter per column, criteria AND-ed. For multi-parameter narrowing the
// user re-runs the tool: the applied selection seeds the next round.
// =============================================================================

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using CTR.App.SmartFilter;

namespace CTR.App.UI;

public partial class SmartFilterDialog : Window
{
    private readonly Document _doc;
    private readonly Autodesk.Revit.DB.View _view;
    private readonly List<CategoryItem> _categories;

    private List<Element> _working = new();

    /// <summary>Element ids to select in Revit — valid when DialogResult is true.</summary>
    public IList<ElementId> ResultIds { get; private set; } = Array.Empty<ElementId>();

    public SmartFilterDialog(
        Document doc,
        Autodesk.Revit.DB.View view,
        IReadOnlyList<CategoryEntry> viewCategories,
        IReadOnlyList<Element> preSelected)
    {
        InitializeComponent();
        _doc  = doc;
        _view = view;

        _categories = viewCategories
            .Select(c => new CategoryItem(c.Id, $"{c.Name}  ({c.Count})"))
            .ToList();

        // A pre-existing selection can contain categories the active view
        // doesn't show (multi-view selection) — surface those too so the
        // checked set faithfully describes the working set.
        var known = _categories.Select(c => c.Id).ToHashSet();
        foreach (var extra in preSelected
                     .GroupBy(e => e.Category!.Id)
                     .Where(g => !known.Contains(g.Key)))
        {
            _categories.Add(new CategoryItem(
                extra.Key, $"{extra.First().Category!.Name}  ({extra.Count()})"));
        }

        CategoryCombo.ItemsSource = _categories;

        if (preSelected.Count > 0)
        {
            var selCats = preSelected.Select(e => e.Category!.Id).ToHashSet();
            foreach (var c in _categories)
                c.IsChecked = selCats.Contains(c.Id);
            SetWorkingSet(preSelected.ToList());
        }
        UpdateCategorySummary();
    }

    // -------------------------------------------------------------------------
    // Working set
    // -------------------------------------------------------------------------

    private void SetWorkingSet(List<Element> elements)
    {
        _working = elements;
        SelectedCount.Text = _working.Count.ToString();

        TypeList.ItemsSource     = SmartFilterEngine.TypeParameterNames(_doc, _working);
        InstanceList.ItemsSource = SmartFilterEngine.InstanceParameterNames(_working);

        ResetValueCombo(TypeValueCombo);
        ResetValueCombo(InstanceValueCombo);
        InvalidateFilterResult();

        bool any = _working.Count > 0;
        FilterButton.IsEnabled = any;
        ApplyButton.IsEnabled  = any;
    }

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        var checkedIds = _categories.Where(c => c.IsChecked).Select(c => c.Id).ToList();
        if (checkedIds.Count == 0)
        {
            MessageBox.Show(this,
                "Check at least one category in the dropdown first.",
                "Smart Filter", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetWorkingSet(SmartFilterEngine.CollectByCategories(_doc, _view, checkedIds));
    }

    private void CategoryCheck_Changed(object sender, RoutedEventArgs e)
        => UpdateCategorySummary();

    private void UpdateCategorySummary()
    {
        int n = _categories.Count(c => c.IsChecked);
        CategoryCombo.Text = n switch
        {
            0 => "Categories",
            1 => _categories.First(c => c.IsChecked).Display,
            _ => $"{n} categories",
        };
    }

    // -------------------------------------------------------------------------
    // Parameter / value pickers
    // -------------------------------------------------------------------------

    private void TypeList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TypeList.SelectedItem is string name)
            FillValueCombo(TypeValueCombo, SmartFilterEngine.TypeValues(_doc, _working, name));
        else
            ResetValueCombo(TypeValueCombo);
        InvalidateFilterResult();
    }

    private void InstanceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (InstanceList.SelectedItem is string name)
            FillValueCombo(InstanceValueCombo, SmartFilterEngine.InstanceValues(_doc, _working, name));
        else
            ResetValueCombo(InstanceValueCombo);
        InvalidateFilterResult();
    }

    private void ValueCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => InvalidateFilterResult();

    private static void FillValueCombo(ComboBox combo, List<string> values)
    {
        combo.ItemsSource = values;
        combo.IsEnabled   = values.Count > 0;
        // Auto-pick a lone value; otherwise leave the choice to the user.
        combo.SelectedIndex = values.Count == 1 ? 0 : -1;
    }

    private static void ResetValueCombo(ComboBox combo)
    {
        combo.ItemsSource = null;
        combo.IsEnabled   = false;
    }

    /// <summary>Criteria changed since the last Filter run — blank the count
    /// so a stale number can't masquerade as the current result.</summary>
    private void InvalidateFilterResult()
        => FilteredCount.Text = "—";

    // -------------------------------------------------------------------------
    // Filter / Apply
    // -------------------------------------------------------------------------

    private List<Element> RunFilter()
    {
        var filtered = SmartFilterEngine.Filter(
            _doc, _working,
            typeParam:  TypeList.SelectedItem as string,
            typeValue:  TypeValueCombo.SelectedItem as string,
            instParam:  InstanceList.SelectedItem as string,
            instValue:  InstanceValueCombo.SelectedItem as string);
        FilteredCount.Text = filtered.Count.ToString();
        return filtered;
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
        => RunFilter();

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        // Always recompute — Apply must reflect the criteria on screen, not
        // the last time Filter happened to be clicked.
        var filtered = RunFilter();
        if (filtered.Count == 0)
        {
            MessageBox.Show(this,
                "No elements match the current filter — nothing to select.",
                "Smart Filter", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ResultIds    = filtered.Select(el => el.Id).ToList();
        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
        => DialogResult = false;

    // -------------------------------------------------------------------------

    /// <summary>Row model for the category checkbox dropdown.</summary>
    private sealed class CategoryItem : INotifyPropertyChanged
    {
        private bool _isChecked;

        public CategoryItem(ElementId id, string display)
        {
            Id      = id;
            Display = display;
        }

        public ElementId Id      { get; }
        public string    Display { get; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
