// =============================================================================
// CTR.App — Schema Viewer Row Models
// =============================================================================
// One mutable INotifyPropertyChanged class per DataGrid tab. The classes
// were originally immutable records, but the Schema Viewer's admin mode
// flips IsReadOnly off on each grid so admins can edit values inline —
// which requires public setters with change notification.
//
// Display formatting (Yes/blank for booleans, comma-separated mm) lives in
// RowFormat so XAML bindings stay simple two-way string bindings. The
// dialog parses the strings back into typed values on CellEditEnding.
// =============================================================================

using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace CTR.App.UI;

public abstract class SchemaRowBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

public sealed class OptionRow : SchemaRowBase
{
    private string _code         = string.Empty;
    private string _description  = string.Empty;
    private string _category     = string.Empty;
    private string _location     = string.Empty;
    private string _required     = string.Empty;
    private string _noContainer  = string.Empty;
    private string _role         = string.Empty;
    private int    _valueCount;

    public string Code        { get => _code;        set => SetField(ref _code,        value); }
    public string Description { get => _description; set => SetField(ref _description, value); }
    public string Category    { get => _category;    set => SetField(ref _category,    value); }
    public string Location    { get => _location;    set => SetField(ref _location,    value); }
    public string Required    { get => _required;    set => SetField(ref _required,    value); }
    public string NoContainer { get => _noContainer; set => SetField(ref _noContainer, value); }
    public string Role        { get => _role;        set => SetField(ref _role,        value); }
    public int    ValueCount  { get => _valueCount;  set => SetField(ref _valueCount,  value); }
}

public sealed class SubOptionRow : SchemaRowBase
{
    private string _code         = string.Empty;
    private string _description  = string.Empty;
    private string _category     = string.Empty;
    private string _location     = string.Empty;
    private string _parent       = string.Empty;
    private string _universal    = string.Empty;
    private string _required     = string.Empty;
    private string _noContainer  = string.Empty;
    private string _role         = string.Empty;
    private int    _valueCount;

    public string Code        { get => _code;        set => SetField(ref _code,        value); }
    public string Description { get => _description; set => SetField(ref _description, value); }
    public string Category    { get => _category;    set => SetField(ref _category,    value); }
    public string Location    { get => _location;    set => SetField(ref _location,    value); }
    public string Parent      { get => _parent;      set => SetField(ref _parent,      value); }
    public string Universal   { get => _universal;   set => SetField(ref _universal,   value); }
    public string Required    { get => _required;    set => SetField(ref _required,    value); }
    public string NoContainer { get => _noContainer; set => SetField(ref _noContainer, value); }
    public string Role        { get => _role;        set => SetField(ref _role,        value); }
    public int    ValueCount  { get => _valueCount;  set => SetField(ref _valueCount,  value); }
}

public sealed class ValueRow : SchemaRowBase
{
    private string _optionCode    = string.Empty;
    private string _valueName     = string.Empty;
    private string _dependent     = string.Empty;
    private string _isBase        = string.Empty;
    private string _parentValue   = string.Empty;
    private string _hostElementId = string.Empty;
    private string _width         = string.Empty;
    private string _height        = string.Empty;

    public string OptionCode    { get => _optionCode;    set => SetField(ref _optionCode,    value); }
    public string ValueName     { get => _valueName;     set => SetField(ref _valueName,     value); }
    public string Dependent     { get => _dependent;     set => SetField(ref _dependent,     value); }
    public string IsBase        { get => _isBase;        set => SetField(ref _isBase,        value); }
    public string ParentValue   { get => _parentValue;   set => SetField(ref _parentValue,   value); }
    public string HostElementId { get => _hostElementId; set => SetField(ref _hostElementId, value); }
    public string Width         { get => _width;         set => SetField(ref _width,         value); }
    public string Height        { get => _height;        set => SetField(ref _height,        value); }
}

public sealed class ContainerRow : SchemaRowBase
{
    private string _code       = string.Empty;
    private string _zone       = string.Empty;
    private string _optionCode = string.Empty;
    private string _valueName  = string.Empty;
    private string _location   = string.Empty;
    private string _x          = string.Empty;
    private string _y          = string.Empty;
    private string _width      = string.Empty;
    private string _height     = string.Empty;
    private string _dependent  = string.Empty;
    private string _viewId     = string.Empty;

    public string Code       { get => _code;       set => SetField(ref _code,       value); }
    public string Zone       { get => _zone;       set => SetField(ref _zone,       value); }
    public string OptionCode { get => _optionCode; set => SetField(ref _optionCode, value); }
    public string ValueName  { get => _valueName;  set => SetField(ref _valueName,  value); }
    public string Location   { get => _location;   set => SetField(ref _location,   value); }
    public string X          { get => _x;          set => SetField(ref _x,          value); }
    public string Y          { get => _y;          set => SetField(ref _y,          value); }
    public string Width      { get => _width;      set => SetField(ref _width,      value); }
    public string Height     { get => _height;     set => SetField(ref _height,     value); }
    public string Dependent  { get => _dependent;  set => SetField(ref _dependent,  value); }
    public string ViewId     { get => _viewId;     set => SetField(ref _viewId,     value); }
}

public sealed class GroupRow : SchemaRowBase
{
    private string _code         = string.Empty;
    private string _description  = string.Empty;
    private string _category     = string.Empty;
    private string _value        = string.Empty;
    private int    _optionsCount;
    private int    _groupsCount;

    public string Code         { get => _code;         set => SetField(ref _code,         value); }
    public string Description  { get => _description;  set => SetField(ref _description,  value); }
    public string Category     { get => _category;     set => SetField(ref _category,     value); }
    public string Value        { get => _value;        set => SetField(ref _value,        value); }
    public int    OptionsCount { get => _optionsCount; set => SetField(ref _optionsCount, value); }
    public int    GroupsCount  { get => _groupsCount;  set => SetField(ref _groupsCount,  value); }
}

public sealed class SettingRow : SchemaRowBase
{
    private string _name  = string.Empty;
    private string _value = string.Empty;

    public SettingRow() { }
    public SettingRow(string name, string value) { _name = name; _value = value; }

    public string Name  { get => _name;  set => SetField(ref _name,  value); }
    public string Value { get => _value; set => SetField(ref _value, value); }
}

public sealed class WallTypeMappingRow : SchemaRowBase
{
    private string _materialId     = string.Empty;
    private string _optionValue    = string.Empty;
    private string _targetWallType = string.Empty;

    public WallTypeMappingRow() { }
    // PascalCase param names to keep the existing call-site named-argument
    // syntax (MaterialID: …, OptionValue: …, TargetWallType: …) working.
    public WallTypeMappingRow(string MaterialID, string OptionValue, string TargetWallType)
    {
        _materialId     = MaterialID;
        _optionValue    = OptionValue;
        _targetWallType = TargetWallType;
    }

    public string MaterialID     { get => _materialId;     set => SetField(ref _materialId,     value); }
    public string OptionValue    { get => _optionValue;    set => SetField(ref _optionValue,    value); }
    public string TargetWallType { get => _targetWallType; set => SetField(ref _targetWallType, value); }
}

internal static class RowFormat
{
    /// <summary>"Yes" if true, empty string otherwise.</summary>
    public static string YesOrBlank(bool value) => value ? "Yes" : string.Empty;

    /// <summary>Parse the YesOrBlank format back to bool. Lenient — accepts
    /// "yes"/"y"/"true"/"1" as true and treats everything else as false.</summary>
    public static bool ParseYesOrBlank(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string v = value.Trim().ToLowerInvariant();
        return v is "yes" or "y" or "true" or "1";
    }

    /// <summary>Formats a mm coordinate with thousand separators, no decimals.</summary>
    public static string Mm(double? value)
        => value.HasValue ? value.Value.ToString("N0", CultureInfo.InvariantCulture) : string.Empty;

    public static string Mm(double value)
        => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Parse a formatted mm string back to double. Blank → null.</summary>
    public static double? ParseMmOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return double.TryParse(value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>Parse a formatted mm string back to double. Blank → 0.</summary>
    public static double ParseMm(string? value) => ParseMmOrNull(value) ?? 0.0;

    public static string IntOrBlank(int? value)
        => value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;

    public static int? ParseIntOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return int.TryParse(value.Trim().Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;
    }

    public static string Trim(string? value) => value ?? string.Empty;

    /// <summary>Option role for display: "Drawing" / "Fixed", blank for Choice (the default).</summary>
    public static string Role(string? role)
    {
        string r = CTR.Core.Schema.OptionRoles.Normalize(role);
        return r == CTR.Core.Schema.OptionRoles.Choice ? string.Empty : r;
    }

    /// <summary>Parse the Role column back to the stored form: null for Choice (blank,
    /// "Choice" or anything unrecognised), else "Drawing" / "Fixed" (any case).</summary>
    public static string? ParseRole(string? value)
    {
        string r = CTR.Core.Schema.OptionRoles.Normalize(value?.Trim());
        return r == CTR.Core.Schema.OptionRoles.Choice ? null : r;
    }
}
