// =============================================================================
// CTR.App — Map Editor Row View-Model
// =============================================================================
// One row in the MapEditor's DataGrid. Each row is a single (Style,
// WidthHeight) → (Family, Type) mapping for the "sized" schema, or
// (Style) → (Family, Type) for "flat", or (Style) → (Type) for "walltype".
//
// TypeOptions feeds the in-cell ComboBox dropdown — it looks up the
// currently-loaded FamilySymbols in the active project for the row's Family.
// The dictionary is shared across all rows (built once when the dialog opens).
// =============================================================================

using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CTR.App.UI;

public sealed class MappingRow : INotifyPropertyChanged
{
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _loadedTypes;

    private string _style          = string.Empty;
    private string _widthHeight    = string.Empty;
    private string _family         = string.Empty;
    private string _type           = string.Empty;
    private string _offsetInches   = string.Empty;
    private bool   _flip;
    private bool   _ignoreZ;

    public MappingRow(IReadOnlyDictionary<string, IReadOnlyList<string>> loadedTypes,
                      string? style        = null,
                      string? widthHeight  = null,
                      string? family       = null,
                      string? type         = null,
                      double? offsetInches = null,
                      bool    flip         = false)
    {
        _loadedTypes  = loadedTypes;
        _style        = style       ?? string.Empty;
        _widthHeight  = widthHeight ?? string.Empty;
        _family       = family      ?? string.Empty;
        _type         = type        ?? string.Empty;
        _offsetInches = offsetInches.HasValue
            ? offsetInches.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;
        _flip         = flip;
    }

    public string Style
    {
        get => _style;
        set
        {
            if (_style == value) return;
            _style = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Group));   // grouping key is derived from Style
        }
    }

    /// <summary>
    /// Grouping key for the fixtures map: the first 3 characters of the Style
    /// (e.g. "Elec_Receptacle_Duplex" → "Ele", "Plumb_Sink" → "Plu"). Using a
    /// fixed prefix instead of "before the first '_'" handles DWGs whose MV
    /// block names don't use underscores. Shorter names group under their full
    /// value; blank styles under "(unnamed)".
    /// </summary>
    public string Group
    {
        get
        {
            string s = (_style ?? string.Empty).Trim();
            if (s.Length == 0) return "(unnamed)";
            return s.Length >= 3 ? s.Substring(0, 3) : s;
        }
    }

    public string WidthHeight
    {
        get => _widthHeight;
        set { if (_widthHeight != value) { _widthHeight = value; OnPropertyChanged(); } }
    }

    public string Family
    {
        get => _family;
        set
        {
            if (_family == value) return;
            _family = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TypeOptions));   // dropdown source depends on Family
        }
    }

    public string Type
    {
        get => _type;
        set { if (_type != value) { _type = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// Offset override in inches as a string (so the grid cell can hold an
    /// empty string meaning "use the default half-width shift"). The
    /// importer parses this via <see cref="TryGetOffsetInches"/>.
    /// </summary>
    public string OffsetInches
    {
        get => _offsetInches;
        set { if (_offsetInches != value) { _offsetInches = value; OnPropertyChanged(); } }
    }

    /// <summary>True → call FamilyInstance.flipFacing() after placement.</summary>
    public bool Flip
    {
        get => _flip;
        set { if (_flip != value) { _flip = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// Fixtures only: when true, the importer ignores the MV block's Z/elevation
    /// and places the fixture at the assigned level's elevation.
    /// </summary>
    public bool IgnoreZ
    {
        get => _ignoreZ;
        set { if (_ignoreZ != value) { _ignoreZ = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// Parse <see cref="OffsetInches"/> as a double; returns null for an
    /// empty cell or unparseable input (caller falls back to the default).
    /// </summary>
    public double? TryGetOffsetInches()
    {
        if (string.IsNullOrWhiteSpace(_offsetInches)) return null;
        if (double.TryParse(_offsetInches.Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double parsed))
            return parsed;
        return null;
    }

    /// <summary>Types loaded in the active project for the current Family.</summary>
    public IReadOnlyList<string> TypeOptions
        => _loadedTypes.TryGetValue(Family, out var list)
            ? list
            : System.Array.Empty<string>();

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
