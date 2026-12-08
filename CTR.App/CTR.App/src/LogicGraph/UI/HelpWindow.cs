// =============================================================================
// CTR Logic Graph — floating help window (native port of the SPA's
// #help-modal, 2026-09-21)
// =============================================================================
// Non-modal, owned by the Logic Graph window, so it can sit beside the editor
// while the user works. Code-built (no XAML): a scrolling column of sections,
// each a two-column grid of "gesture → meaning" rows, themed through the same
// Lg* palette as the panels (LgPalette.Apply). The footer opens the online
// help page (the ribbon Help button's site) at the Logic Graph entry.
// =============================================================================

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CTR.App.LogicGraph.Native;

namespace CTR.App.LogicGraph.UI;

internal sealed class HelpWindow : Window
{
    private const string OnlineHelpUrl = "https://joepro556.github.io/residential-revit-tools/help/ribbon-help.html";

    private sealed record Row(string Key, string Text, Brush? Swatch = null, bool Dashed = false);
    private sealed record Section(string Title, string? Intro, Row[] Rows);

    public HelpWindow()
    {
        Title = "Logic Graph Editor — Help";
        Width = 560; Height = 760; MinWidth = 420; MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12;
        LgPalette.Apply(Resources, dark: false);
        SetResourceReference(BackgroundProperty, "LgCanvasBg");
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Content = Build();
    }

    public void ApplyTheme(string theme) => LgPalette.Apply(Resources, theme == "dark");

    private static readonly Brush Blue = Frozen("#0097BC"), Orange = Frozen("#F97316"), Slate = Frozen("#64748B");

    private static Brush Frozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private static Section[] Sections() => new[]
    {
        new Section("\U0001F5B1 Mouse — Logic Graph", null, new[]
        {
            new Row("Left-click + drag", "Move nodes or groups (a group moves everything inside it)"),
            new Row("Right-click", "Context menu — canvas: add nodes / paste; node: edit, copy, duplicate, group, delete; connection: type"),
            new Row("Double-click node", "Edit the node in the flyout"),
            new Row("Drag from a port", "Create a connection (drop on an input port of another node)"),
            new Row("Alt + click a port", "Remove every connection on that port"),
            new Row("Disconnect All", "Node right-click menu — remove every connection on the selected node(s)"),
            new Row("Scroll wheel", "Zoom the canvas (the bar at the bottom right does the same)"),
            new Row("Right-click + drag", "Pan the canvas"),
            new Row("Drag on empty canvas", "Marquee-select nodes and groups"),
            new Row("Shift / Ctrl + click", "Add to or remove from the selection"),
        }),
        new Section("⌨ Keyboard", null, new[]
        {
            new Row("Ctrl + C / Ctrl + V", "Copy the selected nodes (with the connections between them) / paste them offset"),
            new Row("Ctrl + D", "Duplicate the selected nodes"),
            new Row("Ctrl + G", "Group the selected nodes"),
            new Row("Delete", "Delete the selected connections, else the selected nodes and groups"),
            new Row("Ctrl + Z / Ctrl + Y", "Undo / redo (Ctrl + Shift + Z also redoes)"),
            new Row("Ctrl + S", "Save to the Revit model"),
            new Row("Enter", "Edit the single selected node"),
            new Row("Ctrl + Enter / Escape", "In the flyout: save / cancel (Escape inside a field only leaves the field)"),
            new Row("Ctrl + mouse wheel", "Zoom the Logic Tree and Action Builder tabs"),
            new Row("F1", "Show this help"),
        }),
        new Section("\U0001F50C Ports & Connections", null, new[]
        {
            new Row("+ / − on a value row", "Add or remove ports on that value (hover the row)"),
            new Row("Value → node-level input", "Becomes a Dependent connection automatically (cycle-checked)"),
            new Row("Same input port", "A new connection into a port that already has one replaces it"),
            new Row("Right-click a connection", "Default / AND / OR / Dependent, or delete"),
        }),
        new Section("\U0001F517 Connection Types",
            "Only Dependent wires make a parent for a Choice option; Default, AND and OR wires add no rule there. Into a Drawing option every wire that starts at a VALUE is a condition, whatever its type: the drawing value is placed only when all the values wired into it are selected. Port numbers carry through a Choice value: when a drawing is wired from output port N of a Choice value, whatever is wired into input port N of that same value becomes a condition too (Elevation F into Garage Layout 3-car port 1, port 1 out to the elevation-F standard garage = 3-car AND Elevation F). Wires that start at a whole node are Logic Tree hierarchy and never a condition.",
            new[]
        {
            new Row("Default", "Choice option: a visual link only. Drawing option: a condition", Blue),
            new Row("AND", "Choice option: the value's Dependent parents must ALL be selected (the wire itself is not a parent). Drawing option: a condition", Orange),
            new Row("OR", "Choice option: any one Dependent parent is enough (the default with several). Drawing option: a condition", Orange),
            new Row("Dependent", "The parent link: the value is only available while its parent value is selected; drawn dashed at node level. Drawing option: a condition", Slate, Dashed: true),
        }),
        new Section("\U0001F3AD Roles",
            "Each Option has a Role (the edit flyout's Role row; the node shows a DRAWING or FIXED badge). The Option Solver reads it.",
            new[]
        {
            new Row("Choice (default)", "A buyer selection: its values are picked in the Option Solver and become cards in the configurator export"),
            new Row("Drawing", "Never picked. Each value is placed when every value wired into it is selected (all wires from a value, ANDed; a value → node wire applies to every value; node → node wires are ignored). Wiring two values into one drawing value needs a second input port (hover the row, +). A value with no wires is never placed. Keeps its container (no Container must be False)"),
            new Row("Fixed", "Always selected (its base value, else its first) — e.g. a plan LOCATION. Never a card; a dependency on it always holds"),
            new Row("Display name", "Per value, under the value row in the flyout: the buyer-facing name (the configurator card). Empty = the value name"),
            new Row("Import display names", "☰ → Import display names from CSV…: a Condition column (OPTION:value) and a Choice column (name), e.g. a Chorus options-and-choices export"),
        }),
        new Section("\U0001F4CD Option Location",
            "Each Option carries a Location (F / R / G / I) that tells Generate Containers which side of the home its container belongs on. The compass direction depends on the Model Orientation in Settings (front faces and garage handing).",
            new[]
        {
            new Row("F — Front", "Front side of the home (matches \"Front Faces\" in Settings)"),
            new Row("R — Rear", "Opposite of Front"),
            new Row("G — Garage", "Garage side (matches \"Garage Handing\" in Settings)"),
            new Row("I — Interior", "Opposite of Garage"),
            new Row("▲ / ▼ on a node", "Cycle F → R → G → I"),
            new Row("Greyed spinner", "Dependent nodes inherit the Location from their parent; a conflict shows orange"),
        }),
        new Section("\U0001F4C1 Groups", null, new[]
        {
            new Row("Create", "Select nodes → Ctrl + G, or the sidebar's Group Container for an empty box"),
            new Row("Resize", "Drag the corner handle"),
            new Row("Move / select", "Use the title strip along the bottom edge (the body is click-through)"),
            new Row("Edit", "Right-click the strip → Edit Group…"),
            new Row("Ungroup", "Removes the box and keeps the nodes"),
        }),
        new Section("\U0001F333 Logic Tree tab", "The same graph shown as a hierarchy: a node hangs under the parent VALUE it depends on. Every edit here shares the graph's undo stack and Save.", new[]
        {
            new Row("Click an Available item", "Add it as a root, or as a child of the selected parent value"),
            new Row("Click a value row", "Select it as the parent for the next add (Escape clears)"),
            new Row("Drag an item onto a value", "Same as above; a node dragged inside the tree moves"),
            new Row("★", "Make the child required under this parent (several values → pick which one)"),
            new Row("⊘", "Mark a value N/A under this parent"),
            new Row("✕", "Remove from this parent (shared SubOption) or from the tree"),
            new Row("Options vs SubOptions", "An Option sits in one place; a SubOption can hang under many parents"),
        }),
        new Section("\U0001F3D7 Revit", null, new[]
        {
            new Row("Value badges", "Groups · elements · actions in that value's container; \"empty\" = container without groups; \"no ctr\" = no container yet"),
            new Row("Right-click a value", "Select its groups in Revit, open its OPT_ plan view or its DX_ 3D view"),
            new Row("Find in Revit", "The selected Revit element (or a pick) → the node that owns it"),
            new Row("Status", "Re-reads the model census; it also refreshes after model changes and every Save"),
            new Row("Container outlines", "☰ menu: temporary outlines of every option container in the active plan or 3D view (nothing added to the model) + a report of which containers the graph can't match — use it when values say \"no ctr\"; click again to remove"),
            new Row("Banner", "Base House / Solve All is ON — turn it off before generating or assigning containers"),
        }),
        new Section("\U0001F4A1 Tips", null, new[]
        {
            new Row("Groups", "Nodes moved inside a group's box join it"),
            new Row("Orange header", "AND / OR logic applies to the node"),
            new Row("Sparks", "Flow direction is shown by the moving dots; the Flow button turns them off"),
            new Row("Import / Export JSON", "The ☰ menu; the model is untouched until you Save"),
        }),
    };

    private UIElement Build()
    {
        var root = new DockPanel();

        // Header
        var header = new Border { Padding = new Thickness(16, 12, 16, 12), BorderThickness = new Thickness(0, 0, 0, 1) };
        header.SetResourceReference(Border.BackgroundProperty, "LgPanelBg");
        header.SetResourceReference(Border.BorderBrushProperty, "LgPanelBorder");
        var headerText = new TextBlock { Text = "\U0001F4D6 Logic Graph Editor Help", FontSize = 16, FontWeight = FontWeights.SemiBold };
        headerText.SetResourceReference(TextBlock.ForegroundProperty, "LgText");
        header.Child = headerText;
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // Footer
        var footer = new Border { Padding = new Thickness(16, 8, 16, 8), BorderThickness = new Thickness(0, 1, 0, 0) };
        footer.SetResourceReference(Border.BackgroundProperty, "LgPanelBg");
        footer.SetResourceReference(Border.BorderBrushProperty, "LgPanelBorder");
        var footerPanel = new DockPanel();
        var close = new Button { Content = "Close", Padding = new Thickness(14, 4, 14, 4), MinWidth = 0 };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        footerPanel.Children.Add(close);
        var online = new Button { Content = "Open the online help page ↗", Padding = new Thickness(14, 4, 14, 4), MinWidth = 0, Margin = new Thickness(0, 0, 8, 0) };
        online.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(OnlineHelpUrl) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, "Could not open the help page:\n" + ex.Message, "Help", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        DockPanel.SetDock(online, Dock.Right);
        footerPanel.Children.Add(online);
        var hint = new TextBlock { Text = "Escape closes this window", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "LgTextTertiary");
        footerPanel.Children.Add(hint);
        footer.Child = footerPanel;
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        // Sections
        var column = new StackPanel { Margin = new Thickness(16, 10, 16, 16) };
        foreach (var s in Sections()) column.Children.Add(BuildSection(s));
        root.Children.Add(new ScrollViewer { Content = column, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        return root;
    }

    private static UIElement BuildSection(Section s)
    {
        var box = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 6, 0, 6) };
        box.SetResourceReference(Border.BackgroundProperty, "LgPanelBg");
        box.SetResourceReference(Border.BorderBrushProperty, "LgPanelBorder");
        var stack = new StackPanel();
        var title = new TextBlock { Text = s.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "LgText");
        stack.Children.Add(title);
        if (s.Intro != null)
        {
            var intro = new TextBlock { Text = s.Intro, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            intro.SetResourceReference(TextBlock.ForegroundProperty, "LgTextTertiary");
            stack.Children.Add(intro);
        }
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int r = 0;
        foreach (var row in s.Rows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var keyPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 10, 3), VerticalAlignment = VerticalAlignment.Top };
            if (row.Swatch != null)
            {
                var line = new System.Windows.Shapes.Rectangle { Width = 26, Height = 2, Fill = row.Swatch, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                if (row.Dashed) line.StrokeDashArray = new DoubleCollection { 3, 2 };
                keyPanel.Children.Add(line);
            }
            var key = new TextBlock { Text = row.Key, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            key.SetResourceReference(TextBlock.ForegroundProperty, "LgText");
            keyPanel.Children.Add(key);
            Grid.SetRow(keyPanel, r); Grid.SetColumn(keyPanel, 0);
            grid.Children.Add(keyPanel);

            var text = new TextBlock { Text = row.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
            text.SetResourceReference(TextBlock.ForegroundProperty, "LgTextSecondary");
            Grid.SetRow(text, r); Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            r++;
        }
        stack.Children.Add(grid);
        box.Child = stack;
        return box;
    }
}
