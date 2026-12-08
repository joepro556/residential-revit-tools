// =============================================================================
// CTR.App — CabinetSketch (CabSpec wizard tiles)
// =============================================================================
// Draws a cabinet elevation from a front layout (bands of doors / drawers, top
// to bottom) in one of three looks — slab, inset shaker (face frame showing
// between fronts), overlay shaker — with knob or bar pulls. Every TYPE and
// STYLE tile is drawn from the catalog, so a type added to CabSpec.json gets a
// picture without new artwork. Sizes are inches × Scale (px per inch).
// =============================================================================

using System.Windows;
using System.Windows.Media;
using CTR.App.CabSpec;

namespace CTR.App.UI;

public sealed class CabinetSketch : FrameworkElement
{
    // ---- dependency properties ------------------------------------------------

    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(
        nameof(Rows), typeof(IList<FrontRow>), typeof(CabinetSketch),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CategoryProperty = DependencyProperty.Register(
        nameof(Category), typeof(CabCategory), typeof(CabinetSketch),
        new FrameworkPropertyMetadata(CabCategory.Base, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CabWidthProperty = DependencyProperty.Register(
        nameof(CabWidth), typeof(double), typeof(CabinetSketch),
        new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CabHeightProperty = DependencyProperty.Register(
        nameof(CabHeight), typeof(double), typeof(CabinetSketch),
        new FrameworkPropertyMetadata(34.5, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LookProperty = DependencyProperty.Register(
        nameof(Look), typeof(StyleLook), typeof(CabinetSketch),
        new FrameworkPropertyMetadata(StyleLook.OverlayShaker, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PullProperty = DependencyProperty.Register(
        nameof(Pull), typeof(PullLook), typeof(CabinetSketch),
        new FrameworkPropertyMetadata(PullLook.Bar, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ScaleProperty = DependencyProperty.Register(
        nameof(Scale), typeof(double), typeof(CabinetSketch),
        new FrameworkPropertyMetadata(3.4, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public IList<FrontRow>? Rows { get => (IList<FrontRow>?)GetValue(RowsProperty); set => SetValue(RowsProperty, value); }
    public CabCategory Category  { get => (CabCategory)GetValue(CategoryProperty);   set => SetValue(CategoryProperty, value); }
    public double CabWidth       { get => (double)GetValue(CabWidthProperty);        set => SetValue(CabWidthProperty, value); }
    public double CabHeight      { get => (double)GetValue(CabHeightProperty);       set => SetValue(CabHeightProperty, value); }
    public StyleLook Look        { get => (StyleLook)GetValue(LookProperty);         set => SetValue(LookProperty, value); }
    public PullLook Pull         { get => (PullLook)GetValue(PullProperty);          set => SetValue(PullProperty, value); }
    public double Scale          { get => (double)GetValue(ScaleProperty);           set => SetValue(ScaleProperty, value); }

    // ---- palette --------------------------------------------------------------------

    private static readonly Brush FrontFill = Frozen(Color.FromRgb(0xE8, 0xDE, 0xCD));
    private static readonly Brush BoxFill   = Frozen(Color.FromRgb(0xDA, 0xCE, 0xBA));
    private static readonly Brush ToeFill   = Frozen(Color.FromRgb(0xC6, 0xBA, 0xA6));
    private static readonly Brush PullFill  = Frozen(Color.FromRgb(0x33, 0x33, 0x33));
    private static readonly Pen   Outline   = FrozenPen(Color.FromRgb(0x4A, 0x4A, 0x4A), 1.0);
    private static readonly Pen   PanelLine = FrozenPen(Color.FromRgb(0x7D, 0x74, 0x66), 0.8);

    private const double Toe = 4.0;     // toe kick, inches
    private const double Cap = 1.25;    // wall cabinet top band
    private const double Side = 0.75;   // box side
    private const double Frame = 1.5;   // face frame member
    private const double Reveal = 0.125;

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Max(1, CabWidth * Scale) + 2, Math.Max(1, CabHeight * Scale) + 2);

    protected override void OnRender(DrawingContext dc)
    {
        double s = Scale, w = CabWidth, h = CabHeight;
        if (w <= 0 || h <= 0 || s <= 0) return;
        Rect R(double x, double y, double rw, double rh) => new(1 + x * s, 1 + y * s, Math.Max(0, rw * s), Math.Max(0, rh * s));

        // ---- carcass ------------------------------------------------------------
        double top = 0, bottom = h;
        if (Category == CabCategory.Wall)
        {
            dc.DrawRectangle(BoxFill, Outline, R(0, 0, w, Cap));
            top = Cap;
        }
        else
        {
            dc.DrawRectangle(ToeFill, Outline, R(0, h - Toe, w, Toe));
            bottom = h - Toe;
        }
        dc.DrawRectangle(BoxFill, Outline, R(0, top, w, bottom - top));

        var rows = Rows is { Count: > 0 } ? Rows : new List<FrontRow> { new(FrontKind.Door) };
        bool inset = Look == StyleLook.InsetShaker;

        // ---- opening grid -----------------------------------------------------------
        // Inset: openings inside the face frame, fronts fill them less a small gap.
        // Overlay: fronts cover the face with a reveal between them.
        double gap   = inset ? Frame : Reveal;
        double left  = inset ? Frame : Side * 0.5;
        double right = inset ? w - Frame : w - Side * 0.5;
        double ytop  = top + (inset ? Frame : Side * 0.5);
        double ybot  = bottom - (inset ? Frame : Reveal);

        double avail = ybot - ytop - gap * (rows.Count - 1);
        double fixedSum = rows.Where(r => r.Height > 0).Sum(r => r.Height);
        int flex = rows.Count(r => r.Height <= 0);
        double share = flex > 0 ? Math.Max(1, (avail - fixedSum) / flex) : 0;
        double scaleFix = flex == 0 && fixedSum > 0 ? avail / fixedSum : 1;

        double y = ytop;
        foreach (var row in rows)
        {
            double rh = row.Height > 0 ? row.Height * scaleFix : share;
            int n = Math.Max(1, row.Count);
            double cw = (right - left - gap * (n - 1)) / n;
            for (int i = 0; i < n; i++)
            {
                double x = left + i * (cw + gap);
                double inGap = inset ? 0.12 : 0;
                var front = R(x + inGap, y + inGap, cw - 2 * inGap, rh - 2 * inGap);
                DrawFront(dc, front, row.Kind, i, n, s);
            }
            y += rh + gap;
        }
    }

    private void DrawFront(DrawingContext dc, Rect f, FrontKind kind, int index, int count, double s)
    {
        dc.DrawRectangle(FrontFill, Outline, f);

        // Shaker panel: a frame of stiles / rails around a flat centre.
        if (Look != StyleLook.Slab)
        {
            double stile = (kind == FrontKind.Door ? 2.25 : 1.6) * s;
            double rail  = (kind == FrontKind.Door ? 2.25 : 1.3) * s;
            if (f.Width > 2 * stile + 4 && f.Height > 2 * rail + 3)
                dc.DrawRectangle(null, PanelLine, new Rect(f.X + stile, f.Y + rail, f.Width - 2 * stile, f.Height - 2 * rail));
        }

        if (Pull == PullLook.None || kind == FrontKind.FalseFront) return;

        if (kind == FrontKind.Drawer)
        {
            double cx = f.X + f.Width / 2, cy = f.Y + f.Height / 2;
            if (Pull == PullLook.Knob) Knob(dc, cx, cy, s);
            else
            {
                double len = Math.Min(f.Width * 0.45, 6 * s);
                dc.DrawRectangle(PullFill, null, new Rect(cx - len / 2, cy - 0.22 * s, len, Math.Max(1.2, 0.44 * s)));
            }
            return;
        }

        // Door: pull on the free edge — the right door of a pair opens left.
        bool pullOnLeft = count > 1 && index % 2 == 1;
        double px = pullOnLeft ? f.X + 1.6 * s : f.Right - 1.6 * s;
        bool high = Category != CabCategory.Wall;
        if (Pull == PullLook.Knob)
        {
            double ky = high ? f.Y + 3.0 * s : f.Bottom - 3.0 * s;
            Knob(dc, px, ky, s);
        }
        else
        {
            double len = Math.Min(f.Height * 0.4, 6 * s);
            double by  = high ? f.Y + 2.0 * s : f.Bottom - 2.0 * s - len;
            dc.DrawRectangle(PullFill, null, new Rect(px - 0.22 * s, by, Math.Max(1.2, 0.44 * s), len));
        }
    }

    private static void Knob(DrawingContext dc, double cx, double cy, double s)
    {
        double r = Math.Max(1.6, 0.6 * s);
        dc.DrawEllipse(PullFill, null, new Point(cx, cy), r, r);
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen FrozenPen(Color c, double thickness)
    {
        var p = new Pen(Frozen(c), thickness);
        p.Freeze();
        return p;
    }
}
