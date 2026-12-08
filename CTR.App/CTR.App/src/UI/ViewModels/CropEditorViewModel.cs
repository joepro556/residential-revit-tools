// =============================================================================
// CTR.App — Drawing Package: Crop Editor View-Model
// =============================================================================
// Backs the crop editor in the Sheet Layout panel's bottom card: the active
// view's thumbnail with a translucent crop rectangle the user drags/resizes
// over it. The rectangle is stored NORMALIZED relative to the displayed
// image (0,0 = image top-left, 1,1 = bottom-right, Y down); Apply hands the
// rect to the dialog code-behind, which maps the same fractions onto the
// view's current CropBox — image space and crop space share orientation, so
// the mapping is direct (X right, Y down-on-image = down-from-Max.Y in crop
// coords).
//
// The thumbnail is the view's PAPER extent. Once the wizard has cropped a
// view it also switches Annotation Crop on, so annotations outside the crop
// no longer inflate that extent and the overlay maps onto the crop region
// accurately (the annotation-crop offset is a small, known margin).
// =============================================================================

using System.Windows.Media;
using System.Windows.Input;

namespace CTR.App.UI.ViewModels;

/// <summary>Which grip of the crop rectangle is being dragged.</summary>
public enum CropCorner
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
}

public sealed class CropEditorViewModel : ViewModelBase
{
    // Editor canvas dimensions (device-independent pixels).
    public const double EditorWidth  = 396;
    public const double EditorHeight = 250;

    public event EventHandler? CropApplyRequested;
    public event EventHandler? CropResetRequested;

    public CropEditorViewModel()
    {
        ApplyCropCommand = new RelayCommand(
            () => CropApplyRequested?.Invoke(this, EventArgs.Empty),
            () => HasView && !IsFullRect);
        ResetCropCommand = new RelayCommand(
            () => CropResetRequested?.Invoke(this, EventArgs.Empty),
            () => HasView);
    }

    public ICommand ApplyCropCommand { get; }
    public ICommand ResetCropCommand { get; }

    // -------------------------------------------------------------------------
    // Active view
    // -------------------------------------------------------------------------

    private ViewPlacementState? _state;
    public ViewPlacementState? State
    {
        get => _state;
        private set => Set(ref _state, value);
    }

    private ImageSource? _thumbnail;
    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        private set => Set(ref _thumbnail, value);
    }

    public bool HasView => _state != null && _thumbnail != null;

    public string ViewLabel => _state?.Label ?? string.Empty;

    /// <summary>Show a view in the editor (null clears it). pixelW/H are the
    /// thumbnail's pixel dimensions, used to letterbox it into the canvas.</summary>
    public void SetView(ViewPlacementState? state, ImageSource? thumbnail, double pixelW, double pixelH)
    {
        State     = state;
        Thumbnail = thumbnail;

        // Uniform-fit the image into the editor canvas.
        if (thumbnail != null && pixelW > 1 && pixelH > 1)
        {
            double scale = Math.Min((EditorWidth - 8) / pixelW, (EditorHeight - 8) / pixelH);
            ImgW = pixelW * scale;
            ImgH = pixelH * scale;
        }
        else
        {
            ImgW = EditorWidth - 8;
            ImgH = EditorHeight - 8;
        }
        ImgLeft = (EditorWidth  - ImgW) / 2;
        ImgTop  = (EditorHeight - ImgH) / 2;

        ResetOverlay();
        Raise(nameof(HasView));
        Raise(nameof(ViewLabel));
        RaiseImage();
    }

    public void Clear() => SetView(null, null, 0, 0);

    // -------------------------------------------------------------------------
    // Image placement within the editor canvas
    // -------------------------------------------------------------------------

    public double ImgLeft { get; private set; }
    public double ImgTop  { get; private set; }
    public double ImgW    { get; private set; } = EditorWidth - 8;
    public double ImgH    { get; private set; } = EditorHeight - 8;

    private void RaiseImage()
    {
        Raise(nameof(ImgLeft));
        Raise(nameof(ImgTop));
        Raise(nameof(ImgW));
        Raise(nameof(ImgH));
        RaiseOverlay();
    }

    // -------------------------------------------------------------------------
    // Overlay rectangle (normalized vs the displayed image, Y down)
    // -------------------------------------------------------------------------

    public double RectX { get; private set; }
    public double RectY { get; private set; }
    public double RectW { get; private set; } = 1;
    public double RectH { get; private set; } = 1;

    public bool IsFullRect => RectX < 0.005 && RectY < 0.005 && RectW > 0.995 && RectH > 0.995;

    public void ResetOverlay()
    {
        RectX = 0; RectY = 0; RectW = 1; RectH = 1;
        RaiseOverlay();
    }

    private const double MinFraction = 0.08;

    /// <summary>Move the rect's top-left to a canvas-pixel position (drag).</summary>
    public void MoveFromCanvas(double px, double py)
    {
        RectX = Math.Clamp((px - ImgLeft) / Math.Max(1, ImgW), 0, 1 - RectW);
        RectY = Math.Clamp((py - ImgTop)  / Math.Max(1, ImgH), 0, 1 - RectH);
        RaiseOverlay();
    }

    /// <summary>
    /// Resize by dragging one corner grip to a canvas-pixel position; the
    /// opposite corner stays anchored. Bounds are ordered explicitly because
    /// Math.Clamp throws on min > max (floating point can put a min-size
    /// rect a hair past the image edge).
    /// </summary>
    public void ResizeFromCanvas(double px, double py, CropCorner corner)
    {
        double nx = (px - ImgLeft) / Math.Max(1, ImgW);
        double ny = (py - ImgTop)  / Math.Max(1, ImgH);

        double left = RectX, top = RectY;
        double right = RectX + RectW, bottom = RectY + RectH;

        switch (corner)
        {
            case CropCorner.TopLeft:
                left = SafeClamp(nx, 0, right - MinFraction);
                top  = SafeClamp(ny, 0, bottom - MinFraction);
                break;
            case CropCorner.TopRight:
                right = SafeClamp(nx, left + MinFraction, 1);
                top   = SafeClamp(ny, 0, bottom - MinFraction);
                break;
            case CropCorner.BottomLeft:
                left   = SafeClamp(nx, 0, right - MinFraction);
                bottom = SafeClamp(ny, top + MinFraction, 1);
                break;
            default:
                right  = SafeClamp(nx, left + MinFraction, 1);
                bottom = SafeClamp(ny, top + MinFraction, 1);
                break;
        }

        RectX = left;
        RectY = top;
        RectW = Math.Max(MinFraction, right - left);
        RectH = Math.Max(MinFraction, bottom - top);
        RaiseOverlay();
    }

    private static double SafeClamp(double value, double lo, double hi)
    {
        if (lo > hi) lo = hi;
        return Math.Clamp(value, lo, hi);
    }

    // ---- Canvas bindings for the overlay ------------------------------------

    public double OverlayLeft   => ImgLeft + RectX * ImgW;
    public double OverlayTop    => ImgTop  + RectY * ImgH;
    public double OverlayWidth  => Math.Max(6, RectW * ImgW);
    public double OverlayHeight => Math.Max(6, RectH * ImgH);

    // Corner grips (12×12, centered on each corner).
    public double HandleTLLeft => OverlayLeft - 6;
    public double HandleTLTop  => OverlayTop  - 6;
    public double HandleTRLeft => OverlayLeft + OverlayWidth  - 6;
    public double HandleTRTop  => OverlayTop  - 6;
    public double HandleBLLeft => OverlayLeft - 6;
    public double HandleBLTop  => OverlayTop  + OverlayHeight - 6;
    public double HandleBRLeft => OverlayLeft + OverlayWidth  - 6;
    public double HandleBRTop  => OverlayTop  + OverlayHeight - 6;

    private void RaiseOverlay()
    {
        Raise(nameof(RectX));
        Raise(nameof(RectY));
        Raise(nameof(RectW));
        Raise(nameof(RectH));
        Raise(nameof(IsFullRect));
        Raise(nameof(OverlayLeft));
        Raise(nameof(OverlayTop));
        Raise(nameof(OverlayWidth));
        Raise(nameof(OverlayHeight));
        Raise(nameof(HandleTLLeft));
        Raise(nameof(HandleTLTop));
        Raise(nameof(HandleTRLeft));
        Raise(nameof(HandleTRTop));
        Raise(nameof(HandleBLLeft));
        Raise(nameof(HandleBLTop));
        Raise(nameof(HandleBRLeft));
        Raise(nameof(HandleBRTop));
    }
}
