// =============================================================================
// CTR.App — Ribbon Helper
// =============================================================================
// Idempotent ribbon builders.
//
// Use AddPushButton<T> for plain buttons. Use AddSplitButton or
// AddPulldownButton when you need a group:
//
//   - SplitButton   = visible primary action + dropdown of secondaries.
//                     Click body = primary. Click arrow = dropdown.
//                     Use to bury destructive actions under a safe primary
//                     (e.g. Schema Viewer / Purge Schema).
//
//   - PulldownButton = no primary visible; clicking shows the dropdown.
//                      Use when grouped actions are peers (e.g. multiple
//                      Solver-mode entry points).
//
// Build child buttons with BuildPushButton<T>(...) — same args as
// AddPushButton<T> but it returns the PushButtonData without adding it to
// a panel, so it can be slotted into a SplitButton/PulldownButton instead.
// =============================================================================

using System.Collections.Generic;
using Autodesk.Revit.UI;

namespace CTR.App.UI;

public static class RibbonHelper
{
    // -------------------------------------------------------------------------
    // Tab and panel
    // -------------------------------------------------------------------------

    /// <summary>Get an existing tab or create one. Tolerates other add-ins owning the tab.</summary>
    public static void EnsureTab(UIControlledApplication app, string tabName)
    {
        try
        {
            app.CreateRibbonTab(tabName);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Tab already exists (created by another CT | Revit add-in or pyRevit) — fine.
        }
    }

    /// <summary>Get an existing panel under a tab or create one.</summary>
    public static RibbonPanel EnsurePanel(UIControlledApplication app, string tabName, string panelName)
    {
        foreach (var panel in app.GetRibbonPanels(tabName))
        {
            if (panel.Name == panelName)
                return panel;
        }
        return app.CreateRibbonPanel(tabName, panelName);
    }

    // -------------------------------------------------------------------------
    // PushButtonData factory (for use inside SplitButton / PulldownButton)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Build a PushButtonData bound to <typeparamref name="TCommand"/>. Does
    /// not add to any panel — call this to produce children for
    /// AddSplitButton / AddPulldownButton.
    /// </summary>
    public static PushButtonData BuildPushButton<TCommand>(
        string  name,
        string  text,
        string  iconBase,
        string  toolTip,
        string? longDescription = null)
        where TCommand : class, IExternalCommand
    {
        var (large, small) = RibbonIcons.LoadButtonImages(iconBase);

        return new PushButtonData(
            name:         name,
            text:         text,
            assemblyName: typeof(TCommand).Assembly.Location,
            className:    typeof(TCommand).FullName!)
        {
            ToolTip         = toolTip,
            LongDescription = longDescription,
            LargeImage      = large,
            Image           = small
        };
    }

    // -------------------------------------------------------------------------
    // Top-level button kinds
    // -------------------------------------------------------------------------

    /// <summary>
    /// Add a push button bound to <typeparamref name="TCommand"/>. Idempotent —
    /// returns the existing button if one with the same Name is already present.
    /// </summary>
    public static PushButton AddPushButton<TCommand>(
        RibbonPanel panel,
        string      name,
        string      text,
        string      iconBase,
        string      toolTip,
        string?     longDescription = null)
        where TCommand : class, IExternalCommand
    {
        if (TryFindExisting<PushButton>(panel, name, out var existing))
            return existing;

        return (PushButton)panel.AddItem(
            BuildPushButton<TCommand>(name, text, iconBase, toolTip, longDescription));
    }

    /// <summary>
    /// Add a split button. <paramref name="primary"/> is shown on the body;
    /// every entry in <paramref name="others"/> is added below it in the
    /// dropdown (in order). Idempotent.
    /// </summary>
    public static SplitButton AddSplitButton(
        RibbonPanel             panel,
        string                  name,
        string                  text,
        PushButtonData          primary,
        IEnumerable<PushButtonData>? others = null)
    {
        if (TryFindExisting<SplitButton>(panel, name, out var existing))
            return existing;

        var split = (SplitButton)panel.AddItem(new SplitButtonData(name, text));
        split.AddPushButton(primary);
        if (others != null)
        {
            foreach (var data in others)
                split.AddPushButton(data);
        }
        return split;
    }

    /// <summary>
    /// Build a ToggleButtonData bound to <typeparamref name="TCommand"/>, for
    /// use as a child of a RadioButtonGroup (see AddRadioToggleGroup).
    /// </summary>
    public static ToggleButtonData BuildToggleButtonData<TCommand>(
        string  name,
        string  text,
        string  iconBase,
        string  toolTip,
        string? longDescription = null)
        where TCommand : class, IExternalCommand
    {
        var (large, small) = RibbonIcons.LoadButtonImages(iconBase);
        return new ToggleButtonData(
            name:         name,
            text:         text,
            assemblyName: typeof(TCommand).Assembly.Location,
            className:    typeof(TCommand).FullName!)
        {
            ToolTip         = toolTip,
            LongDescription = longDescription,
            LargeImage      = large,
            Image           = small,
        };
    }

    /// <summary>
    /// Add a RadioButtonGroup containing one or more visible ToggleButtons
    /// plus a hidden "off-state sink". A RadioButtonGroup enforces "exactly
    /// one selected", so it can't render an all-unselected state — the
    /// hidden sink IS the unselected state. Caller drives Group.Current:
    /// assign a visible toggle for its pressed state, or the off-sink to
    /// clear all highlights. (See OnDockableFrameVisibilityChanged in
    /// CtrApplication.)
    ///
    /// With multiple visible toggles the group reads as a mutually-exclusive
    /// selector — used for the Content Browser's Families/Templates tabs.
    /// Idempotent: an existing group + same-named children are reused.
    ///
    /// Returns (group, visibleToggles in arg order, offToggle).
    /// </summary>
    public static (RadioButtonGroup Group, IReadOnlyList<ToggleButton> Toggles, ToggleButton OffToggle)
        AddRadioToggleGroup(
            RibbonPanel panel,
            string      groupName,
            params ToggleButtonData[] visibleToggles)
    {
        if (visibleToggles.Length == 0)
            throw new System.ArgumentException("At least one visible toggle is required.", nameof(visibleToggles));

        RadioButtonGroup group;
        if (TryFindExisting<RadioButtonGroup>(panel, groupName, out var existingGroup))
            group = existingGroup;
        else
            group = (RadioButtonGroup)panel.AddItem(new RadioButtonGroupData(groupName));

        var byName = new Dictionary<string, ToggleButton>();
        foreach (var t in group.GetItems())
            byName[t.Name] = t;

        var toggles = new List<ToggleButton>(visibleToggles.Length);
        foreach (var data in visibleToggles)
        {
            toggles.Add(byName.TryGetValue(data.Name, out var existing)
                ? existing
                : group.AddItem(data));
        }

        // Hidden off-sink. Revit's ToggleButtonData ctor rejects null/empty/
        // whitespace text and needs a valid command class — borrow the first
        // visible toggle's binding (the sink is Visible=false, never clicked).
        string offName = groupName + "_Off";
        ToggleButton offToggle;
        if (byName.TryGetValue(offName, out var existingOff))
        {
            offToggle = existingOff;
        }
        else
        {
            var first = visibleToggles[0];
            var offData = new ToggleButtonData(
                name:         offName,
                text:         "(Off)",
                assemblyName: first.AssemblyName,
                className:    first.ClassName);
            offToggle = group.AddItem(offData);
            try { offToggle.Visible = false; } catch { /* best effort */ }
        }

        return (group, toggles, offToggle);
    }

    /// <summary>
    /// Add a vertical stack of 2 or 3 small buttons (16-px icons + text to
    /// the right of each icon, à la Revit's OOTB "Cope / Cut / Join" stack).
    /// Revit picks the small Image (not LargeImage) automatically when an item
    /// lives inside a stack, so PushButtonData built with BuildPushButton{T}
    /// works without modification.
    ///
    /// Idempotent: if any of the inner buttons' names already exist on the
    /// panel, the call is skipped (returns the existing matching buttons).
    /// </summary>
    public static IList<RibbonItem> AddStackedItems(
        RibbonPanel       panel,
        RibbonItemData    a,
        RibbonItemData    b,
        RibbonItemData?   c = null)
    {
        // Check whether the stack is already on the panel — match by the names
        // of the inner buttons. Revit doesn't surface stacks as a group element
        // so we look up each inner item independently.
        var existing = new List<RibbonItem>();
        if (TryFindExistingByName(panel, a.Name, out var ea)) existing.Add(ea);
        if (TryFindExistingByName(panel, b.Name, out var eb)) existing.Add(eb);
        if (c != null && TryFindExistingByName(panel, c.Name, out var ec)) existing.Add(ec);
        if (existing.Count > 0)
            return existing;

        return c == null
            ? panel.AddStackedItems(a, b)
            : panel.AddStackedItems(a, b, c);
    }

    /// <summary>
    /// Add a pulldown button: a fixed face (own icon + text, no primary
    /// command) whose click opens the dropdown of <paramref name="children"/>
    /// in order. Restored 2026-09-11 for the Interop panel's Export group.
    /// Idempotent.
    /// </summary>
    public static PulldownButton AddPulldownButton(
        RibbonPanel                  panel,
        string                       name,
        string                       text,
        string                       iconBase,
        string                       toolTip,
        IEnumerable<PushButtonData>  children,
        string?                      longDescription = null)
    {
        if (TryFindExisting<PulldownButton>(panel, name, out var existing))
            return existing;

        var (large, small) = RibbonIcons.LoadButtonImages(iconBase);
        var data = new PulldownButtonData(name, text)
        {
            ToolTip         = toolTip,
            LongDescription = longDescription,
            LargeImage      = large,
            Image           = small
        };

        var pulldown = (PulldownButton)panel.AddItem(data);
        foreach (var child in children)
            pulldown.AddPushButton(child);
        return pulldown;
    }

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    private static bool TryFindExisting<TItem>(RibbonPanel panel, string name, out TItem hit)
        where TItem : RibbonItem
    {
        foreach (RibbonItem item in panel.GetItems())
        {
            if (item.Name == name && item is TItem typed)
            {
                hit = typed;
                return true;
            }
        }
        hit = null!;
        return false;
    }

    /// <summary>Name-only lookup — used by AddStackedItems where the inner
    /// items can be any RibbonItem subclass.</summary>
    private static bool TryFindExistingByName(RibbonPanel panel, string name, out RibbonItem hit)
    {
        foreach (RibbonItem item in panel.GetItems())
        {
            if (item.Name == name)
            {
                hit = item;
                return true;
            }
        }
        hit = null!;
        return false;
    }
}
