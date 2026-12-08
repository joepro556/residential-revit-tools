// =============================================================================
// CTR.App — Family Browser — External Event Handler
// =============================================================================
// Queues family operations from the dockable pane onto Revit's main thread:
//
//   - Insert      — Load the .rfa (replacing any existing family of the same
//                   name), activate the matching FamilySymbol, then enter
//                   placement mode via PostRequestForElementTypePlacement so
//                   Revit picks the correct placement UI (face / work plane /
//                   level-based) per the family's category.
//   - LoadOnly    — Same load step, no placement prompt. For users who just
//                   want the family available in the project to reference
//                   elsewhere.
//   - InsertWallType — System tab: WallType is a system family, so LoadFamily
//                   doesn't apply. Reuse the project's type when one with the
//                   same name exists; otherwise CopyElements it out of the
//                   standards .rvt (FamilyPath). Then set it as the document's
//                   default wall type and post the real Wall command, so the
//                   Options Bar keeps the user's session state.
//   - InsertWallSweepType — same reuse-or-copy recipe for wall sweep types
//                   (trim profiles, category OST_Cornices). Default-type slot
//                   is ElementTypeGroup.CorniceType; the posted command is the
//                   native Wall Sweep tool — but only when the active view can
//                   host it (3D/elevation/section), because Revit silently
//                   ignores posted commands that are contextually disabled.
//
// Operations report back through the OperationCompleted event — null on
// success, non-null with an error message otherwise.
// =============================================================================

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI;

namespace CTR.App.DockablePanes;

public enum FamilyOperation
{
    None,
    Insert,
    LoadOnly,
    OpenFamily,
    LaunchTemplate,
    InsertWallType,
    InsertWallSweepType
}

public sealed class FamilyOperationHandler : IExternalEventHandler
{
    public FamilyOperation Operation  { get; set; } = FamilyOperation.None;
    public string?         FamilyPath { get; set; }
    public string?         TypeName   { get; set; }

    /// <summary>Fires when the queued operation finishes. null = success.</summary>
    public event Action<string?>? OperationCompleted;

    public string GetName() => nameof(FamilyOperationHandler);

    public void Execute(UIApplication app)
    {
        try
        {
            if (string.IsNullOrEmpty(FamilyPath) || !File.Exists(FamilyPath))
            {
                Complete("File not found.");
                return;
            }

            // LaunchTemplate creates a brand-new document — it does NOT need
            // an active document, so it's dispatched before the doc guard.
            if (Operation == FamilyOperation.LaunchTemplate)
            {
                ExecuteLaunchTemplate(app);
                return;
            }

            var uiDoc = app.ActiveUIDocument;
            var doc   = uiDoc?.Document;
            if (doc == null)
            {
                Complete("No active document.");
                return;
            }

            switch (Operation)
            {
                case FamilyOperation.Insert:              ExecuteInsert(uiDoc!, doc);              break;
                case FamilyOperation.LoadOnly:            ExecuteLoadOnly(doc);                    break;
                case FamilyOperation.OpenFamily:          ExecuteOpenFamily(app);                  break;
                case FamilyOperation.InsertWallType:      ExecuteInsertWallType(uiDoc!, doc);      break;
                case FamilyOperation.InsertWallSweepType: ExecuteInsertWallSweepType(uiDoc!, doc); break;
                default:                                  Complete("Unknown operation.");          break;
            }
        }
        catch (Exception ex)
        {
            Complete("Error: " + ex.Message);
        }
    }

    private void Complete(string? error) => OperationCompleted?.Invoke(error);

    /// <summary>Bring a window to the foreground (used to hand focus back to
    /// Revit's main window before posting an interactive placement).</summary>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    // -------------------------------------------------------------------------
    // Insert
    // -------------------------------------------------------------------------

    private void ExecuteInsert(UIDocument uiDoc, Document doc)
    {
        string familyName = Path.GetFileNameWithoutExtension(FamilyPath!);

        FamilySymbol? symbol = LoadAndResolveSymbol(doc, familyName, out string? loadError);
        if (symbol == null)
        {
            Complete(loadError ?? $"Could not find family symbol for '{familyName}'.");
            return;
        }

        // Activate if needed (must be inside a transaction).
        bool needsActivation;
        try { needsActivation = !symbol.IsActive; }
        catch { needsActivation = true; }

        if (needsActivation)
        {
            using var t = new Transaction(doc, "CT | Revit: Activate Family Symbol");
            t.Start();
            try
            {
                symbol.Activate();
                doc.Regenerate();
                t.Commit();
            }
            catch
            {
                if (t.HasStarted()) t.RollBack();
            }
        }

        // A modeless caller (the type-catalog palette) can be the foreground
        // window when this runs. PostRequestForElementTypePlacement then leaves
        // the placement pending until Revit is reactivated — which is why a
        // second type only "took" after the palette was closed. Pull Revit's
        // main window to the front first so placement engages immediately. This
        // is a no-op for the dockable-pane path (Revit is already active).
        try { SetForegroundWindow(uiDoc.Application.MainWindowHandle); } catch { /* best-effort */ }

        // Enter placement. PostRequestForElementTypePlacement mimics the
        // project-browser drag-drop path so Revit picks the right placement
        // UI for the family category (level-based / face / work plane).
        try
        {
            try
            {
                uiDoc.PostRequestForElementTypePlacement(symbol);
                Complete(null);
                return;
            }
            catch
            {
                // Older builds / weird categories: fall through to the prompt.
            }

            uiDoc.PromptForFamilyInstancePlacement(symbol);
            Complete(null);
        }
        catch (Exception placeEx)
        {
            // The two placement APIs above (PostRequest + Prompt) cover
            // every category the family library tends to ship. If both
            // fail, surface the error verbatim — there's no further
            // fallback in this build of the Revit API surface area.
            Complete("Placement error: " + placeEx.Message);
        }
    }

    // -------------------------------------------------------------------------
    // Open family file (for editing in a new Revit tab)
    // -------------------------------------------------------------------------

    private void ExecuteOpenFamily(UIApplication app)
    {
        try
        {
            // OpenAndActivateDocument switches Revit's active tab to the
            // family — same behaviour as File → Open on the .rfa.
            app.OpenAndActivateDocument(FamilyPath!);
            Complete(null);
        }
        catch (Exception ex)
        {
            Complete("Could not open family: " + ex.Message);
        }
    }

    // -------------------------------------------------------------------------
    // Launch template — create + activate a new family / project doc
    // -------------------------------------------------------------------------
    // Delegates to TemplateLauncher so the dock path and the start-screen
    // window use identical SaveAs-to-drafts + OpenAndActivate logic. See
    // TemplateLauncher for the rationale (NewFamilyDocument alone doesn't
    // produce a visible active UIDocument).

    private void ExecuteLaunchTemplate(UIApplication app)
        => Complete(TemplateLauncher.Launch(app, FamilyPath!));

    // -------------------------------------------------------------------------
    // Load only
    // -------------------------------------------------------------------------

    private void ExecuteLoadOnly(Document doc)
    {
        if (!LoadFamilyInto(doc, FamilyPath!, out string? error))
        {
            Complete(error);
            return;
        }
        Complete(null);
    }

    // -------------------------------------------------------------------------
    // Insert wall type (System tab)
    // -------------------------------------------------------------------------

    private void ExecuteInsertWallType(UIDocument uiDoc, Document doc)
    {
        string typeName = TypeName ?? string.Empty;
        if (typeName.Length == 0)
        {
            Complete("No wall type name given.");
            return;
        }

        // Collision policy: reuse the project's type when the name already
        // exists — non-destructive, and any project-side tweaks survive.
        WallType? wallType = FindWallType(doc, typeName);

        if (wallType == null)
        {
            Document? libDoc = null;
            try
            {
                libDoc = doc.Application.OpenDocumentFile(FamilyPath!);
                var libType = FindWallType(libDoc, typeName);
                if (libType == null)
                {
                    Complete($"Wall type '{typeName}' not found in {Path.GetFileName(FamilyPath!)}.");
                    return;
                }

                // Materials and the compound structure travel with the copy.
                // Duplicate support types (materials, fill patterns) keep the
                // project's versions — same policy as Pipe Systems.
                var options = new CopyPasteOptions();
                options.SetDuplicateTypeNamesHandler(new KeepDestinationOnDuplicate());

                using var t = new Transaction(doc, "CT | Revit: Load Wall Type");
                t.Start();
                try
                {
                    ElementTransformUtils.CopyElements(
                        libDoc, new[] { libType.Id }, doc, Transform.Identity, options);
                    t.Commit();
                }
                catch
                {
                    if (t.HasStarted()) t.RollBack();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Complete("Load error: " + ex.Message);
                return;
            }
            finally
            {
                try { libDoc?.Close(false); } catch { /* best-effort */ }
            }

            wallType = FindWallType(doc, typeName);
            if (wallType == null)
            {
                Complete($"Copy from library did not produce wall type '{typeName}'.");
                return;
            }
        }

        // Start the Wall tool with the type active. Make the type the
        // document default (that's the Type Selector's state), then post
        // Revit's own Wall command — identical to the user pressing WA, so
        // the Options Bar keeps its remembered session state (Location Line,
        // height constraint, ...). PostRequestForElementTypePlacement is NOT
        // used here: it mimics the Project-Browser drag-drop path, which
        // resets those options to Centerline / Unconnected every time.
        try
        {
            using var t = new Transaction(doc, "CT | Revit: Set Default Wall Type");
            t.Start();
            doc.SetDefaultElementTypeId(ElementTypeGroup.WallType, wallType.Id);
            t.Commit();
        }
        catch { /* Type Selector just keeps its previous type */ }

        // Focus Revit first (see ExecuteInsert). If the command can't post
        // the type is still loaded, so don't surface that as an error dialog.
        try { SetForegroundWindow(uiDoc.Application.MainWindowHandle); } catch { /* best-effort */ }
        try
        {
            uiDoc.Application.PostCommand(
                RevitCommandId.LookupPostableCommandId(PostableCommand.ArchitecturalWall));
        }
        catch
        {
            // Older builds / command unavailable: fall back to the drag-drop
            // style placement (loses Options Bar state but still places).
            try { uiDoc.PostRequestForElementTypePlacement(wallType); } catch { /* type is in the project */ }
        }
        Complete(null);
    }

    private static WallType? FindWallType(Document doc, string name)
        => new FilteredElementCollector(doc)
            .OfClass(typeof(WallType))
            .Cast<WallType>()
            .FirstOrDefault(wt =>
            {
                try { return wt.Name == name; }
                catch { return false; }
            });

    // -------------------------------------------------------------------------
    // Insert wall sweep type (System tab — "Wall Sweeps" root)
    // -------------------------------------------------------------------------

    private void ExecuteInsertWallSweepType(UIDocument uiDoc, Document doc)
    {
        string typeName = TypeName ?? string.Empty;
        if (typeName.Length == 0)
        {
            Complete("No wall sweep type name given.");
            return;
        }

        // Same collision policy as wall types: reuse the project's type when
        // the name already exists, otherwise copy it out of the library. The
        // copy brings the sweep's profile family and material along.
        ElementType? sweepType = FindWallSweepType(doc, typeName);

        if (sweepType == null)
        {
            Document? libDoc = null;
            try
            {
                libDoc = doc.Application.OpenDocumentFile(FamilyPath!);
                var libType = FindWallSweepType(libDoc, typeName);
                if (libType == null)
                {
                    Complete($"Wall sweep type '{typeName}' not found in {Path.GetFileName(FamilyPath!)}.");
                    return;
                }

                var options = new CopyPasteOptions();
                options.SetDuplicateTypeNamesHandler(new KeepDestinationOnDuplicate());

                using var t = new Transaction(doc, "CT | Revit: Load Wall Sweep Type");
                t.Start();
                try
                {
                    ElementTransformUtils.CopyElements(
                        libDoc, new[] { libType.Id }, doc, Transform.Identity, options);
                    t.Commit();
                }
                catch
                {
                    if (t.HasStarted()) t.RollBack();
                    throw;
                }
            }
            catch (Exception ex)
            {
                Complete("Load error: " + ex.Message);
                return;
            }
            finally
            {
                try { libDoc?.Close(false); } catch { /* best-effort */ }
            }

            sweepType = FindWallSweepType(doc, typeName);
            if (sweepType == null)
            {
                Complete($"Copy from library did not produce wall sweep type '{typeName}'.");
                return;
            }
        }

        // Make the type the Type Selector's initial state for the sweep tool.
        // Wall sweeps' default-type slot is CorniceType (their internal name).
        try
        {
            using var t = new Transaction(doc, "CT | Revit: Set Default Wall Sweep Type");
            t.Start();
            doc.SetDefaultElementTypeId(ElementTypeGroup.CorniceType, sweepType.Id);
            t.Commit();
        }
        catch { /* Type Selector just keeps its previous type */ }

        // Post the native Wall Sweep tool — but only when the active view can
        // host it. Revit silently ignores posted commands that are disabled in
        // the current context, so in a plan view we stop after loading the
        // type; the pane words its status message accordingly (and the Edge
        // Trim ribbon button starts the tool later).
        var viewType = uiDoc.ActiveView?.ViewType;
        bool viewOk = viewType is ViewType.ThreeD or ViewType.Elevation or ViewType.Section;
        if (viewOk)
        {
            try { SetForegroundWindow(uiDoc.Application.MainWindowHandle); } catch { /* best-effort */ }
            try
            {
                uiDoc.Application.PostCommand(
                    RevitCommandId.LookupPostableCommandId(PostableCommand.SweepWall));
            }
            catch { /* the type is in the project either way */ }
        }
        Complete(null);
    }

    /// <summary>Wall sweep types are plain ElementTypes in the Wall Sweeps
    /// category (OST_Cornices) — there's no dedicated class to filter on.</summary>
    private static ElementType? FindWallSweepType(Document doc, string name)
        => new FilteredElementCollector(doc)
            .OfCategory(BuiltInCategory.OST_Cornices)
            .WhereElementIsElementType()
            .Cast<ElementType>()
            .FirstOrDefault(et =>
            {
                try { return et.Name == name; }
                catch { return false; }
            });

    /// <summary>On duplicate support-type names during CopyElements, keep the
    /// active project's versions (materials, fill patterns, line patterns).</summary>
    private sealed class KeepDestinationOnDuplicate : IDuplicateTypeNamesHandler
    {
        public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args)
            => DuplicateTypeAction.UseDestinationTypes;
    }

    // -------------------------------------------------------------------------
    // Family loading (shared)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Load the family and return the FamilySymbol to place. When a specific
    /// <see cref="TypeName"/> is requested we use LoadFamilySymbol — this is
    /// REQUIRED for type-catalog families: LoadFamily alone brings in only the
    /// family's default type, so any other catalog type would silently resolve
    /// to the default (the "it only ever inserts the first type" bug). With no
    /// type requested we LoadFamily and take the first symbol.
    /// </summary>
    private FamilySymbol? LoadAndResolveSymbol(Document doc, string familyName, out string? error)
    {
        error = null;
        FamilySymbol? loaded = null;

        using (var t = new Transaction(doc, "CT | Revit: Load Family"))
        {
            t.Start();
            try
            {
                if (!string.IsNullOrEmpty(TypeName))
                    doc.LoadFamilySymbol(FamilyPath!, TypeName, new OverwriteFamilyLoadOptions(), out loaded);
                else
                    doc.LoadFamily(FamilyPath!, new OverwriteFamilyLoadOptions(), out _);
                t.Commit();
            }
            catch (Exception ex)
            {
                if (t.HasStarted()) t.RollBack();
                error = "Load error: " + ex.Message;
                return null;
            }
        }

        if (loaded != null && loaded.IsValidObject) return loaded;

        // LoadFamilySymbol returns null when the type was already present, and
        // the no-type path doesn't hand back a symbol — resolve from the project.
        var symbols = new FilteredElementCollector(doc)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .Where(fs => fs.IsValidObject
                         && fs.Family != null
                         && fs.Family.IsValidObject
                         && fs.Family.Name == familyName)
            .ToList();

        if (symbols.Count == 0) return null;

        FamilySymbol? match = null;
        if (!string.IsNullOrEmpty(TypeName))
        {
            match = symbols.FirstOrDefault(fs =>
            {
                try { return fs.Name == TypeName; }
                catch { return false; }
            });
        }
        return match ?? symbols[0];
    }

    private static bool LoadFamilyInto(Document doc, string familyPath, out string? error)
    {
        error = null;
        using var t = new Transaction(doc, "CT | Revit: Load Family");
        t.Start();
        try
        {
            doc.LoadFamily(familyPath, new OverwriteFamilyLoadOptions(), out _);
            t.Commit();
            return true;
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            error = "Load error: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// IFamilyLoadOptions that always replaces the existing family on
    /// conflict, matching the pyRevit version's behaviour.
    /// </summary>
    // OverwriteLoadOptions moved to the shared CTR.App.UI
    // OverwriteFamilyLoadOptions class, 2026-07-29.
}
