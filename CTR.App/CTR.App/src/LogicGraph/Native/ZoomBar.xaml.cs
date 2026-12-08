// =============================================================================
// CTR.App — ZoomBar: Office-style zoom control for the native tabs
// =============================================================================
// [−] ──●── [+] 100%   Sits in a tab's bottom status bar. Zoom is a clamped
// DependencyProperty (Minimum..Maximum, Step per click / wheel notch);
// ZoomChanged fires on every change, whoever caused it. Colours are inherited:
// Foreground = glyphs + thumb, BorderBrush = track, Background = thumb ring.
// Hosts: TreePanel / ActionBuilderPanel scale their content with a
// LayoutTransform bound to Zoom (so scrollbars follow); GraphPanel maps it to
// the Nodify viewport zoom. Ctrl + mouse wheel on a host calls Nudge().
// =============================================================================

using System.Windows;
using System.Windows.Controls;

namespace CTR.App.LogicGraph.Native;

public partial class ZoomBar : UserControl
{
    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom), typeof(double), typeof(ZoomBar),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnZoomChanged, CoerceZoom));
    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(ZoomBar), new PropertyMetadata(0.5, OnRangeChanged));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(ZoomBar), new PropertyMetadata(2.0, OnRangeChanged));
    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step), typeof(double), typeof(ZoomBar), new PropertyMetadata(0.1));

    public ZoomBar() { InitializeComponent(); }

    public double Zoom { get => (double)GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }
    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Step { get => (double)GetValue(StepProperty); set => SetValue(StepProperty, value); }

    /// <summary>Raised on every effective zoom change (user or programmatic).</summary>
    public event Action<double>? ZoomChanged;

    private static object CoerceZoom(DependencyObject d, object value)
    {
        var bar = (ZoomBar)d;
        double z = (double)value;
        if (double.IsNaN(z) || double.IsInfinity(z)) z = 1.0;
        return Math.Clamp(z, bar.Minimum, bar.Maximum);
    }

    private static void OnZoomChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ZoomBar)d).ZoomChanged?.Invoke((double)e.NewValue);

    private static void OnRangeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => d.CoerceValue(ZoomProperty);

    /// <summary>One notch in / out (Ctrl + wheel, the +/− buttons).</summary>
    public void Nudge(int direction)
    {
        double step = Step > 0 ? Step : 0.1;
        double next = Math.Round((Zoom + Math.Sign(direction) * step) / step) * step;   // snap to the step grid
        Zoom = next;
    }

    public void Reset() => Zoom = 1.0;

    private void Minus_Click(object sender, RoutedEventArgs e) => Nudge(-1);
    private void Plus_Click(object sender, RoutedEventArgs e) => Nudge(+1);
    private void Reset_Click(object sender, RoutedEventArgs e) => Reset();
}

/// <summary>Per-user UI preferences of the Logic Graph window:
/// %APPDATA%\CTR\Revit\LogicGraphUi.json — the theme (light | dark; the
/// native owner since the SPA retired) and the remembered zoom per tab.</summary>
internal static class UiPrefs
{
    private static readonly string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CTR", "Revit", "LogicGraphUi.json");

    public static string Theme
    {
        get
        {
            try
            {
                if (!System.IO.File.Exists(Path)) return "light";
                var root = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(Path)) as System.Text.Json.Nodes.JsonObject;
                return root?["theme"]?.GetValue<string>() == "dark" ? "dark" : "light";
            }
            catch { return "light"; }
        }
        set => Write("theme", value == "dark" ? "dark" : "light");
    }

    public static double Get(string key, double fallback)
    {
        try
        {
            if (!System.IO.File.Exists(Path)) return fallback;
            var root = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(Path)) as System.Text.Json.Nodes.JsonObject;
            if (root?[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out double d) && double.IsFinite(d) && d > 0) return d;
        }
        catch { /* corrupt / unreadable → default */ }
        return fallback;
    }

    public static void Set(string key, double value) => Write(key, Math.Round(value, 2));

    private static void Write(string key, System.Text.Json.Nodes.JsonNode value)
    {
        try
        {
            System.Text.Json.Nodes.JsonObject root = new();
            if (System.IO.File.Exists(Path))
                root = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(Path)) as System.Text.Json.Nodes.JsonObject ?? new();
            root[key] = value;
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            System.IO.File.WriteAllText(Path, CTR.Core.Storage.JsonNodeText.ToIndentedJson(root));
        }
        catch { /* preference only */ }
    }
}
