// =============================================================================
// CTR.App — Leader Rubber-Band Preview
// =============================================================================
// Revit's PickPoint shows only a crosshair — there is no API hook into the
// native rubber-band renderer — so during multi-click placements (the Keynote
// 3-click leader) the user had nothing showing where the leader would land.
//
// This overlay fakes the native preview: a borderless, fully transparent WPF
// window is laid exactly over the active UIView's screen rectangle and marked
// WS_EX_TRANSPARENT + WS_EX_NOACTIVATE, so every click, keystroke and hover
// falls straight through to Revit's pick loop while we draw on top. A
// DispatcherTimer polls the cursor (~60 fps; PickPoint pumps messages on this
// thread, so the timer keeps ticking mid-pick — the same reason the Keynote
// palette stays clickable) and redraws:
//
//   elbow stage (elbow == null): dashed line anchor → cursor, label ghost at
//     the cursor (where a CTRL-click would put the tag);
//   side stage  (elbow != null): fixed anchor → elbow line, then the shoulder
//     segment + label ghost flipping to whichever side the cursor is on —
//     mirroring what ApplyThreeClickLeader will build.
//
// Model → screen mapping comes from UIView.GetWindowRectangle (pixels) +
// GetZoomCorners (model space), re-queried every tick so pan/zoom during the
// pick stays in sync; a failed refresh keeps the last good frame. Everything
// is try/caught — a preview must NEVER break the placement. Wrap the PickPoint
// call in using (LeaderPreview.Start(...)) — Start returns a no-op IDisposable
// on any failure.
// =============================================================================

using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Media  = System.Windows.Media;
using Shapes = System.Windows.Shapes;
using Pt     = System.Windows.Point;

namespace CTR.App.UI;

public sealed class LeaderPreview : IDisposable
{
    private const int    GWL_EXSTYLE      = -20;
    private const int    WS_EX_TOOLWINDOW = 0x00000080;
    private const int    WS_EX_TRANSPARENT = 0x00000020;
    private const int    WS_EX_NOACTIVATE = 0x08000000;
    private const uint   SWP_NOZORDER     = 0x0004;
    private const uint   SWP_NOACTIVATE   = 0x0010;
    private const double DotRadius        = 3.0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern int  GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int  SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after,
                                                                      int x, int y, int cx, int cy, uint flags);

    private readonly UIDocument _uiDoc;
    private readonly View       _view;
    private readonly XYZ        _anchor;      // model point of the leader end (click 1)
    private readonly XYZ?       _elbow;       // fixed elbow during the side stage, null during the elbow stage
    private readonly double     _shoulderIn;  // paper inches (Settings → Keynotes)

    private UIView?         _uiView;
    private Window?         _win;
    private IntPtr          _hwnd;
    private Shapes.Polyline _line  = null!;
    private Shapes.Ellipse  _dot   = null!;
    private TextBlock       _text  = null!;
    private DispatcherTimer? _timer;

    // Last good view mapping (screen pixels + model-space zoom corners).
    private int _rectL, _rectT, _rectW, _rectH;
    private XYZ _ll = XYZ.Zero, _ur = XYZ.Zero;

    private LeaderPreview(UIDocument uiDoc, View view, XYZ anchor, XYZ? elbow, string label, double shoulderIn)
    {
        _uiDoc      = uiDoc;
        _view       = view;
        _anchor     = anchor;
        _elbow      = elbow;
        _shoulderIn = shoulderIn;
        BuildVisuals(label);
    }

    /// <summary>Show the preview until the returned handle is disposed. Never
    /// throws — any failure (no anchor, view not open, window refused) returns
    /// a no-op so the pick runs exactly as before.</summary>
    public static IDisposable Start(UIDocument uiDoc, View view, XYZ? anchor, XYZ? elbow,
                                    string label, double shoulderIn)
    {
        if (anchor == null) return Noop.Instance;
        LeaderPreview? p = null;
        try
        {
            p = new LeaderPreview(uiDoc, view, anchor, elbow, label, shoulderIn);
            if (p.Open()) return p;
        }
        catch { /* fall through */ }
        try { p?.Dispose(); } catch { /* best effort */ }
        return Noop.Instance;
    }

    private sealed class Noop : IDisposable
    {
        public static readonly Noop Instance = new();
        public void Dispose() { }
    }

    private void BuildVisuals(string label)
    {
        var brush = new Media.SolidColorBrush(Media.Color.FromRgb(0x00, 0x97, 0xBC));
        brush.Freeze();

        _line = new Shapes.Polyline
        {
            Stroke           = brush,
            StrokeThickness  = 1.5,
            StrokeDashArray  = new Media.DoubleCollection { 4, 3 },
            StrokeLineJoin   = Media.PenLineJoin.Round,
            IsHitTestVisible = false,
        };
        _dot = new Shapes.Ellipse
        {
            Width            = DotRadius * 2,
            Height           = DotRadius * 2,
            Fill             = brush,
            IsHitTestVisible = false,
        };
        _text = new TextBlock
        {
            Text             = label,
            Foreground       = brush,
            FontWeight       = FontWeights.SemiBold,
            Opacity          = 0.9,
            IsHitTestVisible = false,
        };
    }

    private bool Open()
    {
        _uiView = _uiDoc.GetOpenUIViews().FirstOrDefault(v => v.ViewId == _view.Id);
        if (_uiView == null) return false;

        // First mapping is taken here, still safely inside the API context the
        // caller holds; the per-tick refresh is best-effort after that.
        RefreshMapping();
        if (_rectW <= 0 || _rectH <= 0) return false;

        var canvas = new Canvas { IsHitTestVisible = false };
        canvas.Children.Add(_line);
        canvas.Children.Add(_dot);
        canvas.Children.Add(_text);

        _win = new Window
        {
            WindowStyle        = WindowStyle.None,
            ResizeMode         = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background         = Media.Brushes.Transparent,
            ShowInTaskbar      = false,
            ShowActivated      = false,
            Width              = 10,
            Height             = 10,
            Content            = canvas,
        };

        var helper = new WindowInteropHelper(_win);
        try { helper.Owner = _uiDoc.Application.MainWindowHandle; } catch { /* z-order only */ }
        _win.SourceInitialized += (_, _) =>
        {
            _hwnd = helper.Handle;
            int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        };
        _win.Show();
        if (_hwnd == IntPtr.Zero) _hwnd = helper.Handle;

        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(15),
        };
        _timer.Tick += OnTick;
        _timer.Start();
        OnTick(null, EventArgs.Empty);
        return true;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_win == null || _hwnd == IntPtr.Zero) return;
        try { RefreshMapping(); } catch { /* keep the last good frame */ }
        try { Redraw(); }         catch { /* a preview must never break the pick */ }
    }

    private void RefreshMapping()
    {
        if (_uiView == null) return;
        var rect    = _uiView.GetWindowRectangle();   // screen pixels
        var corners = _uiView.GetZoomCorners();       // model space: [0] lower-left, [1] upper-right
        if (corners == null || corners.Count < 2) return;
        _rectL = rect.Left;
        _rectT = rect.Top;
        _rectW = rect.Right - rect.Left;
        _rectH = rect.Bottom - rect.Top;
        _ll    = corners[0];
        _ur    = corners[1];
    }

    private void Redraw()
    {
        if (_rectW <= 0 || _rectH <= 0) return;
        SetWindowPos(_hwnd, IntPtr.Zero, _rectL, _rectT, _rectW, _rectH, SWP_NOZORDER | SWP_NOACTIVATE);

        var target = PresentationSource.FromVisual(_win)?.CompositionTarget;
        if (target == null) return;
        var fromDevice = target.TransformFromDevice;   // screen px → DIP

        var r  = _view.RightDirection;
        var up = _view.UpDirection;
        double du = (_ur - _ll).DotProduct(r);
        double dv = (_ur - _ll).DotProduct(up);
        if (du < 1e-9 || dv < 1e-9) return;
        double pxPerFt = _rectW / du;

        Pt PxOf(XYZ p) => new(
            _rectL + (p - _ll).DotProduct(r)  / du * _rectW,
            _rectT + _rectH - (p - _ll).DotProduct(up) / dv * _rectH);
        Pt Local(Pt screenPx) => fromDevice.Transform(new Pt(screenPx.X - _rectL, screenPx.Y - _rectT));

        GetCursorPos(out var cur);
        var curLocal    = Local(new Pt(cur.X, cur.Y));
        var anchorLocal = Local(PxOf(_anchor));

        // Ghost text at roughly the printed size (3/32" paper text × scale).
        double scale  = Math.Max(1, _view.Scale);
        double fontPx = 3.0 / 32 / 12 * scale * pxPerFt;
        _text.FontSize = Math.Max(9, Math.Min(48, fontPx * fromDevice.M11));
        _text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tw = _text.DesiredSize.Width;
        double th = _text.DesiredSize.Height;

        var points = new Media.PointCollection { anchorLocal };
        Pt textAt;
        if (_elbow == null)
        {
            // Elbow stage: leader chases the cursor; the ghost rides beside it.
            points.Add(curLocal);
            textAt = new Pt(curLocal.X + 12, curLocal.Y - th - 6);
        }
        else
        {
            // Side stage: leader is fixed, the shoulder + ghost flip to the
            // cursor's side of the elbow — what ApplyThreeClickLeader builds.
            var elbowLocal = Local(PxOf(_elbow));
            double side     = curLocal.X >= elbowLocal.X ? 1 : -1;
            double shoulder = Math.Max(0, _shoulderIn) / 12 * scale * pxPerFt * fromDevice.M11;
            var shoulderEnd = new Pt(elbowLocal.X + side * shoulder, elbowLocal.Y);
            points.Add(elbowLocal);
            points.Add(shoulderEnd);
            textAt = new Pt(side > 0 ? shoulderEnd.X + 2 : shoulderEnd.X - 2 - tw,
                            elbowLocal.Y - th / 2);
        }
        points.Freeze();
        _line.Points = points;
        Canvas.SetLeft(_dot, anchorLocal.X - DotRadius);
        Canvas.SetTop(_dot, anchorLocal.Y - DotRadius);
        Canvas.SetLeft(_text, textAt.X);
        Canvas.SetTop(_text, textAt.Y);
    }

    public void Dispose()
    {
        if (_timer != null)
        {
            try { _timer.Stop(); } catch { /* best effort */ }
            _timer.Tick -= OnTick;
            _timer = null;
        }
        if (_win != null)
        {
            try { _win.Close(); } catch { /* best effort */ }
            _win = null;
        }
        _hwnd = IntPtr.Zero;
    }
}
