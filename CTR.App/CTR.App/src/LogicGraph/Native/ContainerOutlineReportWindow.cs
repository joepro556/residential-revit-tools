// =============================================================================
// CTR.App — Native Logic Graph — container outline report window
// =============================================================================
// The text report from ContainerOutlines.Show, in a code-built MODELESS window
// (the user keeps navigating the Revit view while reading it). Pure WPF — no
// Revit types, so it is safe on the UI path. One at a time: a new report
// replaces the open one.
// =============================================================================

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CTR.App.LogicGraph.Native;

internal static class ContainerOutlineReportWindow
{
    private static Window? _open;

    public static void Show(Window? owner, string report)
    {
        try { _open?.Close(); } catch { /* already closed */ }

        var text = new TextBox
        {
            Text = report,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10),
        };

        var copy = new Button { Content = "Copy", Width = 90, Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "Close", Width = 90, IsCancel = true };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(report); copy.Content = "Copied"; }
            catch { copy.Content = "Copy failed"; }
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(10),
        };
        buttons.Children.Add(copy);
        buttons.Children.Add(close);

        var root = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(text);

        var window = new Window
        {
            Title = "CTR — Container Outlines",
            Content = root,
            Width = 900,
            Height = 640,
            MinWidth = 480,
            MinHeight = 300,
            ShowInTaskbar = false,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        if (owner != null) window.Owner = owner;
        close.Click += (_, _) => window.Close();
        window.Closed += (_, _) => { if (ReferenceEquals(_open, window)) _open = null; };

        _open = window;
        window.Show();
    }
}
