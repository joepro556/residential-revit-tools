// =============================================================================
// CTR.App — Wall Type Mapper Dialog (Code-Behind)
// =============================================================================
// Project-aware editor for the WallTypeMappingsData stored in the active
// project's CT | Revit schema. Drives the Solver's WallTypeMapper stage.
//
// Inputs (sourced from the active document, refreshable):
//   • Project wall types (FilteredElementCollector over WallType)
//       → fills the Placeholder ComboBox + the Target Wall Type column.
//   • All OPT:Value pairs (ILogicGraphStorage.GetAllOptions)
//       → fills the Option Value column.
//
// "Load from Library..." opens WallTypes.rvt as a background document, lists
// its wall types, and copies the user's pick into the active project so it
// shows up in the dropdowns. Mirrors the MapEditor's "Load Library" flow
// (see Cad2Revit/WallTypeLibrary.cs for the underlying CopyElements path).
// The library path is <library>\_RevitStandards\WallTypes.rvt where <library>
// is FamilyBrowserConfig.GetLibraryPath() (falling back to MapPaths.LibraryRoot
// for dev machines without the mapping).
// =============================================================================

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using CTR.App.Cad2Revit;
using CTR.App.DockablePanes;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.App.UI;

public partial class WallTypeMapperDialog : Window
{
    private readonly Document _doc;
    private readonly ILogicGraphStorage _storage;
    private readonly ObservableCollection<WallMappingRowVm> _rows = new();

    private List<string> _wallTypeChoices   = new();
    private List<string> _optionValueChoices = new();

    public WallTypeMapperDialog(Document doc, ILogicGraphStorage storage)
    {
        InitializeComponent();
        _doc = doc;
        _storage = storage;

        Grid.ItemsSource = _rows;
        ReloadChoices();
        LoadFromStorage();
    }

    // -------------------------------------------------------------------------
    // Load / Save
    // -------------------------------------------------------------------------

    private void LoadFromStorage()
    {
        var data = _storage.GetWallTypeMappings(_doc);

        EnabledChk.IsChecked = data.Enabled;
        PlaceholderCombo.Text = string.IsNullOrWhiteSpace(data.PlaceholderWallType)
            ? "EXT - Placeholder"
            : data.PlaceholderWallType;

        _rows.Clear();
        foreach (var m in data.Mappings)
            _rows.Add(new WallMappingRowVm(_optionValueChoices, _wallTypeChoices)
            {
                OptionValue    = m.OptionValue,
                MaterialIdText = m.MaterialID?.ToString() ?? string.Empty,
                TargetWallType = m.TargetWallType,
            });

        SetStatus($"Loaded {_rows.Count} mapping(s).");
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        // Build the new mappings list. Skip blank rows but report rows with
        // an unparseable Material ID — silently dropping them would surprise
        // the user later when their rule didn't fire.
        var newMappings = new List<WallTypeMapping>();
        var bad = new List<int>();
        for (int i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            if (string.IsNullOrWhiteSpace(row.OptionValue) &&
                string.IsNullOrWhiteSpace(row.TargetWallType) &&
                string.IsNullOrWhiteSpace(row.MaterialIdText))
            {
                continue;
            }

            int? matId = null;
            if (!string.IsNullOrWhiteSpace(row.MaterialIdText))
            {
                if (!int.TryParse(row.MaterialIdText.Trim(), out int parsed))
                {
                    bad.Add(i + 1);
                    continue;
                }
                matId = parsed;
            }

            newMappings.Add(new WallTypeMapping
            {
                OptionValue    = (row.OptionValue    ?? string.Empty).Trim(),
                MaterialID     = matId,
                TargetWallType = (row.TargetWallType ?? string.Empty).Trim(),
            });
        }

        if (bad.Count > 0)
        {
            MessageBox.Show(this,
                $"Material ID must be an integer (or blank). Invalid in row(s): {string.Join(", ", bad)}.",
                "Wall Type Mapper", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var data = new WallTypeMappingsData
        {
            Enabled             = EnabledChk.IsChecked == true,
            PlaceholderWallType = (PlaceholderCombo.Text ?? string.Empty).Trim(),
            Mappings            = newMappings,
        };

        using (var t = new Transaction(_doc, "CT | Revit: Update Wall Type Mappings"))
        {
            t.Start();
            try
            {
                _storage.SetWallTypeMappings(_doc, data);
                t.Commit();
            }
            catch (Exception ex)
            {
                if (t.HasStarted()) t.RollBack();
                MessageBox.Show(this,
                    $"Failed to save wall type mappings:\n\n{ex.Message}",
                    "Wall Type Mapper", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    // -------------------------------------------------------------------------
    // Choices population
    // -------------------------------------------------------------------------

    private void ReloadChoices()
    {
        _wallTypeChoices = new FilteredElementCollector(_doc)
            .OfClass(typeof(WallType))
            .Cast<WallType>()
            .Select(w => w.Name ?? string.Empty)
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        _optionValueChoices = new List<string>();
        var opts = _storage.GetAllOptions(_doc);
        foreach (var (code, opt) in opts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            foreach (var valName in opt.OptionValues.Keys.OrderBy(n => n, StringComparer.Ordinal))
                _optionValueChoices.Add($"{code}:{valName}");

        // Re-bind the placeholder combobox.
        string preserved = PlaceholderCombo.Text;
        PlaceholderCombo.ItemsSource = _wallTypeChoices;
        PlaceholderCombo.Text = preserved;

        // Push refreshed choice lists to existing rows so dropdowns reflect
        // newly-loaded wall types or option-value edits without losing values.
        foreach (var row in _rows)
            row.UpdateChoices(_optionValueChoices, _wallTypeChoices);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        ReloadChoices();
        SetStatus($"Refreshed: {_wallTypeChoices.Count} wall type(s), {_optionValueChoices.Count} option value(s).");
    }

    // -------------------------------------------------------------------------
    // Row toolbar
    // -------------------------------------------------------------------------

    private void AddRow_Click(object sender, RoutedEventArgs e)
    {
        _rows.Add(new WallMappingRowVm(_optionValueChoices, _wallTypeChoices));
        Grid.SelectedIndex = _rows.Count - 1;
        Grid.ScrollIntoView(_rows[^1]);
    }

    private void DelRow_Click(object sender, RoutedEventArgs e)
    {
        if (Grid.SelectedItem is WallMappingRowVm row)
            _rows.Remove(row);
    }

    // -------------------------------------------------------------------------
    // Library import — open WallTypes.rvt, pick a wall type, copy to project
    // -------------------------------------------------------------------------

    private void LoadLibrary_Click(object sender, RoutedEventArgs e)
    {
        // Honor the user's configured Family Browser library; fall back to the
        // hardcoded X:\RevitLibrary default for dev machines without one.
        string libraryRoot = FamilyBrowserConfig.GetLibraryPath() ?? MapPaths.LibraryRoot;
        string wallTypesRvt = MapPaths.WallTypesRvtIn(libraryRoot);

        if (!File.Exists(wallTypesRvt))
        {
            MessageBox.Show(this,
                $"WallTypes.rvt not found at:\n{wallTypesRvt}\n\n" +
                "Set up the network library or copy the file there before loading wall types.",
                "Load from Library", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Open the library doc, list wall types, close, pick, copy.
        Document? libDoc = null;
        List<(string Name, ElementId Id)> libTypes;
        try
        {
            libDoc = _doc.Application.OpenDocumentFile(wallTypesRvt);
            libTypes = new FilteredElementCollector(libDoc)
                .OfClass(typeof(WallType))
                .Cast<WallType>()
                .Select(w => (Name: w.Name ?? string.Empty, w.Id))
                .Where(t => t.Name.Length > 0)
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex)
        {
            try { libDoc?.Close(false); } catch { }
            MessageBox.Show(this,
                $"Failed to open the wall type library:\n\n{ex.Message}",
                "Load from Library", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (libTypes.Count == 0)
        {
            try { libDoc.Close(false); } catch { }
            MessageBox.Show(this, "No wall types found in WallTypes.rvt.",
                "Load from Library", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var existing = new HashSet<string>(_wallTypeChoices, StringComparer.Ordinal);
        var pickable = libTypes.Where(t => !existing.Contains(t.Name)).ToList();
        if (pickable.Count == 0)
        {
            try { libDoc.Close(false); } catch { }
            MessageBox.Show(this,
                "Every wall type in WallTypes.rvt is already in this project.",
                "Load from Library", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var picker = new ListPickerDialog(
            "Pick a Wall Type to Copy",
            "Select a wall type from WallTypes.rvt to copy into this project.",
            pickable.Select(t => t.Name)) { Owner = this };
        bool? ok = picker.ShowDialog();

        if (ok != true || picker.SelectedLabel is null)
        {
            try { libDoc.Close(false); } catch { }
            return;
        }

        ElementId pickedId = pickable.First(t => t.Name == picker.SelectedLabel).Id;

        using (var t = new Transaction(_doc, "CT | Revit: Copy Wall Type from Library"))
        {
            t.Start();
            try
            {
                ElementTransformUtils.CopyElements(
                    libDoc,
                    new List<ElementId> { pickedId },
                    _doc,
                    Transform.Identity,
                    new CopyPasteOptions());
                t.Commit();
            }
            catch (Exception ex)
            {
                if (t.HasStarted()) t.RollBack();
                MessageBox.Show(this,
                    $"Failed to copy wall type:\n\n{ex.Message}",
                    "Load from Library", MessageBoxButton.OK, MessageBoxImage.Error);
                try { libDoc.Close(false); } catch { }
                return;
            }
        }

        try { libDoc.Close(false); } catch { }

        ReloadChoices();
        SetStatus($"Copied wall type '{picker.SelectedLabel}' from library.");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void SetStatus(string text) => StatusLabel.Text = text;
}

/// <summary>
/// One DataGrid row. Carries its own copies of the choice lists so the
/// per-cell ComboBoxes can bind via {Binding OptionValueChoices} /
/// {Binding WallTypeChoices} — DataGridTemplateColumn cell-editing templates
/// don't have access to the dialog's DataContext, only the row's.
/// </summary>
public sealed class WallMappingRowVm : INotifyPropertyChanged
{
    private string _optionValue    = string.Empty;
    private string _materialIdText = string.Empty;
    private string _targetWallType = string.Empty;

    public WallMappingRowVm(IEnumerable<string> optionValues, IEnumerable<string> wallTypes)
    {
        OptionValueChoices = new List<string>(optionValues);
        WallTypeChoices    = new List<string>(wallTypes);
    }

    public string OptionValue
    {
        get => _optionValue;
        set { if (_optionValue != value) { _optionValue = value; OnPropertyChanged(nameof(OptionValue)); } }
    }

    public string MaterialIdText
    {
        get => _materialIdText;
        set { if (_materialIdText != value) { _materialIdText = value; OnPropertyChanged(nameof(MaterialIdText)); } }
    }

    public string TargetWallType
    {
        get => _targetWallType;
        set { if (_targetWallType != value) { _targetWallType = value; OnPropertyChanged(nameof(TargetWallType)); } }
    }

    public List<string> OptionValueChoices { get; private set; }
    public List<string> WallTypeChoices    { get; private set; }

    public void UpdateChoices(IEnumerable<string> optionValues, IEnumerable<string> wallTypes)
    {
        OptionValueChoices = new List<string>(optionValues);
        WallTypeChoices    = new List<string>(wallTypes);
        OnPropertyChanged(nameof(OptionValueChoices));
        OnPropertyChanged(nameof(WallTypeChoices));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
