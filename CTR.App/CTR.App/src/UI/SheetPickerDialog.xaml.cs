// =============================================================================
// CTR.App — Sheet Picker Dialog
// =============================================================================
// Multi-select sheet picker with live filter + select-all/none. Used by
// CopyViews2SheetCommand to choose target sheets for a viewport copy.
//
// Each row is a CheckBox bound two-way to a SheetPickItem.IsSelected, so
// clicks toggle the item directly. The filter narrows the visible items by
// substring match on "{Number} {Name}" — selection state persists across
// filter changes (filtering doesn't clear ticks).
// =============================================================================

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Autodesk.Revit.DB;

namespace CTR.App.UI;

public partial class SheetPickerDialog : Window
{
    private readonly List<SheetPickItem> _all;
    private readonly ObservableCollection<SheetPickItem> _visible = new();

    /// <summary>The sheets the user ticked at OK time. Empty on Cancel.</summary>
    public IReadOnlyList<ViewSheet> SelectedSheets { get; private set; } = Array.Empty<ViewSheet>();

    public SheetPickerDialog(string title, string prompt,
                             IEnumerable<ViewSheet> sheets,
                             ViewSheet? excludeSheet = null)
    {
        InitializeComponent();
        Title           = title;
        PromptText.Text = prompt;

        _all = sheets
            .Where(s => excludeSheet == null || s.Id != excludeSheet.Id)
            .OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase)
            .Select(s => new SheetPickItem(s))
            .ToList();

        // Re-bind each item's PropertyChanged so we can keep the counter live.
        foreach (var item in _all)
            item.PropertyChanged += Item_PropertyChanged;

        Items.ItemsSource = _visible;
        RefreshVisible();
        UpdateCountText();
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SheetPickItem.IsSelected))
            UpdateCountText();
    }

    // -------------------------------------------------------------------------
    // Filter
    // -------------------------------------------------------------------------

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
        => RefreshVisible();

    private void RefreshVisible()
    {
        string filter = (FilterBox?.Text ?? string.Empty).Trim();
        _visible.Clear();
        foreach (var item in _all)
        {
            if (filter.Length == 0 ||
                item.Display.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _visible.Add(item);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Select-all / none — apply to currently VISIBLE items only, so a filter
    // can scope the bulk action.
    // -------------------------------------------------------------------------

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _visible) item.IsSelected = true;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _visible) item.IsSelected = false;
    }

    private void UpdateCountText()
    {
        int sel   = _all.Count(i => i.IsSelected);
        int total = _all.Count;
        CountText.Text = $"{sel} of {total} selected";
    }

    // -------------------------------------------------------------------------
    // Submit
    // -------------------------------------------------------------------------

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var picked = _all.Where(i => i.IsSelected).Select(i => i.Sheet).ToList();
        if (picked.Count == 0)
        {
            MessageBox.Show(this, "Pick at least one sheet.",
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        SelectedSheets = picked;
        DialogResult   = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

/// <summary>Row VM for SheetPickerDialog — IsSelected is two-way bound.</summary>
public sealed class SheetPickItem : INotifyPropertyChanged
{
    public ViewSheet Sheet   { get; }
    public string    Display { get; }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnChanged(); } }
    }

    public SheetPickItem(ViewSheet sheet)
    {
        Sheet   = sheet;
        Display = $"{sheet.SheetNumber}  —  {sheet.Name}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? n = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
