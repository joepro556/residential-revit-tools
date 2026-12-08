// =============================================================================
// CTR.App — Native Logic Tree tab (pass 4, 2026-09-21)
// =============================================================================
// Native WPF replacement for the SPA's Logic Tree tab (logic_tree.js). It has
// NO data and NO Revit access of its own: it is attached to the Native Graph
// panel and edits that panel's GraphEditSession (one working copy, one undo
// stack, one Save), rebuilding its tree VMs from the session after every
// load and every VM rebuild (GraphPanel.SessionChanged).
//
// Interaction (web parity): click an Available item → root, or child of the
// selected parent value; click a value row → select it as the parent; ★ on a
// child → required (several values → a picker menu); ⊘ on a value → N/A under
// that parent; × → remove from this parent (shared SubOption) / from the tree;
// double-click / ✎ → the same NodeEditPanel flyout as the graph tab.
// Drag-and-drop (gong-wpf-dragdrop): an Available item or a tree node dropped
// on a value row becomes its child (a tree node moves), dropped on empty tree
// space becomes a root.
// =============================================================================

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GongSolutions.Wpf.DragDrop;
using DragDropEffects = System.Windows.DragDropEffects;

namespace CTR.App.LogicGraph.Native;

public partial class TreePanel : UserControl
{
    private GraphPanel? _graph;
    private GraphEditSession? _session;
    private readonly TreeVm _vm = new();
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private (string NodeId, int ValueIndex)? _selectedParent;
    private NodeEditVm? _form;
    private string? _editingNodeId;
    private bool _saveBlocked;
    private bool _rebuilding;

    public TreePanel()
    {
        InitializeComponent();
        DataContext = _vm;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseWheel += OnPreviewMouseWheel;
        zoomBar.Zoom = UiPrefs.Get("tree", 1.0);
        zoomBar.ZoomChanged += z => UiPrefs.Set("tree", z);

        flyout.SaveRequested += () => Safe(FlyoutSave);
        flyout.DuplicateRequested += () => Safe(FlyoutDuplicate);
        flyout.CancelRequested += () => Safe(() => CloseFlyout(force: false));
        flyout.DeleteRequested += () => Safe(FlyoutDelete);
        flyout.CategoriesRequested += () => Safe(EditCategories);
        flyout.LocationsRequested += () => Safe(EditLocations);

        var drag = new TreeDragHandler();
        GongSolutions.Wpf.DragDrop.DragDrop.SetDragHandler(lstOptions, drag);
        GongSolutions.Wpf.DragDrop.DragDrop.SetDragHandler(lstSubOptions, drag);
        GongSolutions.Wpf.DragDrop.DragDrop.SetDragHandler(tree, drag);
        GongSolutions.Wpf.DragDrop.DragDrop.SetDropHandler(tree, new TreeDropHandler(this));
    }

    // -------------------------------------------------------------------------
    // Host plumbing
    // -------------------------------------------------------------------------

    /// <summary>Share the graph panel's session. Safe to call from the window
    /// ctor (no Revit access).</summary>
    internal void AttachTo(GraphPanel graph)
    {
        if (_graph != null) _graph.SessionChanged -= OnSessionChanged;
        _graph = graph;
        graph.SessionChanged += OnSessionChanged;
        OnSessionChanged(graph.Session);
    }

    /// <summary>Called by the host every time the tab is shown.</summary>
    public void EnsureActivated()
    {
        Safe(() => { if (_session == null && _graph?.Session != null) OnSessionChanged(_graph.Session); else Rebuild(); });
    }

    public void SetSaveBlocked(bool blocked) => Safe(() => { _saveBlocked = blocked; UpdateButtons(); });

    /// <summary>Host close path: apply an open dirty flyout so the shared
    /// session's Save carries it.</summary>
    public void ApplyOpenEdit()
    {
        Safe(() => { if (_form != null && _form.IsDirty && flyout.Visibility == Visibility.Visible && ApplyFlyout()) CloseFlyout(force: true); });
    }

    public void OnHostClosing()
    {
        try
        {
            if (_graph != null) _graph.SessionChanged -= OnSessionChanged;
            DetachSession();
        }
        catch { /* cosmetic */ }
    }

    public void ApplyTheme(string theme) => Safe(() => LgPalette.Apply(Resources, theme == "dark"));

    private void OnSessionChanged(GraphEditSession? session) => Safe(() =>
    {
        if (!ReferenceEquals(session, _session))
        {
            DetachSession();
            _session = session;
            if (_session != null)
            {
                _session.Status += OnSessionStatus;
                _session.StateChanged += OnSessionStateChanged;
            }
            _selectedParent = null;
            _collapsed.Clear();
            CloseFlyout(force: true);
        }
        Rebuild();
        UpdateButtons();
    });

    private void DetachSession()
    {
        if (_session == null) return;
        _session.Status -= OnSessionStatus;
        _session.StateChanged -= OnSessionStateChanged;
        _session = null;
    }

    private void OnSessionStatus(string message, bool error) => Safe(() => SetStatus(message, error));
    private void OnSessionStateChanged() => Safe(UpdateButtons);

    // -------------------------------------------------------------------------
    // Build
    // -------------------------------------------------------------------------

    private void Rebuild()
    {
        _rebuilding = true;
        try
        {
            _vm.Roots.Clear();
            _vm.AvailableOptions.Clear();
            _vm.AvailableSubOptions.Clear();
            if (_session == null)
            {
                _vm.IsEmpty = true;
                _vm.Summary = string.Empty;
                _vm.ParentLabel = string.Empty;
                _vm.NoAvailable = true;
                _vm.NoAvailableText = "Open the Native Graph tab first — the tree shares its graph.";
                _vm.HasOptions = _vm.HasSubOptions = false;
                return;
            }

            // A selected parent that no longer exists (deleted / undone) is dropped.
            if (_selectedParent != null)
            {
                var pn = FindNode(_selectedParent.Value.NodeId);
                if (pn == null || _selectedParent.Value.ValueIndex >= pn.Values.Count) _selectedParent = null;
            }

            var r = TreeVmBuilder.Build(_session, _collapsed, _selectedParent, txtFilter.Text);
            foreach (var root in r.Roots) { WireExpansion(root); _vm.Roots.Add(root); }
            foreach (var o in r.Options) _vm.AvailableOptions.Add(o);
            foreach (var s in r.SubOptions) _vm.AvailableSubOptions.Add(s);

            _vm.IsEmpty = r.Roots.Count == 0;
            _vm.HasOptions = r.Options.Count > 0;
            _vm.HasSubOptions = r.SubOptions.Count > 0;
            _vm.NoAvailable = r.Options.Count == 0 && r.SubOptions.Count == 0;
            _vm.NoAvailableText = txtFilter.Text.Trim().Length > 0 ? "No matching options" : "No options defined yet. Create one with + Option.";
            _vm.Summary = $"{r.Roots.Count} root(s) · {r.PlacedCount} of {_session.Vm.Nodes.Count} node(s) placed";
            _vm.ParentLabel = _selectedParent == null ? string.Empty : ParentLabel(_selectedParent.Value);
            if (txtStatus.Text == "Loading…" || txtStatus.Text.Length == 0)
                SetStatus("Click an option on the left to add it as a root, click a value to select it as the parent, drag options onto values. Double-click a node to edit; Ctrl+Z / Ctrl+Y undo and redo; Ctrl+S saves.");

            // The flyout tracks its node by id across rebuilds; gone → close.
            if (_editingNodeId != null && FindNode(_editingNodeId) == null) CloseFlyout(force: true);
        }
        finally { _rebuilding = false; }
    }

    private void WireExpansion(TreeNodeVm node)
    {
        node.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(TreeNodeVm.IsExpanded)) Remember(node.Key, node.IsExpanded); };
        foreach (var v in node.Values)
        {
            var value = v;
            value.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(TreeValueVm.IsExpanded)) Remember(value.Key, value.IsExpanded); };
            foreach (var child in value.Children) WireExpansion(child);
        }
    }

    private void Remember(string key, bool expanded)
    {
        if (_rebuilding) return;
        if (expanded) _collapsed.Remove(key); else _collapsed.Add(key);
    }

    private string ParentLabel((string NodeId, int ValueIndex) p)
    {
        var node = FindNode(p.NodeId);
        if (node == null) return string.Empty;
        string value = p.ValueIndex >= 0 && p.ValueIndex < node.Values.Count ? node.Values[p.ValueIndex].Name : "?";
        return node.Code + " : " + value;
    }

    private GraphNodeVm? FindNode(string? id) => id == null ? null : _session?.Vm.Nodes.FirstOrDefault(n => n.Id == id);

    private void UpdateButtons()
    {
        bool has = _session != null;
        btnUndo.IsEnabled = has && _session!.CanUndo;
        btnRedo.IsEnabled = has && _session!.CanRedo;
        bool dirty = has && (_session!.IsDirty || (_form?.IsDirty == true && flyout.Visibility == Visibility.Visible));
        btnSave.IsEnabled = dirty && !_saveBlocked;
        btnSave.ToolTip = _saveBlocked ? "Saving is blocked — the active project does not match this editor"
                        : dirty ? "Save the graph to the Revit model (Ctrl+S)" : "Nothing to save";
    }

    // -------------------------------------------------------------------------
    // Available panel
    // -------------------------------------------------------------------------

    private void TxtFilter_TextChanged(object sender, TextChangedEventArgs e) => Safe(Rebuild);

    private void AvailableRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => Safe(() =>
    {
        if ((sender as FrameworkElement)?.DataContext is not AvailableItemVm item) return;
        PlaceNode(item.Graph, move: false);
    });

    /// <summary>Web onAvailableClick: under the selected parent value, else as a root.</summary>
    private void PlaceNode(GraphNodeVm node, bool move)
    {
        if (_session == null) return;
        if (_selectedParent is { } p)
        {
            var parent = FindNode(p.NodeId);
            if (parent == null) { _selectedParent = null; Rebuild(); return; }
            if (_session.TreeAddChild(node, parent, p.ValueIndex, move)) { _selectedParent = null; }   // web clearParentSelection
            Rebuild();
        }
        else
        {
            if (move && _session.TreeIsPlaced(node.Id)) { _session.TreeRemove(node); _session.TreeAddRoot(node); }
            else _session.TreeAddRoot(node);
        }
    }

    // -------------------------------------------------------------------------
    // Tree rows
    // -------------------------------------------------------------------------

    private static T? RowVm<T>(object sender) where T : class => (sender as FrameworkElement)?.DataContext as T;

    private void ValueRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => Safe(() =>
    {
        if (e.ClickCount != 1 || RowVm<TreeValueVm>(sender) is not TreeValueVm value) return;
        if (value.IsDisabled) return;                                    // web: disabled rows don't take clicks
        var key = (value.Owner.Id, value.Index);
        _selectedParent = _selectedParent == key ? null : key;           // web onValueClick toggles
        Rebuild();
    });

    private void NodeHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => Safe(() =>
    {
        if (e.ClickCount == 2 && RowVm<TreeNodeVm>(sender) is TreeNodeVm node) { OpenEdit(node.Graph); e.Handled = true; }
    });

    private void EditBtn_Click(object sender, RoutedEventArgs e) => Safe(() => { if (RowVm<TreeNodeVm>(sender) is TreeNodeVm n) OpenEdit(n.Graph); });
    private void NodeMenu_Edit(object sender, RoutedEventArgs e) => Safe(() => { if (RowVm<TreeNodeVm>(sender) is TreeNodeVm n) OpenEdit(n.Graph); });
    private void NodeMenu_Required(object sender, RoutedEventArgs e) => Safe(() => { if (RowVm<TreeNodeVm>(sender) is TreeNodeVm n) ToggleRequired(n, sender as FrameworkElement); });
    private void NodeMenu_Remove(object sender, RoutedEventArgs e) => Safe(() => { if (RowVm<TreeNodeVm>(sender) is TreeNodeVm n) RemoveNode(n); });
    private void ReqBtn_Click(object sender, RoutedEventArgs e) => Safe(() => { if (RowVm<TreeNodeVm>(sender) is TreeNodeVm n) ToggleRequired(n, sender as FrameworkElement); });
    private void RemoveBtn_Click(object sender, RoutedEventArgs e) => Safe(() => { if (RowVm<TreeNodeVm>(sender) is TreeNodeVm n) RemoveNode(n); });

    private void NaBtn_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_session == null || RowVm<TreeValueVm>(sender) is not TreeValueVm value || value.Owner.Parent is not TreeParentContext p) return;
        _session.TreeToggleValueDisabled(value.Owner.Graph, value.Name, p.NodeId, p.ValueIndex);
    });

    /// <summary>Web toggleConnectionRequired: off → optional; on with one value →
    /// that value; on with several → the picker (a menu at the button).</summary>
    private void ToggleRequired(TreeNodeVm node, FrameworkElement? at)
    {
        if (_session == null || node.Parent is not TreeParentContext p) return;
        if (node.ConnRequired) { _session.TreeSetRequired(node.Graph, p.NodeId, p.ValueIndex, null, on: false); return; }
        if (_session.TreeSetRequired(node.Graph, p.NodeId, p.ValueIndex, null, on: true)) return;

        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = $"Which {node.Code} value is required?", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        menu.Items.Add(new Separator());
        foreach (var v in node.Graph.Values)
        {
            string name = v.Name;
            var item = new MenuItem { Header = name };
            item.Click += (s, e) => Safe(() => _session?.TreeSetRequired(node.Graph, p.NodeId, p.ValueIndex, name, on: true));
            menu.Items.Add(item);
        }
        menu.PlacementTarget = at ?? this;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>Web: × on a shared SubOption under a parent = removeFromParent, else removeFromTree.</summary>
    private void RemoveNode(TreeNodeVm node)
    {
        if (_session == null) return;
        if (node.CanRemoveFromParent && node.Parent is TreeParentContext p) _session.TreeRemoveFromParent(node.Graph, p.NodeId, p.ValueIndex);
        else _session.TreeRemove(node.Graph);
    }

    private void Tree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Right-click selects the row under the mouse so the context menu's DataContext is that row.
        try
        {
            for (DependencyObject? d = e.OriginalSource as DependencyObject; d != null; d = VisualTreeHelper.GetParent(d))
                if (d is TreeViewItem tvi) { tvi.IsSelected = true; tvi.Focus(); break; }
        }
        catch { /* cosmetic */ }
    }

    // -------------------------------------------------------------------------
    // Toolbar
    // -------------------------------------------------------------------------

    private void BtnNewOption_Click(object sender, RoutedEventArgs e) => Safe(() => NewNode(subOption: false));
    private void BtnNewSubOption_Click(object sender, RoutedEventArgs e) => Safe(() => NewNode(subOption: true));

    /// <summary>Web openCreateModal / openCreateSubOptionModal: a fresh node
    /// (placed on the graph at the first free slot) opened for editing.</summary>
    private void NewNode(bool subOption)
    {
        if (_session == null) return;
        var node = _session.AddNode(subOption, new Point(100, 100));
        if (node != null) OpenEdit(node);
    }

    private void BtnExpandAll_Click(object sender, RoutedEventArgs e) => Safe(() => { _collapsed.Clear(); Rebuild(); });
    private void BtnCollapseAll_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        // Collapse every node's values (roots stay listed).
        void Collect(TreeNodeVm n) { _collapsed.Add(n.Key); foreach (var v in n.Values) foreach (var c in v.Children) Collect(c); }
        foreach (var r in _vm.Roots) Collect(r);
        Rebuild();
    });
    private void BtnClearParent_Click(object sender, RoutedEventArgs e) => Safe(() => { _selectedParent = null; Rebuild(); });
    private void BtnUndo_Click(object sender, RoutedEventArgs e) => Safe(() => _session?.Undo());
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => Safe(() => _session?.Redo());
    private void BtnReload_Click(object sender, RoutedEventArgs e) => Safe(() => _graph?.RequestReload());
    private void BtnSave_Click(object sender, RoutedEventArgs e) => Safe(() => _ = SaveAsync());

    private async Task SaveAsync()
    {
        if (_graph == null || _session == null || _saveBlocked) return;
        ApplyOpenEdit();
        bool ok = await _graph.SaveAsync();
        SetStatus(ok ? $"Saved to the model at {DateTime.Now:HH:mm:ss}." : "Save failed — see the Native Graph tab's status line.", !ok);
    }

    /// <summary>Ctrl + wheel = zoom (the plain wheel keeps scrolling).</summary>
    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control) return;
        Safe(() => zoomBar.Nudge(e.Delta > 0 ? +1 : -1));
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Safe(() =>
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            bool inText = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase;
            if (ctrl && e.Key == Key.S) { _ = SaveAsync(); e.Handled = true; return; }
            if (inText) return;
            if (ctrl && e.Key == Key.Z) { _session?.Undo(); e.Handled = true; }
            else if (ctrl && e.Key == Key.Y) { _session?.Redo(); e.Handled = true; }
            else if (e.Key == Key.Escape && _selectedParent != null && flyout.Visibility != Visibility.Visible) { _selectedParent = null; Rebuild(); e.Handled = true; }
        });
    }

    // -------------------------------------------------------------------------
    // Drag and drop (gong-wpf-dragdrop)
    // -------------------------------------------------------------------------

    private static GraphNodeVm? DraggedNode(object? data) => data switch
    {
        AvailableItemVm a => a.Graph,
        TreeNodeVm t => t.Graph,
        _ => null,
    };

    private sealed class TreeDragHandler : DefaultDragHandler
    {
        public override bool CanStartDrag(IDragInfo dragInfo) => DraggedNode(dragInfo.SourceItem) != null;
    }

    private sealed class TreeDropHandler : DefaultDropHandler
    {
        private readonly TreePanel _owner;
        public TreeDropHandler(TreePanel owner) => _owner = owner;

        public override void DragOver(IDropInfo dropInfo)
        {
            var node = DraggedNode(dropInfo.Data);
            if (node == null) { dropInfo.Effects = DragDropEffects.None; return; }
            switch (dropInfo.TargetItem)
            {
                case TreeValueVm value when value.Owner.Id != node.Id:
                    dropInfo.Effects = DragDropEffects.Move;
                    dropInfo.DropTargetAdorner = DropTargetAdorners.Highlight;
                    break;
                case null:
                    dropInfo.Effects = DragDropEffects.Move;   // empty tree space = root
                    break;
                default:
                    dropInfo.Effects = DragDropEffects.None;
                    break;
            }
        }

        public override void Drop(IDropInfo dropInfo)
        {
            var node = DraggedNode(dropInfo.Data);
            if (node == null) return;
            bool fromTree = dropInfo.Data is TreeNodeVm;
            _owner.Safe(() => _owner.HandleDrop(node, dropInfo.TargetItem as TreeValueVm, fromTree));
        }
    }

    private void HandleDrop(GraphNodeVm node, TreeValueVm? target, bool fromTree)
    {
        if (_session == null) return;
        if (target == null)
        {
            if (fromTree && _session.TreeIsPlaced(node.Id)) { _session.TreeRemove(node); }
            _session.TreeAddRoot(node);
            return;
        }
        _session.TreeAddChild(node, target.Owner.Graph, target.Index, move: fromTree);
    }

    // -------------------------------------------------------------------------
    // Edit flyout (mirrors GraphPanel; the flyout is a second NodeEditPanel bound
    // to the same session)
    // -------------------------------------------------------------------------

    private void OpenEdit(GraphNodeVm node)
    {
        if (_session == null) return;
        if (flyout.Visibility == Visibility.Visible && _editingNodeId == node.Id) { flyout.FocusCode(); return; }
        if (!ConfirmDiscardEdits()) return;

        _form = new NodeEditVm(node, _session.Categories, _session.LocationName);
        _form.PropertyChanged += Form_PropertyChanged;
        _editingNodeId = node.Id;
        flyout.DataContext = _form;
        flyout.Visibility = Visibility.Visible;
        flyout.FocusCode();
        UpdateButtons();
    }

    private void Form_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NodeEditVm.IsDirty)) Safe(UpdateButtons);
    }

    private bool ConfirmDiscardEdits()
    {
        if (_form == null || !_form.IsDirty || flyout.Visibility != Visibility.Visible) return true;
        var choice = MessageBox.Show(Window.GetWindow(this),
            $"Discard unsaved changes to \"{_form.Code}\"?",
            "CTR — Unsaved Edits", MessageBoxButton.YesNo, MessageBoxImage.Question);
        return choice == MessageBoxResult.Yes;
    }

    private void CloseFlyout(bool force)
    {
        if (flyout.Visibility != Visibility.Visible) return;
        if (!force && !ConfirmDiscardEdits()) return;
        if (_form != null) _form.PropertyChanged -= Form_PropertyChanged;
        _form = null;
        _editingNodeId = null;
        flyout.DataContext = null;
        flyout.Visibility = Visibility.Collapsed;
        UpdateButtons();
    }

    private bool ApplyFlyout()
    {
        if (_session == null || _form == null || _form.IsGroup) return false;
        var node = FindNode(_editingNodeId);
        if (node == null) { SetStatus("That node no longer exists.", error: true); return false; }
        return _session.ApplyNodeEdit(node, _form);
    }

    private void FlyoutSave() { if (ApplyFlyout()) CloseFlyout(force: true); }

    private void FlyoutDuplicate()
    {
        if (_session == null || _form == null || _form.IsGroup) return;
        if (!ApplyFlyout()) return;
        var node = FindNode(_editingNodeId);
        CloseFlyout(force: true);
        if (node == null) return;
        var clone = _session.DuplicateBelow(node);
        if (clone != null) OpenEdit(clone);
    }

    private void FlyoutDelete()
    {
        if (_session == null || _form == null) return;
        var node = FindNode(_editingNodeId);
        CloseFlyout(force: true);
        if (node != null) _session.DeleteNodes(new[] { node });
    }

    private void EditCategories()
    {
        if (_session == null) return;
        if (CatalogueDialogs.EditCategories(Window.GetWindow(this), _session))
            _form?.RefreshCategories(_session.Categories);
    }

    private void EditLocations()
    {
        if (_session == null) return;
        if (CatalogueDialogs.EditLocations(Window.GetWindow(this), _session))
            _form?.RefreshLocationNames();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void SetStatus(string text, bool error = false)
    {
        txtStatus.Text = text;
        txtStatus.Foreground = error
            ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
            : (Brush)FindResource("LgTextTertiary");
    }

    private void Safe(Action body)
    {
        try { body(); }
        catch (Exception ex)
        {
            try { SetStatus("Error: " + ex.Message, error: true); }
            catch { /* nothing left to do */ }
        }
    }
}
