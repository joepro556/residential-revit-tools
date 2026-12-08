// =============================================================================
// CTR.Core — Element / Group Geometry Helpers
// =============================================================================
// Small helpers for reading a Revit element's plan location. Wraps the
// Location.Point vs. LocationCurve-midpoint vs. BoundingBox-fallback dance
// every Container-aware tool needs, so callers don't reinvent it (and pick
// the same fallback as the Python originals). Consolidated 2026-07-29 — this
// logic previously existed in four flavours (here, ContainerPipeline,
// OptionSetOperationHandler, OptionSetsBrowserPane).
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace CTR.Core.Containers;

public static class GroupGeometry
{
    /// <summary>
    /// Best-effort centre point of any element in Revit feet. Prefers
    /// <c>Location.Point</c> (cheap, exact for placed groups / instances),
    /// then a <c>LocationCurve</c> midpoint (walls, pipes), then the centroid
    /// of the view-independent bounding box (Z from the box minimum, matching
    /// the historical group behaviour). Returns null when none is available
    /// or the element throws mid-read.
    /// </summary>
    public static XYZ? GetCenterPoint(Element element)
    {
        try
        {
            switch (element.Location)
            {
                case LocationPoint lp:
                    return lp.Point;
                case LocationCurve lc when lc.Curve != null:
                    return lc.Curve.Evaluate(0.5, true);
            }

            var bbox = element.get_BoundingBox(null);
            if (bbox != null)
            {
                return new XYZ(
                    (bbox.Min.X + bbox.Max.X) / 2.0,
                    (bbox.Min.Y + bbox.Max.Y) / 2.0,
                    bbox.Min.Z);
            }
        }
        catch (Exception)
        {
            // Elements can become inaccessible mid-transaction; treat as
            // "no location" rather than aborting the caller's sweep.
        }
        return null;
    }

    /// <summary>
    /// True for a group that is not itself a member of another group and not
    /// an attached detail group. Only these may be moved or deleted on their
    /// own: a nested group rides with its parent, and moving it AGAIN by the
    /// same translation (the bug behind "face-based families detach when
    /// Solve All runs", 2026-09-21) drags its members off their hosts in the
    /// parent group. Returns false when the group can't be read.
    /// </summary>
    public static bool IsTopLevelGroup(Group group)
    {
        try
        {
            return group.GroupId == ElementId.InvalidElementId
                && group.AttachedParentId == ElementId.InvalidElementId;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Move a set of elements by one translation in a SINGLE MoveElements
    /// call, so Revit carries hosts and their hosted elements together (a
    /// face-hosted fixture in one group whose host wall sits in another group
    /// of the same container is unhosted when the groups move one at a time).
    /// If the set is refused as a whole, each element is retried alone so one
    /// pinned or uneditable element doesn't strand the rest.
    /// Returns the ids that moved; every refused id is reported through
    /// <paramref name="onFailure"/> with Revit's message.
    /// </summary>
    public static List<ElementId> MoveTogether(
        Document doc,
        IReadOnlyList<ElementId> ids,
        XYZ translation,
        Action<ElementId, string> onFailure)
    {
        var moved = new List<ElementId>();
        if (ids.Count == 0) return moved;

        try
        {
            ElementTransformUtils.MoveElements(doc, ids.ToList(), translation);
            moved.AddRange(ids);
            return moved;
        }
        catch
        {
            // Fall through to the per-element retry.
        }

        foreach (var id in ids)
        {
            try
            {
                ElementTransformUtils.MoveElements(doc, new[] { id }, translation);
                moved.Add(id);
            }
            catch (Exception ex)
            {
                onFailure(id, ex.Message);
            }
        }
        return moved;
    }
}
