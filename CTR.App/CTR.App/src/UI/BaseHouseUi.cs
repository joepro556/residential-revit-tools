// =============================================================================
// CTR.App — Base House Ribbon State
// =============================================================================
// Base House is the face of a split button on the Layout panel (since
// 2026-09-14; until then it was a RadioButtonGroup toggle, the README's
// stateful-toggle pattern; Solve All shared the split until its removal on
// 2026-09-21). Revit's SplitButton only holds PushButtons, which have no
// pressed state, so the "mode is on" feedback is painted onto the button:
//
//   • an "ON" suffix on the button text ("Base\nHouse (ON)")
//   • a green status dot composited onto the button's own icon at runtime
//     (RenderTargetBitmap over the loaded PNG — the user's icons stay pristine
//     on disk)
//   • the tooltip's first line reports the current state
//
// The state is per-document, so the button re-syncs whenever the active
// document changes (ViewActivated wiring in CtrApplication.OnStartup) and
// after every toggle-command exit path. Storage is only re-read when the
// document actually changed — ViewActivated fires on every view switch.
// =============================================================================

using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.Core.Solver;
using CTR.Core.Storage;

namespace CTR.App.UI;

public static class BaseHouseUi
{
    private sealed class StatefulButton
    {
        public PushButton   Button   = null!;
        public string       OffText  = "";
        public string       OnText   = "";
        public string       OffTip   = "";
        public string       OnTip    = "";
        public ImageSource? OffLarge, OffSmall, OnLarge, OnSmall;
        public bool?        Applied;      // last painted state (null = never)
    }

    private static StatefulButton? _baseHouse;
    private static string?         _lastDocKey;

    /// <summary>
    /// Capture the push button at ribbon-build time. Its current text /
    /// tooltip / images are the OFF look; the ON look is derived from them.
    /// </summary>
    public static void Attach(PushButton baseHouseButton)
    {
        _baseHouse = Wrap(baseHouseButton, "Base\nHouse (ON)");
        Apply(false);
    }

    private static StatefulButton Wrap(PushButton button, string onText)
    {
        var s = new StatefulButton
        {
            Button   = button,
            OffText  = SafeGet(() => button.ItemText, ""),
            OnText   = onText,
            OffTip   = SafeGet(() => button.ToolTip, ""),
            OffLarge = SafeGet<ImageSource?>(() => button.LargeImage, null),
            OffSmall = SafeGet<ImageSource?>(() => button.Image, null),
        };
        s.OnTip   = "Currently ON — click to turn off.\n" + s.OffTip;
        s.OnLarge = WithStatusDot(s.OffLarge);
        s.OnSmall = WithStatusDot(s.OffSmall);
        return s;
    }

    /// <summary>
    /// ViewActivated handler body — re-reads storage only when the active
    /// document changed since the last sync.
    /// </summary>
    public static void OnViewActivated(Document? doc)
    {
        string key = DocKey(doc);
        if (string.Equals(key, _lastDocKey, StringComparison.Ordinal))
            return;
        Refresh(doc);
    }

    /// <summary>
    /// Re-read the given document's state and paint the button accordingly.
    /// Call after every toggle-command exit (success, cancel or failure) so
    /// the ribbon never lies about the model.
    /// </summary>
    public static void Refresh(Document? doc)
    {
        _lastDocKey = DocKey(doc);

        bool on = false;
        try
        {
            if (doc != null && doc.IsValidObject)
                on = new BaseHousePipeline(doc, new LogicGraphStorage()).IsActive();
        }
        catch
        {
            // Unreadable storage reads as Off — the command surfaces real errors.
        }

        Apply(on);
    }

    private static void Apply(bool on) => Paint(_baseHouse, on);

    private static void Paint(StatefulButton? s, bool on)
    {
        if (s == null || s.Applied == on) return;
        s.Applied = on;
        try
        {
            s.Button.ItemText = on ? s.OnText : s.OffText;
            s.Button.ToolTip  = on ? s.OnTip  : s.OffTip;
            var large = on ? s.OnLarge : s.OffLarge;
            var small = on ? s.OnSmall : s.OffSmall;
            if (large != null) s.Button.LargeImage = large;
            if (small != null) s.Button.Image      = small;
        }
        catch
        {
            // Ribbon refused the update (never observed) — the state will be
            // re-asserted on the next Refresh.
        }
    }

    // -------------------------------------------------------------------------
    // Status-dot badge
    // -------------------------------------------------------------------------

    /// <summary>
    /// Composite a green dot (white ring) onto the bottom-right corner of a
    /// ribbon icon. Returns the original when the source isn't a bitmap or
    /// rendering fails, so a missing badge never costs the button its icon.
    /// </summary>
    private static ImageSource? WithStatusDot(ImageSource? source)
    {
        if (source is not BitmapSource bmp) return source;
        try
        {
            int w = bmp.PixelWidth, h = bmp.PixelHeight;
            double d = Math.Max(6.0, Math.Round(w * 0.40));      // 13 px on 32, 6 px on 16
            double ring = Math.Max(1.0, Math.Round(w / 16.0));  // 2 px on 32, 1 px on 16
            var center = new System.Windows.Point(w - d / 2.0 - 0.5, h - d / 2.0 - 0.5);

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(bmp, new System.Windows.Rect(0, 0, w, h));
                dc.DrawEllipse(
                    new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2E, 0xAD, 0x4B)),
                    new Pen(Brushes.White, ring),
                    center, d / 2.0, d / 2.0);
            }

            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            if (rtb.CanFreeze) rtb.Freeze();
            return rtb;
        }
        catch
        {
            return source;
        }
    }

    private static T SafeGet<T>(Func<T> get, T fallback)
    {
        try { return get(); } catch { return fallback; }
    }

    private static string DocKey(Document? doc)
    {
        if (doc == null) return "";
        try { return doc.PathName + "|" + doc.Title; }
        catch { return ""; }
    }
}
