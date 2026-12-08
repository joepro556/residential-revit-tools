// =============================================================================
// CTR.App — CAD2Revit Map Editor (code-behind)
// =============================================================================
// Visual editor for every JSON mapping file the CAD2Revit pipeline consumes.
// Maps live under <library>\_InteropMaps (the library path is whatever
// FamilyBrowserConfig has stored, shared with the Family Browser dockable
// pane). Three schemas are supported:
//
//   "sized"     — doors / windows. Nested by ACA Style + WidthHeight:
//                   { "<Style>": { "family": "...",
//                                  "types": { "<WH>": "<Revit type>" } } }
//   "flat"      — fixtures (lighting / electrical / plumbing). One entry per
//                 ACA MvBlock style:
//                   { "<Style>": { "family": "...", "type": "..." } }
//   "walltype"  — walls. Style → Revit wall type name in WallTypes.rvt
//                 (lives under <library>\_RevitStandards\):
//                   { "<Style>": "<Revit wall type name>" }
//
// "Load from DWG..." runs the ACA exporter (shared with CAD2Revit, see
// Cad2RevitImporter.RunExporter) on a picked DWG and merges the styles it
// finds into the current map's grid. Shown for sized + walltype maps only.
//
// Port of Ba.Models.tab/Arch.panel/ACAImporter.splitpushbutton/MapEditor.pushbutton.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Autodesk.Revit.DB;
using CTR.App.Cad2Revit;
using CTR.App.DockablePanes;
using CTR.Core.Storage;
using Microsoft.Win32;
using TreeViewItem = System.Windows.Controls.TreeViewItem;
using Visibility   = System.Windows.Visibility;

namespace CTR.App.UI;

public partial class MapEditorDialog : Window
{
    // ---------------------------------------------------------------------
    // Schema metadata for the map-file combo box.
    // ---------------------------------------------------------------------

    private enum MapSchema { Sized, Flat, WallType }

    private sealed record MapDescriptor(
        string     Label,
        string     FileName,            // basename — joined with InteropMapDir at runtime
        string?    PsdName,             // PSD key for "sized" schemas, null otherwise
        MapSchema  Schema,
        BuiltInCategory? Category);     // used to pull candidate types for the dropdown

    private static readonly IReadOnlyList<MapDescriptor> DefaultMaps = new[]
    {
        new MapDescriptor("Doors  (door_family_map.json)",                "door_family_map.json",          "DoorStyles_BA",   MapSchema.Sized,    BuiltInCategory.OST_Doors),
        new MapDescriptor("Windows  (window_family_map.json)",            "window_family_map.json",        "WindowStyles_BA", MapSchema.Sized,    BuiltInCategory.OST_Windows),
        new MapDescriptor("Fixtures  (fixture_map.json)",                "fixture_map.json",              "MVBlockStyles_CM", MapSchema.Flat,    null),
        new MapDescriptor("Walls  (wall_type_map.json)",                  "wall_type_map.json",            null,              MapSchema.WallType, null),
    };

    private const string InteropMapSubdir   = "_InteropMaps";
    private const string WallTypesRvtName   = MapPaths.WallTypesRvtFile; // "WallTypes.rvt"

    private const string NestedMapHeader =
        "Maps ACA Style -> Revit Family and (Style, WidthHeight) -> Revit Type. "
      + "Edit 'family' and the entries under 'types' to point at the correct "
      + "Revit family and type names. The '_comment' key is ignored.";
    private const string FlatMapHeader =
        "Maps ACA MvBlock Style -> Revit Family + Type. One entry per style; "
      + "edit 'family' and 'type' to point at the correct Revit family and "
      + "type names. The '_comment' key is ignored.";
    private const string WallTypeMapHeader =
        "Maps ACA wall style name -> Revit wall type name in WallTypes.rvt. "
      + "Blank values are skipped on import; new entries are auto-added when "
      + "a DWG references a style that isn't yet mapped.";

    // ---------------------------------------------------------------------
    // State
    // ---------------------------------------------------------------------

    private readonly Document _doc;
    private readonly string? _libraryPath;
    private string? _interopMapDir;

    private readonly ObservableCollection<MappingRow>                  _rows         = new();

    /// <summary>
    /// Family name → its Revit type names. Seeded at open from families
    /// loaded in the active project; library-only .rfa families get added
    /// on demand when the user picks one (read straight from the .rfa).
    /// Shared by reference with every MappingRow, so on-demand additions
    /// light up the rows' Type dropdowns immediately.
    /// </summary>
    private readonly Dictionary<string, IReadOnlyList<string>>         _loadedTypes;

    private MapDescriptor _currentMap   = DefaultMaps[0];
    private string?       _currentPath;
    private bool          _dirty;
    private bool          _suppressDirty;

    /// <summary>
    /// Lazy {family name → .rfa path} index over the whole library, built once
    /// on first use by the catalog picker so it can resolve a row's Family to
    /// the .rfa whose sibling .txt holds the type catalog. Null until built.
    /// </summary>
    private Dictionary<string, string>? _rfaIndex;

    /// <summary>
    /// PSD config for the active profile — drives "Load from DWG..." and is
    /// surfaced to the user via the "PSD Names..." button. Loaded at open
    /// time and reloaded whenever the editor saves it.
    /// </summary>
    private PsdConfig     _psdConfig;
    private string?       _profileLabel;

    /// <summary>The active profile's raw value ("" = Default). Mirrors the
    /// project's CtrSettings.ActiveMapProfile; switching here persists it.</summary>
    private string _activeProfile = string.Empty;

    /// <summary>Guards the profile combo handler while it's set programmatically.</summary>
    private bool _suppressProfileChange;

    public MapEditorDialog(Document doc, string? activeProfile = null)
    {
        InitializeComponent();
        _doc = doc;

        // Edit the active map profile's folder — Default is _InteropMaps
        // itself, a named profile is _InteropMaps\Profiles\<name>. The active
        // profile is chosen here or in Settings → Map Profile (shared setting).
        _libraryPath   = FamilyBrowserConfig.GetLibraryPath();
        _activeProfile = MapProfiles.IsDefault(activeProfile) ? string.Empty : activeProfile!.Trim();
        ApplyProfileContext();   // sets _interopMapDir, _profileLabel, Title, _psdConfig

        if (_libraryPath != null)
            LibraryHeader.Text = _libraryPath;

        _loadedTypes = CollectLoadedTypes(_doc);
        Grid.ItemsSource = _rows;

        // Track edits the user makes via the grid so the dirty flag flips —
        // both structural changes (add/remove rows) and in-cell edits (handled
        // by per-row PropertyChanged subscriptions wired in Rows_CollectionChanged).
        _rows.CollectionChanged += Rows_CollectionChanged;

        InitMapCombo();
        PopulateProfileCombo();
        PopulateLibraryTree();
        AutoLoadFirst();
    }

    /// <summary>
    /// (Re)derive everything that depends on <see cref="_activeProfile"/>:
    /// the map directory, the profile label/title, and the PSD config.
    /// </summary>
    private void ApplyProfileContext()
    {
        _interopMapDir = _libraryPath != null
            ? MapProfiles.ResolveMapDir(_libraryPath, _activeProfile)
            : null;
        _profileLabel = MapProfiles.IsDefault(_activeProfile)
            ? MapProfiles.DefaultProfileName
            : _activeProfile;
        Title = $"CT | Revit CAD2Revit Map Editor  —  Profile: {_profileLabel}";
        _psdConfig = _interopMapDir != null
            ? PsdConfigFile.Load(_interopMapDir)
            : PsdConfig.Defaults();
    }

    // ---------------------------------------------------------------------
    // Combo init / first-load
    // ---------------------------------------------------------------------

    private void InitMapCombo()
    {
        MapCombo.SelectionChanged -= MapCombo_SelectionChanged;
        MapCombo.Items.Clear();
        foreach (var m in DefaultMaps)
            MapCombo.Items.Add(m.Label);
        MapCombo.SelectedIndex = 0;
        MapCombo.SelectionChanged += MapCombo_SelectionChanged;
    }

    private void AutoLoadFirst()
    {
        _currentMap = DefaultMaps[0];
        ApplySchemaToUi();
        LoadCurrentMap();
    }

    private string? PathFor(MapDescriptor map)
        => _interopMapDir == null ? null : Path.Combine(_interopMapDir, map.FileName);

    private void LoadCurrentMap()
    {
        string? path = PathFor(_currentMap);
        if (path == null)
        {
            _rows.Clear();
            _currentPath = null;
            SetStatus("Set a Family Library path in the Family Browser pane first.");
            return;
        }

        if (File.Exists(path))
        {
            LoadFromPath(path);
        }
        else
        {
            _currentPath = path;
            _rows.Clear();
            ClearDirty();
            SetStatus("Map file does not exist yet (will be created on first save).");
        }
    }

    // ---------------------------------------------------------------------
    // Schema → UI column / button visibility
    // ---------------------------------------------------------------------

    private void ApplySchemaToUi()
    {
        bool isSized    = _currentMap.Schema == MapSchema.Sized;
        bool isWallType = _currentMap.Schema == MapSchema.WallType;

        ColWidthHeight.Visibility = isSized    ? Visibility.Visible : Visibility.Collapsed;
        ColFamily.Visibility      = isWallType ? Visibility.Collapsed : Visibility.Visible;

        // Offset + Flip are sized-map (doors/windows) features — they have
        // no meaning on fixture or wall-type maps, so hide the columns when
        // those schemas are active.
        ColOffset.Visibility      = isSized ? Visibility.Visible : Visibility.Collapsed;
        ColFlip.Visibility        = isSized ? Visibility.Visible : Visibility.Collapsed;

        // "Ignore Z" is a fixtures-only option (place at the level elevation
        // instead of the MV block's Z).
        ColIgnoreZ.Visibility     = _currentMap.Schema == MapSchema.Flat
            ? Visibility.Visible : Visibility.Collapsed;

        // Load-from-DWG is available for every map so each can be populated
        // from an ACA DWG: sized (Style/WidthHeight pairs), walltype (style
        // names), and flat fixture maps (MvBlock styles per ACA category).
        LoadDwgButton.Visibility       = Visibility.Visible;
        ApplyFamButton.Visibility      = isWallType ? Visibility.Collapsed : Visibility.Visible;

        // Catalog type picker is family-based — walls map to WallTypes.rvt
        // names, not family catalogs, so it has no meaning there.
        PickCatalogButton.Visibility   = isWallType ? Visibility.Collapsed : Visibility.Visible;

        // PSD Names applies to sized (door/window — Style/Size PSD) and flat
        // fixture (MV block key PSD) maps; wall-type maps don't use a PSD.
        PsdNamesButton.Visibility      = (isSized || _currentMap.Schema == MapSchema.Flat)
            ? Visibility.Visible : Visibility.Collapsed;

        // The Style + Size column headers track the configured PSD fields
        // so the user can see at a glance which ACA fields each row was
        // built from. In split mode the size header reads "W + H" so it's
        // obvious where the concatenated key came from.
        UpdateSizedColumnHeaders();

        // The first column is the map key: "ACA Style" for door/window/wall
        // maps, the MV block's PSD Name for the fixtures map.
        ColStyle.Header = _currentMap.Schema == MapSchema.Flat
            ? "MVBlock Name (MVBlockStyles_CM)"
            : "ACA Style";

        // Group the fixtures grid by the Style's first 3 characters; other
        // maps stay in insertion order.
        ConfigureGrouping();

        // Reset the catalog button to match the (now possibly empty) selection
        // and the new schema's button visibility.
        UpdateCatalogButtonState();
    }

    /// <summary>
    /// Group + sort the grid view by <see cref="MappingRow.Group"/> for the
    /// fixtures (flat) map; clear grouping/sorting for every other map so they
    /// keep insertion order.
    /// </summary>
    private void ConfigureGrouping()
    {
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_rows);
        if (view == null) return;

        using (view.DeferRefresh())
        {
            view.GroupDescriptions.Clear();
            view.SortDescriptions.Clear();

            if (_currentMap.Schema == MapSchema.Flat)
            {
                view.SortDescriptions.Add(new System.ComponentModel.SortDescription(
                    nameof(MappingRow.Group), System.ComponentModel.ListSortDirection.Ascending));
                view.SortDescriptions.Add(new System.ComponentModel.SortDescription(
                    nameof(MappingRow.Style), System.ComponentModel.ListSortDirection.Ascending));
                view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(
                    nameof(MappingRow.Group)));
            }
        }
    }

    private void UpdateSizedColumnHeaders()
    {
        if (_currentMap.Schema != MapSchema.Sized)
        {
            ColWidthHeight.Header = "Width / Height";
            return;
        }
        PsdSpec? spec = CurrentPsdSpec();
        if (spec == null)
        {
            ColWidthHeight.Header = "Size";
            return;
        }
        ColWidthHeight.Header = spec.UsesSplitSize
            ? $"{spec.WidthField} + {spec.HeightField}"
            : (string.IsNullOrWhiteSpace(spec.SizeField) ? "Size" : spec.SizeField);
    }

    // ---------------------------------------------------------------------
    // Map combo / browse / reload
    // ---------------------------------------------------------------------

    private void MapCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int idx = MapCombo.SelectedIndex;
        if (idx < 0 || idx >= DefaultMaps.Count) return;

        if (!ConfirmDiscard())
        {
            // Revert combo selection without re-firing this handler.
            MapCombo.SelectionChanged -= MapCombo_SelectionChanged;
            MapCombo.SelectedItem = _currentMap.Label;
            MapCombo.SelectionChanged += MapCombo_SelectionChanged;
            return;
        }

        _currentMap = DefaultMaps[idx];
        ApplySchemaToUi();
        LoadCurrentMap();
    }

    private void BrowseMap_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter           = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            Title            = "Open mapping JSON file",
            InitialDirectory = _interopMapDir ?? string.Empty,
        };
        if (dlg.ShowDialog(this) != true) return;
        if (!ConfirmDiscard()) return;

        // Try to guess the schema from the filename so the UI matches.
        _currentMap = InferDescriptorFromPath(dlg.FileName);
        SyncComboToCurrentMap();
        ApplySchemaToUi();
        LoadFromPath(dlg.FileName);
    }

    private void SyncComboToCurrentMap()
    {
        MapCombo.SelectionChanged -= MapCombo_SelectionChanged;
        MapCombo.SelectedItem = _currentMap.Label;
        MapCombo.SelectionChanged += MapCombo_SelectionChanged;
    }

    // ---------------------------------------------------------------------
    // Map profiles — selector + duplicate / new / delete / export. The active
    // profile is the same per-project setting Settings → Map Profile edits.
    // ---------------------------------------------------------------------

    private void PopulateProfileCombo()
    {
        _suppressProfileChange = true;
        ProfileCombo.Items.Clear();
        foreach (var p in MapProfiles.List(_libraryPath))
            ProfileCombo.Items.Add(p);

        string want = MapProfiles.IsDefault(_activeProfile) ? MapProfiles.DefaultProfileName : _activeProfile;
        ProfileCombo.SelectedItem = ProfileCombo.Items.Contains(want) ? want : MapProfiles.DefaultProfileName;
        _suppressProfileChange = false;

        // Default has no folder to delete or export-as-named — but we still
        // allow exporting Default (its root maps). Only Delete is gated.
        DelProfileButton.IsEnabled = !MapProfiles.IsDefault(SelectedProfileValue());
    }

    /// <summary>The combo selection as a raw profile value ("" = Default).</summary>
    private string SelectedProfileValue()
    {
        string sel = ProfileCombo.SelectedItem as string ?? MapProfiles.DefaultProfileName;
        return MapProfiles.IsDefault(sel) ? string.Empty : sel;
    }

    private void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressProfileChange) return;

        string target = SelectedProfileValue();
        if (string.Equals(target, _activeProfile, StringComparison.OrdinalIgnoreCase))
            return;   // no-op re-select

        // Confirm if there are unsaved edits to the current profile.
        if (!ConfirmDiscard())
        {
            // Revert the combo without re-firing.
            _suppressProfileChange = true;
            ProfileCombo.SelectedItem = MapProfiles.IsDefault(_activeProfile)
                ? MapProfiles.DefaultProfileName : _activeProfile;
            _suppressProfileChange = false;
            return;
        }

        SwitchToProfile(target);
    }

    /// <summary>
    /// Make <paramref name="profileValue"/> the active profile: persist it to
    /// the project (so Settings agrees), re-derive the map dir / PSD config,
    /// reload the current map, and resync the combo + Delete gate.
    /// </summary>
    private void SwitchToProfile(string profileValue)
    {
        _activeProfile = profileValue;
        PersistActiveProfile(profileValue);
        ApplyProfileContext();
        _rfaIndex = null;           // library index is profile-independent, but re-pick lazily
        LoadCurrentMap();           // reload the same map file from the new profile

        _suppressProfileChange = true;
        string want = MapProfiles.IsDefault(profileValue) ? MapProfiles.DefaultProfileName : profileValue;
        ProfileCombo.SelectedItem = ProfileCombo.Items.Contains(want) ? want : MapProfiles.DefaultProfileName;
        _suppressProfileChange = false;
        DelProfileButton.IsEnabled = !MapProfiles.IsDefault(profileValue);

        SetStatus($"Switched to profile '{_profileLabel}'.");
    }

    /// <summary>Persist the active profile into the project's CtrSettings
    /// (extensible storage), so the importer + Settings dialog see the same
    /// value. Best-effort — surfaces a status note on failure.</summary>
    private void PersistActiveProfile(string profileValue)
    {
        try
        {
            var storage  = new LogicGraphStorage();
            var settings = storage.GetSettings(_doc);
            settings.ActiveMapProfile = profileValue;
            using var t = new Transaction(_doc, "CT | Revit: Set Active Map Profile");
            t.Start();
            storage.SetSettings(_doc, settings);
            t.Commit();
        }
        catch (Exception ex)
        {
            SetStatus($"Profile switched, but couldn't save it to the project: {ex.Message}");
        }
    }

    private void DupProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireLibrary()) return;
        if (!ConfirmDiscard()) return;

        string source = _profileLabel ?? MapProfiles.DefaultProfileName;
        string? name = PromptProfileName($"Duplicate profile '{source}'", "Name for the new profile:", $"{source} copy");
        if (name == null) return;

        string? error = MapProfiles.Create(_libraryPath!, _activeProfile, name);
        if (error != null) { ShowProfileError(error); return; }

        PopulateProfileCombo();
        SwitchToProfile(name);
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireLibrary()) return;
        if (!ConfirmDiscard()) return;

        string? name = PromptProfileName("New blank profile", "Name for the new profile:", string.Empty);
        if (name == null) return;

        string? error = MapProfiles.CreateBlank(_libraryPath!, name);
        if (error != null) { ShowProfileError(error); return; }

        PopulateProfileCombo();
        SwitchToProfile(name);
    }

    private void DelProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireLibrary()) return;
        if (MapProfiles.IsDefault(_activeProfile))
        {
            SetStatus("The Default profile can't be deleted.");
            return;
        }

        var ok = MessageBox.Show(this,
            $"Delete the profile '{_profileLabel}'?\n\nThis permanently removes its map files and PSD config. This cannot be undone.",
            "Delete Profile", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (ok != MessageBoxResult.Yes) return;

        string? error = MapProfiles.Delete(_libraryPath!, _activeProfile);
        if (error != null) { ShowProfileError(error); return; }

        _activeProfile = string.Empty;   // fall back to Default
        PersistActiveProfile(string.Empty);
        ApplyProfileContext();
        PopulateProfileCombo();
        LoadCurrentMap();
        SetStatus("Profile deleted — switched to Default.");
    }

    private void ExportProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireLibrary()) return;

        var ok = MessageBox.Show(this,
            $"Export the profile '{_profileLabel}' to a single shareable file?",
            "Export Profile", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ok != MessageBoxResult.Yes) return;

        var dlg = new SaveFileDialog
        {
            Title    = "Export Map Profile",
            Filter   = $"CT | Revit profile (*{MapProfiles.ExportExtension})|*{MapProfiles.ExportExtension}",
            FileName = $"{_profileLabel}{MapProfiles.ExportExtension}",
        };
        if (dlg.ShowDialog(this) != true) return;

        string? error = MapProfiles.Export(_libraryPath!, _activeProfile, dlg.FileName);
        if (error != null) { ShowProfileError(error); return; }

        SetStatus($"Exported profile '{_profileLabel}' to {dlg.FileName}.");
    }

    private bool RequireLibrary()
    {
        if (!string.IsNullOrEmpty(_libraryPath)) return true;
        MessageBox.Show(this,
            "No family library is configured. Set one in the Content Browser pane first.",
            "Map Profiles", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    /// <summary>Prompt for a profile name; returns null if cancelled/blank.</summary>
    private string? PromptProfileName(string title, string prompt, string initial)
    {
        var dlg = new TextPromptDialog(title, prompt, initial) { Owner = this };
        if (dlg.ShowDialog() != true) return null;
        return string.IsNullOrWhiteSpace(dlg.Value) ? null : dlg.Value.Trim();
    }

    private void ShowProfileError(string error) =>
        MessageBox.Show(this, error, "Map Profiles", MessageBoxButton.OK, MessageBoxImage.Warning);

    private static MapDescriptor InferDescriptorFromPath(string path)
    {
        string baseLower = Path.GetFileName(path).ToLowerInvariant();
        if (baseLower.Contains("window"))                            return DefaultMaps.First(m => m.Category == BuiltInCategory.OST_Windows);
        if (baseLower.Contains("door"))                              return DefaultMaps.First(m => m.Category == BuiltInCategory.OST_Doors);
        if (baseLower.Contains("wall"))                              return DefaultMaps.First(m => m.Schema == MapSchema.WallType);
        if (baseLower.Contains("fixture") || baseLower.Contains("light") || baseLower.Contains("plumb")
            || baseLower.Contains("elec") || baseLower.Contains("device"))
            return DefaultMaps.First(m => m.Schema == MapSchema.Flat);
        return DefaultMaps[0];   // Doors fallback
    }

    // ---------------------------------------------------------------------
    // JSON load / save
    // ---------------------------------------------------------------------

    private void LoadFromPath(string path)
    {
        try
        {
            // Rows_CollectionChanged stays attached through the load so each
            // loaded row gets its PropertyChanged subscription; _suppressDirty
            // is what keeps the load itself from marking the editor dirty.
            _suppressDirty = true;
            _rows.Clear();

            int count = _currentMap.Schema switch
            {
                MapSchema.Sized    => LoadNestedInto(path, _rows),
                MapSchema.Flat     => LoadFlatInto(path, _rows),
                MapSchema.WallType => LoadWallTypeInto(path, _rows),
                _                  => 0,
            };

            _currentPath      = path;
            ClearDirty();
            SetStatus($"Loaded {count} row(s) from {Path.GetFileName(path)}.");
        }
        catch (Exception ex)
        {
            SetStatus("Load failed: " + ex.Message);
            MessageBox.Show(this,
                "Failed to parse JSON:\n\n" + ex.Message,
                "Load error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    // ---------------------------------------------------------------------
    // Dirty tracking — structural changes AND in-cell edits
    // ---------------------------------------------------------------------

    /// <summary>Rows we've hooked a PropertyChanged handler on, so we can
    /// reliably unsubscribe (Reset/Clear reports no OldItems).</summary>
    private readonly HashSet<MappingRow> _dirtyWatched = new();

    /// <summary>
    /// Keep per-row PropertyChanged subscriptions in sync with the collection
    /// and flip the dirty flag on any structural change. Stays attached during
    /// bulk loads: _suppressDirty (not detaching) is what keeps a load from
    /// marking dirty, while subscriptions still get wired so a later cell edit
    /// is tracked.
    /// </summary>
    private void Rows_CollectionChanged(
        object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            // Clear() reports no OldItems — drop every tracked subscription,
            // then (re)subscribe whatever the collection currently holds.
            foreach (var row in _dirtyWatched) row.PropertyChanged -= Row_PropertyChanged;
            _dirtyWatched.Clear();
            foreach (var row in _rows) WatchRow(row);
        }
        else
        {
            if (e.OldItems != null)
                foreach (MappingRow row in e.OldItems) UnwatchRow(row);
            if (e.NewItems != null)
                foreach (MappingRow row in e.NewItems) WatchRow(row);
        }

        MarkDirty();
    }

    private void WatchRow(MappingRow row)
    {
        if (_dirtyWatched.Add(row)) row.PropertyChanged += Row_PropertyChanged;
    }

    private void UnwatchRow(MappingRow row)
    {
        if (_dirtyWatched.Remove(row)) row.PropertyChanged -= Row_PropertyChanged;
    }

    /// <summary>An in-cell edit (Style / Width-Height / Family / Type / Offset /
    /// Flip) changed a row — flip the dirty flag.</summary>
    private void Row_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        => MarkDirty();

    private JsonObject? ReadJsonObject(string path)
    {
        if (!File.Exists(path)) return null;

        string text;
        try
        {
            text = File.ReadAllText(path);
            // Strip UTF-8 BOM if present.
            if (text.Length > 0 && text[0] == '﻿')
                text = text.Substring(1);
        }
        catch
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                CommentHandling     = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private int LoadNestedInto(string path, ICollection<MappingRow> sink)
    {
        var obj = ReadJsonObject(path);
        if (obj == null) return 0;
        int count = 0;
        foreach (var pair in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pair.Key == "_comment") continue;
            if (pair.Value is not JsonObject entry) continue;

            string family = entry["family"]?.GetValue<string>() ?? string.Empty;
            var types     = entry["types"] as JsonObject;

            if (types == null || types.Count == 0)
            {
                sink.Add(new MappingRow(_loadedTypes, pair.Key, string.Empty, family, string.Empty));
                count++;
                continue;
            }

            foreach (var t in types.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                // Accept both schema variants: plain string (legacy) or
                // {type, offset_inches, flip} object (new). See
                // SizedMapFile.ParseTypeNode for the canonical reader.
                string  typeName     = string.Empty;
                double? offsetInches = null;
                bool    flip         = false;
                if (t.Value is JsonValue v)
                {
                    try { typeName = v.GetValue<string>() ?? string.Empty; }
                    catch { /* leave blank */ }
                }
                else if (t.Value is JsonObject typeObj)
                {
                    typeName = typeObj["type"]?.GetValue<string>() ?? string.Empty;
                    var off  = typeObj["offset_inches"];
                    if (off is JsonValue ov)
                    {
                        try { offsetInches = ov.GetValue<double>(); }
                        catch
                        {
                            try { offsetInches = ov.GetValue<int>(); }
                            catch { /* unparseable — leave null */ }
                        }
                    }
                    try { flip = typeObj["flip"]?.GetValue<bool>() ?? false; }
                    catch { /* leave false */ }
                }
                sink.Add(new MappingRow(_loadedTypes, pair.Key, t.Key, family,
                                        typeName, offsetInches, flip));
                count++;
            }
        }
        return count;
    }

    private int LoadFlatInto(string path, ICollection<MappingRow> sink)
    {
        var obj = ReadJsonObject(path);
        if (obj == null) return 0;
        int count = 0;
        foreach (var pair in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pair.Key == "_comment") continue;
            if (pair.Value is not JsonObject entry) continue;

            string family   = entry["family"]?.GetValue<string>() ?? string.Empty;
            string typeName = entry["type"]?.GetValue<string>()   ?? string.Empty;
            bool   ignoreZ  = false;
            try { ignoreZ = entry["ignore_z"]?.GetValue<bool>() ?? false; } catch { /* leave false */ }

            var row = new MappingRow(_loadedTypes, pair.Key, string.Empty, family, typeName)
            {
                IgnoreZ = ignoreZ,
            };
            sink.Add(row);
            count++;
        }
        return count;
    }

    private int LoadWallTypeInto(string path, ICollection<MappingRow> sink)
    {
        var obj = ReadJsonObject(path);
        if (obj == null) return 0;
        int count = 0;
        foreach (var pair in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pair.Key == "_comment") continue;
            string typeName = pair.Value switch
            {
                JsonValue jv when jv.TryGetValue<string>(out var s) => s,
                _ => string.Empty,
            };
            sink.Add(new MappingRow(_loadedTypes, pair.Key, string.Empty, string.Empty, typeName.Trim()));
            count++;
        }
        return count;
    }

    // ---------------------------------------------------------------------
    // Save
    // ---------------------------------------------------------------------

    private (JsonObject mapping, List<(string Style, string Kept, string Dropped)> conflicts)
        BuildMappingJson()
    {
        var conflicts = new List<(string, string, string)>();
        var mapping   = new JsonObject();

        switch (_currentMap.Schema)
        {
            case MapSchema.Flat:
                {
                    mapping["_comment"] = FlatMapHeader;
                    foreach (var row in _rows)
                    {
                        string style = row.Style.Trim();
                        if (string.IsNullOrEmpty(style)) continue;

                        string family = row.Family.Trim();
                        string type   = row.Type.Trim();

                        if (mapping[style] is JsonObject existing)
                        {
                            string prevFam = existing["family"]?.GetValue<string>() ?? string.Empty;
                            if (!string.IsNullOrEmpty(prevFam) && !string.IsNullOrEmpty(family) && prevFam != family)
                                conflicts.Add((style, prevFam, family));
                        }
                        var obj = new JsonObject
                        {
                            ["family"] = family,
                            ["type"]   = type,
                        };
                        if (row.IgnoreZ) obj["ignore_z"] = true;   // omit the common (false) case
                        mapping[style] = obj;
                    }
                    break;
                }

            case MapSchema.WallType:
                {
                    mapping["_comment"] = WallTypeMapHeader;
                    foreach (var row in _rows.OrderBy(r => r.Style, StringComparer.Ordinal))
                    {
                        string style = row.Style.Trim();
                        if (string.IsNullOrEmpty(style)) continue;
                        mapping[style] = row.Type.Trim();
                    }
                    break;
                }

            default:   // Sized
                {
                    mapping["_comment"] = NestedMapHeader;
                    // Group by style first, then attach types under each style.
                    // Each type carries (TypeName, OffsetInches, Flip) so per-row
                    // overrides round-trip through save → load.
                    var byStyle = new SortedDictionary<string,
                        (string Family,
                         SortedDictionary<string, (string Type, double? OffsetInches, bool Flip)> Types)>(
                            StringComparer.Ordinal);
                    foreach (var row in _rows)
                    {
                        string style = row.Style.Trim();
                        if (string.IsNullOrEmpty(style)) continue;

                        if (!byStyle.TryGetValue(style, out var entry))
                        {
                            entry = (string.Empty,
                                     new SortedDictionary<string, (string, double?, bool)>(StringComparer.Ordinal));
                            byStyle[style] = entry;
                        }

                        string fam = row.Family.Trim();
                        if (!string.IsNullOrEmpty(fam))
                        {
                            if (string.IsNullOrEmpty(entry.Family))
                                entry.Family = fam;
                            else if (entry.Family != fam)
                                conflicts.Add((style, entry.Family, fam));
                        }

                        string wh = row.WidthHeight.Trim();
                        if (!string.IsNullOrEmpty(wh))
                            entry.Types[wh] = (row.Type.Trim(), row.TryGetOffsetInches(), row.Flip);

                        byStyle[style] = entry;
                    }

                    foreach (var (style, entry) in byStyle)
                    {
                        var types = new JsonObject();
                        foreach (var (wh, t) in entry.Types)
                        {
                            // Compact (string) form for default rows; object
                            // form only when offset or flip is non-default.
                            if (!t.OffsetInches.HasValue && !t.Flip)
                            {
                                types[wh] = t.Type;
                            }
                            else
                            {
                                var obj = new JsonObject { ["type"] = t.Type };
                                if (t.OffsetInches.HasValue) obj["offset_inches"] = t.OffsetInches.Value;
                                if (t.Flip)                  obj["flip"]          = true;
                                types[wh] = obj;
                            }
                        }
                        mapping[style] = new JsonObject
                        {
                            ["family"] = entry.Family,
                            ["types"]  = types,
                        };
                    }
                    break;
                }
        }

        return (mapping, conflicts);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath == null)
        {
            SaveAs_Click(sender, e);
            return;
        }
        DoSave(_currentPath);
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter           = "JSON files (*.json)|*.json",
            Title            = "Save mapping JSON",
            InitialDirectory = _interopMapDir ?? string.Empty,
            FileName         = _currentPath != null ? Path.GetFileName(_currentPath) : _currentMap.FileName,
        };
        if (dlg.ShowDialog(this) == true)
            DoSave(dlg.FileName);
    }

    private void DoSave(string path)
    {
        var (mapping, conflicts) = BuildMappingJson();

        if (conflicts.Count > 0)
        {
            var lines = new List<string>
            {
                "Some styles have conflicting Family values across rows:",
                string.Empty,
            };
            foreach (var (style, kept, dropped) in conflicts.Take(10))
                lines.Add($"  '{style}': kept '{kept}', ignored '{dropped}'");
            if (conflicts.Count > 10)
                lines.Add($"  ... and {conflicts.Count - 10} more");
            lines.Add(string.Empty);
            lines.Add("Save anyway?");

            var result = MessageBox.Show(this,
                string.Join("\n", lines),
                "Family conflicts",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
                return;
        }

        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string json = mapping.ToIndentedJson(
                System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
            File.WriteAllText(path, json);

            _currentPath      = path;
            ClearDirty();
            SetStatus("Saved: " + path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Save failed:\n\n" + ex.Message,
                "Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    // ---------------------------------------------------------------------
    // DataGrid actions
    // ---------------------------------------------------------------------

    private MappingRow NewRow(string style = "", string wh = "", string family = "", string type = "")
        => new(_loadedTypes, style, wh, family, type);

    private void AddRow_Click(object sender, RoutedEventArgs e)
    {
        // Add one blank row per selected row (so the user can grow the grid by
        // a known amount in one click); default to a single row when nothing is
        // selected.
        int count = Math.Max(1, Grid.SelectedItems.Count);

        var added = new List<MappingRow>(count);
        for (int i = 0; i < count; i++)
        {
            var row = _currentMap.Schema == MapSchema.Sized
                ? NewRow("NEW STYLE", "NEW SIZE")
                : NewRow("NEW STYLE");
            _rows.Add(row);
            added.Add(row);
        }

        // Select exactly the new rows so the count just inserted is obvious and
        // they're ready to edit.
        Grid.SelectedItems.Clear();
        foreach (var r in added) Grid.SelectedItems.Add(r);
        Grid.ScrollIntoView(added[^1]);

        SetStatus(count == 1 ? "Added 1 row." : $"Added {count} rows.");
    }

    private void DelRow_Click(object sender, RoutedEventArgs e)
    {
        var rows = Grid.SelectedItems.Cast<MappingRow>().ToList();
        if (rows.Count == 0)
        {
            SetStatus("Select one or more rows to delete.");
            return;
        }

        string prompt = rows.Count == 1
            ? $"Delete entry {DescribeRow(rows[0])}?"
            : $"Delete {rows.Count} selected entries?";

        var result = MessageBox.Show(this, prompt, "Confirm",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        foreach (var row in rows) _rows.Remove(row);
        SetStatus(rows.Count == 1 ? "Deleted 1 row." : $"Deleted {rows.Count} rows.");
    }

    /// <summary>Short human label for a row, used in delete confirmations.</summary>
    private string DescribeRow(MappingRow row)
        => _currentMap.Schema == MapSchema.Sized
            ? $"'{row.Style}' / '{row.WidthHeight}'"
            : $"'{row.Style}'";

    private void ApplyLibraryPick_Click(object sender, RoutedEventArgs e)
        => ApplyLibraryPickToSelectedRow();

    private void LibTree_DoubleClick(object sender, MouseButtonEventArgs e)
        => ApplyLibraryPickToSelectedRow();

    private void ApplyLibraryPickToSelectedRow()
    {
        var tag = SelectedLibraryTag();
        if (tag == null)
        {
            SetStatus("Select an .rfa in the library first.");
            return;
        }

        var rows = Grid.SelectedItems.Cast<MappingRow>().ToList();
        if (rows.Count == 0)
        {
            SetStatus("Select one or more rows in the grid first.");
            return;
        }

        string family = tag.Family;

        // Make sure the family's type list is available. Project-loaded
        // families were collected at open; a library-only .rfa is read
        // straight from disk on demand here (once), then cached in _loadedTypes
        // (shared by reference with every row, so the dropdown lights up).
        if (!_loadedTypes.ContainsKey(family) && File.Exists(tag.Path))
        {
            SetStatus($"Reading types from {family}...");
            var harvested = ReadFamilyTypes(tag.Path);
            if (harvested.Count > 0)
                _loadedTypes[family] = harvested;
        }

        // Default each row's Type to the family's first type so the cell shows
        // a valid pick immediately; the dropdown holds the rest for the user to
        // switch to the correct one.
        bool hasTypes = _loadedTypes.TryGetValue(family, out var types) && types.Count > 0;

        foreach (var row in rows)
        {
            row.Family = family;
            if (hasTypes) row.Type = types![0];
        }

        // No Grid.Items.Refresh() here — the cells update via the rows'
        // PropertyChanged, and Refresh() would rebuild the grouped containers,
        // collapsing whichever fixture group the user had expanded.
        MarkDirty();

        string scope = rows.Count == 1 ? "the selected row" : $"{rows.Count} selected rows";
        SetStatus(hasTypes
            ? $"Set family to '{family}' on {scope} — {types!.Count} type(s) available."
            : $"Set family to '{family}' on {scope} — no types found in the .rfa; enter the type manually.");
    }

    // ---------------------------------------------------------------------
    // Catalog type picker — pick the selected row's Revit Type from the
    // family's external type catalog (.txt next to the .rfa).
    // ---------------------------------------------------------------------

    private void PickCatalog_Click(object sender, RoutedEventArgs e)
    {
        if (Grid.SelectedItem is not MappingRow row)
        {
            SetStatus("Select a row in the grid first.");
            return;
        }

        // Resolve which family's catalog to open: the row's Family if set,
        // otherwise the .rfa currently selected in the library tree (which we
        // also stamp onto the row, mirroring "Apply Library Pick").
        var tag = SelectedLibraryTag();
        string family = row.Family.Trim();
        if (family.Length == 0)
        {
            if (tag == null)
            {
                SetStatus("Set the row's Family first (Apply Library Pick), or select an .rfa in the library.");
                return;
            }
            family = tag.Family;
            row.Family = family;
        }

        // Find the .rfa: prefer the matching tree selection, else look it up by
        // name across the library.
        string? rfa = tag != null && string.Equals(tag.Family, family, StringComparison.OrdinalIgnoreCase)
            ? tag.Path
            : ResolveRfaPath(family);

        if (rfa == null || !File.Exists(rfa))
        {
            SetStatus($"Couldn't find '{family}.rfa' in the library to read its catalog.");
            return;
        }

        string catalogPath = Path.ChangeExtension(rfa, ".txt");
        if (!File.Exists(catalogPath))
        {
            SetStatus($"'{family}' has no type catalog (.txt) — use the Revit Type dropdown instead.");
            MessageBox.Show(this,
                $"'{family}' has no external type catalog (.txt) next to its .rfa.\n\n"
              + "Only catalog-based families can be picked here. For this family, "
              + "edit the Revit Type cell directly (its dropdown lists the types found in the .rfa).",
                "No type catalog",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        string? picked = CatalogTypePickerDialog.PickType(this, family, catalogPath, row.Type);
        if (picked == null) return;   // cancelled

        row.Type = picked;   // cell updates via PropertyChanged; no Refresh (keeps groups expanded)
        MarkDirty();
        SetStatus($"Set type to '{picked}' from {family}'s catalog.");
    }

    /// <summary>
    /// Resolve a family name to its .rfa path via a lazily-built library index
    /// (filename without extension = family name, per FamilyLoader convention).
    /// </summary>
    private string? ResolveRfaPath(string family)
    {
        if (string.IsNullOrEmpty(_libraryPath)) return null;
        _rfaIndex ??= FamilyLoader.BuildRfaIndex(_libraryPath);
        return _rfaIndex.TryGetValue(family, out var path) ? path : null;
    }

    // ---------------------------------------------------------------------
    // "Pick Type from Catalog" affordance — enable + highlight the button
    // only when the selected row's chosen family actually has a sibling .txt
    // catalog; disable it otherwise so the user can see at a glance which
    // families are catalog-based.
    // ---------------------------------------------------------------------

    private static readonly System.Windows.Media.Brush CatalogAccentBg =
        Freeze(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xF1, 0xFB)));
    private static readonly System.Windows.Media.Brush CatalogAccentBorder =
        Freeze(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x00, 0x97, 0xBC)));

    private static System.Windows.Media.Brush Freeze(System.Windows.Media.SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    /// <summary>The row whose Family we currently track so the catalog button
    /// re-evaluates when the family changes (Apply, manual edit, or pick).</summary>
    private MappingRow? _watchedRow;

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_watchedRow != null)
            _watchedRow.PropertyChanged -= WatchedRow_PropertyChanged;

        _watchedRow = Grid.SelectedItem as MappingRow;
        if (_watchedRow != null)
            _watchedRow.PropertyChanged += WatchedRow_PropertyChanged;

        UpdateCatalogButtonState();
    }

    private void WatchedRow_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(MappingRow.Family))
            UpdateCatalogButtonState();
    }

    /// <summary>
    /// Enable + highlight the catalog button when the selected row's family has
    /// a type catalog (.txt next to its .rfa); disable it otherwise. No-op when
    /// the button is hidden (wall-type maps).
    /// </summary>
    private void UpdateCatalogButtonState()
    {
        if (PickCatalogButton.Visibility != Visibility.Visible) return;

        // A catalog pick targets one (Style, Size) row — it's meaningless across
        // a multi-row selection, so require exactly one selected row.
        bool hasCatalog = Grid.SelectedItems.Count == 1 && SelectedRowHasCatalog();
        PickCatalogButton.IsEnabled = hasCatalog;

        if (hasCatalog)
        {
            PickCatalogButton.Background  = CatalogAccentBg;
            PickCatalogButton.BorderBrush = CatalogAccentBorder;
            PickCatalogButton.FontWeight  = System.Windows.FontWeights.Bold;
            PickCatalogButton.ToolTip     =
                "This family has a type catalog (.txt) — click to pick a Revit Type from it.";
        }
        else
        {
            PickCatalogButton.ClearValue(BackgroundProperty);
            PickCatalogButton.ClearValue(BorderBrushProperty);
            PickCatalogButton.ClearValue(FontWeightProperty);
            PickCatalogButton.ToolTip =
                "Set the row's Family to a catalog-based family first; this lights up when that "
              + "family has an external type catalog (.txt) to pick a Revit Type from.";
        }
    }

    /// <summary>True when the selected row's family resolves to an .rfa whose
    /// sibling .txt type catalog exists.</summary>
    private bool SelectedRowHasCatalog()
    {
        if (Grid.SelectedItem is not MappingRow row) return false;

        string family = row.Family.Trim();
        if (family.Length == 0) return false;

        string? rfa = ResolveRfaPath(family);
        return rfa != null && File.Exists(Path.ChangeExtension(rfa, ".txt"));
    }

    /// <summary>
    /// Open an .rfa as a background document and return its Revit type
    /// names (sorted). Returns an empty list when the file can't be read.
    /// </summary>
    private List<string> ReadFamilyTypes(string rfaPath)
    {
        var names = new List<string>();
        try
        {
            var famDoc = _doc.Application.OpenDocumentFile(rfaPath);
            try
            {
                foreach (FamilyType ft in famDoc.FamilyManager.Types)
                    if (!string.IsNullOrEmpty(ft.Name))
                        names.Add(ft.Name);
            }
            finally
            {
                try { famDoc.Close(false); } catch { /* best effort */ }
            }
        }
        catch
        {
            // Unreadable / not a family file — caller falls back to manual entry.
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    // ---------------------------------------------------------------------
    // Library tree (X:\RevitLibrary by way of FamilyBrowserConfig)
    // ---------------------------------------------------------------------

    private void RefreshLib_Click(object sender, RoutedEventArgs e) => PopulateLibraryTree();

    private void PopulateLibraryTree()
    {
        LibTree.Items.Clear();

        if (string.IsNullOrEmpty(_libraryPath))
        {
            LibTree.Items.Add(new TreeViewItem { Header = "(no library configured — set one in Family Browser)" });
            return;
        }
        if (!Directory.Exists(_libraryPath))
        {
            LibTree.Items.Add(new TreeViewItem { Header = $"(not reachable: {_libraryPath})" });
            return;
        }

        AddDirItems(_libraryPath, LibTree.Items);
    }

    private static void AddDirItems(string path, ItemCollection parent)
    {
        IEnumerable<string> dirs, files;
        try
        {
            dirs  = Directory.EnumerateDirectories(path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
            files = Directory.EnumerateFiles(path, "*.rfa").OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return;
        }

        foreach (var dir in dirs)
        {
            string name = Path.GetFileName(dir);
            string display = name;
            foreach (var suffix in new[] { ".fldr", ".lib" })
            {
                if (display.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    display = display[..^suffix.Length];
                    break;
                }
            }
            var folderItem = new TreeViewItem
            {
                Header = display,
                Tag    = new LibraryTag { Kind = "dir", Path = dir }
            };
            AddDirItems(dir, folderItem.Items);
            if (folderItem.Items.Count > 0)
                parent.Add(folderItem);
        }

        foreach (var file in files)
        {
            string name   = Path.GetFileNameWithoutExtension(file);
            var leaf      = new TreeViewItem
            {
                Header = name,
                Tag    = new LibraryTag { Kind = "rfa", Path = file, Family = name }
            };
            parent.Add(leaf);
        }
    }

    private sealed class LibraryTag
    {
        public string Kind   { get; init; } = string.Empty;
        public string Path   { get; init; } = string.Empty;
        public string Family { get; init; } = string.Empty;
    }

    /// <summary>The selected library tree item, if it's an .rfa leaf.</summary>
    private LibraryTag? SelectedLibraryTag()
        => LibTree.SelectedItem is TreeViewItem tvi
           && tvi.Tag is LibraryTag tag
           && tag.Kind == "rfa"
            ? tag
            : null;

    private void Filter_TextChanged(object sender, TextChangedEventArgs e)
    {
        string needle = FilterBox.Text.ToLowerInvariant().Trim();
        ApplyFilter(LibTree.Items, needle);
    }

    private static bool ApplyFilter(ItemCollection items, string needle)
    {
        bool anyMatch = false;
        foreach (TreeViewItem item in items)
        {
            bool childMatch = item.Items.Count > 0 && ApplyFilter(item.Items, needle);
            bool ownMatch   = needle.Length == 0
                           || (item.Header?.ToString() ?? string.Empty)
                                .ToLowerInvariant().Contains(needle);

            bool visible = ownMatch || childMatch;
            item.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible && childMatch && needle.Length > 0)
                item.IsExpanded = true;
            anyMatch = anyMatch || visible;
        }
        return anyMatch;
    }

    // ---------------------------------------------------------------------
    // Wall types library (WallTypes.rvt under <library>\_RevitStandards\)
    // ---------------------------------------------------------------------

    private void LoadWallLib_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_libraryPath))
        {
            WallLibStatus.Text = "no library";
            return;
        }

        string rvtPath = MapPaths.WallTypesRvtIn(_libraryPath);
        if (!File.Exists(rvtPath))
        {
            WallLibStatus.Text = "not found";
            MessageBox.Show(this,
                "Wall-types library not found:\n\n" + rvtPath,
                "Library missing",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        WallLibStatus.Text = "loading...";
        try
        {
            var libDoc = _doc.Application.OpenDocumentFile(rvtPath);
            try
            {
                var names = new FilteredElementCollector(libDoc)
                    .OfClass(typeof(WallType))
                    .Cast<WallType>()
                    .Select(wt => wt.Name)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Distinct()
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                WallTypesList.Items.Clear();
                foreach (var n in names) WallTypesList.Items.Add(n);
                WallLibStatus.Text = $"{names.Count} type(s)";
            }
            finally
            {
                try { libDoc.Close(false); } catch { /* best effort */ }
            }
        }
        catch (Exception ex)
        {
            WallLibStatus.Text = "failed";
            MessageBox.Show(this,
                $"Failed to open {WallTypesRvtName}:\n\n{ex.Message}",
                "Open error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ApplyWallType_Click(object sender, RoutedEventArgs e) => ApplyWallTypeToRow();
    private void WallTypesList_DoubleClick(object sender, MouseButtonEventArgs e) => ApplyWallTypeToRow();

    private void ApplyWallTypeToRow()
    {
        if (_currentMap.Schema != MapSchema.WallType)
        {
            SetStatus("Switch to the Walls map to apply a wall type.");
            return;
        }
        if (WallTypesList.SelectedItem is not string typeName)
        {
            SetStatus("Pick a wall type from the list first.");
            return;
        }
        var rows = Grid.SelectedItems.Cast<MappingRow>().ToList();
        if (rows.Count == 0)
        {
            SetStatus("Select one or more rows in the grid first.");
            return;
        }
        foreach (var row in rows) row.Type = typeName;   // PropertyChanged updates cells; no Refresh
        MarkDirty();
        string scope = rows.Count == 1 ? "the selected row" : $"{rows.Count} selected rows";
        SetStatus($"Set wall type to '{typeName}' on {scope}.");
    }

    // ---------------------------------------------------------------------
    // PSD Names editor — opens the modal that edits psd_config.json for the
    // current profile. Reloads the in-memory PSD config on Save so the next
    // "Load from DWG" picks up the change immediately.
    // ---------------------------------------------------------------------

    private void PsdNames_Click(object sender, RoutedEventArgs e)
    {
        if (_interopMapDir == null)
        {
            SetStatus("Set a Family Library path in the Family Browser pane first.");
            return;
        }
        var dlg = new PsdConfigDialog(_interopMapDir, _psdConfig, _profileLabel) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.Result != null)
        {
            _psdConfig = dlg.Result;
            // Refresh the Size column header so it reflects the new PSD
            // field(s) the importer will read.
            UpdateSizedColumnHeaders();
            SetStatus($"Saved PSD names: doors='{_psdConfig.Doors.PsdName}', "
                    + $"windows='{_psdConfig.Windows.PsdName}', "
                    + $"fixtures='{_psdConfig.Fixtures.PsdName}:{_psdConfig.Fixtures.StyleField}'.");
        }
    }

    // ---------------------------------------------------------------------
    // DWG loader — run the ACA exporter, merge harvested styles into the grid
    // ---------------------------------------------------------------------

    private PsdSpec? CurrentPsdSpec()
    {
        if (_currentMap.Schema != MapSchema.Sized) return null;
        return _currentMap.Category == BuiltInCategory.OST_Windows
            ? _psdConfig.Windows
            : _psdConfig.Doors;
    }

    private void LoadDwg_Click(object sender, RoutedEventArgs e)
    {
        bool isWallType = _currentMap.Schema == MapSchema.WallType;
        bool isFlat     = _currentMap.Schema == MapSchema.Flat;
        PsdSpec? spec   = (isWallType || isFlat) ? null : CurrentPsdSpec();

        string harvestLabel =
            isWallType ? "wall"
          : isFlat     ? "fixture"
          : (spec?.PsdName ?? string.Empty);

        var dlg = new OpenFileDialog
        {
            Title       = $"Select ACA DWG to harvest {harvestLabel} styles from",
            Filter      = "DWG Files (*.dwg)|*.dwg|All Files (*.*)|*.*",
            Multiselect = false,
        };
        if (dlg.ShowDialog() != true) return;

        SetStatus("Running ACA export — wait for the console window, then close it when done...");

        if (!Cad2RevitImporter.RunExporter(dlg.FileName, out var data, out var error) || data is null)
        {
            SetStatus($"Export failed: {error}");
            MessageBox.Show(this,
                $"ACA export failed:\n\n{error}",
                "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // Wrap the merge so any silent exception surfaces to the user
        // instead of leaving the grid mysteriously empty.
        try
        {
            if (isWallType)   MergeWallStylesFromDwg(data);
            else if (isFlat)  MergeFlatStylesFromDwg(data);
            else              MergeSizedStylesFromDwg(data);
        }
        catch (Exception ex)
        {
            SetStatus($"Load from DWG crashed: {ex.Message}");
            MessageBox.Show(this,
                "Load from DWG crashed while merging the export:\n\n" +
                ex.GetType().Name + ": " + ex.Message + "\n\n" +
                ex.StackTrace,
                "Load from DWG error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Fixtures map: add a row for each new MV block keyed by the configured
    /// PSD field (default MVBlockStyles_CM:Name). ALL MV blocks are considered
    /// — no category split. On 0 matches, explains that the PSD/field wasn't
    /// found so a PSD mismatch is obvious rather than a silent empty result.
    /// </summary>
    private void MergeFlatStylesFromDwg(AcaExportData data)
    {
        PsdSpec spec = _psdConfig.Fixtures;

        var names = data.Fixtures
            .Select(f => FlatMapFile.ResolveFixtureKey(f, spec))
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        if (names.Count == 0)
        {
            SetStatus($"No MV blocks with a '{spec.PsdName}:{spec.StyleField}' value found in the DWG.");
            MessageBox.Show(this,
                $"No MV blocks carrying a '{spec.PsdName}:{spec.StyleField}' property-set value were found "
              + $"in the selected DWG ({data.Fixtures.Count} MV block(s) scanned).\n\n"
              + "Either the DWG has no MV blocks, or they don't carry that property set. "
              + "If your template uses a different PSD/field, adjust it via PSD Names.",
                "Load from DWG — no fixtures", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var existing = new HashSet<string>(
            _rows.Select(r => r.Style.Trim()), StringComparer.Ordinal);

        int added = 0;
        foreach (var n in names)
        {
            if (existing.Contains(n)) continue;
            _rows.Add(NewRow(style: n));
            added++;
        }

        if (added > 0) MarkDirty();
        SetStatus($"DWG scanned: {names.Count} fixture(s) found; "
                + $"{added} new, {names.Count - added} already present.");
    }

    /// <summary>Walltype maps: add a Style-only row for each new wall style.</summary>
    private void MergeWallStylesFromDwg(AcaExportData data)
    {
        var names = data.WallStyles
            .Select(s => s.GetString("name").Trim())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        if (names.Count == 0)
        {
            SetStatus("No wall styles found in the selected DWG.");
            return;
        }

        var existing = new HashSet<string>(
            _rows.Select(r => r.Style.Trim()), StringComparer.Ordinal);

        int added = 0;
        foreach (var n in names)
        {
            if (existing.Contains(n)) continue;
            _rows.Add(NewRow(style: n));
            added++;
        }

        if (added > 0) MarkDirty();
        SetStatus($"DWG scanned: {names.Count} wall style(s) found; "
                + $"{added} new, {names.Count - added} already present.");
    }

    /// <summary>
    /// Sized maps (doors / windows): merge unique (Style, WidthHeight) pairs.
    /// A "placeholder" row — Style set but WidthHeight blank — is upgraded in
    /// place by the first incoming size for that Style instead of leaving a
    /// stray blank row beside the real data.
    ///
    /// On 0 results, shows a diagnostic popup listing what PSDs WERE present
    /// across the DWG's openings — that's almost always enough information
    /// for the user to fix the PSD Names config and try again.
    /// </summary>
    private void MergeSizedStylesFromDwg(AcaExportData data)
    {
        PsdSpec? spec = CurrentPsdSpec();
        if (spec == null)
        {
            SetStatus("No PSD configured for the current map. Click 'PSD Names...' first.");
            return;
        }
        bool isWindows  = _currentMap.Category == BuiltInCategory.OST_Windows;
        var  openings   = isWindows ? data.Windows : data.Doors;
        var  otherKind  = isWindows ? "doors" : "windows";
        int  otherCount = isWindows ? data.Doors.Count : data.Windows.Count;

        // Track diagnostics so we can explain failure modes rather than
        // just saying "nothing happened". Every silent skip below is now
        // attributed to a specific counter.
        int totalOpenings        = openings.Count;
        int withConfiguredPsd    = 0;
        int withStyleName        = 0;
        int withSizeField        = 0;
        var psdsFoundInExport    = new HashSet<string>(StringComparer.Ordinal);

        var pairs = new List<(string Style, string Wh)>();
        var seen  = new HashSet<string>(StringComparer.Ordinal);

        foreach (var o in openings)
        {
            // Collect every PSD name across openings so we can show the user
            // what they could configure if their pick wasn't right.
            if (o["propertySets"] is JsonObject psets)
            {
                foreach (var kv in psets)
                {
                    if (kv.Value is JsonObject) psdsFoundInExport.Add(kv.Key);
                }
            }

            // Style key is the opening's top-level styleName — no PSD remap.
            string style = (o["styleName"]?.GetValue<string>() ?? string.Empty).Trim();
            if (style.Length > 0) withStyleName++;

            var ps = o.PropertySet(spec.PsdName);
            if (ps == null) continue;
            withConfiguredPsd++;

            string wh = spec.ResolveSize(ps);
            if (wh.Length > 0) withSizeField++;
            if (style.Length == 0 || wh.Length == 0) continue;

            if (seen.Add(style + " " + wh)) pairs.Add((style, wh));
        }

        if (pairs.Count == 0)
        {
            ShowDwgLoadDiagnostic(
                isWindows ? "Windows" : "Doors",
                spec, totalOpenings, withConfiguredPsd, withStyleName, withSizeField,
                psdsFoundInExport, otherCount, otherKind);
            return;
        }

        // Style → queue of placeholder rows (Style set, WidthHeight blank).
        var placeholders = new Dictionary<string, Queue<MappingRow>>(StringComparer.Ordinal);
        foreach (var r in _rows)
        {
            if (r.Style.Trim().Length > 0 && r.WidthHeight.Trim().Length == 0)
            {
                if (!placeholders.TryGetValue(r.Style, out var q))
                    placeholders[r.Style] = q = new Queue<MappingRow>();
                q.Enqueue(r);
            }
        }

        var existing = new HashSet<string>(
            _rows.Where(r => r.WidthHeight.Trim().Length > 0)
                 .Select(r => r.Style + " " + r.WidthHeight),
            StringComparer.Ordinal);

        int added = 0, upgraded = 0;
        foreach (var (style, wh) in pairs)
        {
            if (existing.Contains(style + " " + wh)) continue;

            if (placeholders.TryGetValue(style, out var q) && q.Count > 0)
            {
                var ph = q.Dequeue();
                ph.WidthHeight = wh;
                if (ph.Type.Trim().Length == 0) ph.Type = wh;   // sensible default
                upgraded++;
            }
            else
            {
                // Default Family from any existing row with the same Style.
                string famDefault = _rows
                    .FirstOrDefault(r => r.Style == style && r.Family.Trim().Length > 0)
                    ?.Family ?? string.Empty;
                _rows.Add(NewRow(style, wh, famDefault, wh));
                added++;
            }
        }

        if (added > 0 || upgraded > 0) MarkDirty();

        string summary =
            $"Load from DWG complete.\n\n" +
            $"  • {totalOpenings} {(isWindows ? "window(s)" : "door(s)")} exported from the DWG\n" +
            $"  • {otherCount} {otherKind} also present (switch maps to scan them)\n" +
            $"  • {withConfiguredPsd} had a '{spec.PsdName}' PSD attached\n" +
            $"  • {pairs.Count} unique (Style, Size) combo(s) extracted\n" +
            $"  • {added} new row(s) added to the grid\n" +
            $"  • {upgraded} placeholder row(s) upgraded\n" +
            $"  • {pairs.Count - added - upgraded} combo(s) already in the map";

        SetStatus(
            $"DWG scanned: {totalOpenings} {(isWindows ? "window(s)" : "door(s)")}, "
          + $"{pairs.Count} combo(s); "
          + $"{added} new, {upgraded} upgraded.");

        MessageBox.Show(this, summary,
            $"Load from DWG — {(isWindows ? "Windows" : "Doors")}",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// Show a popup explaining why "Load from DWG" found 0 mappable rows.
    /// Lists the PSDs that WERE present on the DWG's openings so the user
    /// can compare against the configured PSD Name. Without this, a wrong
    /// PSD config silently produces an empty result and the user is left
    /// guessing why nothing populated.
    /// </summary>
    private void ShowDwgLoadDiagnostic(
        string kindLabel, PsdSpec spec,
        int total, int withPsd, int withStyleName, int withSize,
        HashSet<string> psdsInExport,
        int otherCount, string otherKind)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"No new rows were added from the DWG.");
        sb.AppendLine();
        sb.AppendLine($"What was found:");
        sb.AppendLine($"  • {total} {kindLabel.ToLowerInvariant()} exported from DWG");
        sb.AppendLine($"  • {otherCount} {otherKind} also present (switch maps to scan them)");
        sb.AppendLine();
        sb.AppendLine($"Currently configured PSD for {kindLabel}:");
        sb.AppendLine($"  • PSD Name:    {spec.PsdName}");
        if (spec.UsesSplitSize)
            sb.AppendLine($"  • Size:        {spec.WidthField} + {spec.HeightField} (split)");
        else
            sb.AppendLine($"  • Size Field:  {spec.SizeField}");
        sb.AppendLine();
        sb.AppendLine($"Match against the {total} {kindLabel.ToLowerInvariant()}:");
        sb.AppendLine($"  • {withStyleName}/{total} had a non-empty styleName");
        sb.AppendLine($"  • {withPsd}/{total} had a '{spec.PsdName}' PSD attached");
        sb.AppendLine($"  • {withSize}/{withPsd} had a non-empty Size value");
        sb.AppendLine();

        var available = psdsInExport
            .Where(p => p != spec.PsdName)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        if (available.Count > 0)
        {
            sb.AppendLine("PSDs present on this DWG's openings (pick one in PSD Names if "
                        + "you targeted the wrong one):");
            foreach (var p in available)
                sb.AppendLine($"  • {p}");
        }
        else if (withPsd == 0)
        {
            sb.AppendLine($"This DWG's openings have NO property sets at all — there's "
                        + "nothing to harvest. Check the source DWG.");
        }
        else
        {
            sb.AppendLine($"The PSD '{spec.PsdName}' is present but Style or Size fields "
                        + "are empty. Open InspectAEC on a sample DWG to see the actual "
                        + "field names, then update PSD Names to match.");
        }

        SetStatus($"Load from DWG found {total} {kindLabel.ToLowerInvariant()}; "
                + $"0 produced a usable (Style, Size) pair. See diagnostic dialog.");

        MessageBox.Show(this, sb.ToString(),
            $"Load from DWG — no rows added ({kindLabel})",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ---------------------------------------------------------------------
    // Close / dirty handling
    // ---------------------------------------------------------------------

    private void CloseDialog_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        Close();
    }

    private bool ConfirmDiscard()
    {
        if (!_dirty) return true;
        var result = MessageBox.Show(this,
            "Discard unsaved changes?",
            "Unsaved changes",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        return result == MessageBoxResult.Yes;
    }

    private void MarkDirty()
    {
        if (_suppressDirty) return;
        if (_dirty) return;
        _dirty = true;
        SetStatus("Unsaved changes.");
    }

    private void ClearDirty()
    {
        _dirty = false;
    }

    private void SetStatus(string text)
    {
        if (Dispatcher.CheckAccess()) StatusLabel.Text = text;
        else Dispatcher.BeginInvoke(new Action(() => StatusLabel.Text = text));
    }

    // ---------------------------------------------------------------------
    // Revit-side helpers
    // ---------------------------------------------------------------------

    private static Dictionary<string, IReadOnlyList<string>> CollectLoadedTypes(Document doc)
    {
        var byFamily = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        var categories = new[]
        {
            BuiltInCategory.OST_Doors,
            BuiltInCategory.OST_Windows,
            BuiltInCategory.OST_LightingFixtures,
            BuiltInCategory.OST_ElectricalFixtures,
            BuiltInCategory.OST_PlumbingFixtures,
        };

        foreach (var cat in categories)
        {
            foreach (FamilySymbol sym in new FilteredElementCollector(doc)
                .OfCategory(cat)
                .OfClass(typeof(FamilySymbol)))
            {
                string famName = sym.Family?.Name ?? string.Empty;
                if (string.IsNullOrEmpty(famName)) continue;

                if (!byFamily.TryGetValue(famName, out var set))
                    byFamily[famName] = set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(sym.Name);
            }
        }

        return byFamily.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)kvp.Value.ToList(),
            StringComparer.OrdinalIgnoreCase);
    }
}
