// =============================================================================
// CTR.App — Drawing Package Dialog (Code-Behind)
// =============================================================================
// Hosts the DrawingPackageViewModel and owns every Revit-side concern. The
// dialog is MODAL inside DrawingPackageCommand.Execute, so all handlers run
// with the command's valid API context (the same pattern the Settings
// dialog's "Assign Existing Elements" sweep relies on) — no ExternalEvent
// plumbing needed. Mid-wizard work runs in its own committed transactions:
//
//   • Step entry     → lazy view collection + thumbnail export (no txn;
//                      ExportImage requires the doc NOT be modifiable)
//   • Option checked → txn: create the PKG_ plan view + halftoned Core
//                      context copies (OptionViewFactory)
//   • Add Section…   → OptionSectionDialog, then txn: SectionViewFactory
//   • Apply/Reset crop → txn: shrink/restore the active view's CropBox
//                      (original crop boxes remembered per view so Reset and
//                      Cancel can put user views back exactly)
//   • Create Sheets  → txn: prune stale wizard views, then create sheets +
//                      viewports (SheetPackageGenerator)
//   • Cancel / close → optional cleanup txn deleting everything the wizard
//                      created and restoring crops it changed
//
// SIZING NOTE (field bug, fixed 2026-08-27): the layout expander must set
// Width BEFORE raising MinWidth. Raising MinWidth above the current width
// makes Windows grow the window immediately and WPF writes the new size back
// into the Width property — so a subsequent `Width += panel` stacked the
// panel width on top of the already-grown window (the "main portion gets
// wider" bug). Collapse is the mirror image: lower MinWidth first.
// =============================================================================

using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.DrawingPackage;
using CTR.App.UI.ViewModels;
using CTR.Core.Containers;
using CTR.Core.Schema;
using CTR.Core.Storage;
using View  = Autodesk.Revit.DB.View;    // disambiguate vs WPF
using Point = System.Windows.Point;      // disambiguate vs Autodesk.Revit.DB.Point

namespace CTR.App.UI;

public partial class DrawingPackageDialog : Window
{
    private readonly Document _doc;
    private readonly DrawingPackageViewModel _vm;
    private readonly PackageWorkspace _workspace = new();

    private readonly IReadOnlyDictionary<string, ContainerData> _containers;
    private readonly ContainerData? _core;

    // Original crop of every view the wizard's crop editor touched:
    // viewId → (crop box, was CropBoxActive, was Annotation Crop on). Lets
    // Reset Crop and Cancel put user-owned views back exactly as found.
    private readonly Dictionary<long, (BoundingBoxXYZ Box, bool WasActive, bool AnnoWasActive)> _originalCrops = new();

    /// <summary>True once Create Sheets committed successfully.</summary>
    public bool Generated { get; private set; }

    /// <summary>
    /// True when the model changes made during this session should survive
    /// the dialog closing (sheets were generated, or the user chose to keep
    /// the generated views on cancel). The hosting command assimilates its
    /// TransactionGroup when true and rolls it back when false.
    /// </summary>
    public bool KeepChanges { get; private set; }

    public DrawingPackageDialog(Document doc, DrawingPackageViewModel vm, ILogicGraphStorage? storage)
    {
        InitializeComponent();

        _doc = doc;
        _vm  = vm;

        _containers = storage?.GetContainers(doc)
                      ?? new Dictionary<string, ContainerData>();
        _core = FindCore(_containers);

        PopulateStats();

        _vm.StepEntered       += (_, step) => PopulateStep(step);
        _vm.GenerateRequested += (_, _) => OnGenerate();
        _vm.CancelRequested   += (_, _) => Close();
        _vm.ActiveViewChanged += (_, state) => OnActiveViewChanged(state);

        _vm.CropEditor.CropApplyRequested += (_, _) => OnCropApply();
        _vm.CropEditor.CropResetRequested += (_, _) => OnCropReset();

        DataContext = _vm;
    }

    private void PopulateStats()
    {
        try
        {
            var info = _doc.ProjectInformation;
            _vm.Stats.ModelName   = string.IsNullOrWhiteSpace(info?.Name)   ? "—" : info!.Name;
            _vm.Stats.ModelNumber = string.IsNullOrWhiteSpace(info?.Number) ? "—" : info!.Number;
        }
        catch { /* stats stay on placeholders */ }
    }

    private static ContainerData? FindCore(IReadOnlyDictionary<string, ContainerData> containers)
    {
        if (containers.TryGetValue(ContainerNames.CoreCode, out var hit)) return hit;
        return containers.Values.FirstOrDefault(c => c.IsCore());
    }

    // -------------------------------------------------------------------------
    // Lazy step population
    // -------------------------------------------------------------------------

    private void PopulateStep(WizardStepViewModel step)
    {
        if (step.IsPopulated) return;

        switch (step)
        {
            case ViewSelectStepViewModel v when v.Discipline == SheetDiscipline.Plans:
                PopulateViewStep(v, CollectPlanViews());
                break;
            case ViewSelectStepViewModel v when v.Discipline == SheetDiscipline.Elevations:
                PopulateViewStep(v, CollectElevationViews());
                break;
            case ViewSelectStepViewModel v when v.Discipline == SheetDiscipline.Mep:
                PopulateViewStep(v, Collect3DViews());
                break;
            case OptionsStepViewModel o:
                PopulateOptionsStep(o);
                break;
        }
        step.IsPopulated = true;
    }

    private List<View> CollectPlanViews()
    {
        return new FilteredElementCollector(_doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .Where(v => !v.IsTemplate
                        && v.ViewType == ViewType.FloorPlan
                        && !IsWizardOrContainerView(v.Name))
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .Cast<View>()
            .ToList();
    }

    private List<View> CollectElevationViews()
    {
        return new FilteredElementCollector(_doc)
            .OfClass(typeof(ViewSection))
            .Cast<ViewSection>()
            .Where(v => !v.IsTemplate
                        && v.ViewType == ViewType.Elevation
                        && !IsWizardOrContainerView(v.Name))
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .Cast<View>()
            .ToList();
    }

    /// <summary>Every non-template 3D view (isometric and perspective) — the
    /// MEP / Isometric Views step's candidates.</summary>
    private List<View> Collect3DViews()
    {
        return new FilteredElementCollector(_doc)
            .OfClass(typeof(View3D))
            .Cast<View3D>()
            .Where(v => !v.IsTemplate && !IsWizardOrContainerView(v.Name))
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .Cast<View>()
            .ToList();
    }

    private static string TypeLabelFor(View v) => v switch
    {
        View3D { IsPerspective: true } => "Perspective 3D",
        View3D                         => "Isometric 3D",
        _                              => v.ViewType.ToString(),
    };

    private static bool IsWizardOrContainerView(string name) =>
        name.StartsWith(OptionViewFactory.ViewPrefix, StringComparison.Ordinal)
        || name.StartsWith(ContainerNames.OptViewPrefix, StringComparison.Ordinal)
        || name == ContainerNames.MasterViewName;

    private void PopulateViewStep(ViewSelectStepViewModel step, List<View> views)
    {
        step.Candidates.Clear();
        foreach (var v in views)
        {
            RegisterViewState(v);
            var candidate = new ViewCandidateViewModel(v.Id, v.Name, TypeLabelFor(v), step.Discipline);
            step.Candidates.Add(candidate);
            _vm.WireCandidate(candidate, step.Discipline);
        }

        if (views.Count == 0)
        {
            step.StatusText = "No candidate views found in this model.";
            return;
        }

        ExportThumbnails(step, views);
    }

    /// <summary>Measure a view's model extent (crop box when active, else
    /// paper outline × scale) and record its placement state on the VM.</summary>
    private ViewPlacementState RegisterViewState(View v)
    {
        double wFt, hFt;
        try
        {
            if (v.CropBoxActive)
            {
                var cb = v.CropBox;
                wFt = cb.Max.X - cb.Min.X;
                hFt = cb.Max.Y - cb.Min.Y;
            }
            else
            {
                var o = v.Outline;
                wFt = (o.Max.U - o.Min.U) * v.Scale;
                hFt = (o.Max.V - o.Min.V) * v.Scale;
            }
        }
        catch
        {
            wFt = 40; hFt = 30;
        }
        return _vm.RegisterViewState(v.Id, v.Name, wFt, hFt, Math.Max(1, v.Scale));
    }

    private void ExportThumbnails(ViewSelectStepViewModel step, List<View> views)
    {
        Mouse.OverrideCursor = Cursors.Wait;
        step.StatusText = "Rendering previews…";
        try
        {
            for (int i = 0; i < views.Count; i++)
            {
                ReportProgress($"Rendering preview {i + 1} of {views.Count} — {views[i].Name}", i, views.Count);
                string? path = ViewThumbnailCache.GetOrExport(_doc, views[i]);
                step.Candidates[i].SetThumbnailPath(path);
            }
            step.StatusText = $"{views.Count} view{(views.Count == 1 ? "" : "s")} found.";
        }
        finally
        {
            Mouse.OverrideCursor = null;
            ClearProgress();
        }
    }

    private void PopulateOptionsStep(OptionsStepViewModel step)
    {
        step.Rows.Clear();

        if (_core == null)
        {
            step.StatusText = "No Core container found — option views can't be generated.";
            return;
        }

        foreach (var (code, container) in _containers
                     .Where(kv => !kv.Value.IsCore()
                                  && !string.Equals(kv.Key, ContainerNames.CoreCode, StringComparison.Ordinal))
                     .OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            string display = string.IsNullOrEmpty(container.OptionCode)
                ? code
                : $"{container.OptionCode} : {container.ValueName}";

            var row = new OptionRowViewModel(code, display);
            row.Toggled          += (_, _) => OnOptionToggled(row, container);
            row.SectionRequested += (_, _) => OnSectionRequested(row, container);
            step.Rows.Add(row);
        }

        // Preview thumbnails before an option is included: the container
        // workflow's "OPT_{code}" view (created by Generate Containers) shows
        // the option in its container; the PKG_ view replaces it once made.
        Mouse.OverrideCursor = Cursors.Wait;
        step.StatusText = "Rendering previews…";
        try
        {
            for (int i = 0; i < step.Rows.Count; i++)
            {
                var row = step.Rows[i];
                ReportProgress($"Rendering preview {i + 1} of {step.Rows.Count} — {row.Display}", i, step.Rows.Count);
                var preview = FindViewPlanByName(ContainerNames.OptViewPrefix + row.Code);
                if (preview != null)
                    row.SetThumbnailPath(ViewThumbnailCache.GetOrExport(_doc, preview));
            }
        }
        finally
        {
            Mouse.OverrideCursor = null;
            ClearProgress();
        }

        step.StatusText = step.Rows.Count == 0
            ? "No option containers found. Run Generate Containers first."
            : $"{step.Rows.Count} option{(step.Rows.Count == 1 ? "" : "s")} found.";
    }

    private ViewPlan? FindViewPlanByName(string name) =>
        new FilteredElementCollector(_doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.Name == name);

    // -------------------------------------------------------------------------
    // Option view creation
    // -------------------------------------------------------------------------

    private void OnOptionToggled(OptionRowViewModel row, ContainerData container)
    {
        if (!row.IsSelected)
        {
            // Views stay in the model (cheap to keep; cancel/finish cleans up
            // unused ones) — the sheet is simply dropped from the package.
            _vm.SetOptionViews(row.Code, row.Display, null);
            return;
        }

        if (_core == null)
        {
            row.SetSelectedSilently(false);
            return;
        }

        // A PKG_ view left by an earlier run is about to be re-cropped —
        // remember its crop first so Reset Crop / Cancel can restore it.
        CaptureOriginalCropIfExisting(row.Code);

        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            ReportProgress($"Generating option view — {row.Display}…", 0, 2);
            ViewPlan? view = null;
            bool ok = RunTransaction("CT | Revit — Option View", () =>
            {
                view = OptionViewFactory.CreateOptionPlanView(
                    _doc, row.Code, container, _core,
                    _vm.OptionsStep.ContextMarginFeet,
                    _vm.OptionsStep.IncludeContext,
                    _workspace);
            }, out string error);

            if (!ok || view == null)
            {
                _workspace.ForgetOption(row.Code);   // rolled back — drop ids recorded mid-transaction
                row.SetSelectedSilently(false);
                TaskDialog.Show("CT | Revit — Drawing Package",
                    $"Could not create the option view:\n\n{(ok ? "No floor-plan view type or level available." : error)}");
                return;
            }

            RegisterViewState(view);

            ReportProgress("Rendering option preview…", 1, 2);

            // Crop just changed — a stale cached preview would lie.
            ViewThumbnailCache.Invalidate(_doc, view.Id);
            row.SetThumbnailPath(ViewThumbnailCache.GetOrExport(_doc, view));

            _vm.SetOptionViews(row.Code, row.Display, ViewListFor(row.Code));
        }
        finally
        {
            Mouse.OverrideCursor = null;
            ClearProgress();
        }
    }

    private void OnSectionRequested(OptionRowViewModel row, ContainerData container)
    {
        int n = _workspace.OptionSectionViews.TryGetValue(row.Code, out var existing) ? existing.Count : 0;
        var dlg = new OptionSectionDialog(row.Display, $"{OptionViewFactory.ViewPrefix}{row.Code}_SEC{n + 1}")
        {
            Owner = this,
        };
        if (dlg.ShowDialog() != true) return;

        var bounds = OptionViewFactory.GetOptionBounds(_doc, container) ?? FootprintBounds(container);

        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            ReportProgress("Creating section view…", 0, 1);
            ViewSection? section = null;
            bool ok = RunTransaction("CT | Revit — Option Section", () =>
            {
                section = SectionViewFactory.CreateSection(
                    _doc, bounds, dlg.Direction, dlg.ViewName,
                    dlg.SideMarginFeet, dlg.DepthPaddingFeet);
            }, out string error);

            if (!ok || section == null)
            {
                TaskDialog.Show("CT | Revit — Drawing Package",
                    $"Could not create the section view:\n\n{(ok ? "No Section view type available." : error)}");
                return;
            }

            if (!_workspace.OptionSectionViews.TryGetValue(row.Code, out var list))
                _workspace.OptionSectionViews[row.Code] = list = new List<ElementId>();
            list.Add(section.Id);

            RegisterViewState(section);

            row.SectionNames.Add(section.Name);
            row.RefreshSectionSummary();
            _vm.SetOptionViews(row.Code, row.Display, ViewListFor(row.Code));
        }
        finally
        {
            Mouse.OverrideCursor = null;
            ClearProgress();
        }
    }

    /// <summary>If a "PKG_{code}" view already exists (earlier run), record
    /// its crop before the factory re-crops it.</summary>
    private void CaptureOriginalCropIfExisting(string code)
    {
        string name = OptionViewFactory.ViewPrefix + code;
        var existing = new FilteredElementCollector(_doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.Name == name);
        if (existing == null || _originalCrops.ContainsKey(existing.Id.Value)) return;

        try
        {
            _originalCrops[existing.Id.Value] =
                (CloneBox(existing.CropBox), existing.CropBoxActive, ViewCropUtil.IsAnnotationCropActive(existing));
        }
        catch { /* leave unrecorded */ }
    }

    private static BoundingBoxXYZ FootprintBounds(ContainerData container)
    {
        var (minX, minY, maxX, maxY) = container.BoundsFeet();
        return new BoundingBoxXYZ
        {
            Min = new XYZ(minX, minY, 0),
            Max = new XYZ(maxX, maxY, 10),
        };
    }

    /// <summary>The views that make up an option's sheet: its PKG_ plan view
    /// FIRST (always — checking the option includes it), then any sections.</summary>
    private List<(ElementId Id, string Label)> ViewListFor(string code)
    {
        var list = new List<(ElementId, string)>();

        View? plan = _workspace.OptionPlanViews.TryGetValue(code, out var planId)
            ? _doc.GetElement(planId) as View
            : null;

        if (plan == null)
        {
            // Defensive: the factory registers both create and reuse paths,
            // but never let a bookkeeping gap drop the plan from the sheet —
            // find it by its conventional name and adopt it as pre-existing.
            plan = new FilteredElementCollector(_doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.Name == OptionViewFactory.ViewPrefix + code);
            if (plan != null)
            {
                _workspace.OptionPlanViews[code] = plan.Id;
                _workspace.PreExistingIds.Add(plan.Id);
                if (_vm.TryGetViewState(plan.Id) == null) RegisterViewState(plan);
            }
        }

        if (plan != null)
            list.Add((plan.Id, plan.Name));

        if (_workspace.OptionSectionViews.TryGetValue(code, out var sections))
            foreach (var id in sections)
                if (_doc.GetElement(id) is View section)
                    list.Add((id, section.Name));
        return list;
    }

    // -------------------------------------------------------------------------
    // Three-state candidate selection + active view
    // -------------------------------------------------------------------------

    private void Candidate_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ViewCandidateViewModel candidate })
        {
            _vm.HandleCandidateClick(candidate);
            e.Handled = true;
        }
    }

    /// <summary>Option rows use the same cycle; the row's Add Section button
    /// handles its own mouse-down, so it never reaches this handler.</summary>
    private void OptionRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OptionRowViewModel row })
        {
            _vm.HandleOptionRowClick(row);
            e.Handled = true;
        }
    }

    /// <summary>Load the active view's thumbnail into the crop editor.</summary>
    private void OnActiveViewChanged(ViewPlacementState? state)
    {
        if (state == null || _doc.GetElement(state.ViewId) is not View view)
        {
            _vm.CropEditor.Clear();
            return;
        }

        // Always re-export: the crop editor maps drags onto the view's LIVE
        // crop box, so its image must reflect the view's current state.
        string? path = ExportAndPush(view);
        var bmp = LoadBitmap(path);
        _vm.CropEditor.SetView(state, bmp, bmp?.PixelWidth ?? 0, bmp?.PixelHeight ?? 0);
    }

    private static BitmapImage? LoadBitmap(string? path)
    {
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption   = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource     = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    // -------------------------------------------------------------------------
    // Crop apply / reset
    // -------------------------------------------------------------------------

    private void OnCropApply()
    {
        var editor = _vm.CropEditor;
        var state  = editor.State;
        if (state == null || editor.IsFullRect) return;
        if (_doc.GetElement(state.ViewId) is not View view) return;

        double rx = editor.RectX, ry = editor.RectY, rw = editor.RectW, rh = editor.RectH;

        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            bool firstCrop = !_originalCrops.ContainsKey(state.ViewId.Value);
            BoundingBoxXYZ? baseline = null;   // the crop the fractions were applied against

            bool ok = RunTransaction("CT | Revit — Crop View", () =>
            {
                bool wasActive     = view.CropBoxActive;
                bool annoWasActive = ViewCropUtil.IsAnnotationCropActive(view);
                if (!wasActive)
                {
                    view.CropBoxActive = true;
                    _doc.Regenerate();
                }

                // Remember the region Revit had (active or merely remembered)
                // so Reset Crop / Cancel can put it back exactly.
                if (firstCrop)
                    _originalCrops[state.ViewId.Value] = (CloneBox(view.CropBox), wasActive, annoWasActive);

                var cur = view.CropBox;

                // Activating a crop restores the view's REMEMBERED region, but
                // the thumbnail the user dragged on was exported with the crop
                // off (full extent). Re-baseline to the full visible extent so
                // the fractions map onto what was actually on screen.
                if (!wasActive && TryComputeVisibleExtent(view, cur,
                        out double vx0, out double vy0, out double vx1, out double vy1))
                {
                    cur = CloneBox(cur);
                    cur.Min = new XYZ(vx0, vy0, cur.Min.Z);
                    cur.Max = new XYZ(vx1, vy1, cur.Max.Z);
                }
                baseline = CloneBox(cur);

                double w = cur.Max.X - cur.Min.X;
                double h = cur.Max.Y - cur.Min.Y;

                // Image space is Y-down from the top; crop-box local space is
                // Y-up — the image's top edge is the crop box's Max.Y.
                var newBox = CloneBox(cur);
                newBox.Min = new XYZ(cur.Min.X + rx * w,        cur.Max.Y - (ry + rh) * h, cur.Min.Z);
                newBox.Max = new XYZ(cur.Min.X + (rx + rw) * w, cur.Max.Y - ry * h,        cur.Max.Z);
                view.CropBox = newBox;

                // Annotation Crop makes the new region actually govern the
                // view's sheet footprint (annotations outside it are clipped).
                ViewCropUtil.SetAnnotationCropActive(view, true);

                // Deliberately do NOT touch CropBoxVisible — user views keep
                // whatever crop-boundary visibility they had.
            }, out string error);

            if (!ok)
            {
                if (firstCrop) _originalCrops.Remove(state.ViewId.Value);   // rolled back
                TaskDialog.Show("CT | Revit — Drawing Package",
                    $"Could not crop '{view.Name}':\n\n{error}");
                return;
            }

            // First crop: re-baseline the state's extent from the crop the
            // fractions were applied against (more accurate than the outline).
            if (firstCrop && baseline != null)
            {
                state.SetBaseExtent(baseline.Max.X - baseline.Min.X,
                                    baseline.Max.Y - baseline.Min.Y);
                state.ResetCrop();
            }
            state.ApplyCropFraction(rx, ry, rw, rh);

            RefreshThumbnailsFor(view);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            ClearProgress();
        }
    }

    private void OnCropReset()
    {
        var state = _vm.CropEditor.State;
        if (state == null) return;
        if (!_originalCrops.TryGetValue(state.ViewId.Value, out var orig))
        {
            _vm.CropEditor.ResetOverlay();
            return;   // never cropped by the wizard — nothing to restore
        }
        if (_doc.GetElement(state.ViewId) is not View view) return;

        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            bool ok = RunTransaction("CT | Revit — Reset Crop", () =>
            {
                view.CropBox = CloneBox(orig.Box);
                ViewCropUtil.SetAnnotationCropActive(view, orig.AnnoWasActive);   // while the crop is still active
                view.CropBoxActive = orig.WasActive;
            }, out string error);

            if (!ok)
            {
                TaskDialog.Show("CT | Revit — Drawing Package",
                    $"Could not reset the crop on '{view.Name}':\n\n{error}");
                return;
            }

            state.ResetCrop();
            RefreshThumbnailsFor(view);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            ClearProgress();
        }
    }

    private static BoundingBoxXYZ CloneBox(BoundingBoxXYZ box) => new()
    {
        Transform = box.Transform,
        Min = box.Min,
        Max = box.Max,
    };

    /// <summary>
    /// Extent of everything visible in the view, expressed in the crop box's
    /// local frame (X/Y). Approximates what a crop-off thumbnail shows.
    /// </summary>
    private bool TryComputeVisibleExtent(View view, BoundingBoxXYZ crop,
        out double minX, out double minY, out double maxX, out double maxY)
    {
        minX = minY = double.PositiveInfinity;
        maxX = maxY = double.NegativeInfinity;

        Transform inv;
        try { inv = crop.Transform.Inverse; }
        catch { return false; }

        foreach (var e in new FilteredElementCollector(_doc, view.Id).WhereElementIsNotElementType())
        {
            BoundingBoxXYZ? bb;
            try { bb = e.get_BoundingBox(view); }
            catch { continue; }
            if (bb == null) continue;

            for (int k = 0; k < 8; k++)
            {
                var corner = new XYZ((k & 1) == 0 ? bb.Min.X : bb.Max.X,
                                     (k & 2) == 0 ? bb.Min.Y : bb.Max.Y,
                                     (k & 4) == 0 ? bb.Min.Z : bb.Max.Z);
                var p = inv.OfPoint(bb.Transform.OfPoint(corner));
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
            }
        }
        return minX < maxX && minY < maxY;
    }

    /// <summary>Force-export a view's thumbnail and push it to the candidate
    /// cards / option rows that show it. Returns the PNG path.</summary>
    private string? ExportAndPush(View view)
    {
        ViewThumbnailCache.Invalidate(_doc, view.Id);
        string? path = ViewThumbnailCache.GetOrExport(_doc, view);

        foreach (var candidate in _vm.PlansStep.Candidates
                     .Concat(_vm.ElevStep.Candidates)
                     .Concat(_vm.MepStep.Candidates))
            if (candidate.ViewId == view.Id)
                candidate.SetThumbnailPath(path);

        foreach (var row in _vm.OptionsStep.Rows)
            if (_workspace.OptionPlanViews.TryGetValue(row.Code, out var planId) && planId == view.Id)
                row.SetThumbnailPath(path);

        return path;
    }

    /// <summary>Re-export a view's thumbnail everywhere, including the crop
    /// editor when it is showing that view.</summary>
    private void RefreshThumbnailsFor(View view)
    {
        string? path = ExportAndPush(view);

        if (_vm.CropEditor.State?.ViewId == view.Id)
        {
            var bmp = LoadBitmap(path);
            _vm.CropEditor.SetView(_vm.CropEditor.State, bmp, bmp?.PixelWidth ?? 0, bmp?.PixelHeight ?? 0);
        }
    }

    // -------------------------------------------------------------------------
    // Generate
    // -------------------------------------------------------------------------

    private void OnGenerate()
    {
        var specs = _vm.BuildSpecs();
        if (specs.Count == 0)
        {
            TaskDialog.Show("CT | Revit — Drawing Package", "The package has no sheets to create.");
            return;
        }

        int viewCount = specs.Sum(s => s.Views.Count);
        var confirm = new TaskDialog("CT | Revit — Create Drawing Package")
        {
            MainInstruction = $"Create {specs.Count} sheet(s) with {viewCount} view(s)?",
            MainContent     = "Sheets and viewports are created now. The whole wizard session — "
                            + "generated views, crops and sheets — becomes a single Undo step.",
            CommonButtons   = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            DefaultButton   = TaskDialogResult.Yes,
        };
        if (confirm.Show() != TaskDialogResult.Yes) return;

        PackageGenerationResult? result = null;
        var pruned = new List<string>();
        Mouse.OverrideCursor = Cursors.Wait;
        bool ok;
        string error;
        try
        {
            ReportProgress("Preparing…", 0, specs.Count);
            ok = RunTransaction("CT | Revit — Create Drawing Package", () =>
            {
                pruned = PruneUnusedOptionViews();
                result = SheetPackageGenerator.Generate(_doc, _vm.SelectedTitleblockId, specs,
                    (i, n, label) => ReportProgress($"Creating sheet {label} ({i + 1} of {n})…", i, n));
            }, out error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
            ClearProgress();
        }

        if (!ok || result == null)
        {
            TaskDialog.Show("CT | Revit — Drawing Package",
                $"Sheet generation failed — nothing was created:\n\n{error}");
            return;
        }

        // Workspace bookkeeping only once the deletes are really committed —
        // a rolled-back transaction restores the elements, so they must stay
        // tracked for the Cancel cleanup.
        foreach (var code in pruned) _workspace.ForgetOption(code);

        Generated   = true;
        KeepChanges = true;
        ShowResults(result);
        DialogResult = true;   // closes the dialog
    }

    /// <summary>
    /// Delete this session's views for options that no longer contribute a
    /// sheet (unchecked again, or the Options sheet type switched off), so
    /// Finish doesn't leave orphan PKG_ views behind. Pre-existing views are
    /// never touched. Returns the pruned codes; the caller forgets them once
    /// the transaction commits.
    /// </summary>
    private List<string> PruneUnusedOptionViews()
    {
        var active = _vm.ActiveOptionCodes;
        var stale  = _workspace.OptionPlanViews.Keys
            .Concat(_workspace.OptionSectionViews.Keys)
            .Distinct()
            .Where(code => !active.Contains(code))
            .ToList();

        foreach (var code in stale)
        {
            foreach (var id in _workspace.IdsForOption(code).Distinct().ToList())
            {
                try { if (_doc.GetElement(id) != null) _doc.Delete(id); }
                catch { /* best effort */ }
            }
        }
        return stale;
    }

    private static void ShowResults(PackageGenerationResult result)
    {
        var lines = new List<string>();
        if (result.CreatedSheets.Count > 0)
        {
            lines.Add("Created:");
            lines.AddRange(result.CreatedSheets.Select(s => $"  • {s}"));
        }
        if (result.Warnings.Count > 0)
        {
            lines.Add("");
            lines.Add("Warnings:");
            lines.AddRange(result.Warnings.Take(15).Select(w => $"  • {w}"));
            if (result.Warnings.Count > 15)
                lines.Add($"  …and {result.Warnings.Count - 15} more");
        }
        if (result.Errors.Count > 0)
        {
            lines.Add("");
            lines.Add($"Errors ({result.Errors.Count}):");
            lines.AddRange(result.Errors.Take(10).Select(e => $"  • {e}"));
        }

        new TaskDialog("CT | Revit — Drawing Package")
        {
            MainInstruction = result.CreatedSheets.Count > 0
                ? $"Created {result.CreatedSheets.Count} sheet(s)."
                : "No sheets were created.",
            MainContent = string.Join("\n", lines),
        }.Show();
    }

    // -------------------------------------------------------------------------
    // Cancel / close cleanup
    // -------------------------------------------------------------------------

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (Generated) return;

        bool hasCreated = _workspace.HasCreatedElements;
        bool hasCrops   = _originalCrops.Count > 0;
        if (!hasCreated && !hasCrops) return;   // nothing changed → group rolls back harmlessly

        int count = _workspace.AllCreatedIds().Distinct().Count();
        var parts = new List<string>();
        if (hasCreated) parts.Add($"created {count} element(s) (option views, sections, context copies)");
        if (hasCrops)   parts.Add($"changed the crop on {_originalCrops.Count} view(s)");

        var td = new TaskDialog("CT | Revit — Drawing Package")
        {
            MainInstruction = "Undo the changes made by this wizard?",
            MainContent = $"The wizard {string.Join(" and ", parts)}.\n\n"
                        + "• Yes — remove the generated views and restore the original crops.\n"
                        + "• No — keep everything as it is now.",
            CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            DefaultButton = TaskDialogResult.Yes,
        };
        if (td.Show() != TaskDialogResult.Yes)
        {
            KeepChanges = true;   // "No" — the hosting group assimilates the session
            return;
        }

        // "Yes" — the hosting group rolls the whole session back; this explicit
        // cleanup is the belt-and-braces fallback for anything a rollback
        // can't cover (KeepChanges stays false).
        RunTransaction("CT | Revit — Discard Package Changes", () =>
        {
            _workspace.DeleteAll(_doc);

            // Restore crops on surviving views (wizard-created ones are gone).
            foreach (var (idValue, orig) in _originalCrops)
            {
                try
                {
                    if (_doc.GetElement(new ElementId(idValue)) is View v)
                    {
                        v.CropBox = CloneBox(orig.Box);
                        ViewCropUtil.SetAnnotationCropActive(v, orig.AnnoWasActive);
                        v.CropBoxActive = orig.WasActive;
                    }
                }
                catch { /* best effort */ }
            }
        }, out _);
    }

    // -------------------------------------------------------------------------
    // Footer progress
    // -------------------------------------------------------------------------

    /// <summary>
    /// Update the footer progress bar and repaint. All wizard work runs
    /// synchronously on Revit's UI thread, so the flush pumps only dispatcher
    /// priorities ABOVE input (data-binding + render): the bar redraws but no
    /// clicks or keys are processed — no reentrancy into the Revit API work
    /// (or into an open transaction) that is driving the progress.
    /// </summary>
    private void ReportProgress(string text, double value, double max)
    {
        _vm.SetProgress(text, value, max);
        FlushRender();
    }

    private void ClearProgress()
    {
        _vm.ClearProgress();
        FlushRender();
    }

    private void FlushRender()
    {
        try { Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render); }
        catch { /* a failed repaint must never kill model work */ }
    }

    // -------------------------------------------------------------------------
    // Transaction helper
    // -------------------------------------------------------------------------

    private bool RunTransaction(string name, Action work, out string error)
    {
        using var t = new Transaction(_doc, name);
        try
        {
            t.Start();

            var failOpts = t.GetFailureHandlingOptions();
            failOpts.SetFailuresPreprocessor(new SilentFailuresPreprocessor());
            t.SetFailureHandlingOptions(failOpts);

            work();

            if (t.Commit() != TransactionStatus.Committed)
            {
                error = "The transaction did not commit.";
                return false;
            }
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Swallow warnings (view creation, element copies) so the wizard
    /// never stalls on a warning dialog. Errors still surface normally.</summary>
    private sealed class SilentFailuresPreprocessor : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            a.DeleteAllWarnings();
            return FailureProcessingResult.Continue;
        }
    }

    // -------------------------------------------------------------------------
    // Layout expander (see SIZING NOTE in the header)
    // -------------------------------------------------------------------------

    private const double LayoutPanelWidth = 430;
    private const double BaseMinWidth    = 900;    // keep in sync with XAML MinWidth

    private bool _layoutExpanded;

    private void OnLayoutExpanded(object sender, RoutedEventArgs e)
    {
        if (_layoutExpanded) return;
        _layoutExpanded = true;

        double baseWidth = ActualWidth > 0 ? ActualWidth : Width;
        LayoutColumn.Width = new GridLength(LayoutPanelWidth);
        Width    = baseWidth + LayoutPanelWidth;         // BEFORE MinWidth — see header
        MinWidth = BaseMinWidth + LayoutPanelWidth;

        // Grow the window so the Sheet Layout and Crop View cards both fit
        // without a manual resize — capped to the monitor's working area
        // (the ScrollViewer around the panel covers anything beyond that).
        UpdateLayout();
        LayoutPanelRoot.Measure(new System.Windows.Size(LayoutPanelWidth, double.PositiveInfinity));
        double extra = LayoutPanelRoot.DesiredSize.Height - LayoutScroll.ActualHeight;
        if (extra > 0)
        {
            var work = CurrentWorkArea();
            Height = Math.Min(ActualHeight + extra, work.Height);
        }
        KeepOnScreen();
    }

    /// <summary>Working area (DIPs) of the monitor this window is on — NOT
    /// SystemParameters.WorkArea, which is the primary monitor's and would
    /// drag a dialog on a second screen back to the first.</summary>
    private Rect CurrentWorkArea()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var wa   = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;   // device px
            var m    = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice
                       ?? System.Windows.Media.Matrix.Identity;
            return new Rect(m.Transform(new Point(wa.Left, wa.Top)),
                            m.Transform(new Point(wa.Right, wa.Bottom)));
        }
        catch
        {
            return SystemParameters.WorkArea;
        }
    }

    /// <summary>Nudge the window back inside its monitor after growing.</summary>
    private void KeepOnScreen()
    {
        var work = CurrentWorkArea();
        if (Left + ActualWidth  > work.Right)  Left = Math.Max(work.Left, work.Right  - ActualWidth);
        if (Top  + ActualHeight > work.Bottom) Top  = Math.Max(work.Top,  work.Bottom - ActualHeight);
    }

    private void OnLayoutCollapsed(object sender, RoutedEventArgs e)
    {
        if (!_layoutExpanded) return;
        _layoutExpanded = false;

        double baseWidth = ActualWidth > 0 ? ActualWidth : Width;
        LayoutColumn.Width = new GridLength(0);
        MinWidth = BaseMinWidth;                         // BEFORE Width — mirror image
        Width    = Math.Max(BaseMinWidth, baseWidth - LayoutPanelWidth);
    }

    private void OnAutoArrange(object sender, RoutedEventArgs e)
        => _vm.SelectedSheet?.AutoArrange();

    // -------------------------------------------------------------------------
    // Layout canvas drag
    // -------------------------------------------------------------------------

    private PlacedViewViewModel? _dragItem;
    private Vector _dragOffset;   // mouse position minus box center, canvas px

    private void PlacedBox_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not PlacedViewViewModel pv)
            return;

        // Clicking a box also makes its view the active one (crop editor +
        // scale dropdown follow).
        if (!pv.IsActive)
            _vm.ActivateView(pv.ViewId);

        _dragItem = pv;
        var pos = e.GetPosition(SheetCanvasHost);
        var center = new Point(pv.CanvasLeft + pv.CanvasBoxWidth / 2,
                               pv.CanvasTop  + pv.CanvasBoxHeight / 2);
        _dragOffset = pos - center;
        fe.CaptureMouse();
        e.Handled = true;
    }

    private void PlacedBox_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragItem == null || e.LeftButton != MouseButtonState.Pressed) return;

        var pos = e.GetPosition(SheetCanvasHost) - _dragOffset;
        _dragItem.SetCenterFromCanvas(pos.X, pos.Y);
    }

    private void PlacedBox_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe) fe.ReleaseMouseCapture();
        _dragItem = null;
    }

    // -------------------------------------------------------------------------
    // Package Sheets drag & drop (views between / within sheets)
    // -------------------------------------------------------------------------

    private const string PlacedViewDataFormat = "CTR.DrawingPackage.PlacedView";
    private PlacedViewViewModel? _dndCandidate;
    private Point _dndStart;

    private void ViewRow_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PlacedViewViewModel pv })
        {
            _dndCandidate = pv;
            _dndStart = e.GetPosition(this);
        }
    }

    private void ViewRow_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dndCandidate == null || e.LeftButton != MouseButtonState.Pressed) return;

        var delta = e.GetPosition(this) - _dndStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var dragged = _dndCandidate;
        _dndCandidate = null;
        DragDrop.DoDragDrop((DependencyObject)sender,
            new DataObject(PlacedViewDataFormat, dragged), DragDropEffects.Move);
    }

    private void ViewRow_MouseUp(object sender, MouseButtonEventArgs e)
    {
        // A click that never turned into a drag activates the view.
        if (_dndCandidate != null) _vm.ActivateView(_dndCandidate.ViewId);
        _dndCandidate = null;
    }

    private void SheetTarget_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(PlacedViewDataFormat)
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void ViewRow_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(PlacedViewDataFormat) is not PlacedViewViewModel dragged) return;
        if (sender is not FrameworkElement { DataContext: PlacedViewViewModel target } fe) return;

        var sheet = _vm.FindSheetContaining(target);
        if (sheet == null) return;

        int index = sheet.PlacedViews.IndexOf(target);
        if (e.GetPosition(fe).Y > fe.ActualHeight / 2) index++;   // lower half → after
        _vm.MoveView(dragged, sheet, index);
        e.Handled = true;
    }

    private void SheetHeader_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(PlacedViewDataFormat) is not PlacedViewViewModel dragged) return;
        if (sender is not FrameworkElement { DataContext: SheetLayoutViewModel sheet }) return;

        _vm.MoveView(dragged, sheet, sheet.PlacedViews.Count);
        e.Handled = true;
    }

    // -------------------------------------------------------------------------
    // Crop overlay drag (move + corner grips)
    // -------------------------------------------------------------------------

    private bool _cropDragging;
    private Vector _cropDragOffset;   // mouse minus overlay top-left

    private void CropRect_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        _cropDragging = true;
        var pos = e.GetPosition(CropEditorHost);
        _cropDragOffset = pos - new Point(_vm.CropEditor.OverlayLeft, _vm.CropEditor.OverlayTop);
        fe.CaptureMouse();
        e.Handled = true;
    }

    private void CropRect_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_cropDragging || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(CropEditorHost) - _cropDragOffset;
        _vm.CropEditor.MoveFromCanvas(pos.X, pos.Y);
    }

    private void CropRect_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe) fe.ReleaseMouseCapture();
        _cropDragging = false;
    }

    private bool _cropResizing;
    private CropCorner _cropResizeCorner;

    private void CropHandle_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        _cropResizeCorner = fe.Tag is string tag && Enum.TryParse(tag, out CropCorner corner)
            ? corner
            : CropCorner.BottomRight;
        _cropResizing = true;
        fe.CaptureMouse();
        e.Handled = true;
    }

    private void CropHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_cropResizing || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(CropEditorHost);
        _vm.CropEditor.ResizeFromCanvas(pos.X, pos.Y, _cropResizeCorner);
    }

    private void CropHandle_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe) fe.ReleaseMouseCapture();
        _cropResizing = false;
    }
}
