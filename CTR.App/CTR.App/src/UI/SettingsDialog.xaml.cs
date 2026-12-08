// =============================================================================
// CTR.App — Settings Dialog (code-behind)
// =============================================================================
// Tabbed settings dialog with sidebar navigation. Tabs:
//   - Settings           — general toggles from SettingDefinitions
//   - Container Settings — Preserve IDs + Model Orientation (sprite preview)
//   - Project Standards  — workset standards: name list + per-category
//                          default worksets (auto-assign toggle + on-demand
//                          "assign existing" sweep). Library-shared JSON.
//   - Import/Export      — active CAD2Revit map profile
//   - About              — startup-splash toggle (machine-local) + version info
//
// On Save & Close, the typed CtrSettings is written to ExtensibleStorage
// inside a single transaction owned by the calling SettingsCommand.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using CTR.App.Cad2Revit;
using CTR.App.DockablePanes;
using CTR.App.Keynotes;
using CTR.App.Trim;
using CTR.App.Worksets;
using CTR.Core.Schema;
using CTR.Core.Settings;
using Microsoft.Win32;
using Visibility = System.Windows.Visibility;

namespace CTR.App.UI;

public partial class SettingsDialog : Window
{
    // -------------------------------------------------------------------------
    // State
    // -------------------------------------------------------------------------

    private readonly Document         _doc;
    private readonly ISettingsService _settingsService;
    private readonly CtrSettings  _resolved;
    private readonly ISet<string>     _overrideKeys;

    // Live values behind the ON/OFF toggle switches (keyed by setting key).
    private readonly Dictionary<string, bool>             _toggleValues       = new();
    private readonly Dictionary<string, TextBlock>        _overrideLabels     = new();
    private readonly Dictionary<string, StackPanel>       _categoryPanels     = new();

    // Splash-screen "show on startup" toggle (About tab). Machine-local pref,
    // persisted to SplashConfig on Save & Close.
    private bool _splashShowOn;

    // Model Orientation — shared control (compass + sprite + plan style).
    private ModelOrientationControl? _orientation;

    // Import/Export — active CAD2Revit map profile.
    private ListBox?  _mapProfileList;
    private Button?   _delProfileButton;
    private string    _currentMapProfile = string.Empty;

    // Project Standards — office-standard workset configuration (list +
    // auto-assign toggle + category map). Edited in-memory; written back to
    // Worksets.json on Save & Close.
    private ListBox?   _worksetList;
    private Button?    _wsRenameButton;
    private Button?    _wsRemoveButton;
    private Button?    _wsUpButton;
    private Button?    _wsDownButton;
    private bool       _autoAssignOn;
    private readonly List<(string Key, ComboBox Combo)> _categoryRows = new();
    private ScrollViewer? _categoryScroll;   // grows with the window

    /// <summary>What Worksets.json held when the dialog opened — the baseline
    /// for "did anything change" at Save & Close.</summary>
    private WorksetStandardsData _wsDataLoaded = new();

    /// <summary>What the workset controls are seeded from: unsaved edits
    /// carried across the native-Worksets-dialog round trip when present,
    /// else <see cref="_wsDataLoaded"/>.</summary>
    private WorksetStandardsData _wsSeed = new();
    private readonly WorksetStandardsData? _pendingWorksets;

    /// <summary>Dropdown entry meaning "no default workset for this category".</summary>
    private const string NoWorksetItem = "(none)";

    /// <summary>Set when the user clicked the "…" button: the owning command
    /// should post Revit's native Worksets dialog and reopen Settings after,
    /// seeded with <see cref="PendingWorksetState"/>.</summary>
    public bool OpenNativeWorksetsRequested { get; private set; }

    /// <summary>The unsaved workset UI state captured at the "…" click.</summary>
    public WorksetStandardsData? PendingWorksetState { get; private set; }

    /// <summary>
    /// Settings the user committed via Save & Close. Null when the dialog
    /// was cancelled. The owning command writes this to ExtensibleStorage
    /// inside a transaction.
    /// </summary>
    public CtrSettings? Result { get; private set; }

    /// <param name="pendingWorksets">Unsaved workset UI state to seed the
    /// Project Standards controls with (used when reopening after the native
    /// Worksets dialog round trip). Null = seed from Worksets.json.</param>
    /// <param name="initialTab">Sidebar tab to preselect; null = first tab.</param>
    public SettingsDialog(Document doc, ISettingsService settingsService,
                          WorksetStandardsData? pendingWorksets = null,
                          string? initialTab = null)
    {
        InitializeComponent();
        _doc             = doc;
        _settingsService = settingsService;
        _pendingWorksets = pendingWorksets;
        _resolved        = settingsService.Resolve(doc) ?? CtrSettings.Defaults();
        _overrideKeys    = new HashSet<string>(settingsService.GetOverriddenKeys());

        _currentMapProfile = _resolved.ActiveMapProfile ?? string.Empty;

        BuildGeneralTab();
        BuildContainerSettingsTab();
        BuildProjectStandardsTab();
        BuildKeynotesTab();
        BuildWallTrimTab();
        BuildImportExportTab();
        BuildAboutTab();

        int initialIndex = 0;
        if (initialTab != null)
        {
            for (int i = 0; i < CategoryList.Items.Count; i++)
            {
                if ((CategoryList.Items[i] as ListBoxItem)?.Content as string == initialTab)
                { initialIndex = i; break; }
            }
        }
        if (CategoryList.Items.Count > 0)
            CategoryList.SelectedIndex = initialIndex;

        // Resizable by edge-drag but NO Minimize/Maximize caption buttons:
        // strip their window styles once the native handle exists (WPF has no
        // ResizeMode that gives resize without the buttons).
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            _ = SetWindowLong(hwnd, GWL_STYLE,
                GetWindowLong(hwnd, GWL_STYLE) & ~(WS_MINIMIZEBOX | WS_MAXIMIZEBOX));
        };

        // Let the long lists absorb extra height when the user stretches the
        // window (they'd otherwise stay fixed and just grow dead space).
        SizeChanged += (_, _) => UpdateScalableListHeights();
    }

    private void UpdateScalableListHeights()
    {
        double extra = Math.Max(0, ActualHeight - 500);
        if (_worksetList    != null) _worksetList.Height    = 130 + extra * 0.25;
        if (_categoryScroll != null) _categoryScroll.Height = 260 + extra * 0.75;
    }

    private const int GWL_STYLE      = -16;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_MAXIMIZEBOX = 0x00010000;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    // -------------------------------------------------------------------------
    // Tab builders
    // -------------------------------------------------------------------------

    private void BuildGeneralTab()
    {
        CategoryList.Items.Add(new ListBoxItem { Content = SettingTabs.General });

        var panel = new StackPanel { Visibility = Visibility.Collapsed };
        foreach (var def in SettingDefinitions.ForTab(SettingTabs.General))
            panel.Children.Add(BuildSettingGroup(def));

        ContentPanel.Children.Add(panel);
        _categoryPanels[SettingTabs.General] = panel;
    }

    private void BuildContainerSettingsTab()
    {
        CategoryList.Items.Add(new ListBoxItem { Content = SettingTabs.ContainerSettings });

        var panel = new StackPanel { Visibility = Visibility.Collapsed };

        // Toggle settings tagged for this tab (currently: Preserve Element IDs).
        foreach (var def in SettingDefinitions.ForTab(SettingTabs.ContainerSettings))
            panel.Children.Add(BuildSettingGroup(def));

        // Model Orientation rendered as a GroupBox so it matches the visual
        // style of the toggle settings above (gray-outlined header + body).
        panel.Children.Add(BuildModelOrientationGroup());

        ContentPanel.Children.Add(panel);
        _categoryPanels[SettingTabs.ContainerSettings] = panel;
    }

    private GroupBox BuildSettingGroup(SettingDefinition def)
    {
        var inner = new StackPanel();

        // [LOCAL OVERRIDE] badge — visible only when this key is overridden
        var overrideLabel = new TextBlock
        {
            Text       = "[LOCAL OVERRIDE]",
            FontSize   = 10,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("OverrideBrush"),
            Margin     = new Thickness(0, 0, 0, 6),
            Visibility = _overrideKeys.Contains(def.Key) ? Visibility.Visible : Visibility.Collapsed
        };
        inner.Children.Add(overrideLabel);
        _overrideLabels[def.Key] = overrideLabel;

        bool currentValue = def.Get(_resolved);
        _toggleValues[def.Key] = currentValue;

        // Description fills the row; ON/OFF switch anchored top-right of the
        // box — same placement as every other toggle in this dialog.
        var row = new DockPanel();
        var sw  = BuildToggleSwitch(currentValue, v => _toggleValues[def.Key] = v,
            $"{def.Label} — ON = {def.TrueLabel}, OFF = {def.FalseLabel}");
        DockPanel.SetDock(sw, Dock.Right);
        sw.VerticalAlignment = VerticalAlignment.Top;
        sw.Margin            = new Thickness(12, 0, 4, 0);
        row.Children.Add(sw);
        row.Children.Add(new TextBlock
        {
            Text         = def.Description,
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = (Brush)FindResource("MutedBrush"),
        });
        inner.Children.Add(row);

        return new GroupBox
        {
            Header  = def.Label,
            Content = inner
        };
    }

    // -------------------------------------------------------------------------
    // Project Standards tab — workset standards (list + category defaults)
    // -------------------------------------------------------------------------

    private void BuildProjectStandardsTab()
    {
        CategoryList.Items.Add(new ListBoxItem { Content = SettingTabs.ProjectStandards });

        _wsDataLoaded = WorksetStandards.LoadData(FamilyBrowserConfig.GetLibraryPath());
        _wsSeed       = _pendingWorksets ?? _wsDataLoaded;

        var panel = new StackPanel { Visibility = Visibility.Collapsed };
        panel.Children.Add(BuildWorksetsGroup());
        panel.Children.Add(BuildCategoryWorksetsGroup());

        ContentPanel.Children.Add(panel);
        _categoryPanels[SettingTabs.ProjectStandards] = panel;
    }

    // -------------------------------------------------------------------------
    // Import/Export tab — active CAD2Revit map profile
    // -------------------------------------------------------------------------

    private void BuildImportExportTab()
    {
        CategoryList.Items.Add(new ListBoxItem { Content = SettingTabs.ImportExport });

        var panel = new StackPanel { Visibility = Visibility.Collapsed };
        panel.Children.Add(BuildMapProfileGroup());

        ContentPanel.Children.Add(panel);
        _categoryPanels[SettingTabs.ImportExport] = panel;
    }

    private GroupBox BuildMapProfileGroup()
    {
        var inner = new StackPanel();

        inner.Children.Add(new TextBlock
        {
            Text =
                "Map Profiles for the Cad2Revit Importer tool.\n",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = (Brush)FindResource("MutedBrush"),
            Margin       = new Thickness(0, 0, 0, 12)
        });

        inner.Children.Add(new TextBlock
        {
            Text              = "Active Profile (highlight one — the buttons below act on it):",
            FontSize          = 12,
            FontWeight        = FontWeights.SemiBold,
            Margin            = new Thickness(0, 0, 0, 4)
        });

        _mapProfileList = new ListBox
        {
            Height = 130,
            Margin = new Thickness(0, 0, 0, 8),
        };
        _mapProfileList.SelectionChanged += (_, _) =>
        {
            _currentMapProfile = SelectedMapProfileValue();
            UpdateProfileButtonsEnabled();
        };
        inner.Children.Add(_mapProfileList);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal };
        AddProfileButton(btnRow, "New…",       NewProfile_Click,       "Create a new blank profile.");
        AddProfileButton(btnRow, "Duplicate…", DuplicateProfile_Click, "Copy the highlighted profile to a new name.");
        _delProfileButton = AddProfileButton(btnRow, "Delete",   DeleteProfile_Click, "Delete the highlighted profile (the Default profile can't be deleted).");
        AddProfileButton(btnRow, "Export…",  ExportProfile_Click, "Save the highlighted profile to a single shareable file.");
        AddProfileButton(btnRow, "Import…",  ImportProfile_Click, "Bring in a profile shared from another machine.");
        inner.Children.Add(btnRow);

        RefreshMapProfileList();

        return new GroupBox
        {
            Header  = "Map Profile",
            Content = inner
        };
    }

    private Button AddProfileButton(System.Windows.Controls.Panel parent, string content, RoutedEventHandler onClick, string tip)
    {
        var b = new Button
        {
            Content  = content,
            Height   = 26,
            MinWidth = 84,
            Margin   = new Thickness(0, 0, 6, 0),
            Padding  = new Thickness(8, 2, 8, 2),
            FontSize = 11,
            ToolTip  = tip,
        };
        b.Click += onClick;
        parent.Children.Add(b);
        return b;
    }

    /// <summary>Re-list the profile folders and select the current profile.</summary>
    private void RefreshMapProfileList()
    {
        if (_mapProfileList == null) return;

        var profiles = MapProfiles.List(FamilyBrowserConfig.GetLibraryPath());
        _mapProfileList.Items.Clear();
        foreach (var p in profiles)
            _mapProfileList.Items.Add(p);

        string want = MapProfiles.IsDefault(_currentMapProfile)
            ? MapProfiles.DefaultProfileName
            : _currentMapProfile;
        string? match = profiles.FirstOrDefault(
            p => string.Equals(p, want, StringComparison.OrdinalIgnoreCase));
        _mapProfileList.SelectedItem = match ?? MapProfiles.DefaultProfileName;
        UpdateProfileButtonsEnabled();
    }

    private void UpdateProfileButtonsEnabled()
    {
        bool isDefault = MapProfiles.IsDefault(SelectedMapProfileValue());
        if (_delProfileButton != null) _delProfileButton.IsEnabled = !isDefault;
    }

    /// <summary>The list selection as a setting value — empty for Default.</summary>
    private string SelectedMapProfileValue()
    {
        string sel = _mapProfileList?.SelectedItem as string ?? MapProfiles.DefaultProfileName;
        return MapProfiles.IsDefault(sel) ? string.Empty : sel;
    }

    /// <summary>The library path, or null (with a message) when none is set.</summary>
    private string? RequireProfileLibrary()
    {
        string? library = FamilyBrowserConfig.GetLibraryPath();
        if (!string.IsNullOrWhiteSpace(library)) return library;
        MessageBox.Show(this,
            "No family library is configured. Set one in the Content Browser "
          + "pane before managing map profiles.",
            "Map Profile", MessageBoxButton.OK, MessageBoxImage.Information);
        return null;
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        string? library = RequireProfileLibrary();
        if (library == null) return;

        var prompt = new TextPromptDialog("New Map Profile", "Name for the new blank profile:")
        {
            Owner     = this,
            Validator = name => string.IsNullOrWhiteSpace(name) ? "Enter a profile name." : null,
        };
        if (prompt.ShowDialog() != true) return;

        string? error = MapProfiles.CreateBlank(library, prompt.Value);
        if (error != null) { ShowProfileError(error); return; }

        _currentMapProfile = prompt.Value;
        RefreshMapProfileList();
    }

    private void DuplicateProfile_Click(object sender, RoutedEventArgs e)
    {
        string? library = RequireProfileLibrary();
        if (library == null) return;

        string sourceName  = _mapProfileList?.SelectedItem as string ?? MapProfiles.DefaultProfileName;
        string sourceValue = SelectedMapProfileValue();

        var prompt = new TextPromptDialog(
            "Duplicate Map Profile",
            $"Name for the copy of '{sourceName}':", $"{sourceName} copy")
        {
            Owner     = this,
            Validator = name => string.IsNullOrWhiteSpace(name) ? "Enter a profile name." : null,
        };
        if (prompt.ShowDialog() != true) return;

        string? error = MapProfiles.Create(library, sourceValue, prompt.Value);
        if (error != null) { ShowProfileError(error); return; }

        _currentMapProfile = prompt.Value;
        RefreshMapProfileList();
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        string? library = RequireProfileLibrary();
        if (library == null) return;

        string value = SelectedMapProfileValue();
        if (MapProfiles.IsDefault(value))
        {
            MessageBox.Show(this, "The Default profile can't be deleted.",
                "Delete Map Profile", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string name = _mapProfileList?.SelectedItem as string ?? value;
        var ok = MessageBox.Show(this,
            $"Delete the profile '{name}'?\n\nThis permanently removes its map files and PSD config. This cannot be undone.",
            "Delete Map Profile", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (ok != MessageBoxResult.Yes) return;

        string? error = MapProfiles.Delete(library, value);
        if (error != null) { ShowProfileError(error); return; }

        _currentMapProfile = string.Empty;   // fall back to Default
        RefreshMapProfileList();
    }

    private void ExportProfile_Click(object sender, RoutedEventArgs e)
    {
        string? library = RequireProfileLibrary();
        if (library == null) return;

        string value = SelectedMapProfileValue();
        string name  = _mapProfileList?.SelectedItem as string ?? MapProfiles.DefaultProfileName;

        var dlg = new SaveFileDialog
        {
            Title    = "Export Map Profile",
            Filter   = $"CT | Revit profile (*{MapProfiles.ExportExtension})|*{MapProfiles.ExportExtension}",
            FileName = $"{name}{MapProfiles.ExportExtension}",
        };
        if (dlg.ShowDialog() != true) return;

        string? error = MapProfiles.Export(library, value, dlg.FileName);
        if (error != null) { ShowProfileError(error); return; }

        MessageBox.Show(this, $"Exported profile '{name}' to:\n\n{dlg.FileName}",
            "Export Map Profile", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ImportProfile_Click(object sender, RoutedEventArgs e)
    {
        string? library = RequireProfileLibrary();
        if (library == null) return;

        var dlg = new OpenFileDialog
        {
            Title       = "Import Map Profile",
            Filter      = $"CT | Revit profile (*{MapProfiles.ExportExtension})|*{MapProfiles.ExportExtension}|All files (*.*)|*.*",
            Multiselect = false,
        };
        if (dlg.ShowDialog() != true) return;

        var prompt = new TextPromptDialog(
            "Import Map Profile",
            "Name for the imported profile:", MapProfiles.ReadExportName(dlg.FileName))
        {
            Owner     = this,
            Validator = name => string.IsNullOrWhiteSpace(name) ? "Enter a profile name." : null,
        };
        if (prompt.ShowDialog() != true) return;

        string? error = MapProfiles.Import(library, dlg.FileName, prompt.Value);
        if (error != null) { ShowProfileError(error); return; }

        _currentMapProfile = prompt.Value;
        RefreshMapProfileList();
        MessageBox.Show(this, $"Imported profile '{prompt.Value}'.",
            "Import Map Profile", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ShowProfileError(string error) =>
        MessageBox.Show(this, error, "Map Profile", MessageBoxButton.OK, MessageBoxImage.Warning);

    // -------------------------------------------------------------------------
    // Project Standards tab — office-standard workset list
    // -------------------------------------------------------------------------

    private GroupBox BuildWorksetsGroup()
    {
        var inner = new StackPanel();

        inner.Children.Add(new TextBlock
        {
            Text =
                "The default worksets that are created using the Create Worksets tool.\n",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = (Brush)FindResource("MutedBrush"),
            Margin       = new Thickness(0, 0, 0, 12)
        });

        inner.Children.Add(new TextBlock
        {
            Text       = "Workset names (highlight one — the buttons below act on it):",
            FontSize   = 12,
            FontWeight = FontWeights.SemiBold,
            Margin     = new Thickness(0, 0, 0, 4)
        });

        _worksetList = new ListBox
        {
            Height = 130,
            Margin = new Thickness(0, 0, 0, 8),
        };
        foreach (var name in _wsSeed.Worksets)
            _worksetList.Items.Add(name);
        _worksetList.SelectionChanged  += (_, _) => UpdateWorksetButtonsEnabled();
        _worksetList.MouseDoubleClick  += (_, _) => BeginWorksetEdit();   // rename in place
        inner.Children.Add(_worksetList);

        // Small segmented icon-button groups, right-aligned:
        // [add remove]  [up down]  [rename restore-defaults].
        // Buttons inside a group touch (no margin) so each group reads as one
        // segmented control, like Revit's own mini toolbars.
        var btnRow = new StackPanel
        {
            Orientation         = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var editGroup = NewIconGroup(btnRow, first: true);
        AddIconButton(editGroup, "\uE710", "Add a workset name to the end of the list.", WorksetAdd_Click);                                                            // plus
        _wsRemoveButton = AddIconButton(editGroup, "\uE738", "Remove the highlighted entry from the list (existing project worksets are untouched).", WorksetRemove_Click);   // minus
        var moveGroup = NewIconGroup(btnRow);
        _wsUpButton   = AddIconButton(moveGroup, "\uE74A", "Move the highlighted entry up (earlier in creation order).", (_, _) => MoveWorkset(-1));
        _wsDownButton = AddIconButton(moveGroup, "\uE74B", "Move the highlighted entry down (later in creation order).", (_, _) => MoveWorkset(+1));
        var miscGroup = NewIconGroup(btnRow);
        _wsRenameButton = AddIconButton(miscGroup, "\uE70F", "Rename the highlighted workset entry (or just double-click it in the list).", WorksetRename_Click);      // pencil
        AddIconButton(miscGroup, "\uE72C", "Replace the list with the built-in standard worksets.", WorksetDefaults_Click);                                            // refresh
        var nativeGroup = NewIconGroup(btnRow);
        AddIconButton(nativeGroup, "\uE712",                                                                                                                           // "\u2026" (More)
            "Open Revit's native Worksets dialog.\n\n",
            OpenNativeWorksets_Click);
        inner.Children.Add(btnRow);

        UpdateWorksetButtonsEnabled();

        return new GroupBox
        {
            Header  = "Worksets",
            Content = inner
        };
    }

    /// <summary>A segment group in an icon-button toolbar row: buttons inside
    /// touch (no margins) so the group reads as one control; 8px gap between
    /// groups.</summary>
    private static StackPanel NewIconGroup(System.Windows.Controls.Panel parent, bool first = false)
    {
        var group = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin      = new Thickness(first ? 0 : 8, 0, 0, 0),
        };
        parent.Children.Add(group);
        return group;
    }

    /// <summary>Small square icon button (Segoe MDL2 Assets glyph content).</summary>
    private Button AddIconButton(System.Windows.Controls.Panel parent, string glyph, string tip, RoutedEventHandler onClick)
    {
        var b = new Button
        {
            Content    = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize   = 11,
            Width      = 24,
            // The dialog XAML has an implicit Button style with MinWidth=80
            // (for the footer buttons) — and MinWidth BEATS Width in WPF
            // layout, which rendered these 80px wide. Local value wins over
            // the style setter, so zero it here.
            MinWidth   = 0,
            Height     = 22,
            Padding    = new Thickness(0),
            Margin     = new Thickness(0),
            ToolTip    = tip,
        };
        b.Click += onClick;
        parent.Children.Add(b);
        return b;
    }

    /// <summary>
    /// ON/OFF slide switch for auto-assign (checkbox replacement). Two halves:
    /// the colored labeled half is the state, the plain half is the "knob".
    /// Clicking anywhere toggles and reports the new value via
    /// <paramref name="onChanged"/>. Used by every boolean setting in this
    /// dialog (auto-assign, the SettingDefinitions toggles, splash screen).
    /// </summary>
    private static FrameworkElement BuildToggleSwitch(bool initial, Action<bool> onChanged, string toolTip,
                                                      string onLabel = "ON", string offLabel = "OFF",
                                                      double width = 76)
    {
        // CTR theme blue (same accent as the Option Solver / row highlights).
        var onBrush   = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x97, 0xBC));
        var offBrush  = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDE, 0xDE, 0xDE));
        var knobBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFA, 0xFA, 0xFA));
        var edgeBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8A, 0x8A, 0x8A));
        var offText   = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x66, 0x66, 0x66));
        onBrush.Freeze(); offBrush.Freeze(); knobBrush.Freeze(); edgeBrush.Freeze(); offText.Freeze();

        var leftLabel = new TextBlock
        {
            FontSize = 11, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment   = VerticalAlignment.Center,
        };
        var rightLabel = new TextBlock
        {
            FontSize = 11, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment   = VerticalAlignment.Center,
        };
        var leftCell  = new Border { Child = leftLabel };
        var rightCell = new Border
        {
            Child           = rightLabel,
            BorderBrush     = edgeBrush,
            BorderThickness = new Thickness(1, 0, 0, 0),
        };

        var grid = new System.Windows.Controls.Grid { Width = width, Height = 22 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        System.Windows.Controls.Grid.SetColumn(rightCell, 1);
        grid.Children.Add(leftCell);
        grid.Children.Add(rightCell);

        var shell = new Border
        {
            Child               = grid,
            BorderBrush         = edgeBrush,
            BorderThickness     = new Thickness(1),
            CornerRadius        = new CornerRadius(3),
            Cursor              = Cursors.Hand,
            VerticalAlignment   = VerticalAlignment.Center,
            SnapsToDevicePixels = true,
            ToolTip             = toolTip,
        };

        bool state = initial;
        void Render()
        {
            if (state)
            {
                leftCell.Background  = onBrush;
                leftLabel.Text       = onLabel;
                leftLabel.Foreground = Brushes.White;
                rightCell.Background = knobBrush;
                rightLabel.Text      = string.Empty;
            }
            else
            {
                leftCell.Background  = knobBrush;
                leftLabel.Text       = string.Empty;
                rightCell.Background = offBrush;
                rightLabel.Text      = offLabel;
                rightLabel.Foreground = offText;
            }
        }
        shell.MouseLeftButtonUp += (_, _) => { state = !state; onChanged(state); Render(); };
        Render();

        return shell;
    }

    private void UpdateWorksetButtonsEnabled()
    {
        int idx   = _worksetList?.SelectedIndex ?? -1;
        int count = _worksetList?.Items.Count ?? 0;
        if (_wsRenameButton != null) _wsRenameButton.IsEnabled = idx >= 0;
        if (_wsRemoveButton != null) _wsRemoveButton.IsEnabled = idx >= 0;
        if (_wsUpButton     != null) _wsUpButton.IsEnabled     = idx > 0;
        if (_wsDownButton   != null) _wsDownButton.IsEnabled   = idx >= 0 && idx < count - 1;
    }

    private void MoveWorkset(int delta)
    {
        EndWorksetEdit(commit: true);
        int idx = _worksetList?.SelectedIndex ?? -1;
        int to  = idx + delta;
        if (idx < 0 || to < 0 || to >= _worksetList!.Items.Count) return;

        var item = _worksetList.Items[idx];
        _worksetList.Items.RemoveAt(idx);
        _worksetList.Items.Insert(to, item);
        _worksetList.SelectedIndex = to;
        UpdateWorksetButtonsEnabled();
    }

    /// <summary>Name validator for add/rename: Revit-legal and not already
    /// listed (case-insensitive), ignoring the row being renamed.</summary>
    private Func<string, string?> WorksetNameValidator(int exceptIndex) => name =>
    {
        string? err = WorksetStandards.ValidateName(name);
        if (err != null) return err;

        for (int i = 0; i < _worksetList!.Items.Count; i++)
        {
            if (i == exceptIndex) continue;
            if (string.Equals((string)_worksetList.Items[i], name.Trim(),
                    StringComparison.OrdinalIgnoreCase))
                return $"'{name.Trim()}' is already in the list.";
        }
        return null;
    };

    private void WorksetAdd_Click(object sender, RoutedEventArgs e)
    {
        EndWorksetEdit(commit: true);
        var prompt = new TextPromptDialog("Add Workset", "Name for the new workset:")
        {
            Owner     = this,
            Validator = WorksetNameValidator(exceptIndex: -1),
        };
        if (prompt.ShowDialog() != true) return;

        _worksetList!.Items.Add(prompt.Value);
        _worksetList.SelectedIndex = _worksetList.Items.Count - 1;
        _worksetList.ScrollIntoView(_worksetList.SelectedItem);
    }

    private void WorksetRename_Click(object sender, RoutedEventArgs e) => BeginWorksetEdit();

    // -------------------------------------------------------------------------
    // In-place rename: double-click (or the pencil button) swaps the list row
    // for a TextBox. Enter/click-away commits, Esc reverts. State lives in the
    // three fields below; EndWorksetEdit is re-entrancy-safe because it clears
    // them before doing any UI work.
    // -------------------------------------------------------------------------

    private TextBox? _wsEditBox;
    private int      _wsEditIndex = -1;
    private string   _wsEditOriginal = string.Empty;

    private void BeginWorksetEdit()
    {
        if (_worksetList == null) return;
        EndWorksetEdit(commit: true);   // only one edit at a time

        int idx = _worksetList.SelectedIndex;
        if (idx < 0 || _worksetList.Items[idx] is not string current) return;

        var box = new TextBox
        {
            Text     = current,
            FontSize = 12,
            Padding  = new Thickness(2, 1, 2, 1),
        };
        _wsEditBox      = box;
        _wsEditIndex    = idx;
        _wsEditOriginal = current;

        box.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)  { EndWorksetEdit(commit: true);  ke.Handled = true; }
            if (ke.Key == Key.Escape) { EndWorksetEdit(commit: false); ke.Handled = true; }
        };
        box.LostKeyboardFocus += (_, _) => EndWorksetEdit(commit: true);

        _worksetList.Items[idx] = box;
        _worksetList.SelectedIndex = idx;
        box.Dispatcher.BeginInvoke(new Action(() => { box.Focus(); box.SelectAll(); }),
            System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Finish the in-place rename, validating on commit (an invalid
    /// name reverts with a message rather than blocking).</summary>
    private void EndWorksetEdit(bool commit)
    {
        if (_worksetList == null || _wsEditBox == null || _wsEditIndex < 0) return;

        var box = _wsEditBox; int idx = _wsEditIndex; string original = _wsEditOriginal;
        _wsEditBox = null; _wsEditIndex = -1; _wsEditOriginal = string.Empty;

        string entered   = (box.Text ?? string.Empty).Trim();
        string finalName = original;
        if (commit && !string.Equals(entered, original, StringComparison.Ordinal))
        {
            string? err = WorksetNameValidator(exceptIndex: idx)(entered);
            if (err == null)
                finalName = entered;
            else
                MessageBox.Show(this, err, "Rename Workset",
                    MessageBoxButton.OK, MessageBoxImage.Information);
        }

        _worksetList.Items[idx] = finalName;
        _worksetList.SelectedIndex = idx;
    }

    private void WorksetRemove_Click(object sender, RoutedEventArgs e)
    {
        EndWorksetEdit(commit: true);
        int idx = _worksetList?.SelectedIndex ?? -1;
        if (idx < 0) return;

        _worksetList!.Items.RemoveAt(idx);
        if (_worksetList.Items.Count > 0)
            _worksetList.SelectedIndex = Math.Min(idx, _worksetList.Items.Count - 1);
        UpdateWorksetButtonsEnabled();
    }

    private void WorksetDefaults_Click(object sender, RoutedEventArgs e)
    {
        EndWorksetEdit(commit: true);
        var ok = MessageBox.Show(this,
            "Replace the list with the built-in standard worksets?\n\n"
          + string.Join(", ", WorksetStandards.Defaults),
            "Restore Default Worksets", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ok != MessageBoxResult.Yes) return;

        _worksetList!.Items.Clear();
        foreach (var name in WorksetStandards.Defaults)
            _worksetList.Items.Add(name);
        UpdateWorksetButtonsEnabled();
    }

    // -------------------------------------------------------------------------
    // Project Standards tab — category → workset defaults
    // -------------------------------------------------------------------------

    private GroupBox BuildCategoryWorksetsGroup()
    {
        var inner = new StackPanel();

        _autoAssignOn = _wsSeed.AutoAssignByCategory;

        // Description row: text fills, ON/OFF switch anchored top-right of
        // the box (no side label — the description says what it toggles).
        var descRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var autoSwitch = BuildToggleSwitch(_autoAssignOn, v => _autoAssignOn = v,
            "Turn live workset auto-assignment on or off.");
        DockPanel.SetDock(autoSwitch, Dock.Right);
        autoSwitch.VerticalAlignment = VerticalAlignment.Top;
        autoSwitch.Margin            = new Thickness(12, 0, 4, 0);
        descRow.Children.Add(autoSwitch);
        descRow.Children.Add(new TextBlock
        {
            Text =
                "Auto-Assign an element by the category selected below. "
              + "Categories set to (none) are left unchanged.",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = (Brush)FindResource("MutedBrush"),
        });
        inner.Children.Add(descRow);

        // "Assign existing" sweep on its own right-aligned row.
        var assignRow = new StackPanel
        {
            Orientation         = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin              = new Thickness(0, 0, 0, 10)
        };
        var assignButton = new Button
        {
            Content  = "Assign Existing Elements…",
            Height   = 26,
            MinWidth = 84,
            Padding  = new Thickness(8, 2, 8, 2),
            FontSize = 11,
            ToolTip  = "Move every existing element of the mapped categories onto its "
                     + "workset now (one undoable transaction; categories mapped to a "
                     + "workset this project doesn't have are skipped).",
        };
        assignButton.Click += AssignExisting_Click;
        assignRow.Children.Add(assignButton);
        inner.Children.Add(assignRow);

        // One row per model category: label + workset dropdown. Rows are
        // striped, separated by a hairline, and highlight while their
        // dropdown has focus so it's always clear which category is being
        // edited.
        var stripeBrush    = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF6, 0xF6, 0xF6));
        var highlightBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9, 0xF0, 0xF8));
        var hairlineBrush  = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0xE6, 0xE6));
        stripeBrush.Freeze(); highlightBrush.Freeze(); hairlineBrush.Freeze();

        var rowsPanel = new StackPanel();
        _categoryRows.Clear();

        int rowIndex = 0;
        foreach (var (key, display) in ListModelCategories())
        {
            var row = new DockPanel();

            var combo = new ComboBox
            {
                Width    = 150,
                FontSize = 11,
            };
            DockPanel.SetDock(combo, Dock.Right);
            row.Children.Add(combo);

            row.Children.Add(new TextBlock
            {
                Text              = display,
                FontSize          = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Margin            = new Thickness(0, 0, 8, 0),
                TextTrimming      = TextTrimming.CharacterEllipsis
            });

            var baseBackground = rowIndex++ % 2 == 1 ? stripeBrush : Brushes.Transparent;
            var border = new Border
            {
                Child           = row,
                Background      = baseBackground,
                BorderBrush     = hairlineBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding         = new Thickness(6, 3, 6, 3),
            };
            // Focus anywhere in the row (in practice: its ComboBox, open or
            // closed) → highlight the whole row.
            border.IsKeyboardFocusWithinChanged += (_, e) =>
                border.Background = (bool)e.NewValue ? highlightBrush : baseBackground;

            rowsPanel.Children.Add(border);
            _categoryRows.Add((key, combo));
        }

        _categoryScroll = new ScrollViewer
        {
            Height  = 260,
            Content = rowsPanel,
            VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        inner.Children.Add(_categoryScroll);

        RefreshCategoryCombos();

        return new GroupBox
        {
            Header  = "Category Worksets",
            Content = inner
        };
    }

    /// <summary>
    /// Categories the user can never model by hand, so a per-category default
    /// workset is meaningless — the auto-assign updater would simply never
    /// fire for them. Filtered out of the Category Worksets list. Patterns
    /// (Analytical / Fabrication / Vibration / "… Sets" / Data Exchanges) are
    /// handled in <see cref="IsMappableCategory"/>; this set catches the rest
    /// by BuiltInCategory name.
    /// </summary>
    private static readonly HashSet<string> ExcludedCategoryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "OST_CurtainWallMullions",     // part of the curtain wall itself
        "OST_CurtainWallPanels",
        "OST_CurtaSystem",             // Curtain Systems
        "OST_Materials",
        "OST_ProjectInformation",
        "OST_MechanicalEquipmentSet",  // Mechanical Equipment Sets (also caught by " Sets")
        "OST_DuctSystem",              // Duct Systems — auto-created, never modeled
        "OST_PipingSystem",            // Piping Systems — auto-created, never modeled
        "OST_SwitchSystem",            // Switch System — auto-created, never modeled
    };

    private static bool IsMappableCategory(string key, string display)
    {
        if (ExcludedCategoryKeys.Contains(key)) return false;
        if (key.Contains("Analytical", StringComparison.OrdinalIgnoreCase)
            || display.Contains("Analytical", StringComparison.OrdinalIgnoreCase)) return false;
        if (key.StartsWith("OST_Fabrication", StringComparison.OrdinalIgnoreCase)) return false;
        if (display.StartsWith("Vibration", StringComparison.OrdinalIgnoreCase)) return false;
        if (display.Contains("Data Exchange", StringComparison.OrdinalIgnoreCase)) return false;
        if (display.EndsWith(" Sets", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// All top-level model categories of the active document that take bound
    /// parameters (Revit's own "real categories" filter) AND that a user can
    /// actually model by hand (see <see cref="IsMappableCategory"/>), as
    /// (BuiltInCategory key, display name), sorted by display name.
    /// </summary>
    private List<(string Key, string Display)> ListModelCategories()
    {
        var cats = new List<(string Key, string Display)>();
        foreach (Category c in _doc.Settings.Categories)
        {
            try
            {
                if (c.CategoryType != CategoryType.Model) continue;
                if (!c.AllowsBoundParameters) continue;
                var bic = c.BuiltInCategory;
                if (bic == BuiltInCategory.INVALID) continue;
                if (!IsMappableCategory(bic.ToString(), c.Name)) continue;
                cats.Add((bic.ToString(), c.Name));
            }
            catch
            {
                // A category that throws on inspection is one we can't map.
            }
        }
        cats.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase));
        return cats;
    }

    /// <summary>This project's user workset names (alphabetical); empty when
    /// the document isn't workshared.</summary>
    private List<string> ProjectWorksetNames()
    {
        try
        {
            if (!_doc.IsWorkshared) return new List<string>();
            return WorksetAssigner.UserWorksetsByName(_doc).Keys
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Rebuild every category dropdown's items from the PROJECT's user
    /// worksets (the standards list above plays no part here), preserving
    /// each row's selection by name — on first run the selection comes from
    /// the saved category map. A mapped name this project doesn't have is
    /// kept as an extra item so the office-shared mapping isn't silently
    /// dropped on the next Save & Close.
    /// </summary>
    private void RefreshCategoryCombos()
    {
        if (_categoryRows.Count == 0) return;

        var worksets = ProjectWorksetNames();

        foreach (var (key, combo) in _categoryRows)
        {
            string current = combo.SelectedItem as string
                ?? (_wsSeed.CategoryWorksets.TryGetValue(key, out var seeded)
                        ? seeded : NoWorksetItem);

            combo.Items.Clear();
            combo.Items.Add(NoWorksetItem);
            foreach (var ws in worksets)
                combo.Items.Add(ws);
            if (current != NoWorksetItem
                && !worksets.Any(w => string.Equals(w, current, StringComparison.OrdinalIgnoreCase)))
                combo.Items.Add(current);   // mapped elsewhere — keep, don't lose it

            int idx = -1;
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (string.Equals((string)combo.Items[i], current, StringComparison.OrdinalIgnoreCase))
                { idx = i; break; }
            }
            combo.SelectedIndex = idx >= 0 ? idx : 0;   // 0 = (none)
        }
    }

    /// <summary>The full workset configuration as the controls currently show
    /// it (any in-place rename is committed first). Null before the Project
    /// Standards tab has been built.</summary>
    private WorksetStandardsData? BuildCurrentWorksetData()
    {
        if (_worksetList == null) return null;
        EndWorksetEdit(commit: true);
        return new WorksetStandardsData
        {
            Worksets             = _worksetList.Items.Cast<string>().ToList(),
            AutoAssignByCategory = _autoAssignOn,
            CategoryWorksets     = ReadCategoryMapFromControls(),
        };
    }

    /// <summary>Close the dialog and hand off to the owning command to open
    /// Revit's native Worksets dialog, then reopen Settings with the changes
    /// merged into the (unsaved) workset state captured here.</summary>
    private void OpenNativeWorksets_Click(object sender, RoutedEventArgs e)
    {
        if (!_doc.IsWorkshared)
        {
            MessageBox.Show(this,
                "This project is not workshared yet, so Revit's Worksets dialog "
              + "can't open. Run the Worksets tool (Project panel) first — it "
              + "offers to enable worksharing.",
                "Worksets", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PendingWorksetState = BuildCurrentWorksetData();
        if (PendingWorksetState == null) return;

        OpenNativeWorksetsRequested = true;
        Result       = null;
        DialogResult = false;
        Close();
    }

    /// <summary>The category map as currently shown — only rows with a real
    /// workset picked.</summary>
    private Dictionary<string, string> ReadCategoryMapFromControls()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, combo) in _categoryRows)
        {
            if (combo.SelectedItem is string ws && ws != NoWorksetItem)
                map[key] = ws;
        }
        return map;
    }

    private void AssignExisting_Click(object sender, RoutedEventArgs e)
    {
        if (!_doc.IsWorkshared)
        {
            MessageBox.Show(this,
                "This project is not workshared, so it has no worksets yet.\n\n"
              + "Run the Worksets tool (Project panel) first — it offers to "
              + "enable worksharing and creates the standard worksets.",
                "Assign Worksets", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var map = ReadCategoryMapFromControls();
        if (map.Count == 0)
        {
            MessageBox.Show(this,
                "No categories are mapped to a workset yet. Pick a workset in "
              + "the dropdowns below first.",
                "Assign Worksets", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var ok = MessageBox.Show(this,
            $"Move every existing element of the {map.Count} mapped "
          + "category(ies) onto its workset?\n\nCategories mapped to a workset "
          + "this project doesn't have are skipped. This runs as one "
          + "transaction and can be undone.",
            "Assign Worksets", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ok != MessageBoxResult.Yes) return;

        try
        {
            // The dialog is modal inside SettingsCommand's Execute, so we're
            // in a valid Revit API context and no other transaction is open
            // (the command's settings transaction starts after the dialog
            // closes).
            var result = WorksetAssigner.AssignExisting(_doc, map);

            var summary =
                $"Moved {result.Assigned} element(s) to their mapped workset.\n"
              + $"Already correct: {result.AlreadyCorrect}\n"
              + $"Skipped (group members / not assignable): {result.Skipped}";
            if (result.MissingWorksets.Count > 0)
                summary += "\nNot in this project (categories skipped): "
                         + string.Join(", ", result.MissingWorksets);

            MessageBox.Show(this, summary, "Assign Worksets",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Could not assign worksets:\n\n" + ex.Message,
                "Assign Worksets", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // -------------------------------------------------------------------------
    // Model Orientation section (lives on the Container Settings tab)
    // -------------------------------------------------------------------------

    private GroupBox BuildModelOrientationGroup()
    {
        var inner = new StackPanel();

        inner.Children.Add(new TextBlock
        {
            Text =
                "Define the orientation of the home in the project for Container generation. \n\n",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = (Brush)FindResource("MutedBrush"),
            Margin       = new Thickness(0, 0, 0, 16)
        });

        _orientation = new ModelOrientationControl
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin              = new Thickness(0, 0, 0, 8)
        };
        _orientation.Initialize(
            _resolved.ModelFrontFaces, _resolved.ModelGarageSide, _resolved.PlanStyle);
        inner.Children.Add(_orientation);

        return new GroupBox
        {
            Header  = "Model Orientation",
            Content = inner
        };
    }

    // -------------------------------------------------------------------------
    // Wall Trim tab — office-wide WallTrim.json (trim category, door casing
    // rule, shortest piece). The Wall Trim ribbon tool reads it on every run.
    // -------------------------------------------------------------------------

    private WallTrimSettings _trimLoaded = new();
    private ComboBox? _trimCategoryCombo;
    private TextBox?  _trimCasingParamBox;
    private TextBox?  _trimCasingWidthBox;
    private TextBox?  _trimMinPieceBox;

    private void BuildWallTrimTab()
    {
        CategoryList.Items.Add(new ListBoxItem { Content = SettingTabs.WallTrim });

        _trimLoaded = WallTrimSettings.Load(FamilyBrowserConfig.GetLibraryPath());
        var s = _trimLoaded;
        var muted = (Brush)FindResource("MutedBrush");

        var panel = new StackPanel { Visibility = Visibility.Collapsed };
        var inner = new StackPanel();

        inner.Children.Add(new TextBlock
        {
            Text =
                "Wall Trim (Edit panel → Trim tools) sweeps a profile along the finish face of every room "
              + "wall as base or crown molding. These settings are shared by everyone on the library.",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = muted,
            Margin       = new Thickness(0, 0, 0, 10),
        });

        _trimCategoryCombo = new ComboBox { Width = 180, FontSize = 11 };
        foreach (var (_, label) in WallTrimSettings.CategoryChoices)
            _trimCategoryCombo.Items.Add(label);
        _trimCategoryCombo.SelectedItem = s.CategoryLabel;
        if (_trimCategoryCombo.SelectedItem == null)
        {
            _trimCategoryCombo.Items.Add(s.Category);
            _trimCategoryCombo.SelectedItem = s.Category;
        }
        inner.Children.Add(LabeledRow("Category the trim is created in", _trimCategoryCombo));
        inner.Children.Add(new TextBlock
        {
            Text =
                "Each piece is a DirectShape in this category. Its Trim.* parameters (elevation, material, "
              + "extend / square each end, length) are bound to the category as shared instance parameters — "
              + "with Walls they also appear, empty, on every real wall in the project. Pick Generic Models "
              + "if that bothers you; existing trim keeps its category.",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = muted,
            Margin       = new Thickness(0, 0, 0, 10),
        });

        _trimCasingParamBox = new TextBox { Text = s.CasingParameter, Width = 180, FontSize = 11 };
        inner.Children.Add(LabeledRow("Door / window casing width parameter", _trimCasingParamBox));

        _trimCasingWidthBox = new TextBox
        {
            Text = s.CasingWidthIn.ToString("0.###", CultureInfo.InvariantCulture),
            Width = 60, FontSize = 11, TextAlignment = TextAlignment.Right,
        };
        inner.Children.Add(LabeledRow("Casing width when the family has no such parameter (inches)", _trimCasingWidthBox));
        inner.Children.Add(new TextBlock
        {
            Text =
                "The gap cut out of the trim at a door or window is its Width plus the casing on each side. "
              + "The casing is read from the family (instance, then type) by the parameter name above — "
              + "Revit's stock doors call it \"Trim Width\" — and falls back to the fixed width.",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = muted,
            Margin       = new Thickness(0, 0, 0, 10),
        });

        _trimMinPieceBox = new TextBox
        {
            Text = s.MinPieceIn.ToString("0.###", CultureInfo.InvariantCulture),
            Width = 60, FontSize = 11, TextAlignment = TextAlignment.Right,
        };
        inner.Children.Add(LabeledRow("Shortest piece to generate (inches)", _trimMinPieceBox));

        panel.Children.Add(new GroupBox { Header = "Wall Trim", Content = inner });
        ContentPanel.Children.Add(panel);
        _categoryPanels[SettingTabs.WallTrim] = panel;
    }

    private WallTrimSettings ReadWallTrimSettingsFromControls()
    {
        var s = _trimLoaded.Clone();
        if (_trimCategoryCombo?.SelectedItem is string label)
        {
            var hit = WallTrimSettings.CategoryChoices.FirstOrDefault(c => c.Label == label);
            s.Category = hit.Name ?? label;
        }
        string prm = (_trimCasingParamBox?.Text ?? s.CasingParameter).Trim();
        s.CasingParameter = prm;
        if (double.TryParse(_trimCasingWidthBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var cw))
            s.CasingWidthIn = Math.Max(0, cw);
        if (double.TryParse(_trimMinPieceBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var mp))
            s.MinPieceIn = Math.Max(0, mp);
        return s;
    }

    // -------------------------------------------------------------------------
    // About tab — startup splash toggle + version info
    // -------------------------------------------------------------------------

    private void BuildAboutTab()
    {
        const string aboutTab = "About";
        CategoryList.Items.Add(new ListBoxItem { Content = aboutTab });

        var panel = new StackPanel { Visibility = Visibility.Collapsed };

        // Both sections rendered as GroupBoxes for visual consistency with
        // the toggle settings on the other tabs.
        panel.Children.Add(BuildSplashGroup());
        panel.Children.Add(BuildVersionInfoGroup());

        ContentPanel.Children.Add(panel);
        _categoryPanels[aboutTab] = panel;
    }

    /// <summary>
    /// Startup-splash toggle. Machine-local (SplashConfig), not a model setting,
    /// because the splash shows before any document is open. Styled to match the
    /// true/false RadioButton pairs used by the model settings on other tabs.
    /// </summary>
    private GroupBox BuildSplashGroup()
    {
        var inner = new StackPanel();

        _splashShowOn = SplashConfig.GetShowOnStartup();

        var row = new DockPanel();
        var sw  = BuildToggleSwitch(_splashShowOn, v => _splashShowOn = v,
            "Show the splash screen each time Revit starts.");
        DockPanel.SetDock(sw, Dock.Right);
        sw.VerticalAlignment = VerticalAlignment.Top;
        sw.Margin            = new Thickness(12, 0, 4, 0);
        row.Children.Add(sw);
        row.Children.Add(new TextBlock
        {
            Text =
                "Show the CT | Revit splash screen each time Revit starts.",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = (Brush)FindResource("MutedBrush"),
        });
        inner.Children.Add(row);

        return new GroupBox
        {
            Header  = "Splash Screen",
            Content = inner
        };
    }

    private GroupBox BuildVersionInfoGroup()
    {
        var inner = new StackPanel();

        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0";
        var rows = new List<(string Label, string Value)>
        {
            ("CT | Revit (App)",  version),
            ("CT | Revit (Core)", typeof(CtrSettings).Assembly.GetName().Version?.ToString() ?? "0.0"),
            (".NET",         Environment.Version.ToString()),
            ("OS",           Environment.OSVersion.VersionString)
        };

        foreach (var (label, value) in rows)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            row.Children.Add(new TextBlock
            {
                Text       = label + ":",
                FontSize   = 12,
                FontWeight = FontWeights.SemiBold,
                Width      = 140
            });
            row.Children.Add(new TextBlock
            {
                Text         = value,
                FontSize     = 12,
                Foreground   = (Brush)FindResource("MutedBrush"),
                TextWrapping = TextWrapping.Wrap
            });
            inner.Children.Add(row);
        }

        return new GroupBox
        {
            Header  = "About",
            Content = inner
        };
    }

    // -------------------------------------------------------------------------
    // Event handlers
    // -------------------------------------------------------------------------

    private void CategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (var panel in _categoryPanels.Values)
            panel.Visibility = Visibility.Collapsed;

        if (CategoryList.SelectedItem is ListBoxItem item
            && item.Content is string category
            && _categoryPanels.TryGetValue(category, out var visible))
        {
            visible.Visibility = Visibility.Visible;
        }
    }

    // -------------------------------------------------------------------------
    // Keynotes tab — office-wide CT-R keynote settings (the settings block of
    // Keynotes.json; the keynote list itself is edited in the Keynote Editor)
    // -------------------------------------------------------------------------

    private KeynoteSettings _keynoteLoaded = new();
    private bool      _keynoteBelow;
    private ComboBox? _keynoteTagCombo;
    private TextBox?  _keynotePrefixBox;
    private TextBox?  _keynoteSuffixBox;
    private TextBox?  _keynoteShoulderBox;
    private TextBox?  _keynoteTitleBox;
    private TextBox?  _keynoteOffsetXBox;
    private TextBox?  _keynoteOffsetYBox;

    /// <summary>Dropdown entry meaning "pick the tag family automatically".</summary>
    private const string AutoTagItem = "(auto — first tag family named *Keynote*)";

    private void BuildKeynotesTab()
    {
        CategoryList.Items.Add(new ListBoxItem { Content = SettingTabs.Keynotes });

        _keynoteLoaded = KeynoteDatabase.Load(FamilyBrowserConfig.GetLibraryPath()).Settings;
        var s = _keynoteLoaded;
        var muted = (Brush)FindResource("MutedBrush");

        var panel = new StackPanel { Visibility = Visibility.Collapsed };

        // ---- Keynote Tag ----------------------------------------------------
        var tagInner = new StackPanel();

        _keynoteBelow = s.Layout == KeynoteLayout.Below;
        var layoutRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var layoutSwitch = BuildToggleSwitch(_keynoteBelow, v => _keynoteBelow = v,
            "Several keynotes on one element: RIGHT = comma-separated on one line, BELOW = one per line.",
            onLabel: "BELOW", offLabel: "RIGHT", width: 100);
        DockPanel.SetDock(layoutSwitch, Dock.Right);
        layoutSwitch.VerticalAlignment = VerticalAlignment.Top;
        layoutSwitch.Margin            = new Thickness(12, 0, 4, 0);
        layoutRow.Children.Add(layoutSwitch);
        layoutRow.Children.Add(new TextBlock
        {
            Text =
                "When an element carries several keynotes its single tag lists them all, "
              + "always in numerical order. Extra keynotes go to the RIGHT (comma-separated) "
              + "or BELOW (one per line). Changing this re-lays-out every existing tag on the "
              + "next Update Schedules.",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = muted,
        });
        tagInner.Children.Add(layoutRow);

        // Per-key wrappers ("[" … "]") — written around EACH key by the tool,
        // so they must NOT also be in the tag family's label prefix/suffix.
        var wrapRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var wrapBoxes = new StackPanel { Orientation = Orientation.Horizontal };
        _keynotePrefixBox = new TextBox { Text = s.KeyPrefix, Width = 44, FontSize = 11, TextAlignment = TextAlignment.Center, ToolTip = "Written before each key" };
        _keynoteSuffixBox = new TextBox { Text = s.KeySuffix, Width = 44, FontSize = 11, TextAlignment = TextAlignment.Center, ToolTip = "Written after each key" };
        wrapBoxes.Children.Add(_keynotePrefixBox);
        wrapBoxes.Children.Add(new TextBlock { Text = " key ", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = muted });
        wrapBoxes.Children.Add(_keynoteSuffixBox);
        DockPanel.SetDock(wrapBoxes, Dock.Right);
        wrapRow.Children.Add(wrapBoxes);
        wrapRow.Children.Add(new TextBlock
        {
            Text              = "Before / after each key (e.g. [ and ] → [01.14.12], [05.52.01]). Leave the tag label's own prefix/suffix empty.",
            FontSize          = 11,
            TextWrapping      = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin            = new Thickness(0, 0, 8, 0),
        });
        tagInner.Children.Add(wrapRow);

        _keynoteShoulderBox = new TextBox
        {
            Text = s.ShoulderIn.ToString("0.###", CultureInfo.InvariantCulture),
            Width = 60, FontSize = 11, TextAlignment = TextAlignment.Right,
            ToolTip = "Paper inches, scaled by the view. Used by 3-click placement.",
        };
        tagInner.Children.Add(LabeledRow("Leader shoulder — elbow to tag edge (inches)", _keynoteShoulderBox));

        _keynoteTagCombo = new ComboBox { Width = 280, FontSize = 11 };
        _keynoteTagCombo.Items.Add(AutoTagItem);
        string current = string.IsNullOrWhiteSpace(s.TagFamily)
            ? AutoTagItem
            : string.IsNullOrWhiteSpace(s.TagType) ? s.TagFamily : $"{s.TagFamily} : {s.TagType}";
        bool found = current == AutoTagItem;
        foreach (var (family, type, _) in KeynoteTags.ListTagSymbols(_doc))
        {
            string label = $"{family} : {type}";
            _keynoteTagCombo.Items.Add(label);
            if (string.Equals(label, current, StringComparison.OrdinalIgnoreCase)) { found = true; current = label; }
        }
        if (!found) _keynoteTagCombo.Items.Add(current);   // keep the office choice even if not loaded here
        _keynoteTagCombo.SelectedItem = current;
        tagInner.Children.Add(LabeledRow("Keynote tag family : type", _keynoteTagCombo));
        tagInner.Children.Add(new TextBlock
        {
            Text =
                "A Multi-Category Tag whose label reads the Key.Tag shared parameter. The list shows "
              + "the multi-category tag types loaded in this project.",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = muted,
            Margin       = new Thickness(0, 4, 0, 0),
        });
        panel.Children.Add(new GroupBox { Header = "Keynote Tag", Content = tagInner });

        // ---- Keynote Schedules ------------------------------------------------
        var schInner = new StackPanel();
        schInner.Children.Add(new TextBlock
        {
            Text =
                "Update Schedules builds one keynote schedule per sheet, named \"<Title> - <Sheet Number>\", "
              + "and places NEW ones this far in from the titleblock's top-right corner. Schedules you've "
              + "already dragged into place stay where they are.",
            TextWrapping = TextWrapping.Wrap,
            FontSize     = 11,
            Foreground   = muted,
            Margin       = new Thickness(0, 0, 0, 10),
        });
        _keynoteTitleBox = new TextBox { Text = s.ScheduleTitle, Width = 180, FontSize = 11 };
        schInner.Children.Add(LabeledRow("Schedule title", _keynoteTitleBox));
        _keynoteOffsetXBox = new TextBox
        {
            Text = s.ScheduleOffsetXIn.ToString("0.##", CultureInfo.InvariantCulture),
            Width = 60, FontSize = 11, TextAlignment = TextAlignment.Right,
        };
        schInner.Children.Add(LabeledRow("Offset from right edge (inches)", _keynoteOffsetXBox));
        _keynoteOffsetYBox = new TextBox
        {
            Text = s.ScheduleOffsetYIn.ToString("0.##", CultureInfo.InvariantCulture),
            Width = 60, FontSize = 11, TextAlignment = TextAlignment.Right,
        };
        schInner.Children.Add(LabeledRow("Offset from top edge (inches)", _keynoteOffsetYBox));
        panel.Children.Add(new GroupBox { Header = "Keynote Schedules", Content = schInner });

        ContentPanel.Children.Add(panel);
        _categoryPanels[SettingTabs.Keynotes] = panel;
    }

    /// <summary>Label on the left, control docked right — the row shape used
    /// throughout the Keynotes tab.</summary>
    private static DockPanel LabeledRow(string label, FrameworkElement control)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(control, Dock.Right);
        row.Children.Add(control);
        row.Children.Add(new TextBlock
        {
            Text              = label,
            FontSize          = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin            = new Thickness(0, 0, 8, 0),
        });
        return row;
    }

    private KeynoteSettings ReadKeynoteSettingsFromControls()
    {
        var s = _keynoteLoaded.Clone();
        s.Layout = _keynoteBelow ? KeynoteLayout.Below : KeynoteLayout.Right;

        string sel = _keynoteTagCombo?.SelectedItem as string ?? AutoTagItem;
        if (sel == AutoTagItem)
        {
            s.TagFamily = string.Empty;
            s.TagType   = string.Empty;
        }
        else
        {
            int i = sel.IndexOf(" : ", StringComparison.Ordinal);
            s.TagFamily = i < 0 ? sel : sel[..i];
            s.TagType   = i < 0 ? string.Empty : sel[(i + 3)..];
        }

        s.KeyPrefix = _keynotePrefixBox?.Text ?? s.KeyPrefix;
        s.KeySuffix = _keynoteSuffixBox?.Text ?? s.KeySuffix;

        if (double.TryParse(_keynoteShoulderBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var sh))
            s.ShoulderIn = Math.Max(0, sh);

        string title = (_keynoteTitleBox?.Text ?? string.Empty).Trim();
        s.ScheduleTitle = title.Length > 0 ? title : "KEYNOTES";

        if (double.TryParse(_keynoteOffsetXBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var x))
            s.ScheduleOffsetXIn = x;
        if (double.TryParse(_keynoteOffsetYBox?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            s.ScheduleOffsetYIn = y;
        return s;
    }

    private void SaveAndClose_Click(object sender, RoutedEventArgs e)
    {
        // Machine-local splash preference is written directly (not part of the
        // model-stored CtrSettings the owning command commits).
        SplashConfig.SetShowOnStartup(_splashShowOn);

        // Keynote settings live in the library-shared Keynotes.json (settings
        // block only — the keynote list is the editor's). Written only when
        // changed; a failed write warns but doesn't block the rest.
        var knData = ReadKeynoteSettingsFromControls();
        if (!knData.SameAs(_keynoteLoaded))
        {
            string? knErr = KeynoteDatabase.SaveSettings(FamilyBrowserConfig.GetLibraryPath(), knData);
            if (knErr != null)
                MessageBox.Show(this, knErr, "Keynotes", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Wall Trim policy (category, casing rule, min piece) — library-shared
        // WallTrim.json, written only when changed.
        var trimData = ReadWallTrimSettingsFromControls();
        if (!trimData.SameAs(_trimLoaded))
        {
            string? trErr = WallTrimSettings.Save(FamilyBrowserConfig.GetLibraryPath(), trimData);
            if (trErr != null)
                MessageBox.Show(this, trErr, "Wall Trim", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Workset configuration (list + auto-assign toggle + category map) is
        // a disk file (library-shared), not a model setting — write it here,
        // only when it actually changed. A failed write (e.g. read-only
        // share) warns but doesn't block the rest of Save & Close.
        var wsData = BuildCurrentWorksetData();
        if (wsData != null && !wsData.SameAs(_wsDataLoaded))
        {
            string? err = WorksetStandards.SaveData(FamilyBrowserConfig.GetLibraryPath(), wsData);
            if (err != null)
                MessageBox.Show(this, err, "Worksets", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        Result = ReadSettingsFromControls();
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Result = null;
        DialogResult = false;
        Close();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private CtrSettings ReadSettingsFromControls()
    {
        var s = new CtrSettings
        {
            // Carry through anything the dialog doesn't expose (MasterSetTitleBlock,
            // AddGridlinesToContainers) so we don't reset values managed by future
            // tabs we haven't built yet.
            MasterSetTitleBlock      = _resolved.MasterSetTitleBlock,
            AddGridlinesToContainers = _resolved.AddGridlinesToContainers,
            ModelFrontFaces          = _orientation?.FrontFaces ?? _resolved.ModelFrontFaces,
            ModelGarageSide          = _orientation?.GarageSide ?? _resolved.ModelGarageSide,
            PlanStyle                = _orientation?.PlanStyle  ?? _resolved.PlanStyle,
            ActiveMapProfile         = SelectedMapProfileValue()
        };

        foreach (var def in SettingDefinitions.All)
            def.Set(s, _toggleValues.TryGetValue(def.Key, out var on) && on);

        return s;
    }

}
