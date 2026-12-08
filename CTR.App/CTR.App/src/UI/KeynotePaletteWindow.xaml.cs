// =============================================================================
// CTR.App — Keynote Palette (code-behind)
// =============================================================================
// MODELESS catalog-style palette for placing CT-R keynotes. Mirrors the
// Content Browser flow: pick a keynote → click elements in the view → ESC →
// pick the next keynote. The tree renders from the office Keynotes.json
// (no Document access on the WPF thread); every Revit operation — the pick
// loop (KeynotePlacementSession) and the schedule sweep — is queued through
// one DelegateExternalEventHandler.
//
// Clicking a different keynote WHILE the pick loop runs just swaps what the
// next pick places (the session re-reads PendingKey every iteration), so the
// palette works even without pressing ESC between keynotes.
// =============================================================================

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Autodesk.Revit.UI;
using CTR.App.DockablePanes;
using CTR.App.Keynotes;
using TextBox = System.Windows.Controls.TextBox;
using TreeViewItem = System.Windows.Controls.TreeViewItem;

namespace CTR.App.UI;

public partial class KeynotePaletteWindow : Window
{
    private readonly UIApplication                _uiApp;
    private readonly DelegateExternalEventHandler _handler;
    private readonly ExternalEvent                _externalEvent;
    private readonly KeynotePlacementSession      _session;

    private KeynoteDatabase _db = new();

    public KeynotePaletteWindow(UIApplication uiApp)
    {
        InitializeComponent();
        _uiApp = uiApp;

        _handler       = new DelegateExternalEventHandler("Keynotes");
        _externalEvent = ExternalEvent.Create(_handler);
        _session       = new KeynotePlacementSession(uiApp);
        _session.Status += SetStatus;

        Closed += (_, _) =>
        {
            _session.PendingKey = null;   // a running loop ends at its next pick
            _externalEvent.Dispose();
        };

        ReloadDatabase();
    }

    // -------------------------------------------------------------------------
    // Database + tree
    // -------------------------------------------------------------------------

    private void ReloadDatabase()
    {
        _db = KeynoteDatabase.Load(FamilyBrowserConfig.GetLibraryPath());
        _session.Database = _db;
        RebuildTree();
        SetStatus(_db.LoadedFromDisk
            ? $"{_db.Keynotes.Count(k => !k.Retired)} keynotes loaded."
            : $"No keynote database yet — use Edit Keynotes… to create {_db.Path}");
    }

    private void RebuildTree()
    {
        string? selectedKey = SelectedEntry()?.Key;
        string filter = (SearchBox?.Text ?? string.Empty).Trim();
        bool filtering = filter.Length > 0;

        KeynoteTree.Items.Clear();

        // Category nodes, nested by their (explicit or prefix-inferred) parent.
        // Two passes: every node exists before any is attached, so the order
        // in the file doesn't matter.
        var nodes = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        var cats  = _db.Categories.OrderBy(c => c.Key, KeynoteKeys.Comparer).ToList();
        foreach (var cat in cats)
        {
            nodes[cat.Key] = new TreeViewItem
            {
                Header     = CategoryHeader(cat),
                Tag        = cat,
                IsExpanded = filtering,
            };
        }
        foreach (var cat in cats)
        {
            var node   = nodes[cat.Key];
            var parent = _db.ParentOf(cat);
            if (parent != null && nodes.TryGetValue(parent.Key, out var parentNode)
                && !ReferenceEquals(parentNode, node) && !_db.IsWithin(parent, cat))
                parentNode.Items.Add(node);
            else
                KeynoteTree.Items.Add(node);
        }

        TreeViewItem? uncategorised = null;
        TreeViewItem? toSelect = null;
        foreach (var k in _db.Keynotes)
        {
            if (k.Retired) continue;
            if (filtering && !Matches(k, filter)) continue;

            var leaf = new TreeViewItem { Header = KeynoteHeader(k), Tag = k, ToolTip = k.Text };
            var cat  = _db.CategoryOf(k);
            if (cat != null && nodes.TryGetValue(cat.Key, out var catNode))
            {
                catNode.Items.Add(leaf);
            }
            else
            {
                uncategorised ??= new TreeViewItem { Header = "(uncategorised)", IsExpanded = true };
                uncategorised.Items.Add(leaf);
            }
            if (selectedKey != null && string.Equals(k.Key, selectedKey, StringComparison.OrdinalIgnoreCase))
                toSelect = leaf;
        }
        if (uncategorised != null) KeynoteTree.Items.Add(uncategorised);

        // While filtering, drop categories with no matching keynotes beneath
        // them (deepest first so emptied parents go too).
        if (filtering)
        {
            foreach (var node in nodes.Values.OrderByDescending(n => _db.PathTo((KeynoteCategory)n.Tag).Count))
            {
                if (node.Items.Count == 0)
                {
                    if (node.Parent is TreeViewItem p) p.Items.Remove(node);
                    else KeynoteTree.Items.Remove(node);
                }
            }
        }

        if (toSelect != null)
        {
            toSelect.IsSelected = true;
            toSelect.BringIntoView();
        }
    }

    private static bool Matches(KeynoteEntry k, string filter) =>
        k.Key.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0
        || k.Text.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

    private static object CategoryHeader(KeynoteCategory c)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = c.Key, FontWeight = FontWeights.SemiBold, MinWidth = 64 });
        sp.Children.Add(new TextBlock { Text = c.Title, FontWeight = FontWeights.SemiBold });
        return sp;
    }

    private static object KeynoteHeader(KeynoteEntry k)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = k.Key, MinWidth = 64, Foreground = System.Windows.Media.Brushes.Black });
        sp.Children.Add(new TextBlock
        {
            Text         = k.Text,
            Foreground   = System.Windows.Media.Brushes.DimGray,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth     = 260,
        });
        return sp;
    }

    private KeynoteEntry? SelectedEntry() => (KeynoteTree?.SelectedItem as TreeViewItem)?.Tag as KeynoteEntry;

    // -------------------------------------------------------------------------
    // Selection / placement
    // -------------------------------------------------------------------------

    private void KeynoteTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        var entry = SelectedEntry();
        PlaceButton.IsEnabled = entry != null;
        if (entry == null)
        {
            if ((KeynoteTree.SelectedItem as TreeViewItem)?.Tag is KeynoteCategory c)
                DetailText.Text = $"{c.Key}  {c.Title}";
            return;
        }

        DetailText.Text = string.IsNullOrWhiteSpace(entry.Notes)
            ? $"{entry.Key}  —  {entry.Text}"
            : $"{entry.Key}  —  {entry.Text}\n{entry.Notes}";

        // Live swap: the running pick loop places this key next.
        if (_session.IsRunning)
        {
            _session.PendingKey = entry.Key;
            SetStatus($"Next pick {(_session.RemoveMode ? "removes" : "places")} {entry.Key}.");
        }
    }

    private void KeynoteTree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedEntry() != null) StartPlacement();
    }

    private void KeynoteTree_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SelectedEntry() != null)
        {
            StartPlacement();
            e.Handled = true;
        }
    }

    private void Place_Click(object sender, RoutedEventArgs e) => StartPlacement();

    private void StartPlacement()
    {
        var entry = SelectedEntry();
        if (entry == null) return;

        _session.PendingKey = entry.Key;
        _session.RemoveMode = RemoveModeBox.IsChecked == true;
        _session.OptMode    = OptModeBox.IsChecked == true;

        if (_session.IsRunning)
        {
            SetStatus($"Next pick {(_session.RemoveMode ? "removes" : "places")} {entry.Key}.");
            return;
        }

        _handler.Queue(app =>
        {
            if (app.ActiveUIDocument?.Document == null)
            {
                SetStatus("Open a project document first.");
                return;
            }
            _session.Run();
        });
        _externalEvent.Raise();
    }

    private void RemoveMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;   // fires during InitializeComponent
        _session.RemoveMode = RemoveModeBox.IsChecked == true;
        if (_session.IsRunning)
            SetStatus(_session.RemoveMode ? "Remove mode — next pick removes the keynote." : "Add mode — next pick places the keynote.");
    }

    private void OptMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;   // fires during InitializeComponent
        _session.OptMode = OptModeBox.IsChecked == true;
        if (_session.IsRunning)
            SetStatus(_session.OptMode
                ? "OPT mode — the next keynote is placed as [key]* (optional item)."
                : "OPT mode off — keynotes are placed plain.");
    }

    // -------------------------------------------------------------------------
    // Editor / schedules / reload
    // -------------------------------------------------------------------------

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new KeynoteEditorDialog(FamilyBrowserConfig.GetLibraryPath()) { Owner = this };
        if (dlg.ShowDialog() == true) ReloadDatabase();
    }

    private void UpdateSchedules_Click(object sender, RoutedEventArgs e)
    {
        if (_session.IsRunning)
        {
            SetStatus("Finish placing keynotes (ESC) before updating schedules.");
            return;
        }

        var db = _db;
        SetStatus("Updating keynote schedules…");
        _handler.Queue(app =>
        {
            var doc = app.ActiveUIDocument?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                SetStatus("Open a project document first.");
                return;
            }

            var report = KeynoteScheduleBuilder.Run(doc, db, out var error);
            if (report == null)
            {
                SetStatus("Schedule update failed.");
                TaskDialog.Show("Keynotes", error ?? "Unknown error.");
                return;
            }

            SetStatus($"Schedules updated — {report.SheetsWithKeynotes} sheet(s) with keynotes.");
            new TaskDialog("Keynote Schedules")
            {
                MainInstruction = report.SheetsWithKeynotes > 0
                    ? $"Keynote schedules updated on {report.SheetsWithKeynotes} sheet(s)."
                    : "No sheets carry keynote tags yet.",
                MainContent = report.Summary(),
            }.Show();
        });
        _externalEvent.Raise();
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => ReloadDatabase();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (KeynoteTree == null) return;   // fires during InitializeComponent
        RebuildTree();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // -------------------------------------------------------------------------
    // Status (called from either thread)
    // -------------------------------------------------------------------------

    private void SetStatus(string message)
    {
        if (Dispatcher.CheckAccess()) StatusText.Text = message;
        else Dispatcher.BeginInvoke(new Action(() => StatusText.Text = message));
    }
}
