// =============================================================================
// CTR.App — Family Tree View Model
// =============================================================================
// Backing item for the FamilyBrowser TreeView. Roles distinguished by ItemType:
//   - Folder:   a directory under the library / templates root. Has Children.
//   - Family:   a single .rfa file. FamilyPath set, Children empty.
//   - Template: a single .rft/.rte template file (Templates tab). FamilyPath
//               set to the template; double-click launches a new doc from it.
//   - SystemType: a system-family type from a standards .rvt (System tab —
//               wall types today). Name = the type name; FamilyPath = the
//               library .rvt the type is copied out of on insert.
//   - SystemSweepType: a wall sweep type (trim profile) from the same
//               standards .rvt (System tab, "Wall Sweeps" root). Insert
//               copies it in and starts the native Wall Sweep tool.
//
// Icons are loaded lazily by the pane (folder/library icons are shared; family
// thumbnails are extracted per-file by FamilyThumbnailExtractor).
// =============================================================================

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace CTR.App.DockablePanes;

public enum FamilyTreeItemType
{
    Folder,
    Family,
    Template,
    SystemType,
    SystemSweepType
}

public sealed class FamilyTreeItem : INotifyPropertyChanged
{
    public string                 Name       { get; init; } = string.Empty;
    public FamilyTreeItemType     ItemType   { get; init; } = FamilyTreeItemType.Folder;

    /// <summary>Absolute path to the .rfa (Family rows) or folder (used by some
    /// breadcrumb paths). Null when not applicable.</summary>
    public string?                FamilyPath { get; set; }

    public ObservableCollection<FamilyTreeItem> Children { get; } = new();

    private ImageSource? _icon;
    public ImageSource? Icon
    {
        get => _icon;
        set { if (!ReferenceEquals(_icon, value)) { _icon = value; OnPropertyChanged(); } }
    }

    /// <summary>Folder rows only — the glyphs shown collapsed vs. expanded.
    /// The <see cref="IsExpanded"/> setter swaps <see cref="Icon"/> between
    /// them so a folder visibly opens/closes as the user drills in.</summary>
    public ImageSource? CollapsedIcon { get; set; }
    public ImageSource? ExpandedIcon  { get; set; }

    public int IconWidth  { get; init; } = 20;
    public int IconHeight { get; init; } = 20;

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            OnPropertyChanged();

            // Folder rows swap their glyph to the open/closed variant.
            if (ItemType == FamilyTreeItemType.Folder)
            {
                var glyph = value ? ExpandedIcon : CollapsedIcon;
                if (glyph != null) Icon = glyph;
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// One row in the Family Types panel: the type <see cref="Name"/> plus a
/// formatted <see cref="Details"/> line of "Param: value" pairs read from the
/// family's type catalog (.txt). <see cref="Details"/> is empty when types come
/// from the .rfa itself (no catalog) — the panel hides the detail line then.
/// Must be public so WPF data binding can reach its properties.
/// </summary>
public sealed class FamilyTypeEntry
{
    public string Name    { get; init; } = string.Empty;
    public string Details { get; init; } = string.Empty;
    public bool   HasDetails => !string.IsNullOrEmpty(Details);
}
