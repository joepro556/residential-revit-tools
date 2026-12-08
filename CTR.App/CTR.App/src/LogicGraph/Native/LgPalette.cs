// =============================================================================
// CTR.App — Native Logic Graph / Tree — shared theme palette
// =============================================================================
// The Lg* brushes every native panel templates against. Values mirror the
// SPA's common.css tokens (see LogicGraphWindow.ApplyTheme) so the native tabs
// read as the web tabs' own chrome. Each panel keeps its OWN copy of the
// brushes in its Resources (a UserControl's XAML replaces the dictionary at
// InitializeComponent) — this helper rewrites them on a theme change.
// =============================================================================

using System.Windows;
using System.Windows.Media;

namespace CTR.App.LogicGraph.Native;

internal static class LgPalette
{
    public static void Apply(ResourceDictionary resources, bool dark)
    {
        bool d = dark;
        Set(resources, "LgCanvasBg",        d ? "#111113" : "#F8F9FB");
        Set(resources, "LgGridLine",        d ? "#08FFFFFF" : "#0A000000");
        Set(resources, "LgPanelBg",         d ? "#1A1A1E" : "#FFFFFF");
        Set(resources, "LgPanelBorder",     d ? "#2A2A30" : "#E5E7EB");
        Set(resources, "LgNodeBg",          d ? "#1E1E22" : "#FFFFFF");
        Set(resources, "LgNodeBgDependent", d ? "#222228" : "#FAFBFC");
        Set(resources, "LgNodeChipBg",      d ? "#232328" : "#F1F3F5");
        Set(resources, "LgBorderLight",     d ? "#0FFFFFFF" : "#0F000000");
        Set(resources, "LgText",            d ? "#F0F0F2" : "#1A1A2E");
        Set(resources, "LgTextSecondary",   d ? "#A0A0B0" : "#4A4A5A");
        Set(resources, "LgTextTertiary",    d ? "#78788A" : "#6B7280");
        Set(resources, "LgTextMuted",       d ? "#555566" : "#9CA3AF");
        Set(resources, "LgHover",           d ? "#2A2A30" : "#EDF0F3");
        Set(resources, "LgConnDefault",     d ? "#A0A0B0" : "#1A1A2E");
        Set(resources, "LgSparkDefault",    d ? "#7DD3FC" : "#0EA5E9");
        Set(resources, "LgSparkLogic",      d ? "#FED7AA" : "#FB923C");
        Set(resources, "LgSparkDependent",  d ? "#CBD5E1" : "#64748B");
        Set(resources, "LgSelection",       d ? "#A0CE67" : "#0097BC");
        Set(resources, "LgSelectionFill",   d ? "#1AA0CE67" : "#1A0097BC");
        Set(resources, "LgMinimapBg",       d ? "#E6141417" : "#E6FFFFFF");
        Set(resources, "LgMinimapViewport", d ? "#A0CE67" : "#0097BC");
        Set(resources, "LgBannerBg",        d ? "#3A2A14" : "#FFF4E5");
        Set(resources, "LgBannerFg",        d ? "#FED7AA" : "#9A3412");
        // Option-role badges (DRAWING / FIXED); white text on both themes.
        Set(resources, "LgRoleDrawing",     d ? "#DB2777" : "#BE185D");
        Set(resources, "LgRoleFixed",       d ? "#0D9488" : "#0F766E");
    }

    private static void Set(ResourceDictionary resources, string key, string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        resources[key] = brush;
    }
}
