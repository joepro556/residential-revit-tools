// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — editor / container subclasses
// =============================================================================
// Nodify's GroupingNode assumes its drag handle (PART_Header) sits at the TOP:
// after every header size change it sets the ItemContainer's
// DesiredSizeForSelection to (width, header height), i.e. a strip measured
// from the container's top-left, and ItemContainer.IsSelectableLocation /
// IsSelectableInArea only honour that strip. Our group boxes carry the web
// editor's design — the title strip is at the BOTTOM — so clicks on the strip
// fell outside the selectable area and a group could neither be selected,
// dragged nor deleted. These subclasses move the selectable strip to the
// bottom for group items; nodes keep Nodify's default behaviour.
// =============================================================================

using System.Windows;
using Nodify;

namespace CTR.App.LogicGraph.Native;

public class GraphEditor : NodifyEditor
{
    protected override DependencyObject GetContainerForItemOverride()
        => new GraphItemContainer(this) { RenderTransform = new System.Windows.Media.TranslateTransform() };
}

public class GraphItemContainer : ItemContainer
{
    /// <summary>Height of the group's bottom title strip (GroupTemplate row 1).</summary>
    internal const double GroupStripHeight = 26;

    public GraphItemContainer(NodifyEditor editor) : base(editor) { }

    private bool IsGroup => DataContext is GraphGroupVm;

    /// <summary>Group: only the bottom strip counts (position is container-relative).</summary>
    protected override bool IsSelectableLocation(Point position)
    {
        if (!IsGroup) return base.IsSelectableLocation(position);
        double top = Math.Max(0, ActualHeight - GroupStripHeight);
        return position.X >= 0 && position.X <= ActualWidth && position.Y >= top && position.Y <= ActualHeight;
    }

    /// <summary>Group: the marquee selects a group by its bottom strip.</summary>
    public override bool IsSelectableInArea(Rect area, bool isContained)
    {
        if (!IsGroup) return base.IsSelectableInArea(area, isContained);
        var strip = new Rect(Location.X, Location.Y + Math.Max(0, ActualHeight - GroupStripHeight), ActualWidth, Math.Min(GroupStripHeight, ActualHeight));
        return isContained ? area.Contains(strip) : area.IntersectsWith(strip);
    }
}
