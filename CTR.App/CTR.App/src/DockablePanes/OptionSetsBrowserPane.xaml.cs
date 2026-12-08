// =============================================================================
// CTR.App — Option Sets Browser (dockable pane code-behind)
// =============================================================================
// WPF Page that hosts the Option Sets Browser as a Revit dockable pane.
//
// Lifecycle:
//   1. Constructed once in OnStartup and handed to RegisterDockablePane.
//   2. SetUiApp(...) called from CtrApplication.ControlledApplication's
//      ApplicationInitialized event (when UIApplication finally exists).
//   3. LoadContainers() called whenever the user clicks Refresh, or when the
//      ribbon button shows the pane, or after an operation completes.
//
// Revit-side mutations are queued via the ExternalEvent in
// OptionSetOperationHandler; this Page never touches the Revit API.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Containers;
using CTR.Core.Schema;
using CTR.Core.Storage;
using ContextMenu  = System.Windows.Controls.ContextMenu;
using MenuItem     = System.Windows.Controls.MenuItem;
using TreeViewItem = System.Windows.Controls.TreeViewItem;

namespace CTR.App.DockablePanes;

public partial class OptionSetsBrowserPane : Page, IDockablePaneProvider
{
    private readonly ObservableCollection<ContainerTreeItem> _root = new();
    private readonly OptionSetOperationHandler                _handler;
    private readonly ExternalEvent                            _event;

    private UIApplication?    _uiApp;

    /// <summary>Leading icon for option (container) rows. Loaded once.</summary>
    private readonly ImageSource? _optionIcon;

    public OptionSetsBrowserPane()
    {
        InitializeComponent();
        OptionTree.ItemsSource = _root;

        _optionIcon = RibbonIcons.Load("OptionIcon", 16);

        _handler                       = new OptionSetOperationHandler();
        _handler.OperationCompleted   += OnOperationCompleted;
        _event                         = ExternalEvent.Create(_handler);
    }

    // -------------------------------------------------------------------------
    // IDockablePaneProvider
    // -------------------------------------------------------------------------

    public void SetupDockablePane(DockablePaneProviderData data)
    {
        data.FrameworkElement = this;
        data.InitialState     = new DockablePaneState
        {
            DockPosition = DockPosition.Right
        };
    }

    // -------------------------------------------------------------------------
    // Lifecycle wiring (called by CtrApplication once UIApplication exists)
    // -------------------------------------------------------------------------

    public void SetUiApp(UIApplication uiApp)
    {
        _uiApp = uiApp;
        LoadContainers();
    }

    // -------------------------------------------------------------------------
    // Container loading
    // -------------------------------------------------------------------------

    public void LoadContainers()
    {
        try
        {
            SetStatus("Loading containers...");
            _root.Clear();

            var doc = _uiApp?.ActiveUIDocument?.Document;
            if (doc == null)
            {
                SetStatus("No active document.");
                return;
            }

            var data = new LogicGraphStorage().Load(doc);
            if (data == null || data.Containers.Count == 0)
            {
                SetStatus("No containers defined. Run 'Generate Containers' first.");
                return;
            }

            // Snapshot every group's centre once so we don't re-collect per
            // container (n × m → n + m).
            var groupCentres = CollectGroupCentres(doc);

            // Bucket containers by category prefix (STR/CAB/...).
            var byCategory = new Dictionary<string, List<(string Code, ContainerData Data, bool HasGroups)>>();
            int containerCount = 0;
            int populatedCount = 0;

            foreach (var (code, container) in data.Containers)
            {
                if (code == ContainerNames.CoreCode) continue;

                string category = OptionCategories.FromOptionCode(container.OptionCode);
                bool hasGroups = AnyGroupInside(groupCentres, container);

                if (!byCategory.TryGetValue(category, out var bucket))
                    byCategory[category] = bucket = new();
                bucket.Add((code, container, hasGroups));

                containerCount++;
                if (hasGroups) populatedCount++;
            }

            // Render in canonical category order, with stray categories appended.
            var orderedCategories = OptionCategories.Order
                .Where(byCategory.ContainsKey)
                .Concat(byCategory.Keys.Where(k => !OptionCategories.Order.Contains(k)).OrderBy(k => k))
                .ToList();

            foreach (var category in orderedCategories)
            {
                var bucket    = byCategory[category];
                var folder    = new ContainerTreeItem
                {
                    Name     = $"{category} ({OptionCategories.DisplayName(category)})",
                    ItemType = ContainerTreeItemType.Folder
                };

                foreach (var (code, container, hasGroups) in bucket
                    .OrderBy(b => DisplayNameFor(b.Code, b.Data), StringComparer.Ordinal))
                {
                    var item = new ContainerTreeItem
                    {
                        Name          = DisplayNameFor(code, container),
                        ItemType      = ContainerTreeItemType.Container,
                        ContainerCode = code,
                        ContainerData = container,
                        HasGroups     = hasGroups,
                        Icon          = _optionIcon
                    };
                    folder.Children.Add(item);
                }

                _root.Add(folder);
            }

            SetStatus($"Loaded {containerCount} containers ({populatedCount} populated).");
        }
        catch (Exception ex)
        {
            SetStatus("Error: " + ex.Message);
        }
    }

    private static string DisplayNameFor(string code, ContainerData container)
    {
        // Mirrors the Python's "OptionCode:ValueName" (or just code if no OptionCode).
        return string.IsNullOrEmpty(container.OptionCode)
            ? code
            : $"{container.OptionCode}:{container.ValueName}";
    }

    private static List<XYZ> CollectGroupCentres(Document doc)
    {
        var pts = new List<XYZ>();
        foreach (Group g in new FilteredElementCollector(doc).OfClass(typeof(Group)))
        {
            var c = GroupGeometry.GetCenterPoint(g);
            if (c != null) pts.Add(c);
        }
        return pts;
    }

    private static bool AnyGroupInside(List<XYZ> points, ContainerData container)
    {
        foreach (var p in points)
            if (container.ContainsXY(p.X, p.Y))
                return true;
        return false;
    }

    private void SetStatus(string text)
    {
        if (Dispatcher.CheckAccess())
            StatusText.Text = text;
        else
            Dispatcher.BeginInvoke(new Action(() => StatusText.Text = text));
    }

    // -------------------------------------------------------------------------
    // Toolbar / tree events
    // -------------------------------------------------------------------------

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadContainers();

    private void Tree_SelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (OptionTree.SelectedItem is ContainerTreeItem item)
        {
            if (item.ItemType == ContainerTreeItemType.Container)
            {
                string status = item.HasGroups ? "Populated" : "Empty";
                string desc   = item.ContainerData?.ValueName ?? string.Empty;
                SetStatus($"{item.Name} — {desc} [{status}]");
            }
            else
            {
                SetStatus("Category: " + item.Name);
            }
        }
    }

    private void Tree_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (OptionTree.SelectedItem is ContainerTreeItem item
            && item.ItemType == ContainerTreeItemType.Container)
        {
            NavigateToContainer(item);
        }
    }

    private void Tree_RightClick(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(OptionTree);
        var hit = VisualTreeHelper.HitTest(OptionTree, pos);
        if (hit?.VisualHit == null) return;

        DependencyObject? element = hit.VisualHit;
        while (element != null)
        {
            if (element is TreeViewItem tvi)
            {
                if (tvi.DataContext is ContainerTreeItem ti
                    && ti.ItemType == ContainerTreeItemType.Container)
                {
                    BuildContainerContextMenu(ti).IsOpen = true;
                    e.Handled = true;
                }
                return;
            }
            element = VisualTreeHelper.GetParent(element);
        }
    }

    private void Tree_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Forward wheel events to the outer ScrollViewer — the TreeView
        // intercepts them otherwise.
        if (MainScroll == null) return;
        double newOffset = MainScroll.VerticalOffset - (e.Delta / 3.0);
        newOffset = Math.Max(0, Math.Min(newOffset, MainScroll.ScrollableHeight));
        MainScroll.ScrollToVerticalOffset(newOffset);
        e.Handled = true;
    }

    // -------------------------------------------------------------------------
    // Context menu
    // -------------------------------------------------------------------------

    private ContextMenu BuildContainerContextMenu(ContainerTreeItem item)
    {
        var menu = new ContextMenu();

        menu.Items.Add(MakeMenuItem("Go to View",    item, (_, _) => NavigateToContainer(item)));
        menu.Items.Add(MakeMenuItem("Isolate in 3D", item, (_, _) => QueueOperation(OptionSetOperation.IsolateIn3D, item)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("Update Group", item, (_, _) => QueueOperation(OptionSetOperation.UpdateGroup, item)));
        menu.Items.Add(MakeMenuItem("Add Group",    item, (_, _) => QueueOperation(OptionSetOperation.AddGroup,    item)));
        menu.Items.Add(new Separator());

        // Always enabled — Move to Core now sweeps loose elements too, which
        // the HasGroups dot doesn't know about. An empty container just
        // reports "Nothing to move" in the status bar.
        menu.Items.Add(MakeMenuItem("Move to Core", item, (_, _) => QueueOperation(OptionSetOperation.MoveToCore, item)));

        return menu;
    }

    private static MenuItem MakeMenuItem(string header, ContainerTreeItem tag, RoutedEventHandler onClick)
    {
        var mi = new MenuItem { Header = header, Tag = tag };
        mi.Click += onClick;
        return mi;
    }

    // -------------------------------------------------------------------------
    // Operation queuing
    // -------------------------------------------------------------------------

    private void NavigateToContainer(ContainerTreeItem item)
    {
        SetStatus($"Opening view for {item.Name}...");
        QueueOperation(OptionSetOperation.NavigateView, item);
    }

    private void QueueOperation(OptionSetOperation op, ContainerTreeItem item)
    {
        if (item.ContainerCode == null || item.ContainerData == null) return;

        _handler.Operation     = op;
        _handler.ContainerCode = item.ContainerCode;
        _handler.ContainerData = item.ContainerData;
        _event.Raise();
    }

    private void OnOperationCompleted(string? error, string? info)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (error != null)
            {
                SetStatus("Error: " + error);
                TaskDialog.Show("Option Sets Browser", error);
            }
            else
            {
                SetStatus(info ?? "Operation completed.");
                // Reload the tree so HasGroups dots refresh.
                LoadContainers();
            }
        }));
    }
}
