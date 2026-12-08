// =============================================================================
// CTR.App — Keynote Editor (code-behind)
// =============================================================================
// Database-style editor for the office keynote library (Keynotes.json):
// category tree on the left (sections → categories → sub-categories, by the
// EXPLICIT parent recorded on each category, like Revit's keynote table),
// editable keynote grid on the right (Key / Category / Description / Notes /
// Retired), search, Revit keynote .txt import/export. Pure WPF + file I/O —
// no Revit API, so it opens both from the ribbon (modal over Revit) and from
// the modeless palette.
//
// Edits live in memory until Save & Close, which validates (non-empty, unique
// keys) and rewrites the JSON.
// =============================================================================

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using CTR.App.Keynotes;
using Microsoft.Win32;
using TextBox = System.Windows.Controls.TextBox;
using TreeViewItem = System.Windows.Controls.TreeViewItem;

namespace CTR.App.UI;

public partial class KeynoteEditorDialog : Window
{
    private readonly KeynoteDatabase _db;

    private readonly ObservableCollection<KeynoteRow> _rows = new();
    private readonly ListCollectionView _view;

    /// <summary>Category whose keynotes (and descendants') the grid shows; null = all.</summary>
    private KeynoteCategory? _selectedCategory;

    public KeynoteEditorDialog(string? libraryRoot)
    {
        InitializeComponent();
        _db = KeynoteDatabase.Load(libraryRoot);

        PathText.Text = (_db.LoadedFromDisk ? "Editing " : "New database → ") + _db.Path;

        foreach (var k in _db.Keynotes) _rows.Add(KeynoteRow.From(k));
        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_rows);
        _view.CustomSort = new RowComparer();
        _view.Filter     = RowPasses;
        KeynoteGrid.ItemsSource = _view;

        RefreshCategoryColumn();
        RebuildCategoryTree();
        UpdateHeader();
    }

    // -------------------------------------------------------------------------
    // Category tree
    // -------------------------------------------------------------------------

    private void RebuildCategoryTree(string? selectKey = null)
    {
        selectKey ??= _selectedCategory?.Key;
        CategoryTree.Items.Clear();

        var all = new TreeViewItem { Header = "All keynotes", IsExpanded = true, FontWeight = FontWeights.SemiBold };
        CategoryTree.Items.Add(all);

        _db.SortAll();
        var nodes = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var cat in _db.Categories)
        {
            nodes[cat.Key] = new TreeViewItem
            {
                Header     = cat.Title.Length > 0 ? $"{cat.Key}   {cat.Title}" : cat.Key,
                Tag        = cat,
                IsExpanded = true,
                FontWeight = FontWeights.Normal,
            };
        }

        TreeViewItem? toSelect = null;
        foreach (var cat in _db.Categories)
        {
            var node   = nodes[cat.Key];
            var parent = _db.ParentOf(cat);
            if (parent != null && nodes.TryGetValue(parent.Key, out var parentNode)
                && !ReferenceEquals(parentNode, node) && !_db.IsWithin(parent, cat))
                parentNode.Items.Add(node);
            else
                all.Items.Add(node);

            if (selectKey != null && string.Equals(cat.Key, selectKey, StringComparison.OrdinalIgnoreCase))
                toSelect = node;
        }

        (toSelect ?? all).IsSelected = true;
    }

    private void CategoryTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) => Safe(() =>
    {
        _selectedCategory = (CategoryTree.SelectedItem as TreeViewItem)?.Tag as KeynoteCategory;
        if (RenameCategoryButton != null) RenameCategoryButton.IsEnabled = _selectedCategory != null;
        if (DeleteCategoryButton != null) DeleteCategoryButton.IsEnabled = _selectedCategory != null;
        RefreshView();
    });

    /// <summary>
    /// Re-filter / re-sort the grid SAFELY. A WPF DataGrid leaves its row in
    /// edit mode when focus goes elsewhere (the tree, a button), and
    /// ListCollectionView.Refresh() throws "'Refresh' is not allowed during an
    /// AddNew or EditItem transaction" in that state — an exception that, out
    /// of a WPF handler inside Revit, brings Revit down. So: commit any
    /// pending edit first, then refresh only when the view is idle.
    /// </summary>
    private void RefreshView()
    {
        if (_view == null) return;
        try
        {
            if (_view.IsEditingItem || _view.IsAddingNew)
            {
                KeynoteGrid?.CommitEdit(DataGridEditingUnit.Row, true);
                if (_view.IsEditingItem) _view.CommitEdit();
                if (_view.IsAddingNew)   _view.CommitNew();
            }
            if (!_view.IsEditingItem && !_view.IsAddingNew)
                _view.Refresh();
        }
        catch (InvalidOperationException)
        {
            // Still mid-edit (e.g. a validation failure) — the next
            // RowEditEnding refresh catches up.
        }
        UpdateHeader();
    }

    /// <summary>Run a UI action, reporting any failure in a message box
    /// instead of letting it escape into Revit's message loop.</summary>
    private void Safe(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Keynote Editor", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateHeader()
    {
        if (KeynotesHeader == null) return;
        int shown = _view.Count;
        KeynotesHeader.Text = _selectedCategory == null
            ? $"Keynotes ({shown} of {_rows.Count})"
            : $"{string.Join(" › ", _db.PathTo(_selectedCategory).Select(c => c.Key))}  {_selectedCategory.Title}   ({shown} keynotes)";
    }

    /// <summary>The Category column's dropdown: every category key (+ blank =
    /// infer from the key prefix). Rebuilt whenever categories change.</summary>
    private void RefreshCategoryColumn()
    {
        var keys = new List<string> { string.Empty };
        keys.AddRange(_db.Categories.OrderBy(c => c.Key, KeynoteKeys.Comparer).Select(c => c.Key));
        CategoryColumn.ItemsSource = keys;
    }

    private void AddCategory_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        RefreshView();   // commit any pending grid edit first
        var dlg = new KeynoteCategoryDialog(_db, null, _selectedCategory?.Key ?? string.Empty) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        _db.Categories.Add(new KeynoteCategory { Key = dlg.Key, Title = dlg.Title2, Parent = dlg.Parent });
        RefreshCategoryColumn();
        RebuildCategoryTree(dlg.Key);
    });

    private void RenameCategory_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var cat = _selectedCategory;
        if (cat == null) return;
        RefreshView();

        var dlg = new KeynoteCategoryDialog(_db, cat, string.Empty) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        string oldKey = cat.Key, newKey = dlg.Key;
        cat.Title  = dlg.Title2;
        cat.Parent = dlg.Parent;

        if (!string.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase))
        {
            cat.Key = newKey;

            // Children point at the parent BY KEY — always follow the rename.
            foreach (var c in _db.Categories.Where(c => string.Equals(c.Parent, oldKey, StringComparison.OrdinalIgnoreCase)))
                c.Parent = newKey;
            foreach (var r in _rows.Where(r => string.Equals(r.Parent, oldKey, StringComparison.OrdinalIgnoreCase)))
                r.Parent = newKey;

            // Optionally re-number keys that carry the old key as a dotted prefix.
            string oldPrefix = oldKey + ".";
            int prefixed = _rows.Count(r => r.Key.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                         + _db.Categories.Count(c => c.Key.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase));
            if (prefixed > 0 && MessageBox.Show(this,
                    $"{prefixed} key(s) start with \"{oldPrefix}\". Re-number them to \"{newKey}.\" as well?\n\n"
                  + "Keys already placed on drawings will NOT follow — they keep the old number.",
                    "Edit Category", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                foreach (var r in _rows.Where(r => r.Key.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)))
                    r.Key = newKey + "." + r.Key[oldPrefix.Length..];
                foreach (var c in _db.Categories.Where(c => c.Key.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)))
                    c.Key = newKey + "." + c.Key[oldPrefix.Length..];
            }
        }

        RefreshCategoryColumn();
        RebuildCategoryTree(newKey);
        RefreshView();
    });

    private void DeleteCategory_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var cat = _selectedCategory;
        if (cat == null) return;
        RefreshView();
        string parentKey = _db.ParentOf(cat)?.Key ?? string.Empty;
        if (MessageBox.Show(this,
                $"Remove category {cat.Key} \"{cat.Title}\"?\n\nIts sub-categories and keynotes move up to "
              + (parentKey.Length > 0 ? $"{parentKey}." : "the top level."),
                "Delete Category", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        foreach (var c in _db.Categories.Where(c => string.Equals(c.Parent, cat.Key, StringComparison.OrdinalIgnoreCase)))
            c.Parent = parentKey;
        foreach (var r in _rows.Where(r => string.Equals(r.Parent, cat.Key, StringComparison.OrdinalIgnoreCase)))
            r.Parent = parentKey;

        _db.Categories.Remove(cat);
        _selectedCategory = null;
        RefreshCategoryColumn();
        RebuildCategoryTree(parentKey);
    });

    // -------------------------------------------------------------------------
    // Keynote grid
    // -------------------------------------------------------------------------

    private KeynoteCategory? CategoryOfRow(KeynoteRow r)
    {
        if (r.Parent.Length > 0)
        {
            var c = _db.FindCategory(r.Parent);
            if (c != null) return c;
        }
        return _db.CategoryByPrefix(r.Key);
    }

    private bool RowPasses(object o)
    {
        if (o is not KeynoteRow r) return false;
        if (_selectedCategory != null)
        {
            var c = CategoryOfRow(r);
            if (c == null || !_db.IsWithin(c, _selectedCategory)) return false;
        }

        string filter = (SearchBox?.Text ?? string.Empty).Trim();
        if (filter.Length == 0) return true;
        return r.Key.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
            || r.Text.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
            || r.Notes.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_view == null) return;   // fires during InitializeComponent
        Safe(RefreshView);
    }

    private void KeynoteGrid_RowEditEnding(object sender, DataGridRowEditEndingEventArgs e)
    {
        // Re-sort / re-filter after the edit lands. Deferred at Background
        // priority so the DataGrid has finished committing the row first
        // (RefreshView is a no-op if it's somehow still editing).
        Dispatcher.BeginInvoke(new Action(() => Safe(RefreshView)),
                               System.Windows.Threading.DispatcherPriority.Background);
    }

    private void AddKeynote_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        RefreshView();   // commits the row the user may still be typing in

        string parent = _selectedCategory?.Key ?? string.Empty;
        var row = new KeynoteRow { Key = NextKey(parent), Parent = parent };
        _rows.Add(row);
        RefreshView();

        KeynoteGrid.SelectedItem = row;
        KeynoteGrid.ScrollIntoView(row);
        KeynoteGrid.CurrentCell = new DataGridCellInfo(row, KeynoteGrid.Columns[2]);
        KeynoteGrid.BeginEdit();
    });

    /// <summary>Next free "&lt;category&gt;.NN" (two-digit, zero-padded) among the
    /// keynotes of that category; bare "NN" when there's no category.</summary>
    private string NextKey(string categoryKey)
    {
        string p = categoryKey.Length > 0 ? categoryKey + "." : string.Empty;
        int max = 0;
        foreach (var r in _rows)
        {
            if (!r.Key.StartsWith(p, StringComparison.OrdinalIgnoreCase)) continue;
            string rest = r.Key[p.Length..];
            if (rest.Contains('.')) continue;   // deeper level
            if (int.TryParse(rest, out int n)) max = Math.Max(max, n);
        }
        return p + (max + 1).ToString("00");
    }

    private void DeleteKeynote_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        RefreshView();
        var selected = KeynoteGrid.SelectedItems.OfType<KeynoteRow>().ToList();
        if (selected.Count == 0) return;
        if (MessageBox.Show(this,
                $"Delete {selected.Count} keynote(s)?\n\nTags already placed with these keys keep the number but "
              + "lose their schedule description. Marking them Retired instead hides them from the palette while "
              + "existing sheets still schedule correctly.",
                "Delete Keynotes", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        foreach (var r in selected) _rows.Remove(r);
        UpdateHeader();
    });

    // -------------------------------------------------------------------------
    // Import / export
    // -------------------------------------------------------------------------

    private void Import_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        RefreshView();
        var dlg = new OpenFileDialog
        {
            Title  = "Import Keynotes",
            Filter = "Keynote table (*.txt;*.csv)|*.txt;*.csv|Revit keynote table (*.txt)|*.txt|CSV (*.csv)|*.csv|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        var answer = MessageBox.Show(this,
            "Overwrite the description of keys that already exist in the database?\n\n"
          + "No = keep existing entries, add only new keys.",
            "Import Keynotes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;

        try
        {
            SyncRowsToDatabase();
            var (nc, nk) = _db.ImportRevitKeynoteFile(dlg.FileName, answer == MessageBoxResult.Yes);
            ReloadRowsFromDatabase();
            MessageBox.Show(this, $"Imported {nc} categor{(nc == 1 ? "y" : "ies")} and {nk} keynote(s).",
                "Import Keynotes", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Import failed:\n" + ex.Message, "Import Keynotes",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    });

    private void Export_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        RefreshView();
        var dlg = new SaveFileDialog
        {
            Title    = "Export Revit Keynote Table",
            Filter   = "Revit keynote table (*.txt)|*.txt",
            FileName = "Keynotes.txt",
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            SyncRowsToDatabase();
            _db.ExportRevitKeynoteFile(dlg.FileName);
            MessageBox.Show(this, "Exported to:\n" + dlg.FileName, "Export Keynotes",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Export failed:\n" + ex.Message, "Export Keynotes",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    });

    // -------------------------------------------------------------------------
    // Save / cancel
    // -------------------------------------------------------------------------

    private void SyncRowsToDatabase()
    {
        _db.Keynotes = _rows.Select(r => r.ToEntry()).ToList();
        _db.SortAll();
    }

    private void ReloadRowsFromDatabase()
    {
        _rows.Clear();
        foreach (var k in _db.Keynotes) _rows.Add(KeynoteRow.From(k));
        RefreshCategoryColumn();
        RebuildCategoryTree();
        RefreshView();
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        RefreshView();   // commits any row still being edited

        // Validate: non-empty, unique keys.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _rows)
        {
            r.Key = KeynoteKeys.Normalize(r.Key);
            if (r.Key.Length == 0)
            {
                MessageBox.Show(this, "Every keynote needs a key.", "Keynote Editor",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!seen.Add(r.Key))
            {
                MessageBox.Show(this, $"The key {r.Key} is used more than once.", "Keynote Editor",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        SyncRowsToDatabase();
        string? err = _db.Save();
        if (err != null)
        {
            MessageBox.Show(this, err, "Keynote Editor", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        DialogResult = true;
        Close();
    });

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    // -------------------------------------------------------------------------
    // Row model
    // -------------------------------------------------------------------------

    private sealed class RowComparer : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
            => KeynoteKeys.Compare((x as KeynoteRow)?.Key, (y as KeynoteRow)?.Key);
    }

    public sealed class KeynoteRow : INotifyPropertyChanged
    {
        private string _key = string.Empty, _text = string.Empty, _notes = string.Empty, _parent = string.Empty;
        private bool _retired;

        public string Key     { get => _key;     set { if (_key != value)     { _key = value ?? string.Empty;     Changed(nameof(Key)); } } }
        public string Parent  { get => _parent;  set { if (_parent != value)  { _parent = value ?? string.Empty;  Changed(nameof(Parent)); } } }
        public string Text    { get => _text;    set { if (_text != value)    { _text = value ?? string.Empty;    Changed(nameof(Text)); } } }
        public string Notes   { get => _notes;   set { if (_notes != value)   { _notes = value ?? string.Empty;   Changed(nameof(Notes)); } } }
        public bool   Retired { get => _retired; set { if (_retired != value) { _retired = value;                 Changed(nameof(Retired)); } } }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

        public static KeynoteRow From(KeynoteEntry k) => new()
        {
            Key = k.Key, Parent = k.Parent, Text = k.Text, Notes = k.Notes, Retired = k.Retired,
        };

        public KeynoteEntry ToEntry() => new()
        {
            Key = KeynoteKeys.Normalize(Key), Parent = KeynoteKeys.Normalize(Parent),
            Text = (Text ?? string.Empty).Trim(), Notes = (Notes ?? string.Empty).Trim(), Retired = Retired,
        };
    }
}
