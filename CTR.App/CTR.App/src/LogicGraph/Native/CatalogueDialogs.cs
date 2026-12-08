// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — catalogue dialogs
// =============================================================================
// The web editor's "…" dialogs beside Category and Container Location:
//   CategoriesDialog — project category catalogue (Code / Display Name / zone
//                      dx,dy), web openCategoriesModal / saveCategoriesModal;
//   LocationsDialog  — the four location names (codes F/R/G/I fixed), web
//                      openLocationsModal / saveLocationsModal.
// Both are modal, code-built (no XAML), and hand the result to the session,
// whose validation message they show when the save is refused.
// =============================================================================

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CTR.Core.Schema;

namespace CTR.App.LogicGraph.Native;

internal static class CatalogueDialogs
{
    private sealed class CategoryRow
    {
        public string Code { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public int ZonePositionDx { get; set; }
        public int ZonePositionDy { get; set; }
    }

    private sealed class LocationRow
    {
        public string Code { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
    }

    /// <summary>Returns true when the catalogue was saved.</summary>
    public static bool EditCategories(Window? owner, GraphEditSession session)
    {
        var rows = new ObservableCollection<CategoryRow>(session.Categories.Select(c => new CategoryRow
        {
            Code = c.Code, DisplayName = c.DisplayName, ZonePositionDx = c.ZonePositionDx, ZonePositionDy = c.ZonePositionDy,
        }));

        var grid = new DataGrid
        {
            ItemsSource = rows,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            RowHeaderWidth = 0,
            MinHeight = 220,
            FontSize = 12,
        };
        grid.Columns.Add(new DataGridTextColumn { Header = "Code", Binding = new System.Windows.Data.Binding("Code"), Width = 90 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Display Name", Binding = new System.Windows.Data.Binding("DisplayName"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Zone dx", Binding = new System.Windows.Data.Binding("ZonePositionDx"), Width = 70 });
        grid.Columns.Add(new DataGridTextColumn { Header = "Zone dy", Binding = new System.Windows.Data.Binding("ZonePositionDy"), Width = 70 });

        var add = new Button { Content = "Add", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 6, 0) };
        var remove = new Button { Content = "Remove", Padding = new Thickness(12, 4, 12, 4) };
        add.Click += (_, _) => { rows.Add(new CategoryRow { Code = "NEW", DisplayName = "New Category" }); grid.SelectedIndex = rows.Count - 1; };
        remove.Click += (_, _) =>
        {
            if (grid.SelectedItem is CategoryRow r && r.Code != "Other") rows.Remove(r);
        };

        var dialog = BuildDialog(owner, "Category Catalogue",
            "Code is the trade prefix stored on Options (e.g. \"STR\" in \"STR-ELEV-CONFIG\"). Zone dx/dy place the category's containers relative to the Core. \"Other\" is always present.",
            grid, new StackPanel { Orientation = Orientation.Horizontal, Children = { add, remove }, Margin = new Thickness(0, 8, 0, 0) },
            out var save, out var status);

        bool saved = false;
        save.Click += (_, _) =>
        {
            grid.CommitEdit(DataGridEditingUnit.Row, true);
            string? error = session.SetCategories(rows.Select(r => new CategoryDef
            {
                Code = r.Code, DisplayName = r.DisplayName, ZonePositionDx = r.ZonePositionDx, ZonePositionDy = r.ZonePositionDy,
            }));
            if (error != null) { status.Text = error; return; }
            saved = true;
            dialog.DialogResult = true;
        };
        dialog.ShowDialog();
        return saved;
    }

    /// <summary>Returns true when the names were saved.</summary>
    public static bool EditLocations(Window? owner, GraphEditSession session)
    {
        var rows = session.Locations.Select(l => new LocationRow { Code = l.Code, DisplayName = l.DisplayName }).ToList();
        var boxes = new List<TextBox>();
        var panel = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < rows.Count; i++)
        {
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var code = new TextBlock { Text = rows[i].Code, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
            var box = new TextBox { Text = rows[i].DisplayName, Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(6, 4, 6, 4) };
            Grid.SetRow(code, i); Grid.SetRow(box, i); Grid.SetColumn(box, 1);
            panel.Children.Add(code);
            panel.Children.Add(box);
            boxes.Add(box);
        }

        var reset = new Button { Content = "Reset to Defaults", Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        reset.Click += (_, _) =>
        {
            for (int i = 0; i < boxes.Count; i++) boxes[i].Text = GraphEditSession.DefaultLocations[i].DisplayName;
        };

        var dialog = BuildDialog(owner, "Container Location Names",
            "Renames apply to every node in this project. Spinners show the first letter of each name; the stored code (F / R / G / I) never changes.",
            panel, reset, out var save, out var status);

        bool saved = false;
        save.Click += (_, _) =>
        {
            string? error = session.SetLocations(rows.Select((r, i) => new LocationDef { Code = r.Code, DisplayName = boxes[i].Text }));
            if (error != null) { status.Text = error; return; }
            saved = true;
            dialog.DialogResult = true;
        };
        dialog.ShowDialog();
        return saved;
    }

    private static Window BuildDialog(Window? owner, string title, string intro, UIElement body, UIElement? extra,
                                      out Button save, out TextBlock status)
    {
        var root = new DockPanel { Margin = new Thickness(16) };

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        status = new TextBlock { Foreground = Brushes.OrangeRed, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 6, 0), IsCancel = true };
        save = new Button { Content = "Save", Padding = new Thickness(14, 5, 14, 5), IsDefault = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { cancel, save } };
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(status);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var introText = new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = Brushes.Gray, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(introText, Dock.Top);
        root.Children.Add(introText);

        if (extra != null)
        {
            DockPanel.SetDock(extra, Dock.Bottom);
            root.Children.Add(extra);
        }
        root.Children.Add(body);

        var dialog = new Window
        {
            Title = "CT | Revit — " + title,
            Content = root,
            Width = 520,
            Height = 420,
            MinWidth = 420,
            MinHeight = 300,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            ShowInTaskbar = false,
            FontFamily = new FontFamily("Segoe UI"),
            ResizeMode = ResizeMode.CanResize,
        };
        return dialog;
    }
}
