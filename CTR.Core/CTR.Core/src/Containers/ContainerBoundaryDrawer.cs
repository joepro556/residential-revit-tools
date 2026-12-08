// =============================================================================
// CTR.Core — Container Boundary Drawer
// =============================================================================
// Draws the visible boundary of a container in a Revit view. Two paths:
//
//   1) FAMILY PATH (preferred). Caller hands in an OptBox FamilySymbol; we
//      place an instance at the container's centre and stuff its Size.X /
//      Size.Y / Label.Container parameters with the container's dimensions
//      and label (Size.Z, when the family has it, gets the level-to-level
//      height on first placement). The container's VALUE CODE is stamped on
//      the instance too (Opt.ContainerID parameter — OptBox_3D — or the older
//      Key.Container name, else the Comments parameter with a recognisable
//      prefix) so a box can always be resolved
//      back to its record — that is what lets a moved box update its
//      container (ContainerReconciler / ContainerMoveUpdater).
//
//      A MODEL-BASED OptBox (Generic Model — OptBoxSymbols.IsModelBased) is
//      placed as a model element on the view's level (one per container,
//      model-wide); the legacy detail-component family is placed per view.
//      The Core box is PINNED: the Core is locked after the first generate.
//
//   2) DETAIL-LINE FALLBACK. Used when the OptBox family isn't loaded.
//      Four detail lines forming a rectangle plus a text-note label at the
//      bottom-left corner ("CODE : Value", or "CORE" for the core).
//
// Also exposes a helper to delete every existing OptBox instance (in a view
// for the detail family, model-wide for the model family) so ContainerBoxes
// can re-draw cleanly.
//
// All methods REQUIRE an active transaction. Callers own the transaction.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using CTR.Core.Schema;

namespace CTR.Core.Containers;

public static class ContainerBoundaryDrawer
{
    /// <summary>Inset (feet) for the label from the container's bottom-left corner.</summary>
    private const double LabelInsetFeet = 2.0;

    public const string ParamSizeX = "Size.X";
    public const string ParamSizeY = "Size.Y";
    public const string ParamSizeZ = "Size.Z";
    public const string ParamLabel = "Label.Container";

    /// <summary>
    /// Text instance parameter on the OptBox_3D family holding the container's
    /// value code (user-authored name). <see cref="ParamKeyLegacy"/> is the
    /// name this code first proposed; both are read, the first present is
    /// written. When the family has neither the code goes into Comments as
    /// <see cref="KeyCommentPrefix"/> + code.
    /// </summary>
    public const string ParamKey       = "Opt.ContainerID";
    public const string ParamKeyLegacy = "Key.Container";
    public const string KeyCommentPrefix = "CTR.Container=";

    /// <summary>Size.Z when no level sits above the placement level.</summary>
    private const double DefaultHeightFeet = 10.0;

    // -------------------------------------------------------------------------
    // Family-symbol path
    // -------------------------------------------------------------------------

    /// <summary>
    /// Place an OptBox family instance at the container's centre, sized via
    /// Size.X / Size.Y and labelled via Label.Container. Pass the container's
    /// dictionary key as <paramref name="valueCode"/> so the instance can be
    /// resolved back to its record (Core: <see cref="ContainerNames.CoreCode"/>).
    /// </summary>
    public static FamilyInstance? PlaceInstance(
        Document doc, View view, ContainerData container, FamilySymbol symbol,
        string? valueCode = null)
    {
        var instance = CreateInstance(doc, view,
            container.CenterXFeet(), container.CenterYFeet(), symbol);
        if (instance == null) return null;

        SetParam(instance, ParamSizeX, container.WidthFeet());
        SetParam(instance, ParamSizeY, container.HeightFeet());
        SetHeightIfUnset(doc, instance);
        SetParam(instance, ParamLabel, LabelFor(container));

        string code = valueCode ?? (container.IsCore() ? ContainerNames.CoreCode : string.Empty);
        if (!string.IsNullOrEmpty(code))
            WriteKey(instance, code);

        if (container.IsCore())
        {
            try { instance.Pinned = true; } catch { /* cosmetic */ }
        }

        return instance;
    }

    /// <summary>
    /// Place an OptBox family instance with explicit dimensions and label —
    /// used for nesting group boxes where the bounds come from
    /// <see cref="NestingGroupAnalyzer.BoundsForGroup"/>, not a container.
    /// Such boxes carry NO key and are ignored by the reconciler.
    /// </summary>
    public static FamilyInstance? PlaceInstance(
        Document doc, View view,
        double centerXFeet, double centerYFeet,
        double widthFeet, double heightFeet,
        FamilySymbol symbol,
        string? label = null)
    {
        var instance = CreateInstance(doc, view, centerXFeet, centerYFeet, symbol);
        if (instance == null) return null;

        SetParam(instance, ParamSizeX, widthFeet);
        SetParam(instance, ParamSizeY, heightFeet);
        SetHeightIfUnset(doc, instance);
        if (!string.IsNullOrEmpty(label))
            SetParam(instance, ParamLabel, label);

        return instance;
    }

    /// <summary>
    /// Model-based family → model element on the view's level (lowest level
    /// fallback); detail family → view-specific instance. Returns null when
    /// Revit refuses the placement.
    /// </summary>
    private static FamilyInstance? CreateInstance(
        Document doc, View view, double cxFeet, double cyFeet, FamilySymbol symbol)
    {
        bool modelBased;
        try { modelBased = symbol.Family != null && OptBoxFamilyLoader.IsModelFamily(symbol.Family); }
        catch { modelBased = false; }

        try
        {
            if (!symbol.IsActive) symbol.Activate();
        }
        catch { /* best effort */ }

        if (!modelBased)
        {
            try { return doc.Create.NewFamilyInstance(new XYZ(cxFeet, cyFeet, 0), symbol, view); }
            catch { return null; }
        }

        var level = (view as ViewPlan)?.GenLevel ?? LowestLevel(doc);
        if (level != null)
        {
            try
            {
                return doc.Create.NewFamilyInstance(
                    new XYZ(cxFeet, cyFeet, level.Elevation), symbol, level,
                    StructuralType.NonStructural);
            }
            catch { /* fall through to the level-less overload */ }
        }

        try
        {
            return doc.Create.NewFamilyInstance(
                new XYZ(cxFeet, cyFeet, 0), symbol, StructuralType.NonStructural);
        }
        catch { return null; }
    }

    /// <summary>
    /// Size.Z (OptBox_3D only): left alone when the family default is already
    /// a positive height; otherwise the gap to the next level above the
    /// instance's level, or <see cref="DefaultHeightFeet"/>.
    /// </summary>
    private static void SetHeightIfUnset(Document doc, FamilyInstance instance)
    {
        try
        {
            var p = instance.LookupParameter(ParamSizeZ);
            if (p == null || p.IsReadOnly || p.StorageType != StorageType.Double) return;
            if (p.HasValue && p.AsDouble() > 0.01) return;

            double height = DefaultHeightFeet;
            if (instance.LevelId != ElementId.InvalidElementId
                && doc.GetElement(instance.LevelId) is Level level)
            {
                var above = new FilteredElementCollector(doc)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .Where(l => l.Elevation > level.Elevation + 0.01)
                    .OrderBy(l => l.Elevation)
                    .FirstOrDefault();
                if (above != null) height = above.Elevation - level.Elevation;
            }
            p.Set(height);
        }
        catch { /* best effort */ }
    }

    private static Level? LowestLevel(Document doc)
        => new FilteredElementCollector(doc)
            .OfClass(typeof(Level))
            .Cast<Level>()
            .OrderBy(l => l.Elevation)
            .FirstOrDefault();

    /// <summary>
    /// Delete existing OptBox instances so a redraw doesn't duplicate them:
    /// every instance in <paramref name="view"/> for the detail family, every
    /// instance in the MODEL for the model-based family (they are not
    /// view-specific). Returns the number deleted.
    /// </summary>
    public static int DeleteOptBoxInstances(Document doc, View view, OptBoxSymbols symbols)
    {
        var typeIds = new HashSet<ElementId>();
        if (symbols.Container != null) typeIds.Add(symbols.Container.Id);
        if (symbols.Group     != null) typeIds.Add(symbols.Group.Id);
        if (symbols.Node      != null) typeIds.Add(symbols.Node.Id);
        if (symbols.Core      != null) typeIds.Add(symbols.Core.Id);

        if (typeIds.Count == 0) return 0;

        var collector = symbols.IsModelBased
            ? new FilteredElementCollector(doc)
            : new FilteredElementCollector(doc, view.Id);

        var ids = collector
            .OfClass(typeof(FamilyInstance))
            .Cast<FamilyInstance>()
            .Where(fi => typeIds.Contains(fi.Symbol.Id))
            .Select(fi => fi.Id)
            .ToList();

        int count = 0;
        foreach (var id in ids)
        {
            try
            {
                if (doc.GetElement(id) is { Pinned: true } pinned)
                    pinned.Pinned = false;
                doc.Delete(id);
                count++;
            }
            catch { /* best effort */ }
        }
        return count;
    }

    // -------------------------------------------------------------------------
    // Container key on the instance
    // -------------------------------------------------------------------------

    /// <summary>
    /// Stamp the container's value code on the instance: Opt.ContainerID (or
    /// Key.Container) when the family carries it, otherwise Comments with
    /// <see cref="KeyCommentPrefix"/>.
    /// </summary>
    public static void WriteKey(FamilyInstance instance, string valueCode)
    {
        try
        {
            var p = instance.LookupParameter(ParamKey) ?? instance.LookupParameter(ParamKeyLegacy);
            if (p != null && !p.IsReadOnly && p.StorageType == StorageType.String)
            {
                p.Set(valueCode);
                return;
            }

            var c = instance.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
            if (c != null && !c.IsReadOnly)
                c.Set(KeyCommentPrefix + valueCode);
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// The container value code stamped on an OptBox instance, or null for a
    /// box without one (nesting-group boxes, boxes placed by older builds).
    /// </summary>
    public static string? ReadKey(FamilyInstance instance)
    {
        try
        {
            foreach (var name in new[] { ParamKey, ParamKeyLegacy })
            {
                var p = instance.LookupParameter(name);
                if (p != null && p.StorageType == StorageType.String)
                {
                    string? v = p.AsString();
                    if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
                }
            }

            string? comment = instance
                .get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?
                .AsString();
            // The CTR prefix, else the one boxes were stamped with before the rename.
            foreach (string prefix in new[] { KeyCommentPrefix, CTR.Core.Compat.LegacyNames.Stamp(KeyCommentPrefix) })
            {
                if (string.IsNullOrEmpty(comment) || !comment.StartsWith(prefix, StringComparison.Ordinal)) continue;
                string v = comment[prefix.Length..].Trim();
                return v.Length > 0 ? v : null;
            }
        }
        catch { /* unreadable → no key */ }
        return null;
    }

    /// <summary>Read a Length parameter (feet) off the instance, or null when absent.</summary>
    public static double? ReadLength(FamilyInstance instance, string name)
    {
        try
        {
            var p = instance.LookupParameter(name);
            if (p != null && p.HasValue && p.StorageType == StorageType.Double)
                return p.AsDouble();
        }
        catch { }
        return null;
    }

    // -------------------------------------------------------------------------
    // Detail-line fallback path
    // -------------------------------------------------------------------------

    /// <summary>
    /// Draw a 4-line rectangle around the container in the given view. The
    /// optional line style applies to all four lines.
    /// </summary>
    public static IReadOnlyList<DetailCurve> DrawRectangle(
        Document doc, View view, ContainerData container,
        GraphicsStyle? lineStyle = null)
    {
        var (minX, minY, maxX, maxY) = container.BoundsFeet();
        return DrawRectangleAt(doc, view, minX, minY, maxX, maxY, lineStyle);
    }

    /// <summary>
    /// Draw a rectangle from explicit bounds. Used by the nesting-group
    /// fallback path where the rect isn't tied to a single container.
    /// </summary>
    public static IReadOnlyList<DetailCurve> DrawRectangleAt(
        Document doc, View view,
        double minX, double minY, double maxX, double maxY,
        GraphicsStyle? lineStyle = null)
    {
        var p1 = new XYZ(minX, minY, 0);
        var p2 = new XYZ(maxX, minY, 0);
        var p3 = new XYZ(maxX, maxY, 0);
        var p4 = new XYZ(minX, maxY, 0);

        var lines = new[]
        {
            Line.CreateBound(p1, p2),
            Line.CreateBound(p2, p3),
            Line.CreateBound(p3, p4),
            Line.CreateBound(p4, p1)
        };

        var created = new List<DetailCurve>(4);
        foreach (var line in lines)
        {
            var curve = doc.Create.NewDetailCurve(view, line);
            if (curve == null) continue;
            if (lineStyle != null)
                curve.LineStyle = lineStyle;
            created.Add(curve);
        }
        return created;
    }

    /// <summary>
    /// Place a text-note label at the bottom-left inside corner of the
    /// container. Returns null if no text-note type is available.
    /// </summary>
    public static TextNote? DrawLabel(Document doc, View view, ContainerData container)
        => DrawLabelAt(doc, view,
            container.MinPoint().X + LabelInsetFeet,
            container.MinPoint().Y + LabelInsetFeet,
            LabelFor(container));

    /// <summary>Place a text-note label at an explicit point.</summary>
    public static TextNote? DrawLabelAt(Document doc, View view, double xFeet, double yFeet, string text)
    {
        var textTypeId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
        if (textTypeId == ElementId.InvalidElementId)
            return null;

        try
        {
            return TextNote.Create(doc, view.Id, new XYZ(xFeet, yFeet, 0), text, textTypeId);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Convenience: draw the rectangle AND the label in one call. Returns
    /// the four detail lines and the (nullable) label.
    /// </summary>
    public static (IReadOnlyList<DetailCurve> Lines, TextNote? Label) DrawWithLabel(
        Document doc, View view, ContainerData container,
        GraphicsStyle? lineStyle = null)
    {
        var lines = DrawRectangle(doc, view, container, lineStyle);
        var label = DrawLabel(doc, view, container);
        return (lines, label);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>Standard label string for a container ("CORE" or "CODE : Value").</summary>
    public static string LabelFor(ContainerData container)
        => container.IsCore() ? "CORE" : $"{container.OptionCode} : {container.ValueName}";

    internal static void SetParam(FamilyInstance instance, string name, double valueFeet)
    {
        var p = instance.LookupParameter(name);
        if (p != null && !p.IsReadOnly)
            p.Set(valueFeet);
    }

    private static void SetParam(FamilyInstance instance, string name, string value)
    {
        var p = instance.LookupParameter(name);
        if (p != null && !p.IsReadOnly)
            p.Set(value);
    }
}
