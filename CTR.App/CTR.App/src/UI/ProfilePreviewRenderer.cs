// =============================================================================
// CTR.App — Wall Trim profile preview (pure WPF, no Revit types)
// =============================================================================
// Draws the FINAL 2D profile (feet; X into the room, Y up) into a Canvas the
// way it will sit against the wall: wall band on the left of X = 0, dashed
// reference line at Y = 0 (the entered elevation), origin cross, axis hints.
// Kept free of Revit usings so WPF's Line/Path/Point never collide with
// Autodesk.Revit.DB.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CTR.App.UI;

internal static class ProfilePreviewRenderer
{
    private static readonly Brush WallBrush   = new SolidColorBrush(Color.FromRgb(0xE6, 0xE2, 0xDA));
    private static readonly Brush FaceBrush   = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));
    private static readonly Brush RefBrush    = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99));
    private static readonly Brush FillBrush   = new SolidColorBrush(Color.FromRgb(0xBF, 0xDD, 0xEA));
    private static readonly Brush StrokeBrush = new SolidColorBrush(Color.FromRgb(0x00, 0x97, 0xBC));
    private static readonly Brush OriginBrush = new SolidColorBrush(Color.FromRgb(0xD0, 0x40, 0x30));
    private static readonly Brush HintBrush   = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88));

    /// <param name="polys">Closed polylines in feet (final placement).</param>
    /// <param name="referenceLabel">Label for the Y = 0 line ("Floor", "Ceiling").</param>
    public static void Render(Canvas canvas, IReadOnlyList<IReadOnlyList<(double x, double y)>> polys, string referenceLabel)
    {
        canvas.Children.Clear();
        double W = canvas.ActualWidth > 0 ? canvas.ActualWidth : canvas.Width;
        double H = canvas.ActualHeight > 0 ? canvas.ActualHeight : canvas.Height;
        if (W <= 0 || H <= 0) return;

        if (polys.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "No profile", Foreground = HintBrush, FontSize = 12,
            };
            Canvas.SetLeft(empty, W / 2 - 34);
            Canvas.SetTop(empty, H / 2 - 8);
            canvas.Children.Add(empty);
            return;
        }

        double minX = polys.Min(p => p.Min(q => q.x)), maxX = polys.Max(p => p.Max(q => q.x));
        double minY = polys.Min(p => p.Min(q => q.y)), maxY = polys.Max(p => p.Max(q => q.y));
        double extent = Math.Max(Math.Max(maxX - minX, maxY - minY), 1.0 / 12);

        // View window: room side, wall band and the reference line all visible.
        double vx0 = Math.Min(minX, 0) - 0.35 * extent;
        double vx1 = Math.Max(maxX, 0) + 0.25 * extent;
        double vy0 = Math.Min(minY, 0) - 0.25 * extent;
        double vy1 = Math.Max(maxY, 0) + 0.25 * extent;
        double scale = Math.Min(W / (vx1 - vx0), H / (vy1 - vy0));
        double ox = (W - (vx1 - vx0) * scale) / 2;
        double oy = (H - (vy1 - vy0) * scale) / 2;

        double Px(double x) => ox + (x - vx0) * scale;
        double Py(double y) => H - oy - (y - vy0) * scale;

        // Wall band (left of the face).
        var wall = new Rectangle
        {
            Width = Math.Max(0, Px(0)), Height = H, Fill = WallBrush,
        };
        Canvas.SetLeft(wall, 0); Canvas.SetTop(wall, 0);
        canvas.Children.Add(wall);
        var wallLabel = new TextBlock
        {
            Text = "WALL", Foreground = HintBrush, FontSize = 11, FontWeight = FontWeights.SemiBold,
            LayoutTransform = new RotateTransform(-90),
        };
        Canvas.SetLeft(wallLabel, Math.Max(2, Px(0) / 2 - 8));
        Canvas.SetTop(wallLabel, H / 2 - 18);
        canvas.Children.Add(wallLabel);

        // Wall face.
        canvas.Children.Add(new Line
        {
            X1 = Px(0), Y1 = 0, X2 = Px(0), Y2 = H, Stroke = FaceBrush, StrokeThickness = 1.5,
        });

        // Reference line (elevation).
        canvas.Children.Add(new Line
        {
            X1 = 0, Y1 = Py(0), X2 = W, Y2 = Py(0), Stroke = RefBrush, StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 4, 3 },
        });
        var refLabel = new TextBlock { Text = referenceLabel, Foreground = HintBrush, FontSize = 10 };
        Canvas.SetLeft(refLabel, W - 8 - referenceLabel.Length * 5.6);
        Canvas.SetTop(refLabel, Py(0) + 2);
        canvas.Children.Add(refLabel);

        // Profile (all loops in one even-odd geometry so holes render).
        var geo = new PathGeometry { FillRule = FillRule.EvenOdd };
        foreach (var poly in polys)
        {
            if (poly.Count < 3) continue;
            var fig = new PathFigure
            {
                StartPoint = new Point(Px(poly[0].x), Py(poly[0].y)),
                IsClosed = true, IsFilled = true,
            };
            var seg = new PolyLineSegment();
            for (int i = 1; i < poly.Count; i++)
                seg.Points.Add(new Point(Px(poly[i].x), Py(poly[i].y)));
            fig.Segments.Add(seg);
            geo.Figures.Add(fig);
        }
        canvas.Children.Add(new Path
        {
            Data = geo, Fill = FillBrush, Stroke = StrokeBrush, StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round,
        });

        // Origin cross.
        double cx = Px(0), cy = Py(0), r = 5;
        canvas.Children.Add(new Line { X1 = cx - r, Y1 = cy, X2 = cx + r, Y2 = cy, Stroke = OriginBrush, StrokeThickness = 1.2 });
        canvas.Children.Add(new Line { X1 = cx, Y1 = cy - r, X2 = cx, Y2 = cy + r, Stroke = OriginBrush, StrokeThickness = 1.2 });

        // Axis hints.
        var room = new TextBlock { Text = "room →", Foreground = HintBrush, FontSize = 10 };
        Canvas.SetLeft(room, W - 48); Canvas.SetTop(room, H - 16);
        canvas.Children.Add(room);
        var up = new TextBlock { Text = "↑ up", Foreground = HintBrush, FontSize = 10 };
        Canvas.SetLeft(up, Px(0) + 4); Canvas.SetTop(up, 2);
        canvas.Children.Add(up);
    }
}
