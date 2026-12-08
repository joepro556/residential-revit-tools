// =============================================================================
// CTR.App — OptionViewModel
// =============================================================================
// One radio-button group: a labelled option (with optional "required" marker
// and depth-based indent) plus its mutually-exclusive values. Holds the
// authoritative SelectedValueName (null = "None"). Children project their
// IsSelected from this property so there's only ever one source of truth
// per group, and WPF's GroupName mutex doesn't fight the VM.
// =============================================================================

using System.Collections.ObjectModel;
using System.Windows;
using CTR.Core.Solver;

namespace CTR.App.UI.ViewModels;

public sealed class OptionViewModel : ViewModelBase
{
    private const double PixelsPerDepth = 15.0;

    public string OptionCode { get; }
    public string Category   { get; }
    public string GroupKey   { get; }
    public bool   IsRequired { get; }
    public int    Depth      { get; }
    public ObservableCollection<OptionValueViewModel> Values { get; } = new();

    public string Header           => OptionCode + (IsRequired ? "*" : "");
    public bool   IsDependentOption => Depth > 0;
    public Thickness HeaderMargin  => new(Depth * PixelsPerDepth, 0, 0, 4);
    public Thickness ValuesMargin  => new(Depth * PixelsPerDepth + PixelsPerDepth, 0, 0, 0);

    public event EventHandler? SelectionChanged;

    private string? _selectedValueName;
    /// <summary>
    /// The currently-selected real value name, or null for "None". Setting
    /// this raises <see cref="SelectionChanged"/>; the root VM uses that
    /// event to run the dependency cascade.
    /// </summary>
    public string? SelectedValueName
    {
        get => _selectedValueName;
        set
        {
            if (Set(ref _selectedValueName, value))
            {
                foreach (var v in Values) v.NotifyIsSelectedChanged();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public OptionViewModel(string optionCode, string category, bool isRequired, int depth)
    {
        OptionCode = optionCode;
        Category   = category;
        IsRequired = isRequired;
        Depth      = depth;
        GroupKey   = $"{category}-{optionCode}";
    }

    /// <summary>This option's current selection as an OptionValueKey, or null if "None" is selected.</summary>
    public OptionValueKey? GetSelectedKey() =>
        SelectedValueName is null ? null : new OptionValueKey(OptionCode, SelectedValueName);
}
