// =============================================================================
// CTR.App — Generate Containers Dialog (code-behind)
// =============================================================================
// Front-end for the Containers split-button's primary action. Two panels:
//
//   Model Orientation — Standard / Linear Plan radios, a Reverse button
//     (flips garage handing; disabled while Linear is selected), and a
//     N/E/S/W compass with the live orientation-sprite preview. Linear Plan
//     is stored + shown only; the layout engine does not branch on it yet.
//
//   Option Layout — the Floor Plan whose crop region defines the Core, an
//     Open View button (closes the dialog + activates the view so the crop
//     can be adjusted), a read-only Container Size readout, and Override
//     Size / Override Buffer for manual dimensions. Option Layout is FIRST-
//     RUN ONLY — once containers exist the Core is locked and the panel goes
//     read-only.
//
// Generate runs the full layout pass; Cancel aborts. (Boxes-only redraw is
// the split-button's separate Container Boxes ribbon entry.)
// =============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;

namespace CTR.App.UI;

/// <summary>What the user chose when the Generate Containers dialog closed.</summary>
public enum GenerateContainersAction { Cancel, Generate, OpenView }

public partial class GenerateContainersDialog : Window
{
    // -------------------------------------------------------------------------
    // State
    // -------------------------------------------------------------------------

    private readonly bool   _coreLocked;
    private readonly double _defaultBufferFeet;

    private bool   _loaded;                 // true once the ctor finished wiring

    // Computed Core values, captured by RecomputeSize for Generate to read.
    private bool   _cropValid;
    private double _resContainerW, _resContainerH;
    private double _resCoreCx,     _resCoreCy;
    private double _resCropW,      _resCropH;

    /// <summary>What the user clicked. Cancel until Generate / Open View sets it.</summary>
    public GenerateContainersAction Action { get; private set; } = GenerateContainersAction.Cancel;

    public string FrontFaces => Orientation.FrontFaces;
    public string GarageSide => Orientation.GarageSide;
    public string PlanStyle  => Orientation.PlanStyle;

    /// <summary>The view to activate for an Open View round trip.</summary>
    public ViewPlan? ViewForOpen { get; private set; }

    // Resolved Core dimensions (feet) — valid after Generate on the first run.
    public double ResultContainerWidthFeet  { get; private set; }
    public double ResultContainerHeightFeet { get; private set; }
    public double ResultCoreCenterXFeet     { get; private set; }
    public double ResultCoreCenterYFeet     { get; private set; }
    public double ResultCropWidthFeet       { get; private set; }
    public double ResultCropHeightFeet      { get; private set; }

    public GenerateContainersDialog(
        Document doc, View? activeView,
        string frontFaces, string garageSide, string planStyle,
        bool coreLocked,
        double lockedWidthFeet, double lockedHeightFeet, double lockedBufferFeet,
        double defaultBufferFeet)
    {
        InitializeComponent();

        _coreLocked        = coreLocked;
        _defaultBufferFeet = defaultBufferFeet;

        // Orientation control — shared with the Settings dialog.
        Orientation.Initialize(frontFaces, garageSide, planStyle);

        // Floor Plan combo — every non-template floor plan, active view preselected.
        var plans = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan)
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .Select(v => new ViewItem(v))
            .ToList();
        FloorPlanCombo.ItemsSource       = plans;
        FloorPlanCombo.DisplayMemberPath = nameof(ViewItem.Display);
        FloorPlanCombo.SelectedItem =
            plans.FirstOrDefault(p => activeView != null && p.View.Id == activeView.Id)
            ?? plans.FirstOrDefault();

        OverrideBufferBox.Text = defaultBufferFeet.ToString("0.#");

        _loaded = true;

        if (_coreLocked)
        {
            // Core sizing is first-run only — the panel goes read-only and
            // the readout shows the size baked in by the first generate.
            FloorPlanCombo.IsEnabled     = false;
            OpenViewButton.IsEnabled     = false;
            OverrideSizeCheck.IsEnabled  = false;
            OverrideBufferCheck.IsEnabled = false;
            OverrideWidthBox.IsEnabled   = false;
            OverrideHeightBox.IsEnabled  = false;
            OverrideBufferBox.IsEnabled  = false;

            SizeWidthText.Text  = FormatFeet(lockedWidthFeet);
            SizeHeightText.Text = FormatFeet(lockedHeightFeet);
            SizeBufferText.Text = FormatFeet(lockedBufferFeet);

            SetStatus("Core size is locked from the first generate.", ok: true);
            GenerateButton.IsEnabled = true;
        }
        else
        {
            SyncOverrideEnabled();
            RecomputeSize();
        }
    }

    // -------------------------------------------------------------------------
    // Option Layout — view picker + overrides + live Container Size
    // -------------------------------------------------------------------------

    private void View_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loaded && !_coreLocked) RecomputeSize();
    }

    private void Override_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _coreLocked) return;
        SyncOverrideEnabled();

        // Seed the override boxes with the current computed size the first
        // time each is enabled, so the user tweaks from a sensible start.
        if (OverrideSizeCheck.IsChecked == true)
        {
            if (string.IsNullOrWhiteSpace(OverrideWidthBox.Text)  && _resContainerW > 0)
                OverrideWidthBox.Text  = _resContainerW.ToString("0.#");
            if (string.IsNullOrWhiteSpace(OverrideHeightBox.Text) && _resContainerH > 0)
                OverrideHeightBox.Text = _resContainerH.ToString("0.#");
        }
        RecomputeSize();
    }

    private void OverrideValue_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loaded && !_coreLocked) RecomputeSize();
    }

    private void SyncOverrideEnabled()
    {
        bool size   = OverrideSizeCheck.IsChecked   == true;
        bool buffer = OverrideBufferCheck.IsChecked == true;
        OverrideWidthBox.IsEnabled  = size;
        OverrideHeightBox.IsEnabled = size;
        OverrideBufferBox.IsEnabled = buffer;
    }

    /// <summary>
    /// Read the selected view's crop, apply the overrides, refresh the
    /// Container Size readout, and re-run validation. First run only.
    /// </summary>
    private void RecomputeSize()
    {
        _cropValid = false;
        double cropW = 0, cropH = 0, cx = 0, cy = 0;

        if (FloorPlanCombo.SelectedItem is ViewItem vi && vi.View.CropBoxActive)
        {
            var box = vi.View.CropBox;
            if (box != null)
            {
                cropW = box.Max.X - box.Min.X;
                cropH = box.Max.Y - box.Min.Y;
                cx    = (box.Min.X + box.Max.X) / 2.0;
                cy    = (box.Min.Y + box.Max.Y) / 2.0;
                _cropValid = cropW > 0 && cropH > 0;
            }
        }

        // Buffer.
        double buffer = _defaultBufferFeet;
        bool   bufferOk = true;
        if (OverrideBufferCheck.IsChecked == true)
            bufferOk = double.TryParse(OverrideBufferBox.Text, out buffer) && buffer >= 0;

        // Container size.
        double containerW, containerH;
        bool   sizeOk;
        if (OverrideSizeCheck.IsChecked == true)
        {
            bool wOk = double.TryParse(OverrideWidthBox.Text,  out containerW) && containerW > 0;
            bool hOk = double.TryParse(OverrideHeightBox.Text, out containerH) && containerH > 0;
            sizeOk   = wOk && hOk;
        }
        else
        {
            containerW = cropW + 2 * buffer;
            containerH = cropH + 2 * buffer;
            sizeOk     = _cropValid && bufferOk;
        }

        // Readout.
        SizeWidthText.Text  = sizeOk ? FormatFeet(containerW) : "—";
        SizeHeightText.Text = sizeOk ? FormatFeet(containerH) : "—";
        SizeBufferText.Text = bufferOk ? FormatFeet(buffer)   : "—";

        // Stash for Generate (core centre always comes from the crop).
        _resContainerW = containerW;
        _resContainerH = containerH;
        _resCoreCx     = cx;
        _resCoreCy     = cy;
        _resCropW      = cropW;
        _resCropH      = cropH;

        Validate(bufferOk, sizeOk);
    }

    /// <summary>Update the status line + Generate enabled-state. First run only.</summary>
    private void Validate(bool bufferOk, bool sizeOk)
    {
        string? error = null;

        if (FloorPlanCombo.SelectedItem is not ViewItem)
            error = "Select a Floor Plan view for the Core.";
        else if (!_cropValid)
            error = "Current View does not have an active Crop Region";
        else if (OverrideBufferCheck.IsChecked == true && !bufferOk)
            error = "Enter a Buffer of 0 ft or more.";
        else if (OverrideSizeCheck.IsChecked == true && !sizeOk)
            error = "Enter a positive Width and Height to override the size.";

        if (error == null)
        {
            SetStatus("Current selections valid.", ok: true);
            GenerateButton.IsEnabled = true;
        }
        else
        {
            SetStatus(error, ok: false);
            GenerateButton.IsEnabled = false;
        }
    }

    private void SetStatus(string text, bool ok)
    {
        StatusText.Text       = text;
        StatusText.Foreground = ok
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0x7D, 0x32))   // green
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xB0, 0x00, 0x20));  // red
    }

    // -------------------------------------------------------------------------
    // Actions
    // -------------------------------------------------------------------------

    private void OpenView_Click(object sender, RoutedEventArgs e)
    {
        if (FloorPlanCombo.SelectedItem is not ViewItem vi)
        {
            MessageBox.Show(this,
                "Select a Floor Plan view first.",
                Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // A modal dialog can't host crop editing — close, the command
        // activates the view, and the user re-runs Containers when done.
        ViewForOpen  = vi.View;
        Action       = GenerateContainersAction.OpenView;
        DialogResult = true;
        Close();
    }

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (!_coreLocked)
        {
            // GenerateButton is only enabled when validation passes, but the
            // resolved values are captured here for the command to read.
            ResultContainerWidthFeet  = _resContainerW;
            ResultContainerHeightFeet = _resContainerH;
            ResultCoreCenterXFeet     = _resCoreCx;
            ResultCoreCenterYFeet     = _resCoreCy;
            ResultCropWidthFeet       = _resCropW;
            ResultCropHeightFeet      = _resCropH;
        }

        Action       = GenerateContainersAction.Generate;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Action       = GenerateContainersAction.Cancel;
        DialogResult = false;
        Close();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string FormatFeet(double feet) => $"{feet:0.#}'";

    /// <summary>Combo row VM — a floor plan view shown by name.</summary>
    private sealed class ViewItem
    {
        public ViewPlan View    { get; }
        public string   Display { get; }
        public ViewItem(ViewPlan v) { View = v; Display = v.Name; }
    }
}
