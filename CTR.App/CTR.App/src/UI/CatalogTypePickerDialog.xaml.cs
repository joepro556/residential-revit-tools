// =============================================================================
// CTR.App — Catalog Type Picker (modal)
// =============================================================================
// A scaled-down, modal version of the Family Browser's insert palette: it hosts
// the shared TypeCatalogControl (faceted filters + catalog grid) and returns the
// chosen type name instead of inserting anything into the model. Launched from
// the CAD2Revit Map Editor when a row's family is catalog-based (its types live
// in the sibling .txt, not the .rfa), so the user can pick the exact catalog
// type to map a (Style, Size) entry to.
//
// Usage:
//   string? type = CatalogTypePickerDialog.PickType(owner, family, txtPath, current);
//   if (type != null) row.Type = type;   // null == cancelled / no catalog
// =============================================================================

using System.IO;
using System.Windows;

namespace CTR.App.UI;

public partial class CatalogTypePickerDialog : Window
{
    /// <summary>The type the user chose, valid only when DialogResult == true.</summary>
    public string? SelectedType { get; private set; }

    private readonly int _totalTypes;

    private CatalogTypePickerDialog(string familyName, string catalogTxtPath, string? currentType)
    {
        InitializeComponent();

        FamilyNameText.Text = familyName;
        Title = $"Pick Type from Catalog — {familyName}";

        _totalTypes = Catalog.LoadCatalog(catalogTxtPath);

        Catalog.SelectionChanged += (_, _) => SelectButton.IsEnabled = Catalog.SelectedType != null;
        Catalog.TypeActivated    += (_, _) => Accept();
        Catalog.FilterChanged    += (_, _) => UpdateStatusFromFilter();

        // Pre-select the row's existing mapped type so re-opening lands on it.
        if (!string.IsNullOrEmpty(currentType)) Catalog.SelectType(currentType);

        UpdateStatusFromFilter();
    }

    /// <summary>
    /// Show the picker for <paramref name="catalogTxtPath"/> and return the
    /// chosen type name, or null if the user cancelled. Caller is responsible
    /// for confirming the .txt exists (this just parses whatever it's given).
    /// </summary>
    public static string? PickType(
        Window owner, string familyName, string catalogTxtPath, string? currentType)
    {
        var dlg = new CatalogTypePickerDialog(familyName, catalogTxtPath, currentType)
        {
            Owner = owner,
        };
        return dlg.ShowDialog() == true ? dlg.SelectedType : null;
    }

    private void Select_Click(object sender, RoutedEventArgs e) => Accept();

    private void Accept()
    {
        string? typeName = Catalog.SelectedType;
        if (string.IsNullOrEmpty(typeName))
        {
            StatusText.Text = "Select a type first.";
            return;
        }
        SelectedType = typeName;
        DialogResult = true;
    }

    private void UpdateStatusFromFilter()
        => StatusText.Text = Catalog.ActiveFilterCount == 0
            ? (_totalTypes > 0
                ? $"{_totalTypes} type(s) — select one and click Select."
                : "No types found in the catalog (.txt).")
            : $"Showing {Catalog.VisibleTypes} of {_totalTypes} — {Catalog.ActiveFilterCount} filter(s) active.";
}
