// =============================================================================
// CTR.App — Drawing Package: Shared Types
// =============================================================================
// Plain data passed between the wizard view-models (pure UI state) and the
// Revit-side engine pieces (SheetPackageGenerator, OptionViewFactory,
// SectionViewFactory). Keeping these as dumb records means the generator can
// be driven from tests or a future batch mode without the WPF layer.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.DrawingPackage;

/// <summary>Which wizard page/discipline a planned sheet belongs to.</summary>
public enum SheetDiscipline
{
    Plans,
    Elevations,
    Options,
    Mep,
}

/// <summary>
/// One view placed on a planned sheet. NX/NY are the placement CENTER in
/// normalized content-area coordinates: (0,0) = top-left of the sheet's
/// usable area, (1,1) = bottom-right. The generator maps these into sheet
/// UV space (which is Y-up) at creation time. Scale is the view scale to
/// apply before placement (0 = leave the view's current scale).
/// </summary>
public sealed record ViewPlacementSpec(ElementId ViewId, double NX, double NY, int Scale = 0);

/// <summary>A sheet the wizard intends to create.</summary>
public sealed class SheetSpec
{
    public string Number { get; set; } = string.Empty;
    public string Name   { get; set; } = string.Empty;
    public SheetDiscipline Discipline { get; set; }
    public List<ViewPlacementSpec> Views { get; } = new();
}

/// <summary>Outcome of the final generation pass, rendered in a TaskDialog.</summary>
public sealed class PackageGenerationResult
{
    public List<string> CreatedSheets { get; } = new();
    public List<string> Warnings      { get; } = new();
    public List<string> Errors        { get; } = new();
}

/// <summary>
/// Tracks every element the wizard creates mid-session (option plan views,
/// section views, copied context elements) so that Cancel can delete them
/// all and leave the model exactly as it was found. Finish keeps them —
/// the generated sheets reference the views, and the copied context is what
/// makes the option views read correctly.
/// </summary>
public sealed class PackageWorkspace
{
    /// <summary>Comments-parameter tag stamped on copied context elements.</summary>
    public const string ContextTag = "CTR.PackageContext";

    /// <summary>Option plan views created this session, keyed by value code.</summary>
    public Dictionary<string, ElementId> OptionPlanViews { get; } = new(StringComparer.Ordinal);

    /// <summary>Section views created this session, keyed by value code.</summary>
    public Dictionary<string, List<ElementId>> OptionSectionViews { get; } = new(StringComparer.Ordinal);

    /// <summary>Halftoned core-context copies, keyed by value code.</summary>
    public Dictionary<string, List<ElementId>> OptionContextElements { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Tracked views that already existed before this session (a PKG_ view
    /// left by an earlier wizard run, possibly on one of its sheets). They
    /// take part in sheet building but are never deleted by cleanup/prune.
    /// </summary>
    public HashSet<ElementId> PreExistingIds { get; } = new();

    public bool HasCreatedElements => AllCreatedIds().Any();

    /// <summary>Every element this session created (pre-existing ones excluded).</summary>
    public IEnumerable<ElementId> AllCreatedIds()
    {
        foreach (var id in OptionPlanViews.Values)
            if (!PreExistingIds.Contains(id)) yield return id;
        foreach (var list in OptionSectionViews.Values)
            foreach (var id in list)
                if (!PreExistingIds.Contains(id)) yield return id;
        foreach (var list in OptionContextElements.Values)
            foreach (var id in list)
                if (!PreExistingIds.Contains(id)) yield return id;
    }

    /// <summary>Everything this session created for one option (view +
    /// sections + context); pre-existing elements are excluded.</summary>
    public IEnumerable<ElementId> IdsForOption(string code)
    {
        if (OptionPlanViews.TryGetValue(code, out var v) && !PreExistingIds.Contains(v)) yield return v;
        if (OptionSectionViews.TryGetValue(code, out var s))
            foreach (var id in s)
                if (!PreExistingIds.Contains(id)) yield return id;
        if (OptionContextElements.TryGetValue(code, out var c))
            foreach (var id in c)
                if (!PreExistingIds.Contains(id)) yield return id;
    }

    public void ForgetOption(string code)
    {
        OptionPlanViews.Remove(code);
        OptionSectionViews.Remove(code);
        OptionContextElements.Remove(code);
    }

    /// <summary>
    /// Delete every tracked element. Caller owns the transaction. Elements
    /// already deleted (e.g. a view the user removed manually) are skipped.
    /// </summary>
    public int DeleteAll(Document doc)
    {
        int deleted = 0;
        foreach (var id in AllCreatedIds().Distinct().ToList())
        {
            try
            {
                if (doc.GetElement(id) != null)
                {
                    doc.Delete(id);
                    deleted++;
                }
            }
            catch
            {
                // Best effort — an undeletable element must not abort cleanup.
            }
        }
        OptionPlanViews.Clear();
        OptionSectionViews.Clear();
        OptionContextElements.Clear();
        return deleted;
    }
}
