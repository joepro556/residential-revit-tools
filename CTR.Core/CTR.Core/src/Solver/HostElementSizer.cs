// =============================================================================
// CTR.Core — Host Element Sizer
// =============================================================================
// For every selected option value that carries a HostElementId plus Width
// and/or Height, sets the corresponding instance parameters on the linked
// FamilyInstance (typically a door or window). Width/Height are stored in
// the CT | Revit schema in millimetres and converted to Revit's internal feet
// before writing.
//
// Caller is responsible for the surrounding Transaction.
// =============================================================================

using Autodesk.Revit.DB;
using CTR.Core.Common;
using CTR.Core.Schema;
using CTR.Core.Storage;

namespace CTR.Core.Solver;

public sealed class HostElementSizer
{
    private readonly Document _doc;
    private readonly ILogicGraphStorage _storage;
    private readonly ICtrLogger _log;

    public HostElementSizer(Document doc, ILogicGraphStorage storage, ICtrLogger? log = null)
    {
        _doc = doc;
        _storage = storage;
        _log = log ?? NullLogger.Instance;
    }

    /// <summary>
    /// Apply Width/Height instance parameters to every HostElementId on the
    /// selected option values. Mutates the document — caller must own the
    /// active Transaction.
    /// </summary>
    public void Apply(IReadOnlySet<OptionValueKey> selected, SolverResult result)
    {
        var allOptions = _storage.GetAllOptions(_doc);
        var lengthUnit = _doc.GetUnits().GetFormatOptions(SpecTypeId.Length).GetUnitTypeId();

        int processed = 0;
        foreach (var key in selected)
        {
            if (!allOptions.TryGetValue(key.OptionCode, out var opt)) continue;
            if (!opt.OptionValues.TryGetValue(key.ValueName, out var value)) continue;
            if (value.HostElementId is null) continue;

            string label = $"{key.OptionCode}:{key.ValueName}";
            if (TryApplyOne(value, lengthUnit, label, result))
                processed++;
        }

        if (processed > 0)
            result.Results.Add($"Applied sizes to {processed} host element(s)");
    }

    private bool TryApplyOne(OptionValue value, ForgeTypeId lengthUnit, string label, SolverResult result)
    {
        int hostId = value.HostElementId!.Value;
        if (value.Width is null && value.Height is null)
        {
            result.Logs.Add($"[HostSize] {label}: HostElementId={hostId}, no width/height — skipped.");
            return false;
        }

        Element? element;
        try
        {
            element = _doc.GetElement(new ElementId((long)hostId));
        }
        catch (Exception ex)
        {
            string err = $"Invalid HostElementId {hostId} for '{label}': {ex.Message}";
            result.Errors.Add(err);
            _log.Error(err, ex);
            return false;
        }

        if (element is null)
        {
            result.Errors.Add($"Host element {hostId} not found for '{label}'.");
            return false;
        }

        if (element is not FamilyInstance fi)
        {
            result.Errors.Add($"Element {hostId} is not a FamilyInstance ({element.GetType().Name}) for '{label}'.");
            return false;
        }

        result.Logs.Add($"[HostSize] {label}: element {hostId} = '{fi.Name}' ({fi.Symbol.FamilyName}).");

        bool any = false;
        if (value.Width is double widthDisplay)
        {
            double widthFeet = UnitUtils.ConvertToInternalUnits(widthDisplay, lengthUnit);
            any |= WriteParam(fi, "Width", widthFeet, widthDisplay, hostId, label, result);
        }
        if (value.Height is double heightDisplay)
        {
            double heightFeet = UnitUtils.ConvertToInternalUnits(heightDisplay, lengthUnit);
            any |= WriteParam(fi, "Height", heightFeet, heightDisplay, hostId, label, result);
        }
        return any;
    }

    private static bool WriteParam(
        FamilyInstance fi, string paramName,
        double feetValue, double displayValue,
        int hostId, string label, SolverResult result)
    {
        Parameter? p = fi.LookupParameter(paramName);
        if (p is null)
        {
            result.Errors.Add($"Parameter '{paramName}' not found on element {hostId} for '{label}'.");
            return false;
        }
        if (p.IsReadOnly)
        {
            result.Errors.Add($"Parameter '{paramName}' is read-only on element {hostId} for '{label}'.");
            return false;
        }

        try
        {
            p.Set(feetValue);
            result.Logs.Add($"[HostSize] {label}: set {paramName} = {displayValue} (={feetValue:F4} ft) on {hostId}.");
            return true;
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Failed to set {paramName} on element {hostId} for '{label}': {ex.Message}");
            return false;
        }
    }
}
