// =============================================================================
// CTR.App — Generate Containers Command
// =============================================================================
// Primary action of the Options-panel "Containers" split-button. Opens the
// GenerateContainersDialog, then dispatches:
//
//   • Generate — reads option definitions from CT | Revit storage, computes
//     spatial container positions via the directional layout engine (using
//     the dialog's Model Orientation + the Core size), creates per-container
//     views, draws boundaries, and writes containers + settings to storage.
//
//   • Open View — activates the Floor Plan the user picked so they can adjust
//     its crop region, then the command ends. The user re-runs Containers
//     when the crop is set.
//
// CORE SIZING is first-run only: the first generate derives the Core from the
// dialog's picked Floor Plan crop (+ buffer / overrides); afterward it's read
// from stored ContainerSettings and the dialog's Option Layout panel is
// read-only.
//
// MODEL ORIENTATION (Front Faces / Garage Side) is shared with the Settings
// dialog — a generate run persists the dialog's choice back to CtrSettings.
// The Standard / Linear plan style is stored on ContainerSettings.
//
// Boxes-only redraw stays the split-button's separate Container Boxes entry.
//
// Port of Ba.Projects.tab/.../GenerateContainers.pushbutton/script.py.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.Containers;
using CTR.App.DockablePanes;
using CTR.App.UI;
using CTR.Core.Containers;
using CTR.Core.Layout;
using CTR.Core.Schema;
using CTR.Core.Settings;
using CTR.Core.Storage;
using Units = CTR.Core.Common.Units;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class GenerateContainersCommand : IExternalCommand
{
    /// <summary>
    /// Default per-container buffer (feet) the dialog seeds the Buffer field
    /// with — added to each side of the Core crop on the first run.
    /// </summary>
    private const double DefaultBufferFeet = 25.0;

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiDoc = commandData.Application.ActiveUIDocument;
        var doc   = uiDoc?.Document;
        if (doc == null || uiDoc == null)
        {
            TaskDialog.Show("Generate Containers", "No active document.");
            return Result.Cancelled;
        }

        var storage         = new LogicGraphStorage();
        var settingsService = new SettingsService(storage);

        LogicGraphData? data;
        try
        {
            data = storage.Load(doc);
        }
        catch (InvalidOperationException ex)
        {
            TaskDialog.Show("Generate Containers",
                "Failed to load CT | Revit data:\n\n" + ex.Message);
            return Result.Failed;
        }

        if (data == null)
        {
            TaskDialog.Show("Generate Containers",
                "No CT | Revit data found in this model.\n\n"
              + "Use the Logic Graph Editor to create options first.");
            return Result.Cancelled;
        }

        if (ContainerLayoutEngine.FlattenOptions(data).Count == 0)
        {
            bool allFlagged = ContainerLayoutEngine.NoContainerOptionCodes(data).Count > 0;
            TaskDialog.Show("Generate Containers",
                allFlagged
                    ? "Every option is marked \"No Container\" in the Logic Graph — nothing to generate.\n\n"
                    + "Untick No Container on the options that need containers."
                    : "No options found in CT | Revit data.\n\n"
                    + "Add Options or SubOptions in the Logic Graph Editor.");
            return Result.Cancelled;
        }

        // ---- Heads-up: Container Location drives the layout ----------------
        var heads = new TaskDialog("Generate Containers")
        {
            MainInstruction = "Logic Graph | Option Node - Container Location",
            MainContent     =
                "Container layout is dependent on the \"Container Location\" setting "
              + "from Logic Graph. Ensure each Node's Location has been set correctly "
              + "prior to generating containers.",
            CommonButtons   = TaskDialogCommonButtons.Ok | TaskDialogCommonButtons.Cancel,
            DefaultButton   = TaskDialogResult.Ok,
        };
        if (heads.Show() != TaskDialogResult.Ok)
            return Result.Cancelled;

        // ---- Dialog ---------------------------------------------------------
        var resolved = settingsService.Resolve(doc) ?? CtrSettings.Defaults();

        var cs0 = data.ContainerSettings;
        bool coreLocked = cs0 != null && cs0.ContainerWidth > 0;

        double lockedW = 0, lockedH = 0, lockedBuffer = 0;
        if (coreLocked)
        {
            lockedW = Units.MmToFeet(cs0!.ContainerWidth);
            lockedH = Units.MmToFeet(cs0.ContainerHeight);
            if (cs0.CropWidth > 0)
                lockedBuffer = (lockedW - Units.MmToFeet(cs0.CropWidth)) / 2.0;
        }

        var dialog = new GenerateContainersDialog(
            doc,
            uiDoc.ActiveGraphicalView ?? uiDoc.ActiveView,
            resolved.ModelFrontFaces ?? "N",
            resolved.ModelGarageSide ?? "R",
            resolved.PlanStyle ?? "standard",
            coreLocked,
            lockedW, lockedH, lockedBuffer,
            DefaultBufferFeet);

        if (dialog.ShowAsRevitDialog() != true)
            return Result.Cancelled;

        // ---- Open View — activate the picked view and end -------------------
        if (dialog.Action == GenerateContainersAction.OpenView)
        {
            if (dialog.ViewForOpen != null)
            {
                try { uiDoc.ActiveView = dialog.ViewForOpen; }
                catch { /* view couldn't be activated — nothing more to do */ }
            }
            return Result.Succeeded;
        }

        // ---- Generate -------------------------------------------------------
        return Generate(doc, storage, data, dialog,
            NormaliseFront(dialog.FrontFaces),
            NormaliseGarage(dialog.GarageSide),
            dialog.PlanStyle,
            coreLocked);
    }

    // -------------------------------------------------------------------------
    // Generate — full layout pass
    // -------------------------------------------------------------------------

    private static Result Generate(
        Document doc, LogicGraphStorage storage, LogicGraphData data,
        GenerateContainersDialog dialog,
        string frontFaces, string garageSide, string planStyle, bool coreLocked)
    {
        // ---- Container dimensions -------------------------------------------
        double containerWidthFeet, containerHeightFeet, coreCenterXFeet, coreCenterYFeet;
        double cropWidthFeet, cropHeightFeet;

        if (coreLocked)
        {
            // Subsequent runs reuse the stored Core so the layout stays put.
            var cs = data.ContainerSettings!;
            containerWidthFeet  = Units.MmToFeet(cs.ContainerWidth);
            containerHeightFeet = Units.MmToFeet(cs.ContainerHeight);
            coreCenterXFeet     = Units.MmToFeet(cs.CoreCenterX);
            coreCenterYFeet     = Units.MmToFeet(cs.CoreCenterY);
            cropWidthFeet       = cs.CropWidth  > 0 ? Units.MmToFeet(cs.CropWidth)  : containerWidthFeet;
            cropHeightFeet      = cs.CropHeight > 0 ? Units.MmToFeet(cs.CropHeight) : containerHeightFeet;
        }
        else
        {
            // First run — the dialog resolved the Core from the picked Floor
            // Plan's crop + overrides.
            containerWidthFeet  = dialog.ResultContainerWidthFeet;
            containerHeightFeet = dialog.ResultContainerHeightFeet;
            coreCenterXFeet     = dialog.ResultCoreCenterXFeet;
            coreCenterYFeet     = dialog.ResultCoreCenterYFeet;
            cropWidthFeet       = dialog.ResultCropWidthFeet;
            cropHeightFeet      = dialog.ResultCropHeightFeet;

            if (containerWidthFeet <= 0 || containerHeightFeet <= 0)
            {
                TaskDialog.Show("Generate Containers",
                    "Could not determine the Core size from the selected view.");
                return Result.Cancelled;
            }
        }

        // ---- Compute layout (no Revit mutations yet) ------------------------
        var options            = ContainerLayoutEngine.FlattenOptions(data);
        var existingContainers = (IReadOnlyDictionary<string, ContainerData>)data.Containers;

        var layoutInput = new LayoutInput
        {
            Data                = data,
            Options             = options,
            ContainerWidthFeet  = containerWidthFeet,
            ContainerHeightFeet = containerHeightFeet,
            CoreCenterXFeet     = coreCenterXFeet,
            CoreCenterYFeet     = coreCenterYFeet,
            ExistingContainers  = existingContainers,
            FrontFaces          = frontFaces,
            GarageSide          = garageSide
        };

        var (fullLayout, layoutMode) = ContainerLayoutEngine.ComputeWithMode(layoutInput);

        var newContainers = new Dictionary<string, ContainerData>();
        foreach (var (code, ci) in fullLayout)
            if (!existingContainers.ContainsKey(code))
                newContainers[code] = ci;

        // Existing containers are preserved verbatim, so a box the user moved
        // (record not yet synced) stays out of step either way — say so.
        string driftSummary = DriftSummary(doc, data);

        if (newContainers.Count == 0)
        {
            TaskDialog.Show("Generate Containers",
                $"All containers are up to date.\n\n"
              + $"Existing containers: {existingContainers.Count}"
              + driftSummary
              + NoContainerSummary(data));
            return Result.Succeeded;
        }

        // ---- Apply inside a single transaction ------------------------------
        using var t = new Transaction(doc, "CT | Revit: Generate Containers");
        t.Start();
        try
        {
            int viewsCreated;
            using (ContainerMoveUpdater.Suppress())
            {
                viewsCreated = ApplyToModel(doc, fullLayout, newContainers,
                    FamilyBrowserConfig.GetLibraryPath());
            }

            data.Containers = fullLayout;
            UpdateContainerSettings(data,
                containerWidthFeet, containerHeightFeet,
                coreCenterXFeet,    coreCenterYFeet,
                cropWidthFeet,      cropHeightFeet,
                layoutMode,
                frontFaces, garageSide, planStyle);

            // Persist orientation to CtrSettings too, so the Settings
            // dialog (which shares these values) reflects the dialog's choice.
            data.Settings ??= CtrSettings.Defaults();
            data.Settings.ModelFrontFaces = frontFaces;
            data.Settings.ModelGarageSide = garageSide;
            data.Settings.PlanStyle       = planStyle;

            storage.Save(doc, data);
            t.Commit();

            CTR.App.Application.CtrApplication.OptionSetsBrowserPane?.LoadContainers();

            TaskDialog.Show("Generate Containers",
                $"Containers Generated Successfully\n\n"
              + $"New views created: {viewsCreated}\n"
              + $"New containers:    {newContainers.Count}\n"
              + $"Existing preserved: {existingContainers.Count}"
              + driftSummary
              + NoContainerSummary(data));
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            // !HasEnded guard: the try continues past Commit() (pane refresh +
            // summary dialog); rolling back an ended transaction throws.
            if (t.HasStarted() && !t.HasEnded()) t.RollBack();
            TaskDialog.Show("Generate Containers",
                "Error generating containers:\n\n" + ex.Message);
            return Result.Failed;
        }
    }

    /// <summary>
    /// Trailing line for the results dialogs: OptBox elements that no longer
    /// sit on their stored record (moved without the live updater). Read-only.
    /// </summary>
    private static string DriftSummary(Document doc, LogicGraphData data)
    {
        List<ContainerDrift> drifts;
        try { drifts = ContainerReconciler.FindDrift(doc, data); }
        catch { return string.Empty; }
        if (drifts.Count == 0) return string.Empty;

        return $"\n\nMoved boxes: {drifts.Count} container box(es) no longer match their "
             + "stored location — " + string.Join(", ", drifts.Select(d => d.Code).Take(8))
             + (drifts.Count > 8 ? ", …" : string.Empty)
             + ".\nRun Containers ▸ Sync Containers to update the records.";
    }

    /// <summary>
    /// Trailing lines for the results dialogs: which options were skipped
    /// because they carry the Logic Graph's "No Container" flag, and any
    /// leftover container that now belongs to such an option. Leftovers are
    /// never deleted automatically — they may still hold groups.
    /// </summary>
    private static string NoContainerSummary(LogicGraphData data)
    {
        var skipped = ContainerLayoutEngine.NoContainerOptionCodes(data);
        var stale   = ContainerLayoutEngine.StaleNoContainerCodes(data);
        if (skipped.Count == 0 && stale.Count == 0) return string.Empty;

        var sb = new System.Text.StringBuilder();
        sb.Append("\n\nSkipped (No Container): ").Append(skipped.Count)
          .Append(" option(s) — ").Append(string.Join(", ", skipped));
        if (stale.Count > 0)
        {
            sb.Append("\n\nLeft in place: ").Append(stale.Count)
              .Append(" existing container(s) whose option is now marked No Container — ")
              .Append(string.Join(", ", stale))
              .Append(".\nDelete them by hand if they are no longer needed.");
        }
        return sb.ToString();
    }

    // -------------------------------------------------------------------------
    // Revit mutations (transaction-scoped)
    // -------------------------------------------------------------------------

    private static int ApplyToModel(
        Document doc,
        IReadOnlyDictionary<string, ContainerData> fullLayout,
        IDictionary<string, ContainerData> newContainers,
        string? libraryRoot)
    {
        int viewsCreated = 0;

        var symbols = OptBoxFamilyLoader.Load(doc,
            OptBoxFamilyLoader.FindRfaInLibrary(libraryRoot));

        var (masterView, masterIsNew) = ContainerViewBuilder.GetOrCreateMasterView(doc, fullLayout);
        if (masterView != null) viewsCreated++;

        // A model-based OptBox is one element per container for the whole
        // model — placing it in the OPT_ view AND the master would duplicate
        // the handle. Place it once (in the master when we draw there).
        bool modelBased = symbols?.IsModelBased == true;

        if (masterView != null && masterIsNew)
        {
            foreach (var (code, ci) in fullLayout)
                DrawContainerBoundary(doc, masterView, code, ci, symbols);

            DrawNestingGroupBoxes(doc, masterView, fullLayout, symbols);
        }

        foreach (var (valueCode, container) in newContainers)
        {
            var view = ContainerViewBuilder.GetOrCreateContainerView(doc, valueCode, container);
            if (view == null) continue;

            viewsCreated++;
            // ContainerData.ViewId is int in storage; element ids fit in
            // practice (Value is long only for API-forward-compat).
            container.ViewId = (int)view.Id.Value;

            bool drawnInMaster = masterView != null && masterIsNew;
            if (!(modelBased && drawnInMaster))
                DrawContainerBoundary(doc, view, valueCode, container, symbols);

            if (masterView != null && !masterIsNew && !modelBased)
                DrawContainerBoundary(doc, masterView, valueCode, container, symbols);
        }

        return viewsCreated;
    }

    /// <summary>
    /// Draw one container's boundary in a view. Uses the OptBox family
    /// (Core type for Core, Container type otherwise) when symbols are
    /// available; falls back to a detail-line rectangle + text-note label.
    /// </summary>
    private static void DrawContainerBoundary(
        Document doc, View view, string valueCode, ContainerData ci, OptBoxSymbols? symbols)
    {
        if (symbols != null)
        {
            var symbol = ci.IsCore() ? symbols.Core : symbols.Container;
            if (symbol != null)
            {
                ContainerBoundaryDrawer.PlaceInstance(doc, view, ci, symbol, valueCode);
                return;
            }
        }
        ContainerBoundaryDrawer.DrawWithLabel(doc, view, ci);
    }

    /// <summary>
    /// Draw nesting-group boxes (Node for same-option stacks, Group for
    /// dependency groups) in the given view.
    /// </summary>
    private static void DrawNestingGroupBoxes(
        Document doc, View view,
        IReadOnlyDictionary<string, ContainerData> containers,
        OptBoxSymbols? symbols)
    {
        var nesting = NestingGroupAnalyzer.Analyse(containers);
        if (nesting.IsEmpty) return;

        foreach (var (rootOpt, members) in nesting.NodeGroups)
            DrawNestingBox(doc, view, members, containers, rootOpt, symbols?.Node);

        foreach (var (rootOpt, members) in nesting.DependencyGroups)
            DrawNestingBox(doc, view, members, containers, $"GROUP: {rootOpt}", symbols?.Group);
    }

    private static void DrawNestingBox(
        Document doc, View view,
        IReadOnlyList<string> members,
        IReadOnlyDictionary<string, ContainerData> containers,
        string label,
        FamilySymbol? symbol)
    {
        var bounds = NestingGroupAnalyzer.BoundsForGroup(
            members, containers, LayoutConstants.NestingGroupMargin);
        if (bounds == null) return;

        var (minX, minY, maxX, maxY) = bounds.Value;

        if (symbol != null)
        {
            double cx = (minX + maxX) / 2.0;
            double cy = (minY + maxY) / 2.0;
            ContainerBoundaryDrawer.PlaceInstance(
                doc, view, cx, cy, maxX - minX, maxY - minY, symbol, label);
            return;
        }

        ContainerBoundaryDrawer.DrawRectangleAt(doc, view, minX, minY, maxX, maxY);
        ContainerBoundaryDrawer.DrawLabelAt(doc, view, minX + 2.0, maxY - 2.0, label);
    }

    private static void UpdateContainerSettings(
        LogicGraphData data,
        double containerWidthFeet, double containerHeightFeet,
        double coreCenterXFeet,    double coreCenterYFeet,
        double cropWidthFeet,      double cropHeightFeet,
        LayoutMode layoutMode,
        string frontFaces, string garageSide, string planStyle)
    {
        string nowIso  = DateTime.UtcNow.ToString("o");
        string modeStr = layoutMode.ToString().ToLowerInvariant();

        if (data.ContainerSettings == null)
        {
            data.ContainerSettings = new ContainerSettingsData
            {
                ContainerWidth  = Units.FeetToMm(containerWidthFeet),
                ContainerHeight = Units.FeetToMm(containerHeightFeet),
                CoreCenterX     = Units.FeetToMm(coreCenterXFeet),
                CoreCenterY     = Units.FeetToMm(coreCenterYFeet),
                CropWidth       = Units.FeetToMm(cropWidthFeet),
                CropHeight      = Units.FeetToMm(cropHeightFeet),
                LayoutMode      = modeStr,
                ModelFrontFaces = frontFaces,
                ModelGarageSide = garageSide,
                PlanStyle       = planStyle,
                GeneratedAt     = nowIso
            };
        }
        else
        {
            data.ContainerSettings.LastUpdated     = nowIso;
            data.ContainerSettings.LayoutMode      = modeStr;
            data.ContainerSettings.ModelFrontFaces = frontFaces;
            data.ContainerSettings.ModelGarageSide = garageSide;
            data.ContainerSettings.PlanStyle       = planStyle;
        }
    }

    private static string NormaliseFront(string? value)
        => value is "N" or "S" or "E" or "W" ? value : "N";

    private static string NormaliseGarage(string? value)
        => value is "L" or "R" ? value : "R";
}
