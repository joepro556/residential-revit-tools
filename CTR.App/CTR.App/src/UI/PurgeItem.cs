// =============================================================================
// CTR.App — PurgeItem View Model
// =============================================================================
// Row data for the PurgeSchemaDialog list. One per non-empty data section and
// one for the OPT_ views collection. Mutable IsSelected supports two-way
// binding to the row CheckBox.
// =============================================================================

using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CTR.App.UI;

public enum PurgeItemKind
{
    Section,         // a JSON section inside the CT | Revit DataStorage
    Views,           // the OPT_ ViewPlan elements in the document
    OptBoxInstances  // every OptBox family instance drawn in any view
}

public sealed class PurgeItem : INotifyPropertyChanged
{
    public string Key   { get; }   // section name ("Options"...) or "_views"
    public string Label { get; }   // user-visible "Options (12 items)"
    public PurgeItemKind Kind { get; }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnChanged(); } }
    }

    private PurgeItem(string key, string label, int count, PurgeItemKind kind)
    {
        Key = key; Label = label; Kind = kind;
        _ = count;   // count lives on in Label; parameter kept for the factories
    }

    public static PurgeItem Section(string key, string label, int count)
    {
        string suffix = count == 1 ? "item" : "items";
        return new PurgeItem(key, $"{label} ({count} {suffix})", count, PurgeItemKind.Section);
    }

    public static PurgeItem Views(int count)
    {
        return new PurgeItem("_views", $"OPT_ Views ({count} views)", count, PurgeItemKind.Views);
    }

    public static PurgeItem OptBoxes(int count)
    {
        string suffix = count == 1 ? "instance" : "instances";
        return new PurgeItem("_optboxes", $"Container Boxes ({count} {suffix})", count, PurgeItemKind.OptBoxInstances);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
