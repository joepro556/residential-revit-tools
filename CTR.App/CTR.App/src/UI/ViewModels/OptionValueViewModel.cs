// =============================================================================
// CTR.App — OptionValueViewModel
// =============================================================================
// One radio button within an option group. The owning OptionViewModel holds
// the authoritative SelectedValueName; this VM projects IsSelected from
// that single property so WPF's RadioButton.GroupName mutex can drive the
// UI without intermediate inconsistent states.
// =============================================================================

namespace CTR.App.UI.ViewModels;

public sealed class OptionValueViewModel : ViewModelBase
{
    public OptionViewModel Owner            { get; }
    public string          ValueName        { get; }
    public string          ContainerCode    { get; }
    public bool            IsNone           { get; }
    public bool            IsDependent      { get; }
    public string?         DependencyTooltip { get; }

    /// <summary>
    /// The owning option is flagged "No Container" in the Logic Graph: the
    /// value is selectable (dependencies, actions and wall-type mapping still
    /// apply) but the Solver moves and deletes nothing for it.
    /// </summary>
    public bool            NoContainer      { get; }

    private bool _isEnabled = true;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => Set(ref _isEnabled, value);
    }

    public string DisplayName =>
        IsNone      ? "None"
      : NoContainer ? $"{ValueName}  [no container]"
      :               $"{ValueName} ({ContainerCode})";

    /// <summary>
    /// Projection over <see cref="OptionViewModel.SelectedValueName"/>.
    /// Setting to true promotes this VM to be the owner's current selection;
    /// setting to false is a no-op (WPF's group mutex calls us with false
    /// when a sibling becomes checked, which we don't need to act on).
    /// </summary>
    public bool IsSelected
    {
        get => IsNone
            ? Owner.SelectedValueName is null
            : string.Equals(Owner.SelectedValueName, ValueName, StringComparison.Ordinal);
        set
        {
            if (!value) return;
            Owner.SelectedValueName = IsNone ? null : ValueName;
        }
    }

    public OptionValueViewModel(
        OptionViewModel owner,
        string valueName,
        string containerCode,
        bool isNone,
        bool isDependent,
        string? dependencyTooltip,
        bool noContainer = false)
    {
        Owner             = owner;
        ValueName         = valueName;
        ContainerCode     = containerCode;
        IsNone            = isNone;
        IsDependent       = isDependent;
        NoContainer       = noContainer;

        string? tip = dependencyTooltip;
        if (noContainer)
        {
            const string note = "Marked \"No Container\" in the Logic Graph — the Solver moves and "
                              + "deletes nothing for this value; recorded actions and wall-type mapping still run.";
            tip = tip is null ? note : tip + "\n\n" + note;
        }
        DependencyTooltip = tip;
        IsEnabled         = !isDependent;   // dependent values start disabled; cascade promotes them
    }

    internal void NotifyIsSelectedChanged() => Raise(nameof(IsSelected));
}
