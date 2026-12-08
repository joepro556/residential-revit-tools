// =============================================================================
// CTR.App — Type Catalog Control (reusable catalog browser)
// =============================================================================
// The faceted catalog browser shared by two hosts:
//
//   • TypeCatalogWindow        — modeless "Insert Family Type" palette used
//                                 by the Family Browser pane.
//   • CatalogTypePickerDialog  — modal type picker launched from the CAD2Revit
//                                 Map Editor when mapping a catalog-based family.
//
// It reads a Revit external type catalog (the .txt next to the .rfa, standard
// type-catalog format), shows each type as a selectable grid row with its
// parameter values as columns, and offers a per-column facet sidebar to filter
// the list. The control does NO Revit work and knows nothing about insertion
// or row mapping — it only parses the .txt and reports the selected type back
// to its host via SelectedType / SelectionChanged / TypeActivated.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace CTR.App.UI;

public partial class TypeCatalogControl : UserControl
{
    /// <summary>DataTable column holding the type name (catalog column 0).</summary>
    private const string TypeColumn = "Type";

    /// <summary>Byte-order-mark char, stripped if it leads a line.</summary>
    private const char Bom = '﻿';

    /// <summary>Raised whenever the selected grid row changes (or clears).</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Raised when a type row is activated (double-clicked) — hosts
    /// treat this as "accept the current selection".</summary>
    public event EventHandler? TypeActivated;

    /// <summary>Raised after the facet filter is (re)applied, so the host can
    /// refresh its status line from <see cref="TotalTypes"/> /
    /// <see cref="VisibleTypes"/> / <see cref="ActiveFilterCount"/>.</summary>
    public event EventHandler? FilterChanged;

    /// <summary>Current catalog view — its RowFilter is what the facets drive.</summary>
    private DataView? _view;

    /// <summary>Total types parsed from the catalog (before any filtering).</summary>
    public int TotalTypes { get; private set; }

    /// <summary>Types currently visible through the active facet filter.</summary>
    public int VisibleTypes => _view?.Count ?? 0;

    /// <summary>Number of columns that currently constrain the row filter.</summary>
    public int ActiveFilterCount { get; private set; }

    /// <summary>The selected type name (catalog column 0), or null if no row
    /// is selected.</summary>
    public string? SelectedType
        => TypesGrid.SelectedItem is DataRowView row
            ? Convert.ToString(row[TypeColumn])
            : null;

    /// <summary>
    /// One expander facet per filterable column, each holding a checkbox per
    /// distinct value. Rebuilt on each LoadCatalog.
    /// </summary>
    private readonly ObservableCollection<FilterColumn> _filterColumns = new();

    public TypeCatalogControl()
    {
        InitializeComponent();
        FiltersList.ItemsSource = _filterColumns;
    }

    /// <summary>
    /// Parse the type catalog at <paramref name="catalogTxtPath"/> and bind it
    /// to the grid + facets. Returns the number of types found (0 on read
    /// failure or an empty/non-catalog file). Safe to call repeatedly.
    /// </summary>
    public int LoadCatalog(string catalogTxtPath)
    {
        DataTable table = BuildTable(catalogTxtPath, out int typeCount);

        TotalTypes        = typeCount;
        ActiveFilterCount = 0;
        _view             = table.DefaultView;
        TypesGrid.ItemsSource = _view;
        BuildFacets(table);
        return typeCount;
    }

    /// <summary>Select the row whose type name matches <paramref name="typeName"/>
    /// (case-insensitive), if present, and scroll it into view.</summary>
    public void SelectType(string? typeName)
    {
        if (_view == null || string.IsNullOrEmpty(typeName)) return;

        foreach (DataRowView row in _view)
        {
            if (string.Equals(Convert.ToString(row[TypeColumn]), typeName,
                               StringComparison.OrdinalIgnoreCase))
            {
                TypesGrid.SelectedItem = row;
                TypesGrid.ScrollIntoView(row);
                return;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Value filtering (faceted: one expander per column, checkbox per value)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Build a facet per column from its distinct values. The Type column is the
    /// row identity (one unique value per row), so it's not a useful facet and is
    /// skipped. Numeric-looking values sort numerically, then text alphabetically.
    /// </summary>
    private void BuildFacets(DataTable table)
    {
        _filterColumns.Clear();

        foreach (DataColumn col in table.Columns)
        {
            if (col.ColumnName == TypeColumn) continue;

            var distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (DataRow row in table.Rows)
            {
                string v = (row[col] as string ?? string.Empty).Trim();
                if (v.Length > 0) distinct.Add(v);
            }
            if (distinct.Count == 0) continue;

            var values = new List<string>(distinct);
            values.Sort(CompareValues);

            var facet = new FilterColumn(col.ColumnName);
            foreach (var v in values)
                facet.Values.Add(new FilterValue(v, ApplyFilter));
            _filterColumns.Add(facet);
        }
    }

    /// <summary>
    /// Rebuild the view's RowFilter from the checked values: a column with any
    /// checked value constrains rows to those values (OR within the column);
    /// columns are AND-ed together; a column with nothing checked imposes nothing.
    /// </summary>
    private void ApplyFilter()
    {
        if (_view == null) return;

        var clauses = new List<string>();
        foreach (var facet in _filterColumns)
        {
            var picked = new List<string>();
            foreach (var v in facet.Values)
                if (v.IsChecked) picked.Add("'" + v.Value.Replace("'", "''") + "'");
            if (picked.Count == 0) continue;

            string column = "[" + facet.ColumnName.Replace("]", "]]") + "]";
            clauses.Add($"{column} IN ({string.Join(", ", picked)})");
        }

        try { _view.RowFilter = string.Join(" AND ", clauses); }
        catch { return; }   // malformed expression — keep the prior filter

        ActiveFilterCount = clauses.Count;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        FilterChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Numbers sort numerically and ahead of text; text sorts alphabetically.</summary>
    private static int CompareValues(string a, string b)
    {
        bool na = double.TryParse(a, out double da);
        bool nb = double.TryParse(b, out double db);
        if (na && nb) return da.CompareTo(db);
        if (na) return -1;
        if (nb) return 1;
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Uncheck every value across all facets, clearing the filter.</summary>
    public void ClearFilters()
    {
        foreach (var facet in _filterColumns)
            foreach (var v in facet.Values)
                v.SetCheckedSilently(false);   // bulk: don't re-filter per box
        ApplyFilter();
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e) => ClearFilters();

    // -------------------------------------------------------------------------
    // Grid
    // -------------------------------------------------------------------------

    private void Grid_AutoGeneratingColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        // DataView auto-binding uses the column name as the binding PATH, but
        // catalog param columns contain '.' (e.g. "Cab.Width") which WPF reads
        // as a property-path separator → blank cells. Bind through the indexer
        // so the whole name is treated as a single column key.
        if (e.Column is DataGridBoundColumn bound)
        {
            bound.Binding = new Binding($"[{e.PropertyName}]");

            // Setting Binding also sets SortMemberPath to the binding path
            // ("[Cab.Width]"). Sorting resolves that string as a property NAME on
            // the DataRowView — "[Cab.Width]" matches nothing, so a header click
            // throws on the UI thread and (modeless, no dispatcher handler) takes
            // Revit down with it. Point it at the bare column name, which IS a
            // valid property, so sorting works instead of crashing.
            bound.SortMemberPath = e.PropertyName;
        }

        // Right-align the numeric-looking value columns; leave Type left.
        if (e.Column is DataGridTextColumn col && (string)e.PropertyName != TypeColumn)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty,
                                         HorizontalAlignment.Right));
            col.ElementStyle = style;
        }
    }

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => SelectionChanged?.Invoke(this, EventArgs.Empty);

    private void Grid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedType != null) TypeActivated?.Invoke(this, EventArgs.Empty);
    }

    // -------------------------------------------------------------------------
    // Catalog parsing
    // -------------------------------------------------------------------------

    /// <summary>
    /// Parse a Revit type catalog into a DataTable: column 0 is the type name
    /// ("Type"), the rest are the catalog parameters. The first non-blank line
    /// is always the header (consumed, not shown); its first char is the column
    /// delimiter (',' US / ';' EU — a blank type-name column makes the line
    /// start with it). Returns an empty table on read failure.
    /// </summary>
    private static DataTable BuildTable(string txtPath, out int typeCount)
    {
        typeCount = 0;
        var table = new DataTable();

        string[] lines;
        try { lines = File.ReadAllLines(txtPath); }
        catch { return table; }

        // First non-blank line = header.
        int headerIdx = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(lines[i])) { headerIdx = i; break; }
        }
        if (headerIdx < 0) return table;

        string headerLine = lines[headerIdx].TrimStart(Bom);   // drop a stray BOM

        // A real type catalog is plain text. A NUL byte means we were handed a
        // binary file (e.g. the .rfa) — bail rather than render its bytes.
        if (headerLine.IndexOf('\0') >= 0) return table;

        char delim = DetectDelimiter(headerLine);

        var columnNames = BuildColumnNames(headerLine.Split(delim));
        foreach (var name in columnNames) table.Columns.Add(name, typeof(string));

        for (int r = headerIdx + 1; r < lines.Length; r++)
        {
            if (string.IsNullOrWhiteSpace(lines[r])) continue;
            string[] cells = lines[r].TrimStart(Bom).Split(delim);

            string typeName = cells.Length > 0 ? cells[0].Trim().Trim('"') : string.Empty;
            if (typeName.Length == 0) continue;

            var row = table.NewRow();
            for (int c = 0; c < columnNames.Count; c++)
                row[c] = c < cells.Length ? cells[c].Trim().Trim('"') : string.Empty;

            table.Rows.Add(row);
            typeCount++;
        }
        return table;
    }

    private static char DetectDelimiter(string headerLine)
    {
        if (headerLine.Length > 0 && (headerLine[0] == ',' || headerLine[0] == ';'))
            return headerLine[0];
        if (headerLine.Contains('\t')) return '\t';
        if (headerLine.Contains(';') && !headerLine.Contains(',')) return ';';
        return ',';
    }

    /// <summary>
    /// Final DataGrid column names: column 0 is always "Type", the rest are the
    /// catalog params with their "##type##unit" suffix stripped. Names are made
    /// unique and non-empty because DataTable requires that.
    /// </summary>
    private static List<string> BuildColumnNames(string[] headerCells)
    {
        var names = new List<string>();
        var used  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int c = 0; c < headerCells.Length; c++)
        {
            string raw = c == 0 ? TypeColumn : CleanHeader(headerCells[c]);
            if (raw.Length == 0) raw = $"Column {c}";

            string unique = raw;
            int n = 2;
            while (!used.Add(unique)) unique = $"{raw} ({n++})";
            names.Add(unique);
        }

        if (names.Count == 0) names.Add(TypeColumn);
        return names;
    }

    /// <summary>"Width##length##millimeters" → "Width".</summary>
    private static string CleanHeader(string column)
    {
        int hash = column.IndexOf("##", StringComparison.Ordinal);
        string name = hash >= 0 ? column[..hash] : column;
        return name.Trim().Trim('"');
    }

    // -------------------------------------------------------------------------
    // Facet model (bound to the Filters expander list)
    // -------------------------------------------------------------------------

    /// <summary>One column's expander: its name plus a checkbox per distinct value.</summary>
    private sealed class FilterColumn
    {
        public FilterColumn(string columnName) => ColumnName = columnName;
        public string ColumnName { get; }
        public ObservableCollection<FilterValue> Values { get; } = new();
    }

    /// <summary>A single distinct value checkbox; toggling it re-applies the filter.</summary>
    private sealed class FilterValue : INotifyPropertyChanged
    {
        private readonly Action _onChanged;
        private bool _isChecked;

        public FilterValue(string value, Action onChanged)
        {
            Value      = value;
            _onChanged = onChanged;
        }

        public string Value { get; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
                _onChanged();
            }
        }

        /// <summary>Set the state + update the UI WITHOUT triggering a re-filter
        /// (used by Clear All so the filter rebuilds once, not once per box).</summary>
        public void SetCheckedSilently(bool value)
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
