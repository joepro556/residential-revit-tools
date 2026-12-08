// =============================================================================
// CTR.App — Group Selection Helper
// =============================================================================
// Shared plumbing for the container-assignment commands (AssignOption /
// AssignAll): resolve the current Revit selection to exactly one Group, and
// find the container a group currently sits in (with the Core fallback).
// Extracted 2026-07-29 from byte-identical private copies in
// AssignAllCommand and AssignOptionCommand.
// =============================================================================

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.Core.Containers;
using CTR.Core.Schema;

namespace CTR.App.Commands;

internal static class GroupSelectionHelper
{
    /// <summary>
    /// Resolve the active selection to exactly one Group. Returns null with a
    /// caller-supplied user-facing message when the selection is empty,
    /// multiple, or not a group.
    /// </summary>
    public static Group? ResolveSelectedGroup(
        UIDocument uiDoc, Document doc,
        string noSelectionMsg, string notAGroupMsg,
        out string? error)
    {
        var ids = uiDoc.Selection.GetElementIds();
        if (ids.Count == 0)
        {
            error = noSelectionMsg;
            return null;
        }

        if (ids.Count > 1)
        {
            error = "Please select exactly one group.";
            return null;
        }

        var elem = doc.GetElement(ids.First());
        if (elem is not Group group)
        {
            error = notAGroupMsg;
            return null;
        }

        error = null;
        return group;
    }

    /// <summary>
    /// Find the container whose footprint contains <paramref name="center"/>.
    /// Falls back to the Core container when the point is outside every
    /// footprint (mirrors the Python behaviour: assume the user is working on
    /// the master in Core). Returns (null, null) only when there is no Core
    /// container either.
    /// </summary>
    public static (string? Code, ContainerData? Container) FindSourceContainer(
        IReadOnlyDictionary<string, ContainerData> containers, XYZ center)
    {
        var (code, container) = ContainerLookup.FindByPoint(containers, center.X, center.Y);
        if (container != null) return (code, container);

        if (containers.TryGetValue(ContainerNames.CoreCode, out var core))
            return (ContainerNames.CoreCode, core);

        return (null, null);
    }
}
