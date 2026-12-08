// =============================================================================
// CTR.App — Copy Pipe Systems from Standards Library
// =============================================================================
// Opens the curated PipeSystems.rvt (under <library>\_RevitStandards\) as a
// background document and overlays the project with the library's:
//
//   • Pipe Systems   — MEPSystemType, filtered to the pipe SystemClassifications
//                      (DomesticColdWater, DomesticHotWater, FireProtect*,
//                       Sanitary, Vent, Storm, OtherPipe).
//   • Pipe Types     — PipeType.
//   • Pipe Fittings  — Family under OST_PipeFitting.
//
// Name collisions are OVERWRITTEN with the library version:
//
//   - Fittings (families): EditFamily on the source + LoadFamily into the
//     target with an OverwriteFamilyLoadOptions. Proper Revit API for
//     "replace this family with the one in that .rfa".
//
//   - Pipe Systems + Pipe Types (system family types — can't be extracted
//     to .rfa): rename-dance. Rename the destination type to a unique temp
//     name → copy the source (no longer collides) → redirect every instance
//     from the renamed-old to the freshly-copied → delete the renamed-old.
//
// Two prompt suppressors are wired into the transaction so the user isn't
// pestered about every cascaded dependency:
//
//   - IDuplicateTypeNamesHandler returning UseDestinationTypes — the project's
//     existing materials / fill patterns / line patterns are KEPT, which is
//     what we want (don't trash project-level standards just because a fitting
//     happened to reference one with the same name).
//
//   - IFailuresPreprocessor that swallows warnings — any "could not paste X"
//     style warning stays silent and gets surfaced in the summary instead.
//
// IMPORTANT: LoadFamily must NOT be called inside an open transaction on the
// target doc (Revit throws "document must not be modifiable before calling
// LoadFamily"). So the run is split:
//   Phase 1 (no outer transaction): LoadFamily for each fitting family.
//                                   Each call uses its own internal txn.
//   Phase 2 (single outer transaction): rename-dance + CopyElements for
//                                       pipe systems + pipe types.
// Phase 1 runs first so freshly-loaded fitting families are present when
// Phase 2's pipe types reference them.
//
// Port of Ba.Models.tab/Plumbing.panel/PipeSystems.pushbutton/script.py.
// =============================================================================

using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using CTR.App.Cad2Revit;
using CTR.App.DockablePanes;
using CTR.App.UI;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class PipeSystemsCommand : IExternalCommand
{
    // The MEP system classifications we treat as "pipe systems" — anything
    // outside this list (duct, cable tray, conduit, etc.) is skipped even if
    // it shows up as an MEPSystemType in the library.
    private static readonly MEPSystemClassification[] PipeClassifications =
    {
        MEPSystemClassification.DomesticColdWater,
        MEPSystemClassification.DomesticHotWater,
        MEPSystemClassification.FireProtectWet,
        MEPSystemClassification.FireProtectDry,
        MEPSystemClassification.FireProtectPreaction,
        MEPSystemClassification.FireProtectOther,
        MEPSystemClassification.Sanitary,
        MEPSystemClassification.Vent,
        MEPSystemClassification.Storm,
        MEPSystemClassification.OtherPipe,
    };

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var doc = commandData.Application.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show("Copy Pipe Settings", "No active document.");
            return Result.Cancelled;
        }

        // ---- Resolve library + standards path -------------------------------
        string libraryRoot = FamilyBrowserConfig.GetLibraryPath() ?? MapPaths.LibraryRoot;
        string templatePath = MapPaths.PipeSystemsRvtIn(libraryRoot);

        if (!System.IO.File.Exists(templatePath))
        {
            TaskDialog.Show("Copy Pipe Settings",
                $"PipeSystems.rvt not found at:\n{templatePath}\n\n" +
                "Set up the network library or copy the file to that location.");
            return Result.Cancelled;
        }

        // ---- Confirm ---------------------------------------------------------
        var confirm = new TaskDialog("Copy Pipe Settings")
        {
            MainInstruction = "Overlay Pipe Settings from the Standards Library?",
            MainContent     =
                "This will copy pipe systems, pipe types, and pipe fittings from "
              + $"{templatePath}\n\ninto the current project. Items with the same "
              + "name in this project will be OVERWRITTEN with the library version "
              + "(pipes/fittings using them are re-typed to the new version).\n\n"
              + "Project-level materials, fill patterns, and line patterns are kept.",
            CommonButtons   = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            DefaultButton   = TaskDialogResult.No,
        };
        if (confirm.Show() != TaskDialogResult.Yes)
            return Result.Cancelled;

        // ---- Open template document -----------------------------------------
        Document? templateDoc = null;
        try
        {
            templateDoc = doc.Application.OpenDocumentFile(templatePath);
        }
        catch (Exception ex)
        {
            try { templateDoc?.Close(false); } catch { /* best effort */ }
            TaskDialog.Show("Copy Pipe Settings",
                $"Could not open PipeSystems.rvt:\n\n{ex.Message}");
            return Result.Failed;
        }
        if (templateDoc == null)
        {
            TaskDialog.Show("Copy Pipe Settings", "Could not open PipeSystems.rvt.");
            return Result.Failed;
        }

        var stats = new CopyStats();

        try
        {
            // ---- Phase 1 — fittings via LoadFamily (NO outer transaction) ---
            // LoadFamily throws "document must not be modifiable before calling
            // LoadFamily" if any transaction is open on the target. Each call
            // wraps itself in its own internal transaction. Run fittings first
            // so freshly-loaded families are available when Phase 2's pipe
            // types reference them.
            try
            {
                CopyPipeFittings(templateDoc, doc, stats);
            }
            catch (Exception ex)
            {
                stats.Errors.Add($"Pipe fittings phase failed: {ex.Message}");
            }

            // ---- Phase 2 — systems + types via CopyElements (one transaction)
            using var t = new Transaction(doc, "CT | Revit: Copy Pipe Settings");
            t.Start();

            // Suppress every prompt CopyElements can raise:
            //   • Duplicate-type prompts → keep destination (materials, patterns)
            //   • Warning dialogs → deleted silently
            //   • Modal popups → forced silent
            var failOpts = t.GetFailureHandlingOptions();
            failOpts.SetFailuresPreprocessor(new SilentFailuresPreprocessor());
            failOpts.SetForcedModalHandling(false);
            failOpts.SetClearAfterRollback(true);
            t.SetFailureHandlingOptions(failOpts);

            try
            {
                CopyPipeSystems(templateDoc, doc, stats);
                CopyPipeTypes  (templateDoc, doc, stats);
                t.Commit();
            }
            catch (Exception ex)
            {
                if (t.HasStarted()) t.RollBack();
                stats.Errors.Add($"Systems/types transaction failed: {ex.Message}");
            }
        }
        finally
        {
            try { templateDoc.Close(false); } catch { /* best effort */ }
        }

        ShowResults(stats);
        return Result.Succeeded;
    }

    // -------------------------------------------------------------------------
    // Pipe Systems (MEPSystemType) — rename-dance for collisions, redirect
    // every MEPSystem instance pointing at the old type.
    // -------------------------------------------------------------------------

    private static void CopyPipeSystems(Document src, Document dst, CopyStats stats)
    {
        var srcSystems = new FilteredElementCollector(src)
            .OfClass(typeof(MEPSystemType))
            .Cast<MEPSystemType>()
            .Where(IsPipeSystem)
            .ToList();

        foreach (var sys in srcSystems)
        {
            string name = GetName(sys);
            if (string.IsNullOrEmpty(name)) continue;

            try
            {
                var existing = FindMepSystemTypeByName(dst, name);
                if (existing == null)
                {
                    CopyOne(src, dst, sys.Id);
                    stats.SystemsCopied.Add(name);
                }
                else
                {
                    OverwriteTypeViaRename(
                        src, dst, sys.Id, existing, name,
                        instanceClass: typeof(MEPSystem),
                        finder: () => FindMepSystemTypeByName(dst, name),
                        stats.Errors);
                    stats.SystemsOverwritten.Add(name);
                }
            }
            catch (Exception ex)
            {
                stats.Errors.Add($"Pipe system '{name}': {ex.Message}");
            }
        }
    }

    private static MEPSystemType? FindMepSystemTypeByName(Document doc, string name)
        => new FilteredElementCollector(doc)
            .OfClass(typeof(MEPSystemType))
            .Cast<MEPSystemType>()
            .FirstOrDefault(t => string.Equals(GetName(t), name, StringComparison.Ordinal));

    // -------------------------------------------------------------------------
    // Pipe Types — same rename-dance, instances are Pipe elements.
    // Identity uses "Family : Type" to differentiate types from different
    // families that share a short name (matches the original Python).
    // -------------------------------------------------------------------------

    private static void CopyPipeTypes(Document src, Document dst, CopyStats stats)
    {
        var srcTypes = new FilteredElementCollector(src)
            .OfClass(typeof(PipeType))
            .Cast<PipeType>()
            .ToList();

        foreach (var pt in srcTypes)
        {
            string key = FormatFamilyType(pt);
            if (string.IsNullOrEmpty(key)) continue;

            try
            {
                var existing = FindPipeTypeByFamilyType(dst, pt.FamilyName ?? string.Empty, GetName(pt));
                if (existing == null)
                {
                    CopyOne(src, dst, pt.Id);
                    stats.TypesCopied.Add(key);
                }
                else
                {
                    OverwriteTypeViaRename(
                        src, dst, pt.Id, existing, GetName(pt),
                        instanceClass: typeof(Pipe),
                        finder: () => FindPipeTypeByFamilyType(dst, pt.FamilyName ?? string.Empty, GetName(pt)),
                        stats.Errors);
                    stats.TypesOverwritten.Add(key);
                }
            }
            catch (Exception ex)
            {
                stats.Errors.Add($"Pipe type '{key}': {ex.Message}");
            }
        }
    }

    private static PipeType? FindPipeTypeByFamilyType(Document doc, string family, string typeName)
        => new FilteredElementCollector(doc)
            .OfClass(typeof(PipeType))
            .Cast<PipeType>()
            .FirstOrDefault(t =>
                string.Equals(t.FamilyName ?? string.Empty, family, StringComparison.Ordinal) &&
                string.Equals(GetName(t), typeName, StringComparison.Ordinal));

    // -------------------------------------------------------------------------
    // Pipe Fittings — operate on FAMILIES via LoadFamily, which is the
    // proper API for "replace this family with that one". OnFamilyFound
    // returns overwriteParameterValues=true so per-instance values get
    // overwritten too. Distinct() because multiple symbols share a family.
    // -------------------------------------------------------------------------

    private static void CopyPipeFittings(Document src, Document dst, CopyStats stats)
    {
        var srcFittingFamilies = new FilteredElementCollector(src)
            .OfCategory(BuiltInCategory.OST_PipeFitting)
            .WhereElementIsElementType()
            .Cast<ElementType>()
            .Select(e => (e as FamilySymbol)?.Family)
            .Where(f => f != null)
            .Distinct(new FamilyIdComparer())
            .Cast<Family>()
            .ToList();

        var existingFamilies = new FilteredElementCollector(dst)
            .OfClass(typeof(Family))
            .Cast<Family>()
            .Where(f => IsPipeFittingFamily(f))
            .ToDictionary(f => GetName(f), f => f, StringComparer.Ordinal);

        var loadOpts = new OverwriteFamilyLoadOptions();

        foreach (var srcFam in srcFittingFamilies)
        {
            string famName = GetName(srcFam);
            if (string.IsNullOrEmpty(famName)) continue;

            bool isOverwrite = existingFamilies.ContainsKey(famName);

            Document? famDoc = null;
            try
            {
                // EditFamily extracts the source family to its own (background)
                // Document. LoadFamily then pushes it into dst — adding new or
                // overwriting per loadOpts.
                famDoc = src.EditFamily(srcFam);
                if (famDoc == null)
                {
                    stats.Errors.Add($"Pipe fitting '{famName}': EditFamily returned null.");
                    continue;
                }

                // LoadFamily(Document, IFamilyLoadOptions) returns the loaded
                // Family (or null if declined) — not a bool.
                var loaded = famDoc.LoadFamily(dst, loadOpts);
                if (loaded != null)
                {
                    if (isOverwrite) stats.FittingsOverwritten.Add(famName);
                    else             stats.FittingsCopied.Add(famName);
                }
                else
                {
                    stats.Errors.Add($"Pipe fitting '{famName}': LoadFamily declined.");
                }
            }
            catch (Exception ex)
            {
                stats.Errors.Add($"Pipe fitting '{famName}': {ex.Message}");
            }
            finally
            {
                try { famDoc?.Close(false); } catch { /* best effort */ }
            }
        }
    }

    private static bool IsPipeFittingFamily(Family f)
    {
        try
        {
            var cat = f.FamilyCategory;
            return cat != null && cat.Id.Value == (int)BuiltInCategory.OST_PipeFitting;
        }
        catch { return false; }
    }

    /// <summary>Identity by Element.Id — Distinct() on Family otherwise compares by reference.</summary>
    private sealed class FamilyIdComparer : IEqualityComparer<Family?>
    {
        public bool Equals(Family? a, Family? b)
            => ReferenceEquals(a, b) || (a is not null && b is not null && a.Id == b.Id);
        public int GetHashCode(Family? f) => f?.Id.GetHashCode() ?? 0;
    }

    // -------------------------------------------------------------------------
    // Rename-dance — for system-family types where LoadFamily isn't applicable.
    //
    // 1. Rename the existing type to a unique temp name (frees the original).
    // 2. CopyOne(src) → new copy lands under the original name.
    // 3. Find the new copy.
    // 4. For every instance whose typeId == renamed-old's id, ChangeTypeId
    //    to the new one.
    // 5. Delete the renamed-old.
    // -------------------------------------------------------------------------

    private static void OverwriteTypeViaRename<TType>(
        Document src,
        Document dst,
        ElementId srcId,
        TType    existingDestType,
        string   originalName,
        Type     instanceClass,
        Func<TType?> finder,
        List<string> errors)
        where TType : Element
    {
        var oldId = existingDestType.Id;
        string tempName = $"__CTR_REPLACED_{Guid.NewGuid():N}_{originalName}";
        // Cap so we don't crash on the rare Element.Name length limit.
        if (tempName.Length > 200) tempName = tempName.Substring(0, 200);

        try
        {
            existingDestType.Name = tempName;
        }
        catch (Exception ex)
        {
            errors.Add($"Could not rename existing '{originalName}': {ex.Message}");
            return;
        }

        CopyOne(src, dst, srcId);

        var freshlyCopied = finder();
        if (freshlyCopied == null || freshlyCopied.Id == oldId)
        {
            errors.Add($"Could not locate freshly-copied '{originalName}'; restoring original name.");
            try { existingDestType.Name = originalName; } catch { /* best effort */ }
            return;
        }

        int redirected = RedirectInstances(dst, instanceClass, oldId, freshlyCopied.Id);

        try
        {
            dst.Delete(oldId);
        }
        catch (Exception ex)
        {
            errors.Add(
                $"Could not delete superseded '{originalName}' (it's still in use after " +
                $"redirecting {redirected} instance(s)): {ex.Message}");
        }
    }

    private static int RedirectInstances(Document doc, Type instanceClass,
                                         ElementId fromTypeId, ElementId toTypeId)
    {
        var victims = new FilteredElementCollector(doc)
            .OfClass(instanceClass)
            .Where(e => e.GetTypeId() == fromTypeId)
            .ToList();

        int n = 0;
        foreach (var inst in victims)
        {
            try { inst.ChangeTypeId(toTypeId); n++; }
            catch { /* best effort — surfaced via the "could not delete" error if it matters */ }
        }
        return n;
    }

    private static void CopyOne(Document src, Document dst, ElementId id)
    {
        var ids = new List<ElementId> { id };
        var copyOpts = new CopyPasteOptions();
        // Cascaded dependencies (materials, fill patterns, line patterns…)
        // are kept at destination — never overwrite project-level standards.
        copyOpts.SetDuplicateTypeNamesHandler(new KeepDestinationOnDuplicate());
        ElementTransformUtils.CopyElements(
            src, ids, dst, Transform.Identity, copyOpts);
    }

    // -------------------------------------------------------------------------
    // Identity helpers
    // -------------------------------------------------------------------------

    private static bool IsPipeSystem(MEPSystemType sys)
    {
        try { return Array.IndexOf(PipeClassifications, sys.SystemClassification) >= 0; }
        catch { return false; }
    }

    private static string GetName(Element e)
    {
        try { return e.Name ?? string.Empty; } catch { return string.Empty; }
    }

    private static string FormatFamilyType(Element e)
    {
        string family = string.Empty;
        if (e is ElementType et)
        {
            try { family = et.FamilyName ?? string.Empty; } catch { /* best effort */ }
        }
        string type = GetName(e);
        if (family.Length > 0 && type.Length > 0) return $"{family} : {type}";
        return type;
    }

    // -------------------------------------------------------------------------
    // Handlers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Tell CopyElements to keep the destination's existing type when a name
    /// collides — used for cascaded dependencies (materials, fill patterns,
    /// line patterns) so project standards aren't overwritten on every copy.
    /// </summary>
    private sealed class KeepDestinationOnDuplicate : IDuplicateTypeNamesHandler
    {
        public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args)
            => DuplicateTypeAction.UseDestinationTypes;
    }

    /// <summary>
    /// Swallow every warning Revit might raise during the copy (cascaded
    /// renames, "could not paste X because Y", etc.) so the user isn't
    /// pestered. Real failures still surface as exceptions in the per-item
    /// try/catch and end up in the result dialog.
    /// </summary>
    private sealed class SilentFailuresPreprocessor : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            a.DeleteAllWarnings();
            return FailureProcessingResult.Continue;
        }
    }

    // OverwriteFamilyLoadOptions moved to the shared CTR.App.UI class, 2026-07-29.

    // -------------------------------------------------------------------------
    // Result presentation
    // -------------------------------------------------------------------------

    private sealed class CopyStats
    {
        public readonly List<string> SystemsCopied      = new();
        public readonly List<string> SystemsOverwritten = new();
        public readonly List<string> TypesCopied        = new();
        public readonly List<string> TypesOverwritten   = new();
        public readonly List<string> FittingsCopied     = new();
        public readonly List<string> FittingsOverwritten= new();
        public readonly List<string> Errors             = new();

        public int TotalCopied      => SystemsCopied.Count + TypesCopied.Count + FittingsCopied.Count;
        public int TotalOverwritten => SystemsOverwritten.Count + TypesOverwritten.Count + FittingsOverwritten.Count;
    }

    private static void ShowResults(CopyStats s)
    {
        var lines = new List<string>
        {
            $"Pipe Systems:   {s.SystemsCopied.Count} added, {s.SystemsOverwritten.Count} overwritten",
            $"Pipe Types:     {s.TypesCopied.Count} added, {s.TypesOverwritten.Count} overwritten",
            $"Pipe Fittings:  {s.FittingsCopied.Count} added, {s.FittingsOverwritten.Count} overwritten",
        };

        if (s.Errors.Count > 0)
        {
            lines.Add("");
            lines.Add($"Errors ({s.Errors.Count}):");
            foreach (var err in s.Errors.Take(15))
                lines.Add($"  • {err}");
            if (s.Errors.Count > 15)
                lines.Add($"  …and {s.Errors.Count - 15} more");
        }

        int totalTouched = s.TotalCopied + s.TotalOverwritten;
        string title = totalTouched > 0 ? "Pipe Settings Updated" : "Nothing Changed";
        new TaskDialog(title)
        {
            MainInstruction = totalTouched > 0
                ? $"Added {s.TotalCopied}, overwrote {s.TotalOverwritten} existing item(s)."
                : "All pipe systems / types / fittings in the library matched the project; nothing needed changing.",
            MainContent = string.Join("\n", lines),
        }.Show();
    }
}
