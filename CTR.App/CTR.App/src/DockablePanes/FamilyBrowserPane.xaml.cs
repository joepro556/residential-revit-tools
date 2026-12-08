// =============================================================================
// CTR.App — Family Browser (dockable pane code-behind)
// =============================================================================
// WPF Page hosting a tree of .rfa families browsed from a configured library
// root. Right-click on a family for Insert / Load / Open in Explorer / Update
// Thumbnail. Double-click or "Insert Selected" enters placement mode.
//
// Three tabs: Families (.rfa tree), Templates (.rft/.rte tree), and System —
// system-family types from the standards library (wall types today, from
// <library>\_RevitStandards\WallTypes.rvt via WallTypeCatalog). System-tab
// insert copies the type into the project (or reuses a same-named one) and
// starts the Wall tool; the bottom panel renders the type's layer structure.
//
// Library path is machine-local (FamilyBrowserConfig sidecar JSON next to the
// .dll). Folder naming convention:
//   - "<name>.lib"  → strip suffix, show library icon
//   - "<name>.fldr" → strip suffix, show folder icon
//   - Empty folders are skipped from the tree.
//
// Family types panel: when a family row is selected we list its types in the
// bottom panel. The preferred source is an external type catalog (a .txt with
// the same base name next to the .rfa, standard Revit type-catalog format) —
// when present it's authoritative and avoids opening the .rfa at all. Families
// WITH a catalog require a specific type to be chosen before insertion (the
// bare family can't be placed from the button / double-click — only via the
// right-click → Insert Family override). When there's no catalog we fall back
// to opening the .rfa via Application.OpenDocumentFile to enumerate
// FamilyManager.Types; the document is closed immediately after — purely a
// metadata read — and no type selection is required.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using CTR.App.UI;
using ContextMenu  = System.Windows.Controls.ContextMenu;
using MenuItem     = System.Windows.Controls.MenuItem;
using TreeViewItem = System.Windows.Controls.TreeViewItem;
using Visibility   = System.Windows.Visibility;   // vs Page.Visibility property

namespace CTR.App.DockablePanes;

public partial class FamilyBrowserPane : Page, IDockablePaneProvider
{
    /// <summary>Templates live in this subfolder of the configured library
    /// root — e.g. X:\RevitLibrary\_FamilyTemplates. Mirrors the
    /// _InteropMaps convention CAD2Revit uses.</summary>
    private const string TemplatesSubfolder = "_FamilyTemplates";

    private enum PaneMode { Families, Templates, System }

    private readonly ObservableCollection<FamilyTreeItem>   _root           = new();
    private readonly ObservableCollection<FamilyTypeEntry>  _types          = new();
    private readonly List<FamilyTreeItem>                 _allFamilyItems   = new();
    private readonly List<FamilyTreeItem>                 _allTemplateItems = new();
    private readonly List<FamilyTreeItem>                 _allSystemItems   = new();
    private readonly FamilyOperationHandler               _handler;
    private readonly ExternalEvent                        _event;

    // Per-mode tree caches. Building a tree walks the library and extracts a
    // thumbnail from every file (a multi-MB byte scan each), so it's done
    // once per mode and reused on tab switches — without this, switching
    // tabs re-scans the whole library every time. Refresh and Library...
    // invalidate the relevant cache(s).
    private readonly List<FamilyTreeItem>                 _familyRootCache   = new();
    private readonly List<FamilyTreeItem>                 _templateRootCache = new();
    private readonly List<FamilyTreeItem>                 _systemRootCache   = new();
    private bool _familiesLoaded;
    private bool _templatesLoaded;
    private bool _systemLoaded;

    // System tab: details Markdown per type name (for the bottom panel),
    // captured by WallTypeCatalog at scan time so selection never re-opens
    // the standards .rvt. Wall sweep types keep their own dictionary so a
    // sweep and a wall type sharing a name can't collide. Refresh sets the
    // force flag so the next load ignores the on-disk manifest cache and
    // re-reads WallTypes.rvt.
    private readonly Dictionary<string, string> _wallTypeDetails  = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sweepTypeDetails = new(StringComparer.Ordinal);
    private bool _systemForceRescan;

    private UIApplication?    _uiApp;
    private string?           _libraryPath;
    private FamilyTreeItem?   _selected;
    private PaneMode          _mode = PaneMode.Families;

    // Path to the external type catalog (.txt next to the .rfa) for the
    // currently selected family — null when the family ships no catalog.
    // When set, a specific Family Type MUST be chosen before the family can
    // be inserted from the button / double-click (right-click → Insert Family
    // overrides this). Set synchronously on selection so the insert gate
    // never depends on the deferred type-load completing first.
    private string?           _selectedTypeCatalog;

    // The modeless type-catalog palette (one reused instance). Created on first
    // use; nulled when the user closes it. Lets the user place several catalog
    // types and keep working in the model without reopening a dialog.
    private TypeCatalogWindow? _typeCatalogWindow;

    /// <summary>Which view fills the bottom panel for the current mode/selection.</summary>
    private enum BottomPanelContent { TypesList, CatalogButton, Instructions }

    // Shared icons — loaded lazily from Resources\Icons. Folders carry a
    // closed + open glyph (swapped on expand); both fall back to a drawn
    // vector if the PNGs aren't shipped.
    private ImageSource?      _folderClosedIcon;
    private ImageSource?      _folderOpenIcon;
    private ImageSource?      _templateIcon;
    private ImageSource?      _wallTypeIcon;
    private ImageSource?      _sweepTypeIcon;

    public FamilyBrowserPane()
    {
        InitializeComponent();
        FamilyTree.ItemsSource = _root;
        TypesList.ItemsSource  = _types;

        _handler                       = new FamilyOperationHandler();
        _handler.OperationCompleted   += OnOperationCompleted;
        _event                         = ExternalEvent.Create(_handler);

        // Load shared icons up front. Folder rows fall back to a drawn vector
        // glyph so a folder always reads as a folder (not an empty row next
        // to the expand arrow) even without a shipped PNG.
        _folderClosedIcon = LoadShipIcon("folder_closed_32.png") ?? BuildFolderIcon(open: false);
        _folderOpenIcon   = LoadShipIcon("folder_open_32.png")   ?? BuildFolderIcon(open: true);
        _templateIcon     = LoadShipIcon("Templates_16.png");
        _wallTypeIcon     = LoadShipIcon("WallType_32.png")      ?? BuildWallIcon();
        // Sweep rows fall back to the Edge Trim ribbon art — GetPreviewImage
        // rarely yields anything for wall sweep types, so this is the usual glyph.
        _sweepTypeIcon    = LoadShipIcon("EdgeTrim_32.png")      ?? _wallTypeIcon;

        SearchBox.TextChanged += (_, _) =>
        {
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;
        };

        _libraryPath = FamilyBrowserConfig.GetLibraryPath();
        ApplyModeVisuals();   // paint the Families tab active — no scan yet
    }

    // -------------------------------------------------------------------------
    // Tab switching
    // -------------------------------------------------------------------------

    /// <summary>True when the Templates tab is the active tab.</summary>
    public bool IsTemplatesTabActive => _mode == PaneMode.Templates;

    /// <summary>Raised whenever the active tab changes — lets the ribbon
    /// keep the Content Browser / Family Templates toggle highlight in
    /// sync with which tab is showing.</summary>
    public event Action? ModeChanged;

    /// <summary>Public entry point for the ribbon "Family Templates" button —
    /// switches the pane to the Templates tab.</summary>
    public void ShowTemplatesTab() => SwitchMode(PaneMode.Templates);

    /// <summary>Public entry point for the ribbon "Content Browser" button —
    /// switches the pane to the Families tab.</summary>
    public void ShowFamiliesTab() => SwitchMode(PaneMode.Families);

    private void FamiliesTab_Click(object sender, RoutedEventArgs e)  => SwitchMode(PaneMode.Families);
    private void TemplatesTab_Click(object sender, RoutedEventArgs e) => SwitchMode(PaneMode.Templates);
    private void SystemTab_Click(object sender, RoutedEventArgs e)    => SwitchMode(PaneMode.System);

    private void SwitchMode(PaneMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        ApplyMode();
    }

    /// <summary>
    /// Push the current <see cref="_mode"/> onto the UI (visuals only) AND
    /// load the tree for that mode. Used for actual tab switches.
    /// </summary>
    private void ApplyMode()
    {
        ApplyModeVisuals();
        Reload();
        ModeChanged?.Invoke();
    }

    /// <summary>
    /// Tab-strip styling, toolbar/bottom-panel visibility, search placeholder,
    /// and cross-mode state reset — but NOT a tree load. The constructor uses
    /// this so pane construction never triggers a (slow) library scan; the
    /// first scan is deferred to SetUiApp.
    /// </summary>
    private void ApplyModeVisuals()
    {
        bool families  = _mode == PaneMode.Families;
        bool templates = _mode == PaneMode.Templates;
        bool system    = _mode == PaneMode.System;

        var activeBg = (System.Windows.Media.Brush)FindResource("TabActiveBg");
        var idleBg   = (System.Windows.Media.Brush)FindResource("TabIdleBg");
        FamiliesTab.Background  = families  ? activeBg : idleBg;
        TemplatesTab.Background = templates ? activeBg : idleBg;
        SystemTab.Background    = system    ? activeBg : idleBg;
        FamiliesTab.FontWeight  = families  ? FontWeights.Bold : FontWeights.Normal;
        TemplatesTab.FontWeight = templates ? FontWeights.Bold : FontWeights.Normal;
        SystemTab.FontWeight    = system    ? FontWeights.Bold : FontWeights.Normal;

        // Families and System both insert into the project; Templates opens
        // a new document instead. System reuses the Instructions viewer for
        // its wall-type details (rendered Markdown, no list).
        InsertButton.Visibility       = templates ? Visibility.Collapsed : Visibility.Visible;
        OpenTemplateButton.Visibility = templates ? Visibility.Visible   : Visibility.Collapsed;
        SetBottomPanel(families ? BottomPanelContent.TypesList : BottomPanelContent.Instructions);

        SearchPlaceholder.Text = families  ? "Search families..."
                               : templates ? "Search templates..."
                               :             "Search wall types...";

        // Clear cross-mode state. ClearTypes() sets the bottom-panel header
        // to match the active mode ("Family Types" / "Template Instructions"
        // / "Wall Type Details").
        _selected = null;
        InsertButton.IsEnabled = false;
        SearchBox.Text = string.Empty;
        InstructionsViewer.Document = null;
        ClearTypes();
    }

    /// <summary>Rebind the tree to a cached set of root items — no file I/O.</summary>
    private void RebindRoot(List<FamilyTreeItem> cached)
    {
        _root.Clear();
        foreach (var item in cached) _root.Add(item);
    }

    private void Reload()
    {
        switch (_mode)
        {
            case PaneMode.Families:  LoadFamilies();    break;
            case PaneMode.Templates: LoadTemplates();   break;
            case PaneMode.System:    LoadSystemTypes(); break;
        }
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

    public void SetUiApp(UIApplication uiApp)
    {
        _uiApp = uiApp;
        Reload();
    }

    // -------------------------------------------------------------------------
    // Tree loading
    // -------------------------------------------------------------------------

    private void LoadFamilies()
    {
        try
        {
            // Cache hit — rebind the prebuilt tree, no library scan.
            if (_familiesLoaded)
            {
                RebindRoot(_familyRootCache);
                SetStatus($"Loaded {_allFamilyItems.Count} families.");
                return;
            }

            SetStatus("Loading families...");
            _root.Clear();
            _familyRootCache.Clear();
            _allFamilyItems.Clear();

            if (string.IsNullOrEmpty(_libraryPath))
            {
                SetStatus("No library configured. Click 'Library...' to set one.");
                return;
            }

            if (!Directory.Exists(_libraryPath))
            {
                SetStatus($"Library path not found: {_libraryPath}");
                return;
            }

            int familyCount = 0;
            foreach (var item in BuildFolderTree(_libraryPath!))
            {
                _root.Add(item);
                _familyRootCache.Add(item);
                familyCount += CountFamilies(item);
            }

            _familiesLoaded = true;
            SetStatus($"Loaded {familyCount} families.");
        }
        catch (Exception ex)
        {
            SetStatus("Error: " + ex.Message);
        }
    }

    private IEnumerable<FamilyTreeItem> BuildFolderTree(string rootPath)
    {
        List<FamilyTreeItem> items = new();

        IEnumerable<string> dirs, files;
        try
        {
            dirs  = Directory.EnumerateDirectories(rootPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
            files = Directory.EnumerateFiles(rootPath, "*.rfa").OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return items; // Unreadable folder — skip silently.
        }

        // Subdirectories
        foreach (var dir in dirs)
        {
            string name = Path.GetFileName(dir);
            string display = name;

            if (name.EndsWith(".lib", StringComparison.OrdinalIgnoreCase))
                display = name[..^4];
            else if (name.EndsWith(".fldr", StringComparison.OrdinalIgnoreCase))
                display = name[..^5];

            var folderItem = new FamilyTreeItem
            {
                Name          = display,
                ItemType      = FamilyTreeItemType.Folder,
                FamilyPath    = dir,
                CollapsedIcon = _folderClosedIcon,
                ExpandedIcon  = _folderOpenIcon,
                Icon          = _folderClosedIcon,
            };

            foreach (var child in BuildFolderTree(dir))
                folderItem.Children.Add(child);

            // Skip empty folders (no families anywhere underneath).
            if (folderItem.Children.Count > 0)
                items.Add(folderItem);
        }

        // .rfa files
        foreach (var file in files)
        {
            var familyItem = new FamilyTreeItem
            {
                Name       = Path.GetFileNameWithoutExtension(file),
                ItemType   = FamilyTreeItemType.Family,
                FamilyPath = file,
                IconWidth  = 64,
                IconHeight = 64,
                Icon       = FamilyThumbnailExtractor.Extract(file)
            };
            items.Add(familyItem);
            _allFamilyItems.Add(familyItem);
        }

        return items;
    }

    private static int CountFamilies(FamilyTreeItem item)
    {
        int n = item.ItemType == FamilyTreeItemType.Family ? 1 : 0;
        foreach (var c in item.Children) n += CountFamilies(c);
        return n;
    }

    // -------------------------------------------------------------------------
    // Template tree loading (Templates tab)
    // -------------------------------------------------------------------------

    private void LoadTemplates()
    {
        try
        {
            // Cache hit — rebind the prebuilt tree, no template scan.
            if (_templatesLoaded)
            {
                RebindRoot(_templateRootCache);
                SetStatus($"Loaded {_allTemplateItems.Count} template(s).");
                return;
            }

            SetStatus("Loading templates...");
            _root.Clear();
            _templateRootCache.Clear();
            _allTemplateItems.Clear();

            if (string.IsNullOrEmpty(_libraryPath))
            {
                SetStatus("No library configured. Click 'Library...' to set one.");
                return;
            }

            string templatesRoot = Path.Combine(_libraryPath!, TemplatesSubfolder);
            if (!Directory.Exists(templatesRoot))
            {
                SetStatus($"No templates folder found: {templatesRoot}");
                return;
            }

            int count = 0;
            foreach (var item in BuildTemplateTree(templatesRoot))
            {
                _root.Add(item);
                _templateRootCache.Add(item);
                count += CountTemplates(item);
            }

            _templatesLoaded = true;
            SetStatus(count == 0
                ? $"No .rft/.rte templates under {templatesRoot}"
                : $"Loaded {count} template(s).");
        }
        catch (Exception ex)
        {
            SetStatus("Error: " + ex.Message);
        }
    }

    private IEnumerable<FamilyTreeItem> BuildTemplateTree(string rootPath)
    {
        List<FamilyTreeItem> items = new();

        IEnumerable<string> dirs, files;
        try
        {
            dirs  = Directory.EnumerateDirectories(rootPath)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
            files = Directory.EnumerateFiles(rootPath)
                             .Where(f => f.EndsWith(".rft", StringComparison.OrdinalIgnoreCase)
                                      || f.EndsWith(".rte", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return items; // Unreadable folder — skip silently.
        }

        foreach (var dir in dirs)
        {
            var folderItem = new FamilyTreeItem
            {
                Name          = Path.GetFileName(dir),
                ItemType      = FamilyTreeItemType.Folder,
                FamilyPath    = dir,
                CollapsedIcon = _folderClosedIcon,
                ExpandedIcon  = _folderOpenIcon,
                Icon          = _folderClosedIcon,
            };
            foreach (var child in BuildTemplateTree(dir))
                folderItem.Children.Add(child);

            if (folderItem.Children.Count > 0)
                items.Add(folderItem);
        }

        foreach (var file in files)
        {
            // Use the template file's own embedded preview, same as the
            // Families tab does for .rfa thumbnails. Falls back to the
            // shared template icon when a file has no embedded preview.
            var templateItem = new FamilyTreeItem
            {
                Name       = Path.GetFileNameWithoutExtension(file),
                ItemType   = FamilyTreeItemType.Template,
                FamilyPath = file,
                IconWidth  = 64,
                IconHeight = 64,
                Icon       = FamilyThumbnailExtractor.Extract(file) ?? _templateIcon
            };
            items.Add(templateItem);
            _allTemplateItems.Add(templateItem);
        }

        return items;
    }

    private static int CountTemplates(FamilyTreeItem item)
    {
        int n = item.ItemType == FamilyTreeItemType.Template ? 1 : 0;
        foreach (var c in item.Children) n += CountTemplates(c);
        return n;
    }

    // -------------------------------------------------------------------------
    // System tree loading (System tab — wall types from WallTypes.rvt)
    // -------------------------------------------------------------------------

    private void LoadSystemTypes()
    {
        try
        {
            // Cache hit — rebind the prebuilt tree, no library open.
            if (_systemLoaded)
            {
                RebindRoot(_systemRootCache);
                SetStatus($"Loaded {_allSystemItems.Count} system type(s).");
                return;
            }

            _root.Clear();
            _systemRootCache.Clear();
            _allSystemItems.Clear();
            _wallTypeDetails.Clear();
            _sweepTypeDetails.Clear();

            if (string.IsNullOrEmpty(_libraryPath))
            {
                SetStatus("No library configured. Click 'Library...' to set one.");
                return;
            }

            string rvt = Cad2Revit.MapPaths.WallTypesRvtIn(_libraryPath!);
            if (!File.Exists(rvt))
            {
                SetStatus($"Wall types library not found: {rvt}");
                return;
            }

            if (_uiApp == null)
            {
                SetStatus("Revit is still starting — try again in a moment.");
                return;
            }

            // A cold scan opens the .rvt as a background document (seconds).
            // Defer past this dispatcher pass so the tab switch paints first —
            // same trick as the family-types load.
            SetStatus("Scanning wall types library...");
            bool force = _systemForceRescan;
            _systemForceRescan = false;
            Dispatcher.BeginInvoke(
                new Action(() => BuildSystemTree(rvt, force)),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            SetStatus("Error: " + ex.Message);
        }
    }

    private void BuildSystemTree(string rvt, bool forceRescan)
    {
        try
        {
            if (_mode != PaneMode.System) return;   // user already tabbed away

            var (entries, error) = WallTypeCatalog.Scan(_uiApp!.Application, rvt, forceRescan);
            if (error != null)
            {
                SetStatus(error);
                return;
            }

            // Sibling roots per system-family kind: "Walls" and "Wall Sweeps"
            // today; future kinds (floors, roofs, ...) join them here.
            FamilyTreeItem MakeRoot(string name) => new()
            {
                Name          = name,
                ItemType      = FamilyTreeItemType.Folder,
                FamilyPath    = rvt,
                CollapsedIcon = _folderClosedIcon,
                ExpandedIcon  = _folderOpenIcon,
                Icon          = _folderClosedIcon,
            };
            var wallsRoot  = MakeRoot("Walls");
            var sweepsRoot = MakeRoot("Wall Sweeps");

            int wallCount = 0, sweepCount = 0;
            foreach (var entry in entries)
            {
                var item = new FamilyTreeItem
                {
                    Name       = entry.Name,
                    ItemType   = entry.IsSweep ? FamilyTreeItemType.SystemSweepType
                                               : FamilyTreeItemType.SystemType,
                    FamilyPath = rvt,
                    IconWidth  = 64,
                    IconHeight = 64,
                    Icon       = LoadThumbFile(entry.ThumbPath)
                                 ?? (entry.IsSweep ? _sweepTypeIcon : _wallTypeIcon),
                };
                (entry.IsSweep ? sweepsRoot : wallsRoot).Children.Add(item);
                _allSystemItems.Add(item);
                if (entry.IsSweep) { _sweepTypeDetails[entry.Name] = entry.DetailsMarkdown; sweepCount++; }
                else               { _wallTypeDetails[entry.Name]  = entry.DetailsMarkdown; wallCount++; }
            }
            wallsRoot.IsExpanded  = true;
            sweepsRoot.IsExpanded = true;

            _root.Clear();
            _systemRootCache.Clear();
            _root.Add(wallsRoot);
            _systemRootCache.Add(wallsRoot);
            // An empty Wall Sweeps root would just invite confusion — show it
            // only once the standards .rvt actually carries sweep types.
            if (sweepCount > 0)
            {
                _root.Add(sweepsRoot);
                _systemRootCache.Add(sweepsRoot);
            }
            _systemLoaded = true;

            SetStatus(entries.Count == 0
                ? $"No wall types found in {Path.GetFileName(rvt)}."
                : $"Loaded {wallCount} wall type(s), {sweepCount} wall sweep type(s).");
        }
        catch (Exception ex)
        {
            SetStatus("Error: " + ex.Message);
        }
    }

    // -------------------------------------------------------------------------
    // Toolbar buttons
    // -------------------------------------------------------------------------

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        // Refresh is the explicit "rescan now" action — drop the active
        // mode's cache so Reload rebuilds it from disk. For System that
        // also means bypassing the on-disk manifest and re-reading the .rvt.
        switch (_mode)
        {
            case PaneMode.Families:  _familiesLoaded  = false; break;
            case PaneMode.Templates: _templatesLoaded = false; break;
            case PaneMode.System:    _systemLoaded    = false; _systemForceRescan = true; break;
        }
        Reload();
    }

    private void Insert_Click(object sender, RoutedEventArgs e)
    {
        if (_mode == PaneMode.System)
        {
            if (_selected?.ItemType == FamilyTreeItemType.SystemSweepType)
                InsertSelectedWallSweepType();
            else
                InsertSelectedWallType();
        }
        else
        {
            InsertSelectedFamily();
        }
    }

    private void OpenTemplate_Click(object sender, RoutedEventArgs e) => LaunchSelectedTemplate();

    private void SetLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title           = "Select the Family Library root folder",
            InitialDirectory = _libraryPath ?? string.Empty,
            Multiselect     = false
        };

        if (dlg.ShowDialog() == true)
        {
            _libraryPath = dlg.FolderName;
            FamilyBrowserConfig.SetLibraryPath(_libraryPath);
            // New library root — all cached trees are stale.
            _familiesLoaded  = false;
            _templatesLoaded = false;
            _systemLoaded    = false;
            Reload();
        }
    }

    // -------------------------------------------------------------------------
    // Search (flat across all known families)
    // -------------------------------------------------------------------------

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        string q = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(q))
        {
            // Empty search → restore the full tree for the active mode.
            Reload();
            return;
        }

        var pool = _mode switch
        {
            PaneMode.Families  => _allFamilyItems,
            PaneMode.Templates => _allTemplateItems,
            _                  => _allSystemItems,
        };
        string noun = _mode switch
        {
            PaneMode.Families  => "families",
            PaneMode.Templates => "templates",
            _                  => "system types",
        };

        _root.Clear();
        int matches = 0;
        foreach (var item in pool)
        {
            if (item.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _root.Add(item);
                matches++;
            }
        }
        SetStatus($"Found {matches} {noun}.");
    }

    // -------------------------------------------------------------------------
    // Tree events
    // -------------------------------------------------------------------------

    private void Tree_SelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        _selected = FamilyTree.SelectedItem as FamilyTreeItem;

        // ---- Templates tab --------------------------------------------------
        if (_mode == PaneMode.Templates)
        {
            bool isTemplate = _selected?.ItemType == FamilyTreeItemType.Template;
            OpenTemplateButton.IsEnabled = isTemplate;
            if (isTemplate)
            {
                SetStatus("Selected: " + _selected!.Name);
                LoadInstructions(_selected.FamilyPath);
            }
            else
            {
                InstructionsViewer.Document = null;
                if (_selected != null) SetStatus("Folder: " + _selected.Name);
            }
            return;
        }

        // ---- System tab -------------------------------------------------------
        if (_mode == PaneMode.System)
        {
            bool isWallType  = _selected?.ItemType == FamilyTreeItemType.SystemType;
            bool isSweepType = _selected?.ItemType == FamilyTreeItemType.SystemSweepType;
            InsertButton.IsEnabled = isWallType || isSweepType;
            if (isWallType || isSweepType)
            {
                SetStatus("Selected: " + _selected!.Name);
                var details = isSweepType ? _sweepTypeDetails : _wallTypeDetails;
                InstructionsViewer.Document = MarkdownToFlowDocument.Render(
                    details.TryGetValue(_selected.Name, out var md) && md.Length > 0
                        ? md
                        : "*No details captured for this type.*");
            }
            else
            {
                InstructionsViewer.Document = null;
                if (_selected != null) SetStatus("Folder: " + _selected.Name);
            }
            return;
        }

        // ---- Families tab ---------------------------------------------------
        if (_selected == null || _selected.ItemType != FamilyTreeItemType.Family)
        {
            InsertButton.IsEnabled = false;
            _selectedTypeCatalog   = null;
            ClearTypes();
            SetBottomPanel(BottomPanelContent.TypesList);
            if (_selected != null)
                SetStatus("Folder: " + _selected.Name);
            return;
        }

        InsertButton.IsEnabled = true;
        SetStatus("Selected: " + _selected.Name);

        // Decide the insert gate up front — cheap File.Exists, and doing it
        // here (not in the deferred type-load) keeps it correct even if the
        // user clicks Insert before the types list finishes populating.
        _selectedTypeCatalog = FindTypeCatalog(_selected.FamilyPath);

        if (_selected.FamilyPath == null) return;

        ClearTypes();

        // Catalog family: show only the "Choose Type…" button — no .rfa load,
        // no in-panel list. The modeless palette owns the type list + insert.
        if (_selectedTypeCatalog != null)
        {
            TypesHeader.Text = "Family Types (catalog)";
            SetBottomPanel(BottomPanelContent.CatalogButton);
            return;
        }

        // No catalog: show the in-panel list. OpenDocumentFile on a complex
        // .rfa can take a second or two — long enough to visibly stall the
        // selection-highlight render. Defer the load to a Background-priority
        // dispatcher tick so the highlight paints first, then the list fills in.
        SetBottomPanel(BottomPanelContent.TypesList);
        TypesHeader.Text = "Family Types (loading...)";
        var path = _selected.FamilyPath;
        Dispatcher.BeginInvoke(
            new Action(() => LoadFamilyTypes(path)),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private void Tree_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Templates tab: double-click creates a new family/project from the
        // template — it does NOT place anything into the current project.
        if (_mode == PaneMode.Templates)
        {
            if (_selected?.ItemType == FamilyTreeItemType.Template)
                LaunchSelectedTemplate();
            return;
        }

        // System tab: double-click loads the type and starts its placement
        // tool — the Wall tool for wall types, the Wall Sweep tool for sweeps.
        if (_mode == PaneMode.System)
        {
            if (_selected?.ItemType == FamilyTreeItemType.SystemType)
                InsertSelectedWallType();
            else if (_selected?.ItemType == FamilyTreeItemType.SystemSweepType)
                InsertSelectedWallSweepType();
            return;
        }

        if (_selected?.ItemType == FamilyTreeItemType.Family)
            InsertSelectedFamily();
    }

    private void Tree_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TreeScroll == null) return;
        if (e.Delta > 0) TreeScroll.LineUp(); else TreeScroll.LineDown();
        e.Handled = true;
    }

    private void Tree_RightClick(object sender, MouseButtonEventArgs e)
    {
        var hit = VisualTreeHelper.HitTest(FamilyTree, e.GetPosition(FamilyTree));
        if (hit?.VisualHit == null) return;

        DependencyObject? element = hit.VisualHit;
        while (element != null)
        {
            if (element is TreeViewItem tvi)
            {
                if (tvi.DataContext is FamilyTreeItem fi)
                {
                    if (fi.ItemType == FamilyTreeItemType.Family)
                    {
                        BuildFamilyContextMenu(fi).IsOpen = true;
                        e.Handled = true;
                    }
                    else if (fi.ItemType == FamilyTreeItemType.SystemType)
                    {
                        BuildWallTypeContextMenu(fi).IsOpen = true;
                        e.Handled = true;
                    }
                    else if (fi.ItemType == FamilyTreeItemType.SystemSweepType)
                    {
                        BuildWallSweepContextMenu(fi).IsOpen = true;
                        e.Handled = true;
                    }
                }
                return;
            }
            element = VisualTreeHelper.GetParent(element);
        }
    }

    // -------------------------------------------------------------------------
    // Context menu
    // -------------------------------------------------------------------------

    private ContextMenu BuildFamilyContextMenu(FamilyTreeItem item)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("Insert Family",     (_, _) => { _selected = item; InsertSelectedFamily(allowWithoutType: true); }));
        menu.Items.Add(MakeMenuItem("Load into Project", (_, _) => LoadFamilyOnly(item)));
        menu.Items.Add(MakeMenuItem("Open Family",       (_, _) => OpenFamily(item)));
        menu.Items.Add(MakeMenuItem("Open in Explorer",  (_, _) => OpenInExplorer(item)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenuItem("Update Thumbnail",  (_, _) => UpdateThumbnail(item)));
        return menu;
    }

    private ContextMenu BuildWallTypeContextMenu(FamilyTreeItem item)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("Insert Wall Type",         (_, _) => { _selected = item; InsertSelectedWallType(); }));
        menu.Items.Add(MakeMenuItem("Open Library in Explorer", (_, _) => OpenInExplorer(item)));
        return menu;
    }

    private ContextMenu BuildWallSweepContextMenu(FamilyTreeItem item)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MakeMenuItem("Insert Wall Sweep Type",   (_, _) => { _selected = item; InsertSelectedWallSweepType(); }));
        menu.Items.Add(MakeMenuItem("Open Library in Explorer", (_, _) => OpenInExplorer(item)));
        return menu;
    }

    private static MenuItem MakeMenuItem(string header, RoutedEventHandler onClick)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += onClick;
        return mi;
    }

    private static void OpenInExplorer(FamilyTreeItem item)
    {
        if (string.IsNullOrEmpty(item.FamilyPath) || !File.Exists(item.FamilyPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FamilyPath}\"")
            {
                UseShellExecute = true
            });
        }
        catch { /* best-effort */ }
    }

    private void UpdateThumbnail(FamilyTreeItem item)
    {
        if (string.IsNullOrEmpty(item.FamilyPath)) return;

        var dlg = new OpenFileDialog
        {
            Title  = "Select Thumbnail Image (100×100 max)",
            Filter = "PNG Images (*.png)|*.png"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            // Quick size check — keep thumbnails reasonable.
            using (var fs = File.OpenRead(dlg.FileName))
            {
                var probe = new BitmapImage();
                probe.BeginInit();
                probe.CacheOption  = BitmapCacheOption.OnLoad;
                probe.StreamSource = fs;
                probe.EndInit();

                if (probe.PixelWidth > 100 || probe.PixelHeight > 100)
                {
                    MessageBox.Show(
                        $"Image is too large ({probe.PixelWidth}×{probe.PixelHeight}).\n\n"
                      + "Please select an image no larger than 100×100 pixels.",
                        "Invalid Image Size",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            string sidecar = FamilyThumbnailExtractor.SidecarThumbnailPath(item.FamilyPath!);
            File.Copy(dlg.FileName, sidecar, overwrite: true);

            item.Icon = FamilyThumbnailExtractor.Extract(item.FamilyPath!);
            SetStatus("Thumbnail updated for " + item.Name);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Error updating thumbnail:\n" + ex.Message, "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // -------------------------------------------------------------------------
    // Family types panel
    // -------------------------------------------------------------------------

    private void ClearTypes()
    {
        _types.Clear();
        TypesHeader.Text = _mode switch
        {
            PaneMode.Templates => "Template Instructions",
            PaneMode.System    => "Wall Type Details",
            _                  => "Family Types",
        };
    }

    /// <summary>Swap which view fills the bottom panel (list / catalog button /
    /// template instructions). Exactly one is visible at a time.</summary>
    private void SetBottomPanel(BottomPanelContent which)
    {
        TypesScroll.Visibility        = which == BottomPanelContent.TypesList     ? Visibility.Visible : Visibility.Collapsed;
        CatalogPanel.Visibility       = which == BottomPanelContent.CatalogButton ? Visibility.Visible : Visibility.Collapsed;
        InstructionsViewer.Visibility = which == BottomPanelContent.Instructions  ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Locate the external type catalog for a family: a .txt with the same
    /// base name in the same folder (Door.rfa → Door.txt). Returns null when
    /// none exists. Presence flips the family into "pick a type to insert"
    /// mode — the in-panel list is replaced by a button that opens the modeless
    /// <see cref="TypeCatalogWindow"/>.
    /// </summary>
    private static string? FindTypeCatalog(string? familyPath)
    {
        if (string.IsNullOrEmpty(familyPath)) return null;
        string txt = Path.ChangeExtension(familyPath, ".txt");
        return File.Exists(txt) ? txt : null;
    }

    /// <summary>
    /// Fill the in-panel list from the family document itself (FamilyManager
    /// types). Only used for families WITHOUT a type catalog — catalog families
    /// show the "Choose Type…" button instead and never reach here.
    /// </summary>
    private void LoadFamilyTypes(string familyPath)
    {
        ClearTypes();

        try
        {
            var doc = _uiApp?.ActiveUIDocument?.Document;
            if (doc == null) return;

            var app = doc.Application;
            var familyDoc = app.OpenDocumentFile(familyPath);
            if (familyDoc == null)
            {
                TypesHeader.Text = "Family Types (Unable to load)";
                return;
            }

            try
            {
                int count = 0;
                foreach (FamilyType ft in familyDoc.FamilyManager.Types)
                {
                    if (!string.IsNullOrEmpty(ft.Name))
                    {
                        _types.Add(new FamilyTypeEntry { Name = ft.Name });
                        count++;
                    }
                }

                if (count == 0)
                {
                    _types.Add(new FamilyTypeEntry { Name = "(Default)" });
                    TypesHeader.Text = "Family Types (No types defined)";
                }
                else
                {
                    TypesHeader.Text = $"Family Types ({count})";
                }
            }
            finally
            {
                try { familyDoc.Close(false); } catch { /* best-effort */ }
            }
        }
        catch
        {
            TypesHeader.Text = "Family Types (Unable to load)";
        }
    }

    private void Types_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TypesList.SelectedItem is FamilyTypeEntry entry)
            SetStatus("Type: " + entry.Name);
    }

    /// <summary>
    /// Forward wheel scrolling to the types ScrollViewer. Without this the
    /// ListBox's own (non-scrolling, infinitely-tall) inner viewer swallows the
    /// wheel and nothing moves — same fix as the tree's Tree_MouseWheel.
    /// </summary>
    private void Types_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TypesScroll == null) return;
        TypesScroll.ScrollToVerticalOffset(TypesScroll.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    // -------------------------------------------------------------------------
    // Template instructions panel
    // -------------------------------------------------------------------------

    /// <summary>
    /// Render the selected template's instructions into the bottom panel.
    /// Instructions are a same-named .md sidecar next to the template file
    /// (Generic_Fam.rft → Generic_Fam.md). Missing sidecar shows a gentle
    /// placeholder rather than an error.
    /// </summary>
    private void LoadInstructions(string? templatePath)
    {
        if (string.IsNullOrEmpty(templatePath))
        {
            InstructionsViewer.Document = null;
            return;
        }

        string mdPath = Path.ChangeExtension(templatePath, ".md");
        if (!File.Exists(mdPath))
        {
            InstructionsViewer.Document = MarkdownToFlowDocument.Render(
                "*No instructions sidecar (.md) for this template.*");
            return;
        }

        try
        {
            InstructionsViewer.Document =
                MarkdownToFlowDocument.Render(File.ReadAllText(mdPath));
        }
        catch (Exception ex)
        {
            InstructionsViewer.Document = MarkdownToFlowDocument.Render(
                $"*Could not read instructions: {ex.Message}*");
        }
    }

    private void Types_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TypesList.SelectedItem is FamilyTypeEntry && _selected?.ItemType == FamilyTreeItemType.Family)
            InsertSelectedFamily();
    }

    // -------------------------------------------------------------------------
    // Insert / Load operations (queued via ExternalEvent)
    // -------------------------------------------------------------------------

    /// <summary>
    /// True when there's an active document; otherwise pops a notification
    /// telling the user to open a project and returns false. Used by actions
    /// (Insert, Load) that modify the active project — browsing / opening
    /// templates do not need an active doc and skip this check.
    /// </summary>
    private bool RequireActiveDoc(string action)
    {
        if (_uiApp?.ActiveUIDocument?.Document != null) return true;
        MessageBox.Show(
            $"Open a project to use the {action} function.",
            "Content Browser",
            MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    /// <param name="allowWithoutType">
    /// When false (button / double-click), a family that ships a type catalog
    /// can't be placed bare — it opens the modeless type-catalog palette so a
    /// specific type can be chosen. The right-click → Insert Family path passes
    /// true to override that and place the bare family directly.
    /// </param>
    private void InsertSelectedFamily(bool allowWithoutType = false)
    {
        if (!RequireActiveDoc("Insert")) return;

        if (_selected == null || _selected.ItemType != FamilyTreeItemType.Family)
        {
            SetStatus("Please select a family.");
            return;
        }
        if (string.IsNullOrEmpty(_selected.FamilyPath) || !File.Exists(_selected.FamilyPath))
        {
            SetStatus("Family file not found.");
            return;
        }

        // Type-catalog family: route to the palette to pick a specific type
        // rather than placing the bare family. The right-click override skips
        // this and inserts directly.
        if (!allowWithoutType && _selectedTypeCatalog != null)
        {
            OpenTypeCatalog(_selected.FamilyPath);
            return;
        }

        string? typeName = (TypesList.SelectedItem as FamilyTypeEntry)?.Name;
        if (typeName == "(Default)") typeName = null;

        SetStatus("Loading family...");
        _handler.Operation  = FamilyOperation.Insert;
        _handler.FamilyPath = _selected.FamilyPath;
        _handler.TypeName   = typeName;
        _event.Raise();
    }

    /// <summary>
    /// System tab: queue the wall-type insert. The handler reuses an existing
    /// project type of the same name, otherwise copies it out of WallTypes.rvt,
    /// then starts the Wall tool with that type active.
    /// </summary>
    private void InsertSelectedWallType()
    {
        if (!RequireActiveDoc("Insert")) return;

        if (_selected == null || _selected.ItemType != FamilyTreeItemType.SystemType)
        {
            SetStatus("Please select a wall type.");
            return;
        }
        if (string.IsNullOrEmpty(_selected.FamilyPath) || !File.Exists(_selected.FamilyPath))
        {
            SetStatus("Wall types library not found.");
            return;
        }

        SetStatus("Loading wall type...");
        _handler.Operation  = FamilyOperation.InsertWallType;
        _handler.FamilyPath = _selected.FamilyPath;   // WallTypes.rvt
        _handler.TypeName   = _selected.Name;         // the wall type name
        _event.Raise();
    }

    /// <summary>
    /// System tab: queue the wall-sweep-type insert. The handler reuses an
    /// existing project type of the same name, otherwise copies it out of
    /// WallTypes.rvt, sets it as the default sweep type, and (in a 3D /
    /// elevation / section view) starts the native Wall Sweep tool with it.
    /// </summary>
    private void InsertSelectedWallSweepType()
    {
        if (!RequireActiveDoc("Insert")) return;

        if (_selected == null || _selected.ItemType != FamilyTreeItemType.SystemSweepType)
        {
            SetStatus("Please select a wall sweep type.");
            return;
        }
        if (string.IsNullOrEmpty(_selected.FamilyPath) || !File.Exists(_selected.FamilyPath))
        {
            SetStatus("Wall types library not found.");
            return;
        }

        SetStatus("Loading wall sweep type...");
        _handler.Operation  = FamilyOperation.InsertWallSweepType;
        _handler.FamilyPath = _selected.FamilyPath;   // WallTypes.rvt
        _handler.TypeName   = _selected.Name;         // the sweep type name
        _event.Raise();
    }

    // -------------------------------------------------------------------------
    // Type-catalog palette (modeless) — pick a type & insert, window stays open
    // -------------------------------------------------------------------------

    private void OpenCatalog_Click(object sender, RoutedEventArgs e)
        => OpenTypeCatalog(_selected?.FamilyPath);

    /// <summary>
    /// Open (or re-point + re-focus) the modeless type-catalog palette for a
    /// family. The single window instance is reused across families; inserts
    /// are routed back through this pane's ExternalEvent so the placement runs
    /// on Revit's main thread.
    /// </summary>
    private void OpenTypeCatalog(string? familyPath)
    {
        if (string.IsNullOrEmpty(familyPath) || !File.Exists(familyPath))
        {
            SetStatus("Family file not found.");
            return;
        }
        if (FindTypeCatalog(familyPath) == null)
        {
            SetStatus("No type catalog (.txt) for this family.");
            return;
        }
        if (!RequireActiveDoc("Insert")) return;

        if (_typeCatalogWindow == null)
        {
            _typeCatalogWindow = new TypeCatalogWindow();
            _typeCatalogWindow.InsertRequested += OnCatalogInsertRequested;
            _typeCatalogWindow.Closed          += (_, _) => _typeCatalogWindow = null;
        }

        _typeCatalogWindow.LoadCatalog(familyPath);
        if (!_typeCatalogWindow.IsVisible) _typeCatalogWindow.Show();
        _typeCatalogWindow.Activate();
        SetStatus("Type catalog open — pick a type and insert.");
    }

    /// <summary>Queue a placement for the type chosen in the palette. The
    /// palette stays open so the user can place more.</summary>
    private void OnCatalogInsertRequested(string familyPath, string typeName)
    {
        if (!RequireActiveDoc("Insert")) return;
        if (!File.Exists(familyPath)) { SetStatus("Family file not found."); return; }

        SetStatus($"Inserting {Path.GetFileNameWithoutExtension(familyPath)} : {typeName}...");
        _handler.Operation  = FamilyOperation.Insert;
        _handler.FamilyPath = familyPath;
        _handler.TypeName   = typeName;
        _event.Raise();
    }

    private void LaunchSelectedTemplate()
    {
        if (_selected == null || _selected.ItemType != FamilyTreeItemType.Template)
        {
            SetStatus("Please select a template.");
            return;
        }
        if (string.IsNullOrEmpty(_selected.FamilyPath) || !File.Exists(_selected.FamilyPath))
        {
            SetStatus("Template file not found.");
            return;
        }

        SetStatus($"Creating new document from {_selected.Name}...");
        _handler.Operation  = FamilyOperation.LaunchTemplate;
        _handler.FamilyPath = _selected.FamilyPath;
        _handler.TypeName   = null;
        _event.Raise();
    }

    private void LoadFamilyOnly(FamilyTreeItem item)
    {
        if (!RequireActiveDoc("Load into Project")) return;

        if (string.IsNullOrEmpty(item.FamilyPath) || !File.Exists(item.FamilyPath))
        {
            SetStatus("Family file not found.");
            return;
        }
        SetStatus("Loading family...");
        _handler.Operation  = FamilyOperation.LoadOnly;
        _handler.FamilyPath = item.FamilyPath;
        _handler.TypeName   = null;
        _event.Raise();
    }

    private void OpenFamily(FamilyTreeItem item)
    {
        if (string.IsNullOrEmpty(item.FamilyPath) || !File.Exists(item.FamilyPath))
        {
            SetStatus("Family file not found.");
            return;
        }
        SetStatus($"Opening {item.Name}...");
        _handler.Operation  = FamilyOperation.OpenFamily;
        _handler.FamilyPath = item.FamilyPath;
        _handler.TypeName   = null;
        _event.Raise();
    }

    private void OnOperationCompleted(string? error)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (error != null)
            {
                SetStatus("Error: " + error);
                TaskDialog.Show("Family Browser", error);
            }
            else
            {
                SetStatus(_handler.Operation switch
                {
                    FamilyOperation.LoadOnly       => "Family loaded into project.",
                    FamilyOperation.OpenFamily     => "Family file opened.",
                    FamilyOperation.LaunchTemplate => "New document created — click Save to choose a name and location.",
                    FamilyOperation.InsertWallType      => "Wall type ready — Wall tool started, sketch the wall.",
                    FamilyOperation.InsertWallSweepType => SweepReadyMessage(),
                    _                                   => "Family placed — select location in model."
                });
            }
        }));
    }

    /// <summary>Completion status for a wall-sweep-type insert. The handler
    /// only posts the Wall Sweep tool when the active view can host it, so
    /// word the message to match what actually happened.</summary>
    private string SweepReadyMessage()
    {
        try
        {
            var vt = _uiApp?.ActiveUIDocument?.ActiveView?.ViewType;
            bool toolStarted = vt is ViewType.ThreeD or ViewType.Elevation or ViewType.Section;
            return toolStarted
                ? "Sweep type ready — Wall Sweep tool started, click walls to place trim."
                : "Sweep type ready — open a 3D, elevation, or section view, then Edge Trim places it.";
        }
        catch
        {
            return "Sweep type ready.";
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void SetStatus(string text)
    {
        if (Dispatcher.CheckAccess()) StatusText.Text = text;
        else Dispatcher.BeginInvoke(new Action(() => StatusText.Text = text));
    }

    /// <summary>
    /// Draw a folder glyph as a resolution-independent vector — the fallback
    /// when no FolderClosed.png / FolderOpen.png ships in Resources\Icons.
    /// The open variant fans a lighter front flap forward so it reads
    /// distinctly from the closed one.
    /// </summary>
    private static ImageSource BuildFolderIcon(bool open)
    {
        var bodyBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xC7, 0x5C));
        var flapBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF7, 0xD9, 0x88));
        var pen       = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB8, 0x89, 0x3A)), 0.6);

        Drawing drawing;
        if (!open)
        {
            drawing = new GeometryDrawing
            {
                Geometry = Geometry.Parse("M2,4 L6.5,4 L8,5.5 L14,5.5 L14,12.5 L2,12.5 Z"),
                Brush    = bodyBrush,
                Pen      = pen,
            };
        }
        else
        {
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing
            {
                Geometry = Geometry.Parse("M2,4 L6.5,4 L8,5.5 L13.5,5.5 L13.5,7.5 L4.5,7.5 L2,12.5 Z"),
                Brush    = bodyBrush,
                Pen      = pen,
            });
            group.Children.Add(new GeometryDrawing
            {
                Geometry = Geometry.Parse("M2,12.5 L4.5,7.5 L15.5,7.5 L13,12.5 Z"),
                Brush    = flapBrush,
                Pen      = pen,
            });
            drawing = group;
        }

        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    /// <summary>Load a thumbnail PNG from an absolute path (System-tab wall
    /// type previews cached by WallTypeCatalog). Null path or unreadable
    /// file → null, and the caller falls back to the shared wall glyph.</summary>
    private static ImageSource? LoadThumbFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption      = BitmapCacheOption.OnLoad;
            bmp.StreamSource     = ms;
            bmp.DecodePixelWidth = 128;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Draw a wall-section glyph as a resolution-independent vector — the
    /// fallback for wall types whose preview couldn't be generated (and when
    /// no WallType_32.png ships). Two face lines with a hatched core so it
    /// reads as a wall section in plan.
    /// </summary>
    private static ImageSource BuildWallIcon()
    {
        var faceBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9, 0xD9, 0xD9));
        var facePen   = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x55, 0x55, 0x55)), 0.8);
        var hatchPen  = new Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8A, 0x8A, 0x8A)), 0.6);

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing
        {
            Geometry = Geometry.Parse("M2,5 L14,5 L14,11 L2,11 Z"),
            Brush    = faceBrush,
            Pen      = facePen,
        });
        group.Children.Add(new GeometryDrawing
        {
            Geometry = Geometry.Parse("M3,11 L6,5 M6,11 L9,5 M9,11 L12,5"),
            Pen      = hatchPen,
        });

        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    private static ImageSource? LoadShipIcon(string fileName)
    {
        try
        {
            string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
            string path = Path.Combine(dir, "Resources", "Icons", fileName);
            if (!File.Exists(path)) return null;

            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption  = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
