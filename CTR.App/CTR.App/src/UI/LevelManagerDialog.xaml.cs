// =============================================================================
// CTR.App — Project Levels Manager (code-behind)
// =============================================================================
// Vertical-tab dialog: level list on the left, per-level edit panel on the
// right, button bar at the bottom. Edits are accumulated in LevelEntry rows
// and committed to the model in one Transaction on Apply / Save and Close.
//
// Apply order matches the Python original:
//   1) Delete removed levels
//   2) Create new levels (Level.Create gives them an Id)
//   3) Generate plan views where requested
//   4) Update existing levels (Name, Elevation, ViewRange if dirty)
//
// After commit, entries are reloaded from the model so the dialog stays in
// sync (refreshes view-range data, clears the GenerateView/IsNew/Dirty flags).
//
// Port of Ba.Projects.tab/Project.panel/Levels.pushbutton.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autodesk.Revit.DB;
using CTR.Core.Schema;
using Grid        = System.Windows.Controls.Grid;
using RevitUnits  = Autodesk.Revit.DB.Units;
using Visibility  = System.Windows.Visibility;

namespace CTR.App.UI;

public partial class LevelManagerDialog : Window
{
    // Default view-range offsets matching the Python defaults (feet).
    private const double DefaultTopOffset    = 7.667;
    private const double DefaultCutOffset    = 4.0;
    private const double DefaultBottomOffset = 0.0;

    private readonly Document          _doc;
    private readonly CtrSettings   _settings;
    private readonly RevitUnits        _units;

    private List<LevelEntry>           _entries        = new();
    private readonly List<ElementId>   _deletedIds     = new();
    private readonly Dictionary<int, StackPanel> _contentPanels = new();

    public LevelManagerDialog(Document doc, CtrSettings settings)
    {
        InitializeComponent();
        _doc      = doc;
        _settings = settings;
        _units    = doc.GetUnits();

        LoadEntriesFromDocument();
        LevelList.SelectionChanged += LevelList_SelectionChanged;
        RebuildSidebar();
    }

    // -------------------------------------------------------------------------
    // Entry loading
    // -------------------------------------------------------------------------

    private void LoadEntriesFromDocument()
    {
        var levels = new FilteredElementCollector(_doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .OrderByDescending(l => l.Elevation)
            .ToList();

        _entries = levels.Select(BuildEntryFromLevel).ToList();
    }

    private LevelEntry BuildEntryFromLevel(Level level)
    {
        var entry = new LevelEntry(level)
        {
            TopOffset    = DefaultTopOffset,
            CutOffset    = DefaultCutOffset,
            BottomOffset = DefaultBottomOffset
        };

        var view = FindPlanViewForLevel(level.Id);
        if (view != null)
        {
            entry.HasView = true;
            var vr = view.GetViewRange();
            entry.TopOffset    = vr.GetOffset(PlanViewPlane.TopClipPlane);
            entry.CutOffset    = vr.GetOffset(PlanViewPlane.CutPlane);
            entry.BottomOffset = vr.GetOffset(PlanViewPlane.BottomClipPlane);
        }
        return entry;
    }

    private ViewPlan? FindPlanViewForLevel(ElementId levelId)
    {
        return new FilteredElementCollector(_doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.GenLevel != null && v.GenLevel.Id == levelId);
    }

    private ViewFamilyType? GetFloorPlanViewFamilyType()
    {
        return new FilteredElementCollector(_doc)
            .OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .FirstOrDefault(vft => vft.ViewFamily == ViewFamily.FloorPlan);
    }

    // -------------------------------------------------------------------------
    // Unit formatting
    // -------------------------------------------------------------------------

    private string FormatLength(double feet)
        => UnitFormatUtils.Format(_units, SpecTypeId.Length, feet, false);

    private double? ParseLength(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();

        if (UnitFormatUtils.TryParse(_units, SpecTypeId.Length, text, out double value))
            return value;

        // Plain-number fallback — treat as feet (matches the Python fallback).
        return double.TryParse(text, out double raw) ? raw : null;
    }

    // -------------------------------------------------------------------------
    // Sidebar rebuild
    // -------------------------------------------------------------------------

    private void RebuildSidebar(int selectIndex = 0)
    {
        LevelList.SelectionChanged -= LevelList_SelectionChanged;
        LevelList.Items.Clear();
        ContentPanel.Children.Clear();
        _contentPanels.Clear();

        _entries = _entries.OrderByDescending(e => e.Elevation).ToList();

        for (int i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            int idx = i;

            var item = new ListBoxItem
            {
                Content = SidebarLabel(entry),
                Tag     = idx
            };
            LevelList.Items.Add(item);

            var panel = BuildContentPanel(entry, idx);
            panel.Visibility = Visibility.Collapsed;
            ContentPanel.Children.Add(panel);
            _contentPanels[idx] = panel;
        }

        LevelList.SelectionChanged += LevelList_SelectionChanged;

        if (LevelList.Items.Count > 0)
        {
            int sel = Math.Min(selectIndex, LevelList.Items.Count - 1);
            LevelList.SelectedIndex = Math.Max(0, sel);
        }
    }

    private string SidebarLabel(LevelEntry entry) => $"{entry.Name}\n{FormatLength(entry.Elevation)}";

    private void LevelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (var p in _contentPanels.Values) p.Visibility = Visibility.Collapsed;

        if (LevelList.SelectedItem is ListBoxItem item && item.Tag is int idx
            && _contentPanels.TryGetValue(idx, out var panel))
        {
            panel.Visibility = Visibility.Visible;
        }
    }

    // -------------------------------------------------------------------------
    // Content panel
    // -------------------------------------------------------------------------

    private StackPanel BuildContentPanel(LevelEntry entry, int idx)
    {
        var panel = new StackPanel();

        // Header
        panel.Children.Add(new TextBlock
        {
            Text       = entry.Name,
            FontSize   = 16,
            FontWeight = FontWeights.Bold,
            Margin     = new Thickness(0, 0, 0, 12),
            Tag        = "header" // updated when name changes
        });

        // Level Properties
        var propsGroup = new GroupBox
        {
            Header   = "Level Properties",
            Margin   = new Thickness(0, 0, 0, 12),
            Padding  = new Thickness(8),
            FontSize = 12
        };
        var propsInner = new StackPanel();
        propsInner.Children.Add(BuildNameRow(entry, idx, panel));
        propsInner.Children.Add(BuildElevationRow(entry, idx, panel));
        propsGroup.Content = propsInner;
        panel.Children.Add(propsGroup);

        // View Range
        var vrGroup = new GroupBox
        {
            Header   = "View Range",
            Margin   = new Thickness(0, 0, 0, 12),
            Padding  = new Thickness(8),
            FontSize = 12
        };
        var vrInner = new StackPanel();
        if (!entry.HasView && !entry.IsNew)
        {
            vrInner.Children.Add(new TextBlock
            {
                Text       = "(No associated plan view found)",
                FontStyle  = FontStyles.Italic,
                Foreground = Brushes.Gray,
                Margin     = new Thickness(0, 4, 0, 4)
            });
        }
        else
        {
            vrInner.Children.Add(BuildViewRangeRow("Top",       "Offset +", () => entry.TopOffset,    v => entry.TopOffset = v,    entry));
            vrInner.Children.Add(LabelLine("Area Visible as Above"));
            vrInner.Children.Add(BuildViewRangeRow("Cut Plane", "Offset",   () => entry.CutOffset,    v => entry.CutOffset = v,    entry));
            vrInner.Children.Add(LabelLine("Area Visible in View"));
            vrInner.Children.Add(BuildViewRangeRow("Bottom",    "Offset -", () => entry.BottomOffset, v => entry.BottomOffset = v, entry));
        }
        vrGroup.Content = vrInner;
        panel.Children.Add(vrGroup);

        // Plan View
        var pvGroup = new GroupBox
        {
            Header   = "Plan View",
            Margin   = new Thickness(0, 0, 0, 12),
            Padding  = new Thickness(8),
            FontSize = 12
        };
        var chk = new CheckBox
        {
            Content   = "Generate Plan View for this level",
            IsChecked = entry.GenerateView
        };
        chk.Checked   += (_, _) => entry.GenerateView = true;
        chk.Unchecked += (_, _) => entry.GenerateView = false;
        pvGroup.Content = chk;
        panel.Children.Add(pvGroup);

        return panel;
    }

    private static TextBlock LabelLine(string text) => new()
    {
        Text       = text,
        FontSize   = 11,
        Foreground = Brushes.Gray,
        Margin     = new Thickness(20, 2, 0, 2)
    };

    private FrameworkElement BuildNameRow(LevelEntry entry, int idx, StackPanel panelRef)
    {
        var (row, txt) = MakeLabeledTextBox("Level Name", entry.Name);
        txt.LostFocus += (_, _) =>
        {
            entry.Name = txt.Text.Trim();
            RefreshSidebarItem(idx, entry);
            UpdateHeaderText(panelRef, entry.Name);
        };
        return row;
    }

    private FrameworkElement BuildElevationRow(LevelEntry entry, int idx, StackPanel panelRef)
    {
        // Header row ("Absolute" / "From Below" sub-labels)
        var headerRow = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100, GridUnitType.Pixel) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,   GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6,   GridUnitType.Pixel) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,   GridUnitType.Star) });

        var lblAbs = new TextBlock
        {
            Text       = "Absolute",
            FontSize   = 10,
            Foreground = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetColumn(lblAbs, 1);
        headerRow.Children.Add(lblAbs);

        var lblDist = new TextBlock
        {
            Text       = "From Below",
            FontSize   = 10,
            Foreground = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetColumn(lblDist, 3);
        headerRow.Children.Add(lblDist);

        // Data row
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100, GridUnitType.Pixel) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,   GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6,   GridUnitType.Pixel) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,   GridUnitType.Star) });

        var lbl = new TextBlock
        {
            Text       = "Elevation",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize   = 12,
            Foreground = Brushes.DimGray
        };
        Grid.SetColumn(lbl, 0);
        row.Children.Add(lbl);

        var txtElev = new TextBox
        {
            Text       = FormatLength(entry.Elevation),
            Padding    = new Thickness(4, 3, 4, 3),
            ToolTip    = "Absolute elevation"
        };
        Grid.SetColumn(txtElev, 1);
        row.Children.Add(txtElev);

        var txtDist = new TextBox
        {
            Padding = new Thickness(4, 3, 4, 3)
        };
        Grid.SetColumn(txtDist, 3);
        row.Children.Add(txtDist);

        // Populate the distance field (or disable if there's no level below)
        void RefreshDistance()
        {
            var dist = CalcDistanceFromBelow(entry);
            if (dist.HasValue)
            {
                txtDist.Text      = FormatLength(dist.Value);
                txtDist.IsEnabled = true;
                txtDist.ToolTip   = "Distance from level below";
            }
            else
            {
                txtDist.Text      = string.Empty;
                txtDist.IsEnabled = false;
                txtDist.ToolTip   = "No level below (lowest level)";
            }
        }
        RefreshDistance();

        txtElev.LostFocus += (_, _) =>
        {
            var val = ParseLength(txtElev.Text);
            if (val == null) return;
            entry.Elevation = val.Value;
            txtElev.Text    = FormatLength(val.Value);
            RefreshSidebarItem(idx, entry);
            RefreshDistance();
        };

        txtDist.LostFocus += (_, _) =>
        {
            var val = ParseLength(txtDist.Text);
            if (val == null) return;
            var below = GetLevelBelow(entry);
            if (below == null) return;
            entry.Elevation = below.Elevation + val.Value;
            txtDist.Text    = FormatLength(val.Value);
            txtElev.Text    = FormatLength(entry.Elevation);
            RefreshSidebarItem(idx, entry);
        };

        var wrapper = new StackPanel();
        wrapper.Children.Add(headerRow);
        wrapper.Children.Add(row);
        return wrapper;
    }

    private FrameworkElement BuildViewRangeRow(
        string label, string tooltip,
        Func<double> get, Action<double> set,
        LevelEntry entry)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100, GridUnitType.Pixel) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140, GridUnitType.Pixel) });

        var lbl = new TextBlock
        {
            Text       = label,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize   = 12
        };
        Grid.SetColumn(lbl, 0);
        row.Children.Add(lbl);

        var txt = new TextBox
        {
            Text    = FormatLength(get()),
            Padding = new Thickness(4, 3, 4, 3),
            ToolTip = tooltip
        };
        txt.LostFocus += (_, _) =>
        {
            var val = ParseLength(txt.Text);
            if (val == null) return;
            set(val.Value);
            entry.ViewRangeDirty = true;
            txt.Text = FormatLength(val.Value);
        };
        Grid.SetColumn(txt, 1);
        row.Children.Add(txt);

        return row;
    }

    private (Grid Row, TextBox Input) MakeLabeledTextBox(string labelText, string value)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100, GridUnitType.Pixel) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,   GridUnitType.Star) });

        var lbl = new TextBlock
        {
            Text       = labelText,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize   = 12,
            Foreground = Brushes.DimGray
        };
        Grid.SetColumn(lbl, 0);
        row.Children.Add(lbl);

        var txt = new TextBox
        {
            Text    = value,
            Padding = new Thickness(4, 3, 4, 3)
        };
        Grid.SetColumn(txt, 1);
        row.Children.Add(txt);
        return (row, txt);
    }

    private void RefreshSidebarItem(int idx, LevelEntry entry)
    {
        if (idx < 0 || idx >= LevelList.Items.Count) return;
        if (LevelList.Items[idx] is ListBoxItem item)
            item.Content = SidebarLabel(entry);
    }

    private static void UpdateHeaderText(StackPanel contentPanel, string newName)
    {
        if (contentPanel.Children.Count > 0 && contentPanel.Children[0] is TextBlock header)
            header.Text = newName;
    }

    // -------------------------------------------------------------------------
    // Elevation helpers
    // -------------------------------------------------------------------------

    private LevelEntry? GetLevelBelow(LevelEntry entry)
    {
        var sorted = _entries.OrderByDescending(e => e.Elevation).ToList();
        int i = sorted.IndexOf(entry);
        return (i >= 0 && i + 1 < sorted.Count) ? sorted[i + 1] : null;
    }

    private double? CalcDistanceFromBelow(LevelEntry entry)
    {
        var below = GetLevelBelow(entry);
        return below == null ? null : entry.Elevation - below.Elevation;
    }

    // -------------------------------------------------------------------------
    // Sidebar buttons
    // -------------------------------------------------------------------------

    private void BtnAddAbove_Click(object sender, RoutedEventArgs e) => AddLevel(above: true);
    private void BtnAddBelow_Click(object sender, RoutedEventArgs e) => AddLevel(above: false);

    private void AddLevel(bool above)
    {
        int selIdx = LevelList.SelectedIndex;
        bool noSelection = selIdx < 0;
        double refElev;
        int insertIdx;

        if (above)
        {
            if (noSelection)
            {
                refElev   = _entries.Count > 0 ? _entries[0].Elevation + 1.0 : 0.0;
                insertIdx = 0;
            }
            else
            {
                refElev   = _entries[selIdx].Elevation + 1.0;
                insertIdx = selIdx;
            }
        }
        else
        {
            if (noSelection)
            {
                refElev   = _entries.Count > 0 ? _entries[^1].Elevation - 1.0 : 0.0;
                insertIdx = _entries.Count;
            }
            else
            {
                var refEntry = _entries[selIdx];
                refElev = (selIdx + 1 < _entries.Count)
                    ? (refEntry.Elevation + _entries[selIdx + 1].Elevation) / 2.0
                    :  refEntry.Elevation - 1.0;
                insertIdx = selIdx + 1;
            }
        }

        _entries.Add(new LevelEntry
        {
            Name           = "New Level",
            Elevation      = refElev,
            TopOffset      = DefaultTopOffset,
            CutOffset      = DefaultCutOffset,
            BottomOffset   = DefaultBottomOffset,
            GenerateView   = _settings.GenerateViewForNewLevels
        });

        RebuildSidebar(insertIdx);
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        int selIdx = LevelList.SelectedIndex;
        if (selIdx < 0) return;

        if (_entries.Count <= 1)
        {
            MessageBox.Show(this,
                "Cannot delete the last level.",
                "Delete Level",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var entry = _entries[selIdx];
        if (entry.LevelId != null)
            _deletedIds.Add(entry.LevelId);
        _entries.RemoveAt(selIdx);
        RebuildSidebar(Math.Max(0, selIdx - 1));
    }

    // -------------------------------------------------------------------------
    // Bottom buttons
    // -------------------------------------------------------------------------

    private void BtnApply_Click(object sender, RoutedEventArgs e) => ApplyChanges();

    private void BtnSaveClose_Click(object sender, RoutedEventArgs e)
    {
        if (ApplyChanges())
        {
            DialogResult = true;
            Close();
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    // -------------------------------------------------------------------------
    // Apply (transaction)
    // -------------------------------------------------------------------------

    private bool ApplyChanges()
    {
        var vft = GetFloorPlanViewFamilyType();

        using var t = new Transaction(_doc, "CT | Revit: Update Levels");
        t.Start();
        try
        {
            // 1) Delete removed levels
            foreach (var id in _deletedIds)
            {
                try { _doc.Delete(id); } catch { /* best effort */ }
            }
            _deletedIds.Clear();

            // 2) Create new levels
            foreach (var entry in _entries.Where(e => e.IsNew))
            {
                var newLevel = Level.Create(_doc, entry.Elevation);
                newLevel.Name   = UniqueLevelName(entry.Name);
                entry.Level     = newLevel;
                entry.LevelId   = newLevel.Id;
            }

            // 3) Generate plan views where requested
            foreach (var entry in _entries.Where(e => e.GenerateView && vft != null && e.LevelId != null))
            {
                ViewPlan.Create(_doc, vft!.Id, entry.LevelId!);
                entry.HasView      = true;
                entry.GenerateView = false;
            }

            // 4) Update existing levels (name, elevation, view range if dirty)
            foreach (var entry in _entries)
            {
                if (entry.Level == null || entry.LevelId == null) continue;
                if (_doc.GetElement(entry.LevelId) is not Level lv) continue;

                if (lv.Name != entry.Name)
                {
                    try { lv.Name = entry.Name; } catch { /* duplicate name etc. */ }
                }

                if (Math.Abs(lv.Elevation - entry.Elevation) > 0.001)
                    lv.Elevation = entry.Elevation;

                if (entry.ViewRangeDirty)
                {
                    var view = FindPlanViewForLevel(entry.LevelId);
                    if (view != null)
                    {
                        var vr = view.GetViewRange();
                        vr.SetLevelId(PlanViewPlane.TopClipPlane,    lv.Id);
                        vr.SetLevelId(PlanViewPlane.CutPlane,        lv.Id);
                        vr.SetLevelId(PlanViewPlane.BottomClipPlane, lv.Id);
                        vr.SetOffset (PlanViewPlane.TopClipPlane,    entry.TopOffset);
                        vr.SetOffset (PlanViewPlane.CutPlane,        entry.CutOffset);
                        vr.SetOffset (PlanViewPlane.BottomClipPlane, entry.BottomOffset);
                        view.SetViewRange(vr);
                    }
                }
            }

            t.Commit();

            // Reload entries so the UI reflects committed state.
            int sel = LevelList.SelectedIndex;
            LoadEntriesFromDocument();
            RebuildSidebar(Math.Max(0, sel));
            return true;
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            MessageBox.Show(this,
                "Error applying changes:\n\n" + ex.Message,
                "Level Manager",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private string UniqueLevelName(string name)
    {
        var existing = new HashSet<string>(
            new FilteredElementCollector(_doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .Select(l => l.Name));

        if (!existing.Contains(name)) return name;

        int i = 2;
        while (existing.Contains($"{name} {i}")) i++;
        return $"{name} {i}";
    }
}
