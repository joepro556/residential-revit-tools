// =============================================================================
// CTR.App — Container Tree View Model
// =============================================================================
// Backing item for the OptionSetsBrowser TreeView. Two kinds:
//   - Folder: a category grouping (STR / CAB / ELC / ...). No container data.
//   - Container: an individual Option:Value container. Renders as a clickable
//                "hyperlink" via the DataTemplate triggers in the XAML.
//
// HasGroups drives the green/gray status dot in the template. Items are
// immutable after construction — LoadContainers rebuilds the whole tree on
// every refresh — so there is no INotifyPropertyChanged plumbing here.
// (IsExpanded is two-way bound so folders start expanded; expansion state is
// intentionally reset by a refresh.)
// =============================================================================

using System.Collections.ObjectModel;
using System.Windows.Media;
using CTR.Core.Schema;

namespace CTR.App.DockablePanes;

public enum ContainerTreeItemType
{
    Folder,
    Container
}

public sealed class ContainerTreeItem
{
    public string                 Name          { get; init; } = string.Empty;
    public ContainerTreeItemType  ItemType      { get; init; } = ContainerTreeItemType.Folder;

    /// <summary>Value-code (container key in storage) for container rows. Null on folders.</summary>
    public string?                ContainerCode { get; init; }

    /// <summary>Full container record. Null on folders.</summary>
    public ContainerData?         ContainerData { get; init; }

    public ObservableCollection<ContainerTreeItem> Children { get; } = new();

    /// <summary>Leading icon for container (option) rows. Null on folders.</summary>
    public ImageSource? Icon { get; init; }

    /// <summary>Drives the green (populated) / gray (empty) status dot.</summary>
    public bool HasGroups { get; set; }

    /// <summary>Two-way bound by the TreeViewItem style; true so folders start expanded.</summary>
    public bool IsExpanded { get; set; } = true;

    // Bindings to the XAML triggers use the enum's string form ("Folder" or
    // "Container"); expose a string property to avoid converters.
    public string ItemTypeKey => ItemType.ToString();

    // ---------------------------------------------------------------------
    // Removed 2026-07-29: INotifyPropertyChanged machinery (backing fields +
    // PropertyChanged event). No property is ever mutated after construction
    // — the pane rebuilds the entire tree on refresh — so change
    // notifications never fired. Restore it if items ever become mutable
    // in place.
    // ---------------------------------------------------------------------
}
