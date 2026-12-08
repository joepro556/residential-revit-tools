// =============================================================================
// CTR.App — Drawing Package: Sheet Layout View-Models
// =============================================================================
// One SheetLayoutViewModel per planned sheet, holding the views placed on it
// as PlacedViewViewModels. Placement CENTERS are stored NORMALIZED (0..1
// within the sheet's usable content area, Y down); box SIZES are no longer
// arbitrary — each view carries a shared ViewPlacementState (scale + cropped
// model extent) and its box renders at the view's true paper footprint
// against the actual sheet size, so what you arrange approximates what the
// generated sheet will look like.
//
// SheetCanvasContext carries the sheet paper size (from the selected
// titleblock type) and the canvas pixel dimensions; the content-area insets
// mirror SheetPackageGenerator's so canvas and generator agree.
// =============================================================================

using System.Collections.ObjectModel;
using Autodesk.Revit.DB;
using CTR.App.DrawingPackage;

namespace CTR.App.UI.ViewModels;

// -----------------------------------------------------------------------------
// Shared per-view placement state
// -----------------------------------------------------------------------------

/// <summary>
/// Scale + extent state for one Revit view, shared by every UI element that
/// shows it (candidate card, placed box, crop editor, generation spec). Lives
/// on the root VM keyed by view id so it survives sheet rebuilds.
/// </summary>
public sealed class ViewPlacementState : ViewModelBase
{
    public ViewPlacementState(ElementId viewId, string label,
                              double baseModelWidthFt, double baseModelHeightFt, int scale)
    {
        ViewId = viewId;
        Label  = label;
        BaseModelWidthFt  = Math.Max(0.1, baseModelWidthFt);
        BaseModelHeightFt = Math.Max(0.1, baseModelHeightFt);
        _scale = Math.Max(1, scale);
    }

    public ElementId ViewId { get; }
    public string Label { get; }

    /// <summary>Full (uncropped) model extent, captured when the view was
    /// first seen — the reference the normalized crop applies against.</summary>
    public double BaseModelWidthFt  { get; private set; }
    public double BaseModelHeightFt { get; private set; }

    /// <summary>Re-capture the base extent (first crop apply measures the
    /// real crop box, which is more accurate than the paper outline).</summary>
    public void SetBaseExtent(double widthFt, double heightFt)
    {
        BaseModelWidthFt  = Math.Max(0.1, widthFt);
        BaseModelHeightFt = Math.Max(0.1, heightFt);
        RaiseExtentChanged();
    }

    private int _scale;
    /// <summary>View scale denominator (48 = 1/4" = 1'-0"). Applied to the
    /// real view at generation time.</summary>
    public int Scale
    {
        get => _scale;
        set { if (Set(ref _scale, Math.Max(1, value))) RaiseExtentChanged(); }
    }

    // Accumulated normalized crop against the base extent (0..1, Y down).
    public double CropX { get; private set; }
    public double CropY { get; private set; }
    public double CropW { get; private set; } = 1;
    public double CropH { get; private set; } = 1;

    /// <summary>Fold a crop-editor rect (normalized vs the CURRENT crop) into
    /// the accumulated crop.</summary>
    public void ApplyCropFraction(double x, double y, double w, double h)
    {
        CropX += x * CropW;
        CropY += y * CropH;
        CropW *= Math.Clamp(w, 0.01, 1);
        CropH *= Math.Clamp(h, 0.01, 1);
        RaiseExtentChanged();
    }

    public void ResetCrop()
    {
        CropX = 0; CropY = 0; CropW = 1; CropH = 1;
        RaiseExtentChanged();
    }

    /// <summary>Current (cropped) model extent.</summary>
    public double ModelWidthFt  => BaseModelWidthFt  * CropW;
    public double ModelHeightFt => BaseModelHeightFt * CropH;

    /// <summary>Paper footprint at the chosen scale.</summary>
    public double PaperWidthFt  => ModelWidthFt  / _scale;
    public double PaperHeightFt => ModelHeightFt / _scale;

    private void RaiseExtentChanged()
    {
        Raise(nameof(Scale));
        Raise(nameof(ModelWidthFt));
        Raise(nameof(ModelHeightFt));
        Raise(nameof(PaperWidthFt));
        Raise(nameof(PaperHeightFt));
    }
}

/// <summary>A named view scale for the layout panel's scale dropdown.</summary>
public sealed record ScaleChoice(int Value, string Label)
{
    public override string ToString() => Label;
}

// -----------------------------------------------------------------------------
// Canvas context
// -----------------------------------------------------------------------------

/// <summary>
/// Shared geometry for the layout canvas: sheet paper size (feet, from the
/// selected titleblock type) and canvas pixel size. One instance owned by the
/// root VM and referenced by every sheet + placed view.
/// </summary>
public sealed class SheetCanvasContext
{
    public const double CanvasWidth = 384;

    public double SheetWidthFt  { get; set; } = 3.0;   // ARCH D landscape fallback
    public double SheetHeightFt { get; set; } = 2.0;

    public double CanvasHeight =>
        Math.Clamp(CanvasWidth * SheetHeightFt / Math.Max(0.1, SheetWidthFt), 120, 340);

    // Content-area rectangle (canvas px) — mirrors the generator insets.
    public double AreaX => CanvasWidth  * SheetPackageGenerator.InsetLeft;
    public double AreaY => CanvasHeight * SheetPackageGenerator.InsetTop;
    public double AreaW => CanvasWidth  * (1 - SheetPackageGenerator.InsetLeft - SheetPackageGenerator.InsetRight);
    public double AreaH => CanvasHeight * (1 - SheetPackageGenerator.InsetTop  - SheetPackageGenerator.InsetBottom);

    // Content area in paper feet.
    public double ContentWidthFt  => SheetWidthFt  * (1 - SheetPackageGenerator.InsetLeft - SheetPackageGenerator.InsetRight);
    public double ContentHeightFt => SheetHeightFt * (1 - SheetPackageGenerator.InsetTop  - SheetPackageGenerator.InsetBottom);
}

// -----------------------------------------------------------------------------
// Sheet
// -----------------------------------------------------------------------------

public sealed class SheetLayoutViewModel : ViewModelBase
{
    private readonly SheetCanvasContext _ctx;

    public SheetLayoutViewModel(string key, SheetDiscipline discipline, SheetCanvasContext ctx)
    {
        Key = key;
        Discipline = discipline;
        _ctx = ctx;
    }

    /// <summary>Stable identity used to preserve user layout edits across
    /// rebuilds (a view id for plan sheets, a value code for option sheets).</summary>
    public string Key { get; }

    public SheetDiscipline Discipline { get; }

    private string _number = string.Empty;
    public string Number
    {
        get => _number;
        set { if (Set(ref _number, value)) Raise(nameof(DisplayLabel)); }
    }

    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set { if (Set(ref _name, value)) Raise(nameof(DisplayLabel)); }
    }

    public string DisplayLabel => $"{Number}  ·  {Name}";

    public ObservableCollection<PlacedViewViewModel> PlacedViews { get; } = new();

    public int ViewCount => PlacedViews.Count;

    /// <summary>Append a view and re-grid the sheet (default placement).</summary>
    public void AddView(ViewPlacementState state)
    {
        PlacedViews.Add(new PlacedViewViewModel(state, _ctx));
        AutoArrange();
    }

    /// <summary>Insert an existing box (drag-and-drop between sheets) at an
    /// index WITHOUT re-gridding — it keeps its normalized position.</summary>
    public void InsertPlaced(int index, PlacedViewViewModel pv)
    {
        PlacedViews.Insert(Math.Clamp(index, 0, PlacedViews.Count), pv);
        Raise(nameof(ViewCount));
    }

    public void RemovePlaced(PlacedViewViewModel pv)
    {
        PlacedViews.Remove(pv);
        Raise(nameof(ViewCount));
    }

    public void RaiseViewCount() => Raise(nameof(ViewCount));

    /// <summary>
    /// Grid-arrange the placed views' CENTERS (near-square cell grid). Box
    /// sizes always come from each view's scale/extent, not from arranging.
    /// </summary>
    public void AutoArrange()
    {
        int n = PlacedViews.Count;
        if (n == 0) return;

        int cols = (int)Math.Ceiling(Math.Sqrt(n));
        int rows = (int)Math.Ceiling(n / (double)cols);

        for (int i = 0; i < n; i++)
        {
            int c = i % cols;
            int r = i / cols;
            var pv = PlacedViews[i];
            pv.X = (c + 0.5) / cols;
            pv.Y = (r + 0.5) / rows;
        }
        Raise(nameof(ViewCount));
    }

    /// <summary>Re-raise every canvas-derived property (sheet size changed).</summary>
    public void RefreshGeometry()
    {
        foreach (var pv in PlacedViews) pv.RaiseCanvasAll();
    }

    public SheetSpec ToSpec()
    {
        var spec = new SheetSpec { Number = Number, Name = Name, Discipline = Discipline };
        foreach (var pv in PlacedViews)
            spec.Views.Add(new ViewPlacementSpec(pv.ViewId, pv.X, pv.Y, pv.State.Scale));
        return spec;
    }
}

// -----------------------------------------------------------------------------
// Placed view box
// -----------------------------------------------------------------------------

/// <summary>One draggable view box on the layout canvas. Size derives from
/// the shared ViewPlacementState (scale × cropped extent vs sheet size).</summary>
public sealed class PlacedViewViewModel : ViewModelBase
{
    private readonly SheetCanvasContext _ctx;

    public PlacedViewViewModel(ViewPlacementState state, SheetCanvasContext ctx)
    {
        State = state;
        _ctx  = ctx;
        state.PropertyChanged += (_, _) => RaiseCanvasAll();
    }

    public ViewPlacementState State { get; }
    public ElementId ViewId => State.ViewId;
    public string Label => State.Label;

    private bool _isActive;
    /// <summary>True when this view is the one being modified (darker border,
    /// shown in the crop editor and the scale dropdown).</summary>
    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    private double _x = 0.5, _y = 0.5;

    /// <summary>Normalized center X within the content area (0..1).</summary>
    public double X
    {
        get => _x;
        set { if (Set(ref _x, Math.Clamp(value, 0, 1))) RaiseCanvasAll(); }
    }

    /// <summary>Normalized center Y within the content area (0..1, Y down).</summary>
    public double Y
    {
        get => _y;
        set { if (Set(ref _y, Math.Clamp(value, 0, 1))) RaiseCanvasAll(); }
    }

    /// <summary>Normalized box size = paper footprint / content area.</summary>
    public double W => Math.Clamp(State.PaperWidthFt  / Math.Max(0.01, _ctx.ContentWidthFt),  0.04, 1.5);
    public double H => Math.Clamp(State.PaperHeightFt / Math.Max(0.01, _ctx.ContentHeightFt), 0.04, 1.5);

    // ---- Canvas bindings ----------------------------------------------------

    public double CanvasLeft      => _ctx.AreaX + (_x - W / 2) * _ctx.AreaW;
    public double CanvasTop       => _ctx.AreaY + (_y - H / 2) * _ctx.AreaH;
    public double CanvasBoxWidth  => Math.Max(8, W * _ctx.AreaW);
    public double CanvasBoxHeight => Math.Max(8, H * _ctx.AreaH);

    /// <summary>Move the box center from a canvas-pixel position (drag).</summary>
    public void SetCenterFromCanvas(double px, double py)
    {
        X = (px - _ctx.AreaX) / Math.Max(1, _ctx.AreaW);
        Y = (py - _ctx.AreaY) / Math.Max(1, _ctx.AreaH);
    }

    public void RaiseCanvasAll()
    {
        Raise(nameof(W));
        Raise(nameof(H));
        Raise(nameof(CanvasLeft));
        Raise(nameof(CanvasTop));
        Raise(nameof(CanvasBoxWidth));
        Raise(nameof(CanvasBoxHeight));
    }
}
