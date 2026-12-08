// =============================================================================
// CTR.App — Schema Viewer Dialog (code-behind)
// =============================================================================
// Loads CT | Revit data from the active document via the typed Core API and
// populates one DataGrid per tab. Falls back to "raw JSON only" mode if
// typed Load throws (e.g. POCO drift) — the user always sees something.
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using Binding = System.Windows.Data.Binding;
using CTR.App.Application;
using CTR.Core.Schema;
using CTR.Core.Storage;
using Microsoft.Win32;

namespace CTR.App.UI;

public partial class SchemaViewerDialog : Window
{
    private readonly Document _doc;
    private readonly ILogicGraphStorage _storage;

    private LogicGraphData? _typedData;
    private string?         _rawJson;

    public SchemaViewerDialog(Document doc, ILogicGraphStorage storage)
    {
        InitializeComponent();
        _doc     = doc;
        _storage = storage;

        // Admin mode — file-based unlock. When the admin.unlock file is
        // present (and carries the right token), surface edit/template
        // controls; otherwise the dialog stays read-only as before.
        if (CtrAdminMode.IsUnlocked)
        {
            AdminBadge.Visibility         = System.Windows.Visibility.Visible;
            ApplyJsonButton.Visibility    = System.Windows.Visibility.Visible;
            SaveTemplateButton.Visibility = System.Windows.Visibility.Visible;
            LoadTemplateButton.Visibility = System.Windows.Visibility.Visible;
            RawJsonText.IsReadOnly        = false;

            // Unlock every grid (key + derived columns stay locked via the
            // per-column IsReadOnly set in BuildColumns). Hook each grid's
            // CellEditEnding to push edits straight into the typed model
            // and re-serialise the JSON tab as a live preview.
            foreach (var g in AllEditableGrids())
            {
                g.IsReadOnly       = false;
                g.CellEditEnding  += Grid_CellEditEnding;
            }
        }

        BuildColumns();
        LoadData();
    }

    private IEnumerable<DataGrid> AllEditableGrids() => new[]
    {
        GridOptions, GridSubOptions, GridValues,
        GridContainers, GridGroups,
        GridSettings, GridWallMappings,
    };

    // -------------------------------------------------------------------------
    // Column setup
    // -------------------------------------------------------------------------

    private void BuildColumns()
    {
        // Key / derived columns are always isReadOnly:true even in admin mode.
        // Code columns are dictionary keys (renames need careful FK fixup,
        // not in scope here — admins edit those in the Raw JSON tab).
        // ValueCount / OptionsCount / GroupsCount are derived from other
        // sections so direct editing isn't meaningful.

        AddColumn(GridOptions, "Code",        nameof(OptionRow.Code),         150, isReadOnly: true);
        AddColumn(GridOptions, "Description", nameof(OptionRow.Description),  220);
        AddColumn(GridOptions, "Category",    nameof(OptionRow.Category),      90);
        AddColumn(GridOptions, "Location",    nameof(OptionRow.Location),      80);
        AddColumn(GridOptions, "Required",    nameof(OptionRow.Required),      80);
        AddColumn(GridOptions, "No Container", nameof(OptionRow.NoContainer),   95);
        AddColumn(GridOptions, "Role",        nameof(OptionRow.Role),          80);
        AddColumn(GridOptions, "Values",      nameof(OptionRow.ValueCount),    70, isReadOnly: true);

        AddColumn(GridSubOptions, "Code",        nameof(SubOptionRow.Code),         150, isReadOnly: true);
        AddColumn(GridSubOptions, "Description", nameof(SubOptionRow.Description),  200);
        AddColumn(GridSubOptions, "Category",    nameof(SubOptionRow.Category),      90);
        AddColumn(GridSubOptions, "Location",    nameof(SubOptionRow.Location),      80);
        AddColumn(GridSubOptions, "Parent",      nameof(SubOptionRow.Parent),       130);
        AddColumn(GridSubOptions, "Universal",   nameof(SubOptionRow.Universal),     80);
        AddColumn(GridSubOptions, "Required",    nameof(SubOptionRow.Required),      80);
        AddColumn(GridSubOptions, "No Container", nameof(SubOptionRow.NoContainer),   95);
        AddColumn(GridSubOptions, "Role",        nameof(SubOptionRow.Role),          80);
        AddColumn(GridSubOptions, "Values",      nameof(SubOptionRow.ValueCount),    70, isReadOnly: true);

        // Values rows are flattened (OptionCode + ValueName form the composite
        // key into Options/SubOptions → OptionValues). Both keys read-only.
        AddColumn(GridValues, "Option Code",   nameof(ValueRow.OptionCode),    150, isReadOnly: true);
        AddColumn(GridValues, "Value Name",    nameof(ValueRow.ValueName),     150, isReadOnly: true);
        AddColumn(GridValues, "Dependent",     nameof(ValueRow.Dependent),      90);
        AddColumn(GridValues, "Is Base",       nameof(ValueRow.IsBase),         80);
        AddColumn(GridValues, "Parent Value",  nameof(ValueRow.ParentValue),   170);
        AddColumn(GridValues, "Host Element",  nameof(ValueRow.HostElementId), 110);
        AddColumn(GridValues, "Width",         nameof(ValueRow.Width),          90);
        AddColumn(GridValues, "Height",        nameof(ValueRow.Height),         90);

        AddColumn(GridContainers, "Code",      nameof(ContainerRow.Code),       180, isReadOnly: true);
        AddColumn(GridContainers, "Zone",      nameof(ContainerRow.Zone),        70);
        AddColumn(GridContainers, "Option",    nameof(ContainerRow.OptionCode), 130);
        AddColumn(GridContainers, "Value",     nameof(ContainerRow.ValueName),  120);
        AddColumn(GridContainers, "Loc",       nameof(ContainerRow.Location),    50);
        AddColumn(GridContainers, "X (mm)",    nameof(ContainerRow.X),           90);
        AddColumn(GridContainers, "Y (mm)",    nameof(ContainerRow.Y),           90);
        AddColumn(GridContainers, "Width",     nameof(ContainerRow.Width),       90);
        AddColumn(GridContainers, "Height",    nameof(ContainerRow.Height),      90);
        AddColumn(GridContainers, "Dependent", nameof(ContainerRow.Dependent),   80);
        AddColumn(GridContainers, "View ID",   nameof(ContainerRow.ViewId),      90);

        AddColumn(GridGroups, "Code",        nameof(GroupRow.Code),         150, isReadOnly: true);
        AddColumn(GridGroups, "Description", nameof(GroupRow.Description),  200);
        AddColumn(GridGroups, "Category",    nameof(GroupRow.Category),      90);
        AddColumn(GridGroups, "Value",       nameof(GroupRow.Value),        110);
        AddColumn(GridGroups, "Options",     nameof(GroupRow.OptionsCount),  80, isReadOnly: true);
        AddColumn(GridGroups, "Groups",      nameof(GroupRow.GroupsCount),   80, isReadOnly: true);

        AddColumn(GridSettings, "Setting", nameof(SettingRow.Name),  220, isReadOnly: true);
        AddColumn(GridSettings, "Value",   nameof(SettingRow.Value), 320);

        AddColumn(GridWallMappings, "Material ID",       nameof(WallTypeMappingRow.MaterialID),     110);
        AddColumn(GridWallMappings, "Option Value",      nameof(WallTypeMappingRow.OptionValue),    260);
        AddColumn(GridWallMappings, "Target Wall Type",  nameof(WallTypeMappingRow.TargetWallType), 320);
    }

    private static void AddColumn(DataGrid grid, string header, string bindingPath, double width, bool isReadOnly = false)
    {
        grid.Columns.Add(new DataGridTextColumn
        {
            Header     = header,
            Binding    = new Binding(bindingPath) { UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged },
            Width      = new DataGridLength(width),
            IsReadOnly = isReadOnly
        });
    }

    // -------------------------------------------------------------------------
    // Data loading
    // -------------------------------------------------------------------------

    private void LoadData()
    {
        StatusText.Text = "Loading…";
        _rawJson   = _storage.LoadAsJson(_doc)?.ToIndentedJson();
        RawJsonText.Text = _rawJson ?? string.Empty;

        try
        {
            _typedData = _storage.Load(_doc);
        }
        catch (InvalidOperationException ex)
        {
            // Typed parse failed but we still have the raw JSON. Show what we
            // can and surface the error so the user knows why grids are empty.
            _typedData = null;
            StatusText.Text = "Typed parse failed — see Raw JSON tab.";
            MessageBox.Show(
                this,
                "Typed parse of CT | Revit data failed:\n\n" + ex.Message
                + "\n\nThe Raw JSON tab still shows the document. Other tabs "
                + "are empty until the schema POCOs are updated.",
                "Schema Viewer",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            ClearAllGrids();
            return;
        }

        if (_typedData == null)
        {
            StatusText.Text     = "No CT | Revit data found in this project.";
            SubtitleText.Text   = "No data stored";
            ClearAllGrids();
            return;
        }

        Populate(_typedData);
        SubtitleText.Text =
            $"{_typedData.Options.Count} Options | "
          + $"{_typedData.SubOptions.Count} SubOptions | "
          + $"{_typedData.Containers.Count} Containers | "
          + $"{_typedData.Groups.Count} Groups";
        StatusText.Text = "Loaded successfully";
    }

    private void ClearAllGrids()
    {
        GridOptions.ItemsSource      = null;
        GridSubOptions.ItemsSource   = null;
        GridValues.ItemsSource       = null;
        GridContainers.ItemsSource   = null;
        GridGroups.ItemsSource       = null;
        GridSettings.ItemsSource     = null;
        GridWallMappings.ItemsSource = null;
    }

    private void Populate(LogicGraphData data)
    {
        // ---- Options ---------------------------------------------------------
        var optionRows = data.Options
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new OptionRow
            {
                Code        = kv.Key,
                Description = kv.Value.Description,
                Category    = kv.Value.Category,
                Location    = kv.Value.Location,
                Required    = RowFormat.YesOrBlank(kv.Value.Required),
                NoContainer = RowFormat.YesOrBlank(kv.Value.NoContainer),
                Role        = RowFormat.Role(kv.Value.Role),
                ValueCount  = kv.Value.OptionValues.Count,
            })
            .ToList();
        GridOptions.ItemsSource = optionRows;

        // ---- SubOptions ------------------------------------------------------
        var subOptionRows = data.SubOptions
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new SubOptionRow
            {
                Code        = kv.Key,
                Description = kv.Value.Description,
                Category    = kv.Value.Category,
                Location    = kv.Value.Location,
                Parent      = kv.Value.ParentOption ?? string.Empty,
                Universal   = RowFormat.YesOrBlank(kv.Value.Universal),
                Required    = RowFormat.YesOrBlank(kv.Value.Required),
                NoContainer = RowFormat.YesOrBlank(kv.Value.NoContainer),
                Role        = RowFormat.Role(kv.Value.Role),
                ValueCount  = kv.Value.OptionValues.Count,
            })
            .ToList();
        GridSubOptions.ItemsSource = subOptionRows;

        // ---- Values (flattened from Options + SubOptions) -------------------
        var valueRows = new List<ValueRow>();
        foreach (var (optCode, opt) in data.Options.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var (valueName, value) in opt.OptionValues.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                valueRows.Add(new ValueRow
                {
                    OptionCode    = optCode,
                    ValueName     = valueName,
                    Dependent     = RowFormat.YesOrBlank(value.Dependent),
                    IsBase        = RowFormat.YesOrBlank(value.IsBase),
                    ParentValue   = RowFormat.Trim(value.ParentValue),
                    HostElementId = RowFormat.IntOrBlank(value.HostElementId),
                    Width         = RowFormat.Mm(value.Width),
                    Height        = RowFormat.Mm(value.Height),
                });
        }
        foreach (var (optCode, opt) in data.SubOptions.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var (valueName, value) in opt.OptionValues.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                valueRows.Add(new ValueRow
                {
                    OptionCode    = optCode + " (Sub)",
                    ValueName     = valueName,
                    Dependent     = RowFormat.YesOrBlank(value.Dependent),
                    IsBase        = RowFormat.YesOrBlank(value.IsBase),
                    ParentValue   = RowFormat.Trim(value.ParentValue),
                    HostElementId = RowFormat.IntOrBlank(value.HostElementId),
                    Width         = RowFormat.Mm(value.Width),
                    Height        = RowFormat.Mm(value.Height),
                });
        }
        GridValues.ItemsSource = valueRows;

        // ---- Containers ------------------------------------------------------
        var containerRows = data.Containers
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new ContainerRow
            {
                Code       = kv.Key,
                Zone       = kv.Value.Zone,
                OptionCode = kv.Value.OptionCode,
                ValueName  = kv.Value.ValueName,
                Location   = RowFormat.Trim(kv.Value.Location),
                X          = RowFormat.Mm(kv.Value.X),
                Y          = RowFormat.Mm(kv.Value.Y),
                Width      = RowFormat.Mm(kv.Value.Width),
                Height     = RowFormat.Mm(kv.Value.Height),
                Dependent  = RowFormat.YesOrBlank(kv.Value.Dependent),
                ViewId     = RowFormat.IntOrBlank(kv.Value.ViewId),
            })
            .ToList();
        GridContainers.ItemsSource = containerRows;

        // ---- Groups ----------------------------------------------------------
        var groupRows = data.Groups
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new GroupRow
            {
                Code         = kv.Key,
                Description  = kv.Value.Description,
                Category     = kv.Value.Category,
                Value        = kv.Value.Value,
                OptionsCount = kv.Value.ContainedOptions.Count,
                GroupsCount  = kv.Value.ContainedGroups.Count,
            })
            .ToList();
        GridGroups.ItemsSource = groupRows;

        // ---- Settings (ContainerSettings + GraphLayout summary) -------------
        var settingsRows = new List<SettingRow>();
        if (data.ContainerSettings is { } cs)
        {
            settingsRows.Add(new SettingRow("ContainerSettings.ContainerWidth",  RowFormat.Mm(cs.ContainerWidth)));
            settingsRows.Add(new SettingRow("ContainerSettings.ContainerHeight", RowFormat.Mm(cs.ContainerHeight)));
            settingsRows.Add(new SettingRow("ContainerSettings.CoreCenterX",     RowFormat.Mm(cs.CoreCenterX)));
            settingsRows.Add(new SettingRow("ContainerSettings.CoreCenterY",     RowFormat.Mm(cs.CoreCenterY)));
            settingsRows.Add(new SettingRow("ContainerSettings.CropWidth",       RowFormat.Mm(cs.CropWidth)));
            settingsRows.Add(new SettingRow("ContainerSettings.CropHeight",      RowFormat.Mm(cs.CropHeight)));
            settingsRows.Add(new SettingRow("ContainerSettings.LayoutMode",      cs.LayoutMode ?? string.Empty));
            settingsRows.Add(new SettingRow("ContainerSettings.ModelFrontFaces", cs.ModelFrontFaces ?? string.Empty));
            settingsRows.Add(new SettingRow("ContainerSettings.ModelGarageSide", cs.ModelGarageSide ?? string.Empty));
            settingsRows.Add(new SettingRow("ContainerSettings.GeneratedAt",     cs.GeneratedAt ?? string.Empty));
            if (!string.IsNullOrEmpty(cs.LastUpdated))
                settingsRows.Add(new SettingRow("ContainerSettings.LastUpdated", cs.LastUpdated));
        }
        if (data.GraphLayout is { } gl)
        {
            settingsRows.Add(new SettingRow("GraphLayout.nodeIdCounter",       gl.NodeIdCounter.ToString()));
            settingsRows.Add(new SettingRow("GraphLayout.groupIdCounter",      gl.GroupIdCounter.ToString()));
            settingsRows.Add(new SettingRow("GraphLayout.connectionIdCounter", gl.ConnectionIdCounter.ToString()));
            settingsRows.Add(new SettingRow("GraphLayout.nodes",       $"{gl.Nodes?.Count ?? 0} nodes"));
            settingsRows.Add(new SettingRow("GraphLayout.groups",      $"{gl.Groups?.Count ?? 0} groups"));
            settingsRows.Add(new SettingRow("GraphLayout.connections", $"{gl.Connections?.Count ?? 0} connections"));
        }
        if (data.Settings is { } s)
        {
            settingsRows.Add(new SettingRow("Settings.PreserveElementIDsInGroups", s.PreserveElementIDsInGroups.ToString()));
            settingsRows.Add(new SettingRow("Settings.AddGridlinesToContainers",   s.AddGridlinesToContainers.ToString()));
            settingsRows.Add(new SettingRow("Settings.MasterSetTitleBlock",        s.MasterSetTitleBlock));
            settingsRows.Add(new SettingRow("Settings.GenerateViewForNewLevels",   s.GenerateViewForNewLevels.ToString()));
            settingsRows.Add(new SettingRow("Settings.ModelFrontFaces",            s.ModelFrontFaces));
            settingsRows.Add(new SettingRow("Settings.ModelGarageSide",            s.ModelGarageSide));
        }
        GridSettings.ItemsSource = settingsRows;

        // ---- Wall Type Mappings ---------------------------------------------
        var wallRows = new List<WallTypeMappingRow>();
        if (data.WallTypeMappings is { } wt)
        {
            wallRows.Add(new WallTypeMappingRow(
                MaterialID:     "—",
                OptionValue:    $"Enabled: {RowFormat.YesOrBlank(wt.Enabled)}",
                TargetWallType: $"Placeholder: {wt.PlaceholderWallType}"));
            foreach (var m in wt.Mappings)
                wallRows.Add(new WallTypeMappingRow(
                    MaterialID:     m.MaterialID?.ToString() ?? string.Empty,
                    OptionValue:    m.OptionValue,
                    TargetWallType: m.TargetWallType));
        }
        GridWallMappings.ItemsSource = wallRows;
    }

    // -------------------------------------------------------------------------
    // Toolbar handlers
    // -------------------------------------------------------------------------

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadData();

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void ExportJson_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_rawJson))
        {
            MessageBox.Show(this, "No data to export.", "Export", MessageBoxButton.OK);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter   = "JSON files (*.json)|*.json",
            FileName = $"CTR_Schema_{DateTime.Now:yyyyMMdd_HHmmss}.json"
        };
        if (dialog.ShowDialog(this) == true)
        {
            File.WriteAllText(dialog.FileName, _rawJson);
            StatusText.Text = $"Exported to {Path.GetFileName(dialog.FileName)}";
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var selected = TabControl.SelectedItem as TabItem;
        string text = BuildClipboardText(selected);
        if (string.IsNullOrEmpty(text))
        {
            StatusText.Text = "Nothing to copy on this tab.";
            return;
        }

        Clipboard.SetText(text);
        StatusText.Text = "Tab data copied to clipboard.";
    }

    // -------------------------------------------------------------------------
    // Admin actions — only reachable when CtrAdminMode.IsUnlocked.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Parse the Raw JSON textbox and overwrite the active project's
    /// ExtensibleStorage with it. This is destructive — every section of
    /// the schema is replaced. Confirmation required.
    /// </summary>
    private void ApplyJson_Click(object sender, RoutedEventArgs e)
    {
        string text = RawJsonText.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            MessageBox.Show(this, "The Raw JSON tab is empty — nothing to apply.",
                "Apply JSON", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        JsonObject? parsed;
        try
        {
            parsed = JsonNode.Parse(text) as JsonObject;
            if (parsed == null) throw new InvalidOperationException("Top-level must be a JSON object.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "JSON parse failed:\n\n" + ex.Message,
                "Apply JSON", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var confirm = MessageBox.Show(this,
            "Overwrite the active project's CT | Revit schema with this JSON?\n\n"
          + "This replaces every section (Options, SubOptions, Containers, "
          + "GraphLayout, Actions, Settings, Categories, ...) in one transaction. "
          + "It can only be undone via Revit's Undo stack.",
            "Confirm Apply",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            using var t = new Transaction(_doc, "CT | Revit: Apply Admin JSON");
            t.Start();
            _storage.SaveJson(_doc, parsed);
            t.Commit();
            StatusText.Text = "Applied JSON to project storage. Refreshing…";
            LoadData();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Apply failed:\n\n" + ex.Message,
                "Apply JSON", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Write the Raw JSON textbox to the shared library's template file
    /// (<c>&lt;library&gt;\_CT | Revit\schema_template.json</c>). New projects
    /// without CT | Revit data can later seed from this file.
    /// </summary>
    private void SaveTemplate_Click(object sender, RoutedEventArgs e)
    {
        string text = RawJsonText.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            MessageBox.Show(this, "The Raw JSON tab is empty — nothing to save.",
                "Save Template", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Validate up front — don't overwrite a working template with junk.
        try { JsonNode.Parse(text); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "JSON parse failed — won't write an invalid template:\n\n" + ex.Message,
                "Save Template", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string? targetPath = SchemaTemplateStorage.GetTemplatePath();
        if (targetPath == null)
        {
            MessageBox.Show(this,
                "No family library configured. Set the library path in the Family Browser pane first.",
                "Save Template", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(this,
            $"Save this schema as the default template?\n\nDestination:\n{targetPath}",
            "Save Template",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            SchemaTemplateStorage.SaveTemplate(text);
            StatusText.Text = "Saved template: " + targetPath;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Save template failed:\n\n" + ex.Message,
                "Save Template", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // -------------------------------------------------------------------------
    // Inline grid editing — admin mode
    //
    // Each grid's CellEditEnding fires on commit. We defer past the binding's
    // own write-back via Dispatcher.BeginInvoke at Background priority, then
    // rebuild the affected section of _typedData from the row collection and
    // re-serialise the JSON tab. The existing "Apply JSON to Project" button
    // commits the in-memory edits to ExtensibleStorage.
    // -------------------------------------------------------------------------

    private void Grid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit) return;

        // Defer so WPF's two-way binding has actually written the new value
        // into the row property before we read it back.
        Dispatcher.BeginInvoke(
            new Action(SyncGridsToTypedDataAndJson),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// Walk every editable grid's rows back into <see cref="_typedData"/>,
    /// preserving fields that aren't represented as columns (e.g. each
    /// OptionData's OptionValues dictionary). Then re-serialise to the
    /// Raw JSON tab so the admin sees a live preview of what will commit.
    /// </summary>
    private void SyncGridsToTypedDataAndJson()
    {
        if (_typedData == null) return;

        try
        {
            ApplyOptionsRowsToData();
            ApplySubOptionsRowsToData();
            ApplyValueRowsToData();
            ApplyContainerRowsToData();
            ApplyGroupRowsToData();
            ApplySettingRowsToData();
            ApplyWallMappingRowsToData();

            // Re-serialise to the JSON tab — live preview for Apply JSON.
            _rawJson = JsonSerializer.Serialize(_typedData, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            });
            RawJsonText.Text = _rawJson;
            StatusText.Text  = "Edited — click 'Apply JSON to Project' to commit."
                             + BaseFlagWarning()
                             + RoleWarning();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Sync failed: " + ex.Message;
        }
    }

    /// <summary>
    /// The admin grid doesn't enforce invariants, but at most one base value
    /// per option is what the Base House toggle expects — flag violations in
    /// the status bar without blocking the edit.
    /// </summary>
    private string BaseFlagWarning()
    {
        var offenders = new List<string>();
        void Check(string code, Dictionary<string, OptionValue> values)
        {
            if (values.Count(v => v.Value.IsBase) > 1) offenders.Add(code);
        }
        foreach (var (code, opt) in _typedData!.Options)    Check(code, opt.OptionValues);
        foreach (var (code, sub) in _typedData!.SubOptions) Check(code, sub.OptionValues);

        return offenders.Count == 0
            ? string.Empty
            : $"  ⚠ Multiple base values on: {string.Join(", ", offenders)} (Base House expects one per option).";
    }

    /// <summary>
    /// A Drawing option is placed by moving its container into the Core, so
    /// "No Container" on it means nothing would ever be drawn — flag it like
    /// the base-flag check (the Logic Graph flyout shows the same warning).
    /// </summary>
    private string RoleWarning()
    {
        var offenders = _typedData!.Options
            .Where(kv => OptionRoles.IsDrawing(kv.Value.Role) && kv.Value.NoContainer)
            .Select(kv => kv.Key)
            .Concat(_typedData!.SubOptions
                .Where(kv => OptionRoles.IsDrawing(kv.Value.Role) && kv.Value.NoContainer)
                .Select(kv => kv.Key))
            .ToList();

        return offenders.Count == 0
            ? string.Empty
            : $"  ⚠ Drawing option(s) marked No Container: {string.Join(", ", offenders)} (a drawing needs a container).";
    }

    private void ApplyOptionsRowsToData()
    {
        if (GridOptions.ItemsSource is not IEnumerable<OptionRow> rows) return;
        foreach (var row in rows)
        {
            if (!_typedData!.Options.TryGetValue(row.Code, out var entry)) continue;
            entry.Description = row.Description;
            entry.Category    = row.Category;
            entry.Location    = row.Location;
            entry.Required    = RowFormat.ParseYesOrBlank(row.Required);
            entry.NoContainer = RowFormat.ParseYesOrBlank(row.NoContainer);
            entry.Role        = RowFormat.ParseRole(row.Role);
        }
    }

    private void ApplySubOptionsRowsToData()
    {
        if (GridSubOptions.ItemsSource is not IEnumerable<SubOptionRow> rows) return;
        foreach (var row in rows)
        {
            if (!_typedData!.SubOptions.TryGetValue(row.Code, out var entry)) continue;
            entry.Description  = row.Description;
            entry.Category     = row.Category;
            entry.Location     = row.Location;
            entry.ParentOption = string.IsNullOrWhiteSpace(row.Parent) ? null : row.Parent;
            entry.Universal    = RowFormat.ParseYesOrBlank(row.Universal);
            entry.Required     = RowFormat.ParseYesOrBlank(row.Required);
            entry.NoContainer  = RowFormat.ParseYesOrBlank(row.NoContainer);
            entry.Role         = RowFormat.ParseRole(row.Role);
        }
    }

    private void ApplyValueRowsToData()
    {
        if (GridValues.ItemsSource is not IEnumerable<ValueRow> rows) return;
        foreach (var row in rows)
        {
            // Value rows can come from either Options or SubOptions; "(Sub)"
            // suffix on the OptionCode column tells us which.
            string code   = row.OptionCode;
            bool   isSub  = code.EndsWith(" (Sub)", StringComparison.Ordinal);
            if (isSub) code = code[..^" (Sub)".Length];

            IReadOnlyDictionary<string, OptionValue> values = isSub
                ? (_typedData!.SubOptions.TryGetValue(code, out var so) ? so.OptionValues : new Dictionary<string, OptionValue>())
                : (_typedData!.Options.TryGetValue(code,    out var op) ? op.OptionValues : new Dictionary<string, OptionValue>());

            if (!values.TryGetValue(row.ValueName, out var val)) continue;
            val.Dependent     = RowFormat.ParseYesOrBlank(row.Dependent);
            val.IsBase        = RowFormat.ParseYesOrBlank(row.IsBase);
            string? newParent = string.IsNullOrWhiteSpace(row.ParentValue) ? null : row.ParentValue;
            if (!string.Equals(newParent, val.ParentValue, StringComparison.Ordinal))
            {
                // The Solver and the export read ParentValues before ParentValue,
                // so an edited parent replaces the old one there too (other
                // parents of a multi-parent value are kept); blank clears both.
                var others = (val.ParentValues ?? new List<string>())
                    .Where(p => !string.Equals(p, val.ParentValue, StringComparison.Ordinal)
                             && !string.Equals(p, newParent, StringComparison.Ordinal))
                    .ToList();
                val.ParentValues = newParent == null ? null : new List<string> { newParent }.Concat(others).ToList();
            }
            val.ParentValue   = newParent;
            val.HostElementId = RowFormat.ParseIntOrNull(row.HostElementId);
            val.Width         = RowFormat.ParseMmOrNull(row.Width);
            val.Height        = RowFormat.ParseMmOrNull(row.Height);
        }
    }

    private void ApplyContainerRowsToData()
    {
        if (GridContainers.ItemsSource is not IEnumerable<ContainerRow> rows) return;
        foreach (var row in rows)
        {
            if (!_typedData!.Containers.TryGetValue(row.Code, out var entry)) continue;
            entry.Zone       = row.Zone;
            entry.OptionCode = row.OptionCode;
            entry.ValueName  = row.ValueName;
            entry.Location   = string.IsNullOrWhiteSpace(row.Location) ? null : row.Location;
            entry.X          = RowFormat.ParseMm(row.X);
            entry.Y          = RowFormat.ParseMm(row.Y);
            entry.Width      = RowFormat.ParseMm(row.Width);
            entry.Height     = RowFormat.ParseMm(row.Height);
            entry.Dependent  = RowFormat.ParseYesOrBlank(row.Dependent);
            entry.ViewId     = RowFormat.ParseIntOrNull(row.ViewId);
        }
    }

    private void ApplyGroupRowsToData()
    {
        if (GridGroups.ItemsSource is not IEnumerable<GroupRow> rows) return;
        foreach (var row in rows)
        {
            if (!_typedData!.Groups.TryGetValue(row.Code, out var entry)) continue;
            entry.Description = row.Description;
            entry.Category    = row.Category;
            entry.Value       = row.Value;
        }
    }

    /// <summary>
    /// Settings rows are a flat key/value list across multiple typed objects
    /// (ContainerSettings, GraphLayout, CtrSettings). Each row's Name
    /// looks like "ContainerSettings.ContainerWidth" — we route by prefix.
    /// Synthetic / derived rows ("GraphLayout.nodes" → "N nodes") are skipped.
    /// </summary>
    private void ApplySettingRowsToData()
    {
        if (GridSettings.ItemsSource is not IEnumerable<SettingRow> rows) return;

        foreach (var row in rows)
        {
            string key = row.Name;
            string val = row.Value;

            if (key.StartsWith("ContainerSettings.", StringComparison.Ordinal)
                && _typedData!.ContainerSettings is { } cs)
            {
                switch (key)
                {
                    case "ContainerSettings.ContainerWidth":  cs.ContainerWidth  = RowFormat.ParseMm(val); break;
                    case "ContainerSettings.ContainerHeight": cs.ContainerHeight = RowFormat.ParseMm(val); break;
                    case "ContainerSettings.CoreCenterX":     cs.CoreCenterX     = RowFormat.ParseMm(val); break;
                    case "ContainerSettings.CoreCenterY":     cs.CoreCenterY     = RowFormat.ParseMm(val); break;
                    case "ContainerSettings.CropWidth":       cs.CropWidth       = RowFormat.ParseMm(val); break;
                    case "ContainerSettings.CropHeight":      cs.CropHeight      = RowFormat.ParseMm(val); break;
                    case "ContainerSettings.LayoutMode":      cs.LayoutMode      = NullIfBlank(val);       break;
                    case "ContainerSettings.ModelFrontFaces": cs.ModelFrontFaces = NullIfBlank(val);       break;
                    case "ContainerSettings.ModelGarageSide": cs.ModelGarageSide = NullIfBlank(val);       break;
                    case "ContainerSettings.GeneratedAt":     cs.GeneratedAt     = NullIfBlank(val);       break;
                    case "ContainerSettings.LastUpdated":     cs.LastUpdated     = NullIfBlank(val);       break;
                }
            }
            else if (key.StartsWith("Settings.", StringComparison.Ordinal)
                  && _typedData!.Settings is { } s)
            {
                switch (key)
                {
                    case "Settings.PreserveElementIDsInGroups": s.PreserveElementIDsInGroups = ParseBool(val); break;
                    case "Settings.AddGridlinesToContainers":   s.AddGridlinesToContainers   = ParseBool(val); break;
                    case "Settings.MasterSetTitleBlock":        s.MasterSetTitleBlock        = val;          break;
                    case "Settings.GenerateViewForNewLevels":   s.GenerateViewForNewLevels   = ParseBool(val); break;
                    case "Settings.ModelFrontFaces":            s.ModelFrontFaces            = val;          break;
                    case "Settings.ModelGarageSide":            s.ModelGarageSide            = val;          break;
                }
            }
            else if (key.StartsWith("GraphLayout.", StringComparison.Ordinal)
                  && _typedData!.GraphLayout is { } gl)
            {
                switch (key)
                {
                    case "GraphLayout.nodeIdCounter":       gl.NodeIdCounter       = ParseIntOrZero(val); break;
                    case "GraphLayout.groupIdCounter":      gl.GroupIdCounter      = ParseIntOrZero(val); break;
                    case "GraphLayout.connectionIdCounter": gl.ConnectionIdCounter = ParseIntOrZero(val); break;
                    // .nodes / .groups / .connections are derived display strings, skip.
                }
            }
        }
    }

    /// <summary>
    /// Wall-type rows: the synthetic header row ("—") carries the Enabled flag
    /// and placeholder type; subsequent rows are the actual mappings. Rebuild
    /// the Mappings list from those rows on each sync.
    /// </summary>
    private void ApplyWallMappingRowsToData()
    {
        if (GridWallMappings.ItemsSource is not IEnumerable<WallTypeMappingRow> rows) return;
        if (_typedData!.WallTypeMappings == null) return;

        var wt = _typedData.WallTypeMappings;
        var newMappings = new List<WallTypeMapping>();
        foreach (var row in rows)
        {
            if (row.MaterialID == "—")
            {
                // Header row — parse the synthetic strings if the admin
                // edited them. Format is "Enabled: <Yes/blank>" and
                // "Placeholder: <name>".
                if (row.OptionValue.StartsWith("Enabled:", StringComparison.Ordinal))
                {
                    string after = row.OptionValue.Substring("Enabled:".Length).Trim();
                    wt.Enabled = RowFormat.ParseYesOrBlank(after);
                }
                if (row.TargetWallType.StartsWith("Placeholder:", StringComparison.Ordinal))
                {
                    wt.PlaceholderWallType = row.TargetWallType.Substring("Placeholder:".Length).Trim();
                }
                continue;
            }
            if (string.IsNullOrWhiteSpace(row.OptionValue) && string.IsNullOrWhiteSpace(row.TargetWallType))
                continue;
            newMappings.Add(new WallTypeMapping
            {
                OptionValue    = row.OptionValue,
                MaterialID     = RowFormat.ParseIntOrNull(row.MaterialID),
                TargetWallType = row.TargetWallType,
            });
        }
        wt.Mappings = newMappings;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static bool    ParseBool(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string v = value.Trim().ToLowerInvariant();
        return v is "true" or "yes" or "y" or "1";
    }
    private static int     ParseIntOrZero(string? value) => RowFormat.ParseIntOrNull(value) ?? 0;

    /// <summary>
    /// Pull the shared template into the Raw JSON tab so the admin can
    /// review (and optionally Apply) it without leaving Revit.
    /// </summary>
    private void LoadTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (!SchemaTemplateStorage.TemplateExists())
        {
            string? expected = SchemaTemplateStorage.GetTemplatePath();
            MessageBox.Show(this,
                "No schema template found.\n\nExpected at:\n" + (expected ?? "(no library configured)"),
                "Load Template", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string? text = SchemaTemplateStorage.LoadTemplate();
        if (text == null)
        {
            MessageBox.Show(this, "Failed to read the template file.",
                "Load Template", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        RawJsonText.Text = text;
        TabControl.SelectedItem = TabRawJson;
        StatusText.Text = "Template loaded into editor — click 'Apply JSON to Project' to commit.";
    }

    /// <summary>
    /// Build tab-separated text for the active tab. Single switch so the
    /// column ordering and row → string mapping live in one place.
    /// </summary>
    private string BuildClipboardText(TabItem? selected)
    {
        if (selected == TabRawJson)
            return RawJsonText.Text;

        var sb = new StringBuilder();

        if (selected == TabOptions)
        {
            sb.AppendLine("Code\tDescription\tCategory\tLocation\tRequired\tNoContainer\tRole\tValues");
            foreach (var r in (IEnumerable<OptionRow>)GridOptions.ItemsSource ?? Enumerable.Empty<OptionRow>())
                sb.AppendLine($"{r.Code}\t{r.Description}\t{r.Category}\t{r.Location}\t{r.Required}\t{r.NoContainer}\t{r.Role}\t{r.ValueCount}");
        }
        else if (selected == TabSubOptions)
        {
            sb.AppendLine("Code\tDescription\tCategory\tLocation\tParent\tUniversal\tRequired\tNoContainer\tRole\tValues");
            foreach (var r in (IEnumerable<SubOptionRow>)GridSubOptions.ItemsSource ?? Enumerable.Empty<SubOptionRow>())
                sb.AppendLine($"{r.Code}\t{r.Description}\t{r.Category}\t{r.Location}\t{r.Parent}\t{r.Universal}\t{r.Required}\t{r.NoContainer}\t{r.Role}\t{r.ValueCount}");
        }
        else if (selected == TabValues)
        {
            sb.AppendLine("OptionCode\tValueName\tDependent\tIsBase\tParentValue\tHostElementId\tWidth\tHeight");
            foreach (var r in (IEnumerable<ValueRow>)GridValues.ItemsSource ?? Enumerable.Empty<ValueRow>())
                sb.AppendLine($"{r.OptionCode}\t{r.ValueName}\t{r.Dependent}\t{r.IsBase}\t{r.ParentValue}\t{r.HostElementId}\t{r.Width}\t{r.Height}");
        }
        else if (selected == TabContainers)
        {
            sb.AppendLine("Code\tZone\tOption\tValue\tLocation\tX\tY\tWidth\tHeight\tDependent\tViewId");
            foreach (var r in (IEnumerable<ContainerRow>)GridContainers.ItemsSource ?? Enumerable.Empty<ContainerRow>())
                sb.AppendLine($"{r.Code}\t{r.Zone}\t{r.OptionCode}\t{r.ValueName}\t{r.Location}\t{r.X}\t{r.Y}\t{r.Width}\t{r.Height}\t{r.Dependent}\t{r.ViewId}");
        }
        else if (selected == TabGroups)
        {
            sb.AppendLine("Code\tDescription\tCategory\tValue\tOptions\tGroups");
            foreach (var r in (IEnumerable<GroupRow>)GridGroups.ItemsSource ?? Enumerable.Empty<GroupRow>())
                sb.AppendLine($"{r.Code}\t{r.Description}\t{r.Category}\t{r.Value}\t{r.OptionsCount}\t{r.GroupsCount}");
        }
        else if (selected == TabSettings)
        {
            sb.AppendLine("Setting\tValue");
            foreach (var r in (IEnumerable<SettingRow>)GridSettings.ItemsSource ?? Enumerable.Empty<SettingRow>())
                sb.AppendLine($"{r.Name}\t{r.Value}");
        }
        else if (selected == TabWallMappings)
        {
            sb.AppendLine("MaterialID\tOptionValue\tTargetWallType");
            foreach (var r in (IEnumerable<WallTypeMappingRow>)GridWallMappings.ItemsSource ?? Enumerable.Empty<WallTypeMappingRow>())
                sb.AppendLine($"{r.MaterialID}\t{r.OptionValue}\t{r.TargetWallType}");
        }

        return sb.ToString();
    }
}
