// =============================================================================
// CTR.App — Family Swap Dialog (code-behind)
// =============================================================================
// MODELESS window. Revit stays interactive while it's open, and every operation
// that needs the Revit API — PickObject, LoadFamily, the swap itself — is
// queued onto a DelegateExternalEventHandler and run by Revit during idle, in a
// fresh, valid API context.
//
// That's why this window holds NO Document reads on the WPF thread. The trees
// render from FamilyEntry snapshots built inside an API context (instance
// counts and type names baked in); refreshing them means going back through the
// ExternalEvent. The previous modal design instead hid the window and toggled
// Revit's HWND with EnableWindow to let PickObject see clicks, which left Revit
// permanently disabled on close. Modeless removes that class of bug entirely.
//
// Two trees, both grouped Category → Family:
//
//   left  — families placed in the ACTIVE VIEW (what you're replacing)
//   right — every loadable family in the project (what you're replacing it with)
//
// Selection is FAMILY-level. Picking a family means all of its types, and all
// instances of those types, get swapped. Types are paired by name; unmatched
// ones trigger a confirmation prompt before anything is touched.
// =============================================================================

using System.IO;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.FamilySwap;
// Autodesk.Revit.Exceptions.OperationCanceledException is NOT the BCL one.
using RevitExceptions = Autodesk.Revit.Exceptions;
// Autodesk.Revit.UI defines TextBox/ComboBox, colliding with the
// System.Windows.Controls types this code-behind uses.
using TextBox = System.Windows.Controls.TextBox;

namespace CTR.App.UI;

public partial class FamilySwapDialog : Window
{
    private readonly UIApplication _uiApp;

    /// <summary>
    /// Identity of the document this window's catalogs came from. NOT a
    /// Document reference: Revit hands out a fresh managed wrapper each time
    /// you ask for ActiveUIDocument.Document, so reference equality between
    /// two wrappers for the same model is false. ProjectInformation is a real
    /// element in the model, and its UniqueId is stable across wrappers.
    /// </summary>
    private readonly string _docId;

    private readonly DelegateExternalEventHandler _handler;
    private readonly ExternalEvent                _externalEvent;

    private List<FamilyEntry> _sourceEntries;
    private List<FamilyEntry> _targetEntries;

    /// <summary>Last folder browsed for a .rfa, remembered for the session.</summary>
    private static string? _lastLoadDir;

    public FamilySwapDialog(UIApplication uiApp, Document doc, string viewName,
                            List<FamilyEntry> sourceEntries, List<FamilyEntry> targetEntries)
    {
        InitializeComponent();

        _uiApp         = uiApp;
        _docId         = DocumentIdentity(doc);
        _sourceEntries = sourceEntries;
        _targetEntries = targetEntries;

        // No "CT | Revit" prefix — TaskDialog adds one, and this name is the
        // title of the handler's error dialog.
        _handler       = new DelegateExternalEventHandler("Swap Family");
        _externalEvent = ExternalEvent.Create(_handler);
        Closed += (_, _) => _externalEvent.Dispose();

        RenderTrees(viewName);
    }

    // -------------------------------------------------------------------------
    // ExternalEvent plumbing
    // -------------------------------------------------------------------------

    /// <summary>Stable per-model key. See the _docId field comment.</summary>
    private static string DocumentIdentity(Document doc) => doc.ProjectInformation.UniqueId;

    /// <summary>
    /// Queue <paramref name="work"/> to run on Revit's thread in a valid API
    /// context. The work runs later, during idle — nothing after Raise() may
    /// assume it has happened.
    ///
    /// The Document handed to <paramref name="work"/> is resolved fresh at
    /// dispatch time, not captured at open time.
    ///
    /// <paramref name="onAborted"/> runs (on Revit's thread) when the document
    /// guard refuses to dispatch, so callers that disabled UI in anticipation
    /// can put it back.
    /// </summary>
    private void RunInRevit(Action<Document> work, Action? onAborted = null)
    {
        _handler.Queue(app =>
        {
            // Modeless means the user can switch documents out from under us.
            // Everything in the trees belongs to one model, so refuse rather
            // than act on the wrong one.
            var active = app.ActiveUIDocument?.Document;
            if (active == null || DocumentIdentity(active) != _docId)
            {
                TaskDialog.Show("Swap Family",
                    "The active document changed. Reopen Swap Family for the current model.");
                onAborted?.Invoke();
                return;
            }
            work(active);
        });
        _externalEvent.Raise();
    }

    /// <summary>Marshal back onto the WPF thread from inside an ExternalEvent.</summary>
    private void OnUiThread(Action action) => Dispatcher.Invoke(action);

    /// <summary>
    /// Re-read both catalogs. MUST be called from inside the ExternalEvent
    /// (it walks the Document); it hops back to the UI thread to re-render.
    /// </summary>
    private void RefreshCatalogs(Document doc, ElementId? selectSourceId, ElementId? selectTargetId)
    {
        var view   = doc.ActiveView;
        var source = FamilyCatalog.InActiveView(doc, view);
        var target = FamilyCatalog.LoadedInProject(doc);
        string viewName = view.Name;

        OnUiThread(() =>
        {
            _sourceEntries = source;
            _targetEntries = target;
            RenderTrees(viewName, selectSourceId, selectTargetId);
        });
    }

    // -------------------------------------------------------------------------
    // Tree building — pure UI, no Document access
    // -------------------------------------------------------------------------

    private void RenderTrees(string viewName,
                             ElementId? selectSourceId = null, ElementId? selectTargetId = null)
    {
        SourceCountText.Text = $"{_sourceEntries.Count} family(s) placed in \"{viewName}\"";
        TargetCountText.Text = $"{_targetEntries.Count} family(s) loaded";

        RebuildTree(SourceTree, _sourceEntries, SourceFilter.Text,
                    selectSourceId ?? SelectedEntry(SourceTree)?.Id);
        RebuildTree(TargetTree, _targetEntries, TargetFilter.Text,
                    selectTargetId ?? SelectedEntry(TargetTree)?.Id);

        UpdateSummary();
    }

    /// <summary>
    /// Rebuild a tree from <paramref name="entries"/> filtered by
    /// <paramref name="filter"/>. Category nodes are headers (Tag = null); only
    /// family leaves carry a FamilyEntry Tag, so only leaves are selectable.
    /// </summary>
    private static void RebuildTree(TreeView tree, List<FamilyEntry> entries,
                                    string filter, ElementId? selectId)
    {
        tree.Items.Clear();

        var matches = entries.Where(e => e.Matches(filter.Trim())).ToList();

        TreeViewItem? toSelect = null;

        foreach (var catGroup in matches.GroupBy(e => e.CategoryName))
        {
            var catNode = new TreeViewItem
            {
                Header     = catGroup.Key,
                IsExpanded = true,
            };

            foreach (var entry in catGroup)
            {
                // Source entries know which of their types are actually placed;
                // target entries (UsedTypeNames empty) just show the total.
                string typeLabel = entry.UsedTypeNames.Count > 0
                                && entry.UsedTypeNames.Count != entry.TypeNames.Count
                    ? $"{entry.UsedTypeNames.Count} of {entry.TypeNames.Count} type(s) in use"
                    : $"{entry.TypeNames.Count} type(s)";

                var leaf = new TreeViewItem
                {
                    Header  = $"{entry.Name}   ({typeLabel})",
                    Tag     = entry,
                    ToolTip = entry.TypeNames.Count > 0
                        ? string.Join("\n", entry.TypeNames)
                        : null,
                };
                if (selectId != null && entry.Id == selectId)
                    toSelect = leaf;

                catNode.Items.Add(leaf);
            }

            tree.Items.Add(catNode);
        }

        // Select only once the leaf is attached to the tree. A detached
        // TreeViewItem has no TreeView to notify, so setting IsSelected before
        // Items.Add renders it highlighted but leaves TreeView.SelectedItem
        // null — every caller that reads SelectedItem back would see nothing.
        if (toSelect != null)
        {
            toSelect.IsSelected = true;
            toSelect.BringIntoView();
        }
    }

    private static FamilyEntry? SelectedEntry(TreeView tree)
        => (tree.SelectedItem as TreeViewItem)?.Tag as FamilyEntry;

    // -------------------------------------------------------------------------
    // Selection + summary
    // -------------------------------------------------------------------------

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        => UpdateSummary();

    private void SourceFilter_TextChanged(object sender, TextChangedEventArgs e)
        => RefilterTree(SourceTree, _sourceEntries, SourceFilter);

    private void TargetFilter_TextChanged(object sender, TextChangedEventArgs e)
        => RefilterTree(TargetTree, _targetEntries, TargetFilter);

    private void RefilterTree(TreeView? tree, List<FamilyEntry> entries, TextBox? filter)
    {
        if (tree == null || filter == null) return;   // fires during InitializeComponent
        RebuildTree(tree, entries, filter.Text, null);
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (SwapButton == null || SummaryText == null) return;

        var source = SelectedEntry(SourceTree);
        var target = SelectedEntry(TargetTree);

        if (source == null || target == null)
        {
            SwapButton.IsEnabled = false;
            SummaryText.Text     = "Select a family on each side.";
            return;
        }

        if (source.Id == target.Id)
        {
            SwapButton.IsEnabled = false;
            SummaryText.Text     = "Source and target are the same family.";
            return;
        }

        SwapButton.IsEnabled = source.InstanceCount > 0;

        if (source.InstanceCount == 0)
        {
            SummaryText.Text = $"No instances of {source.Name} exist in the model.";
            return;
        }

        var text = $"{source.InstanceCount} instance(s) of {source.Name} "
                 + $"across {source.UsedTypeNames.Count} type(s) in use will become {target.Name}.";

        // Name-pair the types here so the user knows what the swap will do
        // before pressing it — there is no confirmation prompt. Only USED
        // source types can be unmatched: an unplaced type has no instances to
        // re-type. This must stay in step with FamilySwapEngine.BuildTypeMap,
        // which skips unused types and applies the same one-vs-many rule.
        var targetNames = new HashSet<string>(target.TypeNames, StringComparer.OrdinalIgnoreCase);
        var unmatched   = source.UsedTypeNames.Where(n => !targetNames.Contains(n)).ToList();
        if (unmatched.Count == 1)
        {
            text += $"\n\n\"{unmatched[0]}\" has no same-named type in {target.Name}; "
                  + $"its instances will use {target.Name}'s first type.";
        }
        else if (unmatched.Count > 1)
        {
            text += $"\n\n{unmatched.Count} type(s) in use have no same-named type in {target.Name}. "
                  + $"A new type will be created in {target.Name} for each, named "
                  + $"\"Swap_{unmatched[0]}\" and so on.";
        }

        // Cross-category swaps can't use ChangeTypeId — every instance is
        // deleted and rebuilt, so tags/dimensions pointing at them break. Say
        // so before the user commits rather than after.
        if (!string.Equals(source.CategoryName, target.CategoryName, StringComparison.Ordinal))
        {
            text += $"\n\nThese are different categories ({source.CategoryName} → {target.CategoryName}). "
                  + "Instances will be deleted and recreated, which drops any tags, "
                  + "dimensions, or schedule references pointing at them.";
        }

        SummaryText.Text = text;
    }

    // -------------------------------------------------------------------------
    // Pick in view
    // -------------------------------------------------------------------------

    /// <summary>
    /// Hide the window, let the user click a family instance, then select that
    /// instance's family in the source tree.
    ///
    /// PickObject needs an API context, so it runs inside the ExternalEvent —
    /// which also means it blocks Revit's thread (and therefore this window's
    /// rendering) until the user picks. Hiding first keeps the window from
    /// sitting frozen over the view they're trying to click.
    ///
    /// The Hide() lives INSIDE the queued work, past RunInRevit's document
    /// guard. Hiding before Raise() would strand the window invisible whenever
    /// the guard bails out before any restore path runs.
    /// </summary>
    private void PickInView_Click(object sender, RoutedEventArgs e)
    {
        RunInRevit(doc =>
        {
            OnUiThread(Hide);

            ElementId? familyId = null;
            try
            {
                var picked = _uiApp.ActiveUIDocument.Selection.PickObject(
                    ObjectType.Element,
                    new FamilyInstanceSelectionFilter(),
                    "Select a family instance to replace");

                if (doc.GetElement(picked.ElementId) is FamilyInstance fi)
                    familyId = fi.Symbol?.Family?.Id;
            }
            catch (RevitExceptions.OperationCanceledException)
            {
                // Esc or right-click → Cancel. Restore the window unchanged.
            }

            if (familyId == null)
            {
                OnUiThread(RestoreWindow);
                return;
            }

            // The picked family may not be in the tree — an in-place family, or
            // the source filter is hiding it. Clearing the filter is a UI-thread
            // op, and the catalog refresh needs the Document, so do the refresh
            // here and let RefreshCatalogs hop back to render.
            OnUiThread(() => SourceFilter.Text = string.Empty);
            RefreshCatalogs(doc, selectSourceId: familyId, selectTargetId: null);

            OnUiThread(() =>
            {
                RestoreWindow();
                if (SelectedEntry(SourceTree)?.Id != familyId)
                {
                    MessageBox.Show(this,
                        "That instance's family can't be swapped. In-place families are "
                      + "bound to their host element; pick an instance of a loadable family.",
                        "Swap Family", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            });
        });
    }

    private void RestoreWindow()
    {
        Show();
        Activate();
    }

    /// <summary>Restricts picking to loaded-family instances — the only thing swappable.</summary>
    private sealed class FamilyInstanceSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is FamilyInstance;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    // -------------------------------------------------------------------------
    // Load Family
    // -------------------------------------------------------------------------

    private void LoadFamily_Click(object sender, RoutedEventArgs e)
    {
        // The file browser is pure UI — no API context needed, so it runs here
        // and only the LoadFamily call is queued.
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title            = "Load Family",
            Filter           = "Revit Family (*.rfa)|*.rfa",
            CheckFileExists  = true,
            InitialDirectory = _lastLoadDir is { Length: > 0 } d && Directory.Exists(d) ? d : string.Empty,
        };
        if (dlg.ShowDialog(this) != true)
            return;

        _lastLoadDir = Path.GetDirectoryName(dlg.FileName);
        string path  = dlg.FileName;

        RunInRevit(doc =>
        {
            Family? loaded = null;
            try
            {
                using var t = new Transaction(doc, "CT | Revit: Load Family");
                t.Start();
                doc.LoadFamily(path, new OverwriteFamilyLoadOptions(), out loaded);
                t.Commit();
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Swap Family — Load Failed", ex.Message);
                return;
            }

            if (loaded == null)
            {
                // LoadFamily returns false + null when the family is already
                // loaded and the load options decline the overwrite. Nothing to
                // select, but the existing family is already in the tree.
                TaskDialog.Show("Swap Family",
                    $"\"{Path.GetFileNameWithoutExtension(path)}\" was not loaded. "
                  + "It may already exist in the project.");
                return;
            }

            // Auto-select the loaded family, and clear the target filter so the
            // selection is actually visible.
            var loadedId = loaded.Id;
            OnUiThread(() => TargetFilter.Text = string.Empty);
            RefreshCatalogs(doc, selectSourceId: null, selectTargetId: loadedId);
            OnUiThread(() => Activate());   // Window.Activate returns bool, not void
        });
    }

    // -------------------------------------------------------------------------
    // Swap
    // -------------------------------------------------------------------------

    private void Swap_Click(object sender, RoutedEventArgs e)
    {
        var source = SelectedEntry(SourceTree);
        var target = SelectedEntry(TargetTree);
        if (source == null || target == null) return;

        ElementId sourceId = source.Id, targetId = target.Id;

        // Block re-entry: the ExternalEvent fires later, and a second click
        // before it does would queue a swap against a model the first one
        // already changed.
        SwapButton.IsEnabled = false;

        // Every exit that leaves the window open must re-enable Swap, including
        // the ones that throw — otherwise a single error (a bad TaskDialog, a
        // Revit rejection) strands the button dead for the rest of the session.
        bool closing = false;
        RunInRevit(
            work: doc =>
            {
                try
                {
                    closing = SwapCore(doc, sourceId, targetId);
                }
                finally
                {
                    if (!closing) OnUiThread(() => SwapButton.IsEnabled = true);
                }
            },
            onAborted: () => OnUiThread(() => SwapButton.IsEnabled = true));
    }

    /// <summary>
    /// The swap proper. Runs inside the ExternalEvent. Returns true if the
    /// window is closing (the swap ran), false if we're staying open.
    /// </summary>
    private bool SwapCore(Document doc, ElementId sourceId, ElementId targetId)
    {
        if (doc.GetElement(sourceId) is not Family src ||
            doc.GetElement(targetId) is not Family tgt)
        {
            TaskDialog.Show("Swap Family", "The selected families are no longer available.");
            return false;
        }

        // Plan first (read-only), then execute. The plan decides what happens to
        // used source types with no name match in the target family; the swap
        // always proceeds. See FamilySwapEngine's header.
        var map = FamilySwapEngine.BuildTypeMap(doc, src, tgt);

        FamilySwapResult result;

        // One transaction for the whole run — a mid-run throw rolls the
        // model back to where it started rather than leaving half the
        // instances swapped.
        using (var t = new Transaction(doc, "CT | Revit: Swap Family"))
        {
            t.Start();
            try
            {
                result = FamilySwapEngine.Swap(doc, map);
                t.Commit();
            }
            catch
            {
                if (t.HasStarted()) t.RollBack();
                throw;   // DelegateExternalEventHandler surfaces it
            }
        }

        ShowResults(result, map);
        OnUiThread(Close);
        return true;
    }

    private static void ShowResults(FamilySwapResult result, TypeMap map)
    {
        var lines = new List<string>
        {
            $"Re-typed in place: {result.Retyped}",
            $"Recreated:         {result.Recreated}",
        };

        if (result.FellBackTo != null)
        {
            lines.Add("");
            lines.Add($"1 unmatched type swapped to \"{result.FellBackTo}\".");
        }

        if (result.CreatedTypeNames.Count > 0)
        {
            lines.Add("");
            lines.Add($"Created {result.CreatedTypeNames.Count} type(s) in the target family:");
            foreach (var n in result.CreatedTypeNames)
                lines.Add($"  • {n}");
        }

        if (result.Failures.Count > 0)
        {
            lines.Add("");
            lines.Add($"Failed ({result.Failures.Count}):");
            foreach (var msg in result.Failures.Take(15))
                lines.Add($"  • {msg}");
            if (result.Failures.Count > 15)
                lines.Add($"  …and {result.Failures.Count - 15} more");
        }

        new TaskDialog("Swap Family")
        {
            MainInstruction = result.Total > 0
                ? $"Swapped {result.Total} instance(s)."
                : "Nothing was swapped.",
            MainContent = string.Join("\n", lines),
        }.Show();
    }

    // -------------------------------------------------------------------------
    // Close
    // -------------------------------------------------------------------------

    // Modeless: there is no DialogResult to set. Just close.
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // -------------------------------------------------------------------------
    // Load options — overwrite a same-named family already in the project
    // -------------------------------------------------------------------------

    // OverwriteFamilyLoadOptions moved to the shared CTR.App.UI class, 2026-07-29.
}
