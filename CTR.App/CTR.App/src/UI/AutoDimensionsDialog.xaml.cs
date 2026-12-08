// =============================================================================
// CTR.App — Auto Dimensions Dialog
// =============================================================================
// Modal settings dialog for the Auto Dimensions command. Lets the user:
//   • Pick the model elements to dimension ("> Select" — the dialog closes so
//     PickObjects can run, then the command reopens it; same round-trip as
//     Frame Walls' "Select Walls").
//   • Check which supported categories (walls / doors / windows) to include.
//   • Choose the Dimension Type.
//
// The layout itself is fixed (the by-side architectural scheme — see
// DimensionEngine); there are no style / alignment / direction options.
// AutoDimensionsSelection carries the control values across the Select round
// trip so nothing is lost.
// =============================================================================

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Autodesk.Revit.DB;
using CTR.App.AutoDimension;

namespace CTR.App.UI;

/// <summary>What the user chose when the Auto Dimensions dialog closed.</summary>
public enum AutoDimensionsAction { Cancel, PickElements, Create, EraseAll }

/// <summary>
/// Dialog control state — passed in as initial values and read back out on
/// close. Carrying it through a Select round trip preserves every choice.
/// </summary>
public sealed record AutoDimensionsSelection(
    IReadOnlyList<ElementId> PickedIds,
    ISet<BuiltInCategory>    CheckedCategories,
    ElementId?               DimTypeId)
{
    public static AutoDimensionsSelection Default() => new(
        PickedIds:         new List<ElementId>(),
        CheckedCategories: new HashSet<BuiltInCategory>(),
        DimTypeId:         null);
}

public partial class AutoDimensionsDialog : Window
{
    private readonly ObservableCollection<CategoryRow> _categories = new();
    private readonly List<DimTypeItem> _dimTypes;

    public AutoDimensionsAction    Action { get; private set; } = AutoDimensionsAction.Cancel;
    public AutoDimensionsSelection CurrentState { get; private set; }

    public AutoDimensionsDialog(Document doc, AutoDimensionsSelection state)
    {
        InitializeComponent();
        CurrentState = state;

        // Categories are chosen FIRST, then "> Select" only lets the user pick
        // elements of the checked categories. So every category is checkable up
        // front; default to all checked on first open.
        foreach (var c in AutoDimensionCategories.Supported)
        {
            bool isChecked = state.CheckedCategories.Count == 0
                             || state.CheckedCategories.Contains(c.Category);
            _categories.Add(new CategoryRow
            {
                Category  = c.Category,
                Display   = c.Display,
                IsEnabled = true,
                IsChecked = isChecked,
            });
        }
        CategoryList.ItemsSource = _categories;

        // Dimension types — linear styles only.
        _dimTypes = new FilteredElementCollector(doc)
            .OfClass(typeof(DimensionType))
            .Cast<DimensionType>()
            .Where(IsLinear)
            .OrderBy(t => t.Name, System.StringComparer.OrdinalIgnoreCase)
            .Select(t => new DimTypeItem(t))
            .ToList();
        DimTypeCombo.ItemsSource       = _dimTypes;
        DimTypeCombo.DisplayMemberPath = nameof(DimTypeItem.Display);
        DimTypeCombo.SelectedItem =
            _dimTypes.FirstOrDefault(t => t.Type.Id == state.DimTypeId)
            ?? _dimTypes.FirstOrDefault();

        UpdateQty();
        EraseAllButton.IsEnabled = HasDimensions(doc);
    }

    private void UpdateQty() => QtyText.Text = CurrentState.PickedIds.Count.ToString("000");

    private AutoDimensionsSelection CaptureState() => new(
        PickedIds:         CurrentState.PickedIds,
        CheckedCategories: new HashSet<BuiltInCategory>(
                               _categories.Where(r => r.IsChecked).Select(r => r.Category)),
        DimTypeId:         (DimTypeCombo.SelectedItem as DimTypeItem)?.Type.Id);

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        if (_categories.All(r => !r.IsChecked))
        {
            Info("Check at least one category before selecting elements — only "
               + "elements of the checked categories can be picked.");
            return;
        }
        Action       = AutoDimensionsAction.PickElements;
        CurrentState = CaptureState();
        DialogResult = true;
        Close();
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        var checkedPresent = _categories.Where(r => r.IsChecked && r.IsEnabled).ToList();

        if (CurrentState.PickedIds.Count == 0)
        {
            Info("No elements selected. Click \"> Select\" to pick the elements to dimension.");
            return;
        }
        if (checkedPresent.Count == 0)
        {
            Info("Check at least one category to include in the dimensioning run.");
            return;
        }
        if (DimTypeCombo.SelectedItem is not DimTypeItem)
        {
            Info("Pick a Dimension Type.");
            return;
        }

        Action       = AutoDimensionsAction.Create;
        CurrentState = CaptureState();
        DialogResult = true;
        Close();
    }

    private void EraseAll_Click(object sender, RoutedEventArgs e)
    {
        Action       = AutoDimensionsAction.EraseAll;
        CurrentState = CaptureState();
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Action       = AutoDimensionsAction.Cancel;
        DialogResult = false;
        Close();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static bool IsLinear(DimensionType t)
    {
        try { return t.StyleType == DimensionStyleType.Linear; }
        catch { return false; }
    }

    private static bool HasDimensions(Document doc)
        => new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Any();

    private void Info(string msg) =>
        MessageBox.Show(this, msg, Title, MessageBoxButton.OK, MessageBoxImage.Information);

    private sealed class CategoryRow
    {
        public BuiltInCategory Category  { get; set; }
        public string          Display   { get; set; } = "";
        public bool            IsEnabled { get; set; }
        public bool            IsChecked { get; set; }
    }

    private sealed class DimTypeItem
    {
        public DimensionType Type    { get; }
        public string        Display { get; }
        public DimTypeItem(DimensionType t) { Type = t; Display = t.Name; }
    }
}
