// =============================================================================
// CTR.App — Purge Schema Dialog (code-behind)
// =============================================================================
// Multi-select dialog. Caller hands in the inventory (PurgeItem list); on OK,
// SelectedItems exposes only the checked rows.
// =============================================================================

using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;

namespace CTR.App.UI;

public partial class PurgeSchemaDialog : Window
{
    public ObservableCollection<PurgeItem> Items { get; }

    public List<PurgeItem> SelectedItems { get; private set; } = new();

    public PurgeSchemaDialog(IEnumerable<PurgeItem> items)
    {
        InitializeComponent();
        Items = new ObservableCollection<PurgeItem>(items);
        DataContext = this;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in Items) i.IsSelected = true;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var i in Items) i.IsSelected = false;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        SelectedItems = new List<PurgeItem>();
        foreach (var i in Items)
            if (i.IsSelected) SelectedItems.Add(i);

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
