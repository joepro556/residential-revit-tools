// =============================================================================
// CTR.App — Type Catalog Window (modeless insert palette)
// =============================================================================
// A floating, non-modal palette listing the types from a family's external
// type catalog (the .txt next to the .rfa, standard Revit type-catalog format).
// The first catalog line is the HEADER — it becomes the grid's column headers,
// never a data row — and each later line is one selectable type, with its
// parameter values shown as columns.
//
// The window stays open: selecting a type and clicking Insert (or double-
// clicking a row) raises InsertRequested, which the Family Browser pane turns
// into a queued ExternalEvent placement. Because it's modeless the user can
// place a type, move around the model / run normal Revit commands, then pick a
// different type and insert again — no need to reopen the dialog.
//
// The window itself does NO Revit work; it only reports the chosen
// (familyPath, typeName) back to the pane, which owns the ExternalEvent.
// =============================================================================

using System;
using System.IO;
using System.Windows;
using CTR.App.DockablePanes;

namespace CTR.App.UI;

public partial class TypeCatalogWindow : Window
{
    /// <summary>Raised when the user asks to insert — (familyPath, typeName).</summary>
    public event Action<string, string>? InsertRequested;

    private string? _familyPath;
    private int _totalTypes;

    public TypeCatalogWindow()
    {
        InitializeComponent();

        // The faceted catalog browser lives in TypeCatalogControl; this window
        // owns the family preview, status line and Insert/Close buttons.
        Catalog.SelectionChanged += (_, _) => InsertButton.IsEnabled = Catalog.SelectedType != null;
        Catalog.TypeActivated    += (_, _) => RaiseInsert();
        Catalog.FilterChanged    += (_, _) => UpdateStatusFromFilter();
    }

    /// <summary>
    /// (Re)point the palette at a family and load its type catalog. Safe to call
    /// again while the window is open to switch to a different family. The
    /// passed path is the .rfa (kept for the insert callback); the type list is
    /// read from the sibling .txt catalog — NOT the .rfa itself.
    /// </summary>
    public void LoadCatalog(string familyPath)
    {
        _familyPath = familyPath;

        string familyName = Path.GetFileNameWithoutExtension(familyPath);
        FamilyNameText.Text = familyName;
        Title = $"Insert Family Type — {familyName}";

        // Family preview (full 128x128 from the .rfa); hide the frame if none.
        var preview = FamilyThumbnailExtractor.Extract(familyPath);
        PreviewImage.Source = preview;
        PreviewBorder.Visibility = preview != null ? Visibility.Visible : Visibility.Collapsed;

        string catalogPath = Path.ChangeExtension(familyPath, ".txt");
        _totalTypes = Catalog.LoadCatalog(catalogPath);
        InsertButton.IsEnabled = false;

        SetStatus(_totalTypes > 0
            ? $"{_totalTypes} type(s) — select one and click Insert."
            : "No types found in the catalog (.txt).");
    }

    // -------------------------------------------------------------------------
    // Buttons / status
    // -------------------------------------------------------------------------

    private void Insert_Click(object sender, RoutedEventArgs e) => RaiseInsert();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void RaiseInsert()
    {
        if (_familyPath == null) return;

        string? typeName = Catalog.SelectedType;
        if (string.IsNullOrEmpty(typeName))
        {
            SetStatus("Select a type first.");
            return;
        }

        InsertRequested?.Invoke(_familyPath, typeName);
        SetStatus($"Inserting '{typeName}' — pick a location in the model.");
    }

    /// <summary>Refresh the status line from the control's filter state.</summary>
    private void UpdateStatusFromFilter()
        => SetStatus(Catalog.ActiveFilterCount == 0
            ? $"{_totalTypes} type(s) — select one and click Insert."
            : $"Showing {Catalog.VisibleTypes} of {_totalTypes} — {Catalog.ActiveFilterCount} filter(s) active.");

    private void SetStatus(string text) => StatusText.Text = text;
}
