// =============================================================================
// CTR.App — Drawing Package: Sheet Generator
// =============================================================================
// The final step of the wizard: creates one ViewSheet per SheetSpec, places
// the requested titleblock, and drops a Viewport for every planned view at
// its normalized layout position.
//
// Placement mapping: the wizard's layout canvas uses normalized content-area
// coordinates (0,0 = top-left, 1,1 = bottom-right, Y down). The sheet's
// usable area is derived from ViewSheet.Outline, inset for the border and the
// title strip on the right edge (the same insets the canvas draws), and the
// normalized center is mapped into sheet UV space (Y up).
//
// A view that can't be added (already on a sheet — Revit allows most view
// types on only one sheet) is duplicated WithDetailing and the duplicate is
// placed instead, with a warning in the result.
//
// Caller owns the transaction.
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.App.DrawingPackage;

public static class SheetPackageGenerator
{
    // Content-area insets as fractions of the sheet outline. The right inset
    // is large to clear a typical titleblock's title strip. The layout canvas
    // in the wizard mirrors these numbers — keep them in sync.
    public const double InsetLeft   = 0.03;
    public const double InsetRight  = 0.17;
    public const double InsetTop    = 0.05;
    public const double InsetBottom = 0.05;

    // Fallback sheet size (feet) when there is no titleblock to measure
    // (ANSI/ARCH D landscape, 36" × 24").
    private const double FallbackWidthFeet  = 3.0;
    private const double FallbackHeightFeet = 2.0;

    /// <summary>
    /// Create every sheet in <paramref name="sheets"/>. Requires an active
    /// transaction. <paramref name="titleblockTypeId"/> may be
    /// ElementId.InvalidElementId for titleblock-less sheets.
    /// </summary>
    public static PackageGenerationResult Generate(
        Document doc,
        ElementId titleblockTypeId,
        IReadOnlyList<SheetSpec> sheets,
        Action<int, int, string>? progress = null)
    {
        var result = new PackageGenerationResult();

        // Existing sheet numbers — Revit refuses duplicates.
        var usedNumbers = new HashSet<string>(
            new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Select(s => s.SheetNumber),
            StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < sheets.Count; i++)
        {
            var spec = sheets[i];
            progress?.Invoke(i, sheets.Count, $"{spec.Number} — {spec.Name}");
            try
            {
                CreateOneSheet(doc, titleblockTypeId, spec, usedNumbers, result);
            }
            catch (Exception ex)
            {
                result.Errors.Add($"Sheet {spec.Number} — {spec.Name}: {ex.Message}");
            }
        }

        return result;
    }

    private static void CreateOneSheet(
        Document doc,
        ElementId titleblockTypeId,
        SheetSpec spec,
        HashSet<string> usedNumbers,
        PackageGenerationResult result)
    {
        var sheet = ViewSheet.Create(doc, titleblockTypeId);

        string number = UniqueNumber(spec.Number, usedNumbers, result);
        usedNumbers.Add(number);
        sheet.SheetNumber = number;
        try   { sheet.Name = string.IsNullOrWhiteSpace(spec.Name) ? "Unnamed" : spec.Name; }
        catch { /* keep default name on rename failure */ }

        // The titleblock instance must exist before Outline is meaningful.
        doc.Regenerate();

        var outline = sheet.Outline;
        double sheetW = outline.Max.U - outline.Min.U;
        double sheetH = outline.Max.V - outline.Min.V;
        double baseU  = outline.Min.U;
        double baseV  = outline.Min.V;
        if (sheetW < 0.1 || sheetH < 0.1)
        {
            // No titleblock → degenerate outline. Use a nominal D-size area.
            sheetW = FallbackWidthFeet;
            sheetH = FallbackHeightFeet;
            baseU  = 0;
            baseV  = 0;
        }

        double contentU0 = baseU + sheetW * InsetLeft;
        double contentV0 = baseV + sheetH * InsetBottom;
        double contentW  = sheetW * (1 - InsetLeft - InsetRight);
        double contentH  = sheetH * (1 - InsetTop - InsetBottom);

        int placed = 0;
        foreach (var placement in spec.Views)
        {
            ElementId viewId = placement.ViewId;
            var view = doc.GetElement(viewId) as View;
            if (view == null)
            {
                result.Warnings.Add($"{number}: a planned view no longer exists — skipped.");
                continue;
            }

            if (!Viewport.CanAddViewToSheet(doc, sheet.Id, viewId))
            {
                // Most model views live on exactly one sheet. Duplicate with
                // detailing and place the copy.
                try
                {
                    var dupId = view.Duplicate(ViewDuplicateOption.WithDetailing);
                    var dup   = (View)doc.GetElement(dupId);
                    try   { dup.Name = $"{view.Name} ({number})"; }
                    catch { /* default duplicate name is fine */ }
                    viewId = dupId;
                    result.Warnings.Add(
                        $"{number}: '{view.Name}' was already on a sheet — placed a duplicate instead.");
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"{number}: could not place '{view.Name}' ({ex.Message}).");
                    continue;
                }
            }

            // Apply the wizard's chosen scale to the view actually being
            // placed (the duplicate when one was made — never an original
            // that already lives on another sheet).
            if (placement.Scale > 0)
            {
                var placedView = (View)doc.GetElement(viewId);
                if (placedView.Scale != placement.Scale)
                {
                    try   { placedView.Scale = placement.Scale; }
                    catch (Exception ex)
                    {
                        result.Warnings.Add(
                            $"{number}: could not set scale 1:{placement.Scale} on '{placedView.Name}' ({ex.Message}).");
                    }
                }
            }

            // Normalized (Y-down) center → sheet UV (Y-up).
            double u = contentU0 + placement.NX * contentW;
            double v = contentV0 + (1 - placement.NY) * contentH;

            try
            {
                Viewport.Create(doc, sheet.Id, viewId, new XYZ(u, v, 0));
                placed++;
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"{number}: viewport for '{view.Name}' failed ({ex.Message}).");
            }
        }

        result.CreatedSheets.Add($"{number} — {sheet.Name}  ({placed} view{(placed == 1 ? "" : "s")})");
    }

    private static string UniqueNumber(
        string desired, HashSet<string> used, PackageGenerationResult result)
    {
        string number = string.IsNullOrWhiteSpace(desired) ? "PKG-001" : desired.Trim();
        if (!used.Contains(number)) return number;

        for (int i = 1; i < 100; i++)
        {
            string candidate = $"{number}-{i}";
            if (!used.Contains(candidate))
            {
                result.Warnings.Add($"Sheet number '{number}' already exists — using '{candidate}'.");
                return candidate;
            }
        }
        return $"{number}-{Guid.NewGuid().ToString("N")[..6]}";
    }
}
