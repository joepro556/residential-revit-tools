// =============================================================================
// CTR.App — CategoryViewModel
// =============================================================================
// One row in the solver dialog's category sidebar. Holds its options and a
// live SidebarLabel that includes a "selected / total" badge so the user can
// see per-category progress without switching panes.
// =============================================================================

using System.Collections.ObjectModel;

namespace CTR.App.UI.ViewModels;

public sealed class CategoryViewModel : ViewModelBase
{
    public string Name { get; }
    public ObservableCollection<OptionViewModel> Options { get; } = new();

    public int OptionCount => Options.Count;

    private int _selectedCount;
    /// <summary>Number of options in this category with a non-"None" selection.</summary>
    public int SelectedCount
    {
        get => _selectedCount;
        private set
        {
            if (Set(ref _selectedCount, value))
                Raise(nameof(SidebarLabel));
        }
    }

    /// <summary>"STR  (3 / 5)" — name plus selected-of-total badge.</summary>
    public string SidebarLabel => $"{Name}  ({SelectedCount} / {OptionCount})";

    public CategoryViewModel(string name)
    {
        Name = name;
    }

    /// <summary>Recompute SelectedCount from the current option selections.</summary>
    public void RefreshSelectedCount()
    {
        int n = 0;
        foreach (var o in Options)
            if (o.SelectedValueName != null) n++;
        SelectedCount = n;
    }
}
