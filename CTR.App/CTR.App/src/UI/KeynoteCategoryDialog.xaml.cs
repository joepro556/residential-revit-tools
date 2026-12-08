// =============================================================================
// CTR.App — Keynote Category Dialog
// =============================================================================
// Add / edit one keynote category: key, title and PARENT (explicit hierarchy —
// "01" can live under section "00"). The parent list excludes the category
// itself and everything beneath it, so no cycles can be entered.
// =============================================================================

using System.Windows;
using CTR.App.Keynotes;

namespace CTR.App.UI;

public partial class KeynoteCategoryDialog : Window
{
    private const string NoParent = "(top level — section)";

    private readonly KeynoteDatabase  _db;
    private readonly KeynoteCategory? _editing;

    public string Key    { get; private set; } = string.Empty;
    public string Title2 { get; private set; } = string.Empty;
    /// <summary>Chosen parent key; empty = top level.</summary>
    public string Parent { get; private set; } = string.Empty;

    /// <param name="editing">Category being edited, or null when adding.</param>
    /// <param name="initialParent">Preselected parent key for a new category.</param>
    public KeynoteCategoryDialog(KeynoteDatabase db, KeynoteCategory? editing, string initialParent)
    {
        InitializeComponent();
        _db      = db;
        _editing = editing;
        Title    = editing == null ? "New Category" : "Edit Category";

        ParentBox.Items.Add(NoParent);
        foreach (var c in db.Categories.OrderBy(c => c.Key, KeynoteKeys.Comparer))
        {
            if (editing != null && db.IsWithin(c, editing)) continue;   // self or descendant
            ParentBox.Items.Add(Label(db, c));
        }

        string wantParent = editing != null ? (db.ParentOf(editing)?.Key ?? string.Empty) : initialParent;
        var wantCat = wantParent.Length > 0 ? db.FindCategory(wantParent) : null;
        ParentBox.SelectedItem = wantCat != null && ParentBox.Items.Contains(Label(db, wantCat))
            ? Label(db, wantCat) : NoParent;

        KeyBox.Text   = editing?.Key   ?? string.Empty;
        TitleBox.Text = editing?.Title ?? string.Empty;

        Loaded += (_, _) => { KeyBox.Focus(); KeyBox.SelectAll(); };
    }

    private static string Label(KeynoteDatabase db, KeynoteCategory c)
        => string.Join(" › ", db.PathTo(c).Select(p => p.Key)) + (c.Title.Length > 0 ? $"   {c.Title}" : string.Empty);

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string key = KeynoteKeys.Normalize(KeyBox.Text);
        if (key.Length == 0) { Fail("Enter a key."); return; }
        var clash = _db.FindCategory(key);
        if (clash != null && !ReferenceEquals(clash, _editing)) { Fail($"Category {key} already exists."); return; }

        string parent = string.Empty;
        if (ParentBox.SelectedItem is string sel && sel != NoParent)
        {
            // Label = "00 › 01   Title" → last key of the path.
            string path = sel.Split(new[] { "   " }, StringSplitOptions.None)[0];
            parent = path.Split(new[] { " › " }, StringSplitOptions.None)[^1].Trim();
        }
        if (string.Equals(parent, key, StringComparison.OrdinalIgnoreCase)) { Fail("A category can't be its own parent."); return; }

        Key = key; Title2 = (TitleBox.Text ?? string.Empty).Trim(); Parent = parent;
        DialogResult = true;
        Close();
    }

    private void Fail(string message)
    {
        ErrorText.Text       = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
