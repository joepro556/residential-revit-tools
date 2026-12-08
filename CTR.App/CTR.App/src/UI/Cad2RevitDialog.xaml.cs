// =============================================================================
// CTR.App — CAD2Revit Dialog (Code-Behind)
// =============================================================================
// Collects DWG path, target Revit Level, and per-category import flags. The
// dialog is purely a parameter collector — actual import work runs from the
// hosting Cad2RevitCommand once the user clicks Import.
//
// "Edit Maps..." opens the existing MapEditorDialog modally on top of this
// window so the user can fix unmapped Style/WidthHeight entries reported in
// a previous import without leaving the workflow.
// =============================================================================

using System.IO;
using System.Windows;
using Autodesk.Revit.DB;
using CTR.App.Cad2Revit;

namespace CTR.App.UI;

public partial class Cad2RevitDialog : Window
{
    private readonly Document _doc;
    private readonly Dictionary<string, Level> _levelsByLabel = new(StringComparer.Ordinal);

    /// <summary>Populated when the user clicks Import; null on Cancel/X.</summary>
    public Cad2RevitImportRequest? Result { get; private set; }

    public Cad2RevitDialog(Document doc, IEnumerable<Level> levels)
    {
        _doc = doc;
        InitializeComponent();

        // Sort levels by elevation so the combo reads bottom-up. Label
        // includes the elevation so two levels with the same name (rare but
        // possible after a rename) are distinguishable.
        foreach (var lvl in levels.OrderBy(l => l.Elevation))
        {
            string label = $"{lvl.Name}  (elev {lvl.Elevation:F2} ft)";
            _levelsByLabel[label] = lvl;
            level_combo.Items.Add(label);
        }
        if (level_combo.Items.Count > 0) level_combo.SelectedIndex = 0;
    }

    // -------------------------------------------------------------------------
    // Source picker
    // -------------------------------------------------------------------------

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title       = "Select ACA DWG File (one floor per file)",
            Filter      = "DWG Files (*.dwg)|*.dwg|All Files (*.*)|*.*",
            Multiselect = false,
        };
        if (dlg.ShowDialog() == true)
        {
            dwg_path_box.Text = dlg.FileName;
            SetStatus(string.Empty);
        }
    }

    // -------------------------------------------------------------------------
    // Category mass-toggles
    // -------------------------------------------------------------------------

    private void OnCheckAll(object sender, RoutedEventArgs e)  => SetAll(true);
    private void OnCheckNone(object sender, RoutedEventArgs e) => SetAll(false);

    private void SetAll(bool isChecked)
    {
        chk_walls.IsChecked    = isChecked;
        chk_doors.IsChecked    = isChecked;
        chk_windows.IsChecked  = isChecked;
        chk_fixtures.IsChecked = isChecked;
    }

    // -------------------------------------------------------------------------
    // Edit Maps shortcut — open MapEditorDialog modally on top of this one.
    // -------------------------------------------------------------------------

    private void OnEditMaps(object sender, RoutedEventArgs e)
    {
        try
        {
            var mapEditor = new MapEditorDialog(_doc) { Owner = this };
            mapEditor.ShowDialog();
        }
        catch (Exception ex)
        {
            SetStatus($"Failed to open Map Editor: {ex.Message}", isError: true);
        }
    }

    // -------------------------------------------------------------------------
    // Run / Cancel
    // -------------------------------------------------------------------------

    private void OnImport(object sender, RoutedEventArgs e)
    {
        string dwg = (dwg_path_box.Text ?? string.Empty).Trim();
        if (dwg.Length == 0)
        {
            SetStatus("Pick a DWG file first.", isError: true);
            return;
        }
        if (!File.Exists(dwg))
        {
            SetStatus($"DWG not found: {dwg}", isError: true);
            return;
        }

        if (level_combo.SelectedItem is not string lvlLabel ||
            !_levelsByLabel.TryGetValue(lvlLabel, out var level))
        {
            SetStatus("Pick a target level.", isError: true);
            return;
        }

        bool any =
            (chk_walls.IsChecked    ?? false) ||
            (chk_doors.IsChecked    ?? false) ||
            (chk_windows.IsChecked  ?? false) ||
            (chk_fixtures.IsChecked ?? false);
        if (!any)
        {
            SetStatus("Select at least one category to import.", isError: true);
            return;
        }

        Result = new Cad2RevitImportRequest
        {
            DwgPath        = dwg,
            TargetLevel    = level,
            ImportWalls    = chk_walls.IsChecked    ?? false,
            ImportDoors    = chk_doors.IsChecked    ?? false,
            ImportWindows  = chk_windows.IsChecked  ?? false,
            ImportFixtures = chk_fixtures.IsChecked ?? false,
        };
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    // -------------------------------------------------------------------------
    // Status feedback
    // -------------------------------------------------------------------------

    private static readonly System.Windows.Media.Brush MutedBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x66, 0x66, 0x66));
    private static readonly System.Windows.Media.Brush ErrorBrush =
        new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8B, 0x00, 0x00));

    private void SetStatus(string text, bool isError = false)
    {
        status_label.Text = text ?? string.Empty;
        status_label.Foreground = isError ? ErrorBrush : MutedBrush;
    }
}
