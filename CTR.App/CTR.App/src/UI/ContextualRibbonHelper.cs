// =============================================================================
// CTR.App — Contextual Ribbon Helper (Autodesk.Windows / AdWindows API)
// =============================================================================
// Adds a panel + button to one of Revit's contextual ribbon tabs (the
// "Modify | <category>" tabs that appear only while elements of a given kind
// are selected — e.g. "Modify | Model Groups").
//
// Why this exists: the public Autodesk.Revit.UI surface only lets you add
// panels to the standard tabs and to tabs you create yourself; it has no
// API for the contextual tabs Revit owns. The undocumented but widely-used
// Autodesk.Windows (AdWindows.dll) ribbon API does. Big-name add-ins
// (RevitLookup, pyRevit, etc.) all reach for this same surface.
//
// How the click wiring works: we DON'T re-implement IExternalCommand
// dispatch. Instead, we take an already-registered Revit PushButton (a
// regular ribbon button bound to TCommand via PushButtonData), dig out its
// underlying Autodesk.Windows.RibbonButton via reflection on the private
// m_RibbonItem field, copy its CommandHandler (ICommand) onto a new
// AdWindows button, and add that button to the contextual tab. The shared
// CommandHandler is what makes the contextual button invoke the same
// IExternalCommand as the original button, with the same ExternalCommandData
// Revit builds for normal ribbon clicks. No ExternalEvent plumbing needed.
//
// Contextual-tab lifecycle: Revit creates contextual tabs lazily — usually
// the first time the corresponding element type is selected. If the target
// tab doesn't exist when we register, we hook ComponentManager.ItemInitialized
// and add the panel when the tab shows up, then unsubscribe. If the tab
// already exists, we add immediately.
//
// USAGE — drop this at the end of OnStartup, after the source PushButton
// has been registered on the CT | Revit tab:
//
//     ContextualRibbonHelper.AddCloneToContextualTab(
//         sourceButton: assignOptionButton,
//         contextualTabTitle: "Modify | Model Groups",
//         panelTitle: "CT | Revit",
//         cloneName: "CTR_AssignOption_GroupCtx");
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.UI;
using AdWin = Autodesk.Windows;
using ARUI  = Autodesk.Revit.UI;

namespace CTR.App.UI;

internal static class ContextualRibbonHelper
{
    // Track tabs we're still waiting on so the ItemInitialized handler
    // knows what to do for each (tabTitle → list of pending additions).
    private static readonly Dictionary<string, List<PendingAdd>> _pending =
        new(StringComparer.OrdinalIgnoreCase);
    private static bool _itemInitializedHooked;

    // Panels we created, keyed by the clone's Id, so their visibility can be
    // gated by the current selection AFTER the add. Revit reuses ONE shared
    // "Modify" contextual tab across all selection contexts (it just relabels
    // the Title and swaps the category-specific panel group). A panel we add
    // while that tab is titled "Modify | Model Groups" therefore lingers on
    // the tab for EVERY selection — and even with no document open. So we
    // can't rely on tab identity alone; we hide the panel by default and let
    // the caller toggle it visible only when the relevant element is selected.
    private static readonly Dictionary<string, AdWin.RibbonPanel> _clonePanels =
        new(StringComparer.Ordinal);

    private sealed record PendingAdd(
        ARUI.PushButton                     SourceButton,
        string                              PanelTitle,
        string                              CloneName,
        System.Windows.Input.ICommand?      OverrideHandler,
        Func<bool>?                         InitiallyVisible);

    /// <summary>
    /// Add a clone of <paramref name="sourceButton"/> (a regular Revit
    /// PushButton already living on a CT | Revit tab) to the contextual tab
    /// matched by <paramref name="contextualTabTitle"/>. The clone shares
    /// the source button's command handler, so clicking it runs the same
    /// IExternalCommand. If the contextual tab doesn't exist yet, the add
    /// is deferred until Revit creates it (the first time the user selects
    /// a matching element).
    /// </summary>
    /// <param name="sourceButton">Already-registered Revit PushButton.</param>
    /// <param name="contextualTabTitle">English Title shown in the tab
    /// header — e.g. "Modify | Model Groups". Matching is case-insensitive
    /// against tab Title; falls back to a contains-check for slight
    /// punctuation differences across Revit builds.</param>
    /// <param name="panelTitle">Display title of the panel the button is
    /// added under. Reused if a panel with the same title already exists
    /// on the target tab — idempotent.</param>
    /// <param name="cloneName">Unique AutomationName for the cloned button.
    /// Must not collide with any other Autodesk.Windows ribbon item.</param>
    /// <param name="overrideHandler">Optional ICommand to assign as the
    /// clone's CommandHandler instead of the source button's. Use this when
    /// the source button's CommandHandler is context-locked to its tab (the
    /// case for Revit-wired IExternalCommand handlers) and would render the
    /// clone permanently grayed out. Pass a RaiseExternalEventCommand to
    /// dispatch through an ExternalEvent instead.</param>
    /// <param name="initiallyVisible">Optional predicate evaluated the moment
    /// the panel is created to set its starting visibility. Because the panel
    /// lands on the shared "Modify" contextual tab (see <see cref="_clonePanels"/>),
    /// it defaults to HIDDEN and must be toggled on via <see cref="SetClonePanelVisible"/>.
    /// Pass a closure over the live selection so the panel shows immediately
    /// when it's created during the very first matching selection — otherwise
    /// there'd be a one-selection lag before the SelectionChanged handler
    /// finds a panel to show. Defaults to hidden.</param>
    public static void AddCloneToContextualTab(
        ARUI.PushButton                 sourceButton,
        string                          contextualTabTitle,
        string                          panelTitle,
        string                          cloneName,
        System.Windows.Input.ICommand?  overrideHandler = null,
        Func<bool>?                     initiallyVisible = null)
    {
        if (sourceButton == null) throw new ArgumentNullException(nameof(sourceButton));

        var tab = FindContextualTab(contextualTabTitle);
        if (tab != null)
        {
            AddCloneToTab(tab, sourceButton, panelTitle, cloneName, overrideHandler, initiallyVisible);
            return;
        }

        // Defer until the tab is created.
        if (!_pending.TryGetValue(contextualTabTitle, out var list))
        {
            list = new List<PendingAdd>();
            _pending[contextualTabTitle] = list;
        }
        list.Add(new PendingAdd(sourceButton, panelTitle, cloneName, overrideHandler, initiallyVisible));

        if (!_itemInitializedHooked)
        {
            AdWin.ComponentManager.ItemInitialized += OnComponentItemInitialized;
            _itemInitializedHooked = true;
        }
    }

    /// <summary>
    /// Show or hide the panel that hosts the clone identified by
    /// <paramref name="cloneName"/>. No-op until the panel has actually been
    /// created (the contextual tab may not exist yet). Use this from a
    /// SelectionChanged handler to reveal the clone only when the relevant
    /// element type is selected — the panel otherwise lingers on Revit's
    /// shared Modify tab across every context.
    /// </summary>
    public static void SetClonePanelVisible(string cloneName, bool visible)
    {
        if (_clonePanels.TryGetValue(cloneName, out var panel) && panel != null)
        {
            try { panel.IsVisible = visible; } catch { /* ribbon torn down */ }
        }
    }

    // -------------------------------------------------------------------------
    // Tab lookup
    // -------------------------------------------------------------------------

    private static AdWin.RibbonTab? FindContextualTab(string title)
    {
        var ribbon = AdWin.ComponentManager.Ribbon;
        if (ribbon == null) return null;

        foreach (var tab in ribbon.Tabs)
        {
            if (tab == null) continue;
            if (!IsContextualish(tab)) continue;
            if (TitleMatches(tab, title)) return tab;
        }
        return null;
    }

    /// <summary>
    /// Restricted strictly to tabs carrying IsContextualTab = true. The
    /// earlier "starts with Modify" fallback was unsafe — it matched the
    /// persistent main "Modify" tab (the one that's always shown when
    /// anything is selected), and a panel added there shows on every
    /// selection regardless of element category.
    /// </summary>
    private static bool IsContextualish(AdWin.RibbonTab tab)
    {
        try { return tab.IsContextualTab; }
        catch { return false; }
    }

    /// <summary>
    /// Strict equality after stripping whitespace + pipe characters. Earlier
    /// versions used a Contains-based fuzzy match, but that lets a tab named
    /// just "Modify" win against a wanted title of "Modify | Model Groups"
    /// (because "modify" is a substring of "modifymodelgroups"). That meant
    /// the panel got slapped onto the wrong tab and showed up everywhere.
    /// </summary>
    private static bool TitleMatches(AdWin.RibbonTab tab, string wanted)
    {
        string? title = null;
        try { title = tab.Title; } catch { return false; }
        if (string.IsNullOrEmpty(title)) return false;

        if (string.Equals(title, wanted, StringComparison.OrdinalIgnoreCase))
            return true;

        // Tolerate purely-cosmetic punctuation drift between Revit builds
        // (extra spaces around the pipe, etc.) — but require the normalized
        // forms to be identical, not just substrings of each other.
        return string.Equals(Normalize(title), Normalize(wanted), StringComparison.Ordinal);
    }

    private static string Normalize(string s)
        => new string(s.Where(c => !char.IsWhiteSpace(c) && c != '|').ToArray())
              .ToLowerInvariant();

    // -------------------------------------------------------------------------
    // Deferred add — fires once per item creation
    // -------------------------------------------------------------------------

    private static void OnComponentItemInitialized(object? sender, EventArgs e)
    {
        if (_pending.Count == 0) return;

        // Re-scan every time — the initialized item itself isn't always the
        // tab we want, but it's a cheap signal that ribbon topology changed.
        var resolved = new List<string>();
        foreach (var kvp in _pending)
        {
            var tab = FindContextualTab(kvp.Key);
            if (tab == null) continue;

            foreach (var add in kvp.Value)
            {
                try { AddCloneToTab(tab, add.SourceButton, add.PanelTitle, add.CloneName, add.OverrideHandler, add.InitiallyVisible); }
                catch { /* best effort — if one add fails, keep going */ }
            }
            resolved.Add(kvp.Key);
        }
        foreach (var key in resolved) _pending.Remove(key);

        if (_pending.Count == 0 && _itemInitializedHooked)
        {
            AdWin.ComponentManager.ItemInitialized -= OnComponentItemInitialized;
            _itemInitializedHooked = false;
        }
    }

    // -------------------------------------------------------------------------
    // Panel + button add
    // -------------------------------------------------------------------------

    private static void AddCloneToTab(
        AdWin.RibbonTab                 tab,
        ARUI.PushButton                 sourceButton,
        string                          panelTitle,
        string                          cloneName,
        System.Windows.Input.ICommand?  overrideHandler,
        Func<bool>?                     initiallyVisible)
    {
        // Idempotency: if a button with this cloneName already lives on the
        // tab (e.g. ItemInitialized fired twice for the same tab), bail.
        foreach (var existingPanel in tab.Panels)
        {
            if (existingPanel?.Source?.Items == null) continue;
            foreach (var item in existingPanel.Source.Items)
            {
                if (item is AdWin.RibbonButton btn
                    && string.Equals(btn.Id, cloneName, StringComparison.Ordinal))
                {
                    return;
                }
            }
        }

        var sourceAdwButton = GetUnderlyingAdwButton(sourceButton);
        if (sourceAdwButton == null) return;  // reflection broke — silently no-op

        // Find or create a panel with our title on the target tab.
        var panel = tab.Panels.FirstOrDefault(p =>
            p?.Source != null
            && string.Equals(p.Source.Title, panelTitle, StringComparison.OrdinalIgnoreCase));
        if (panel == null)
        {
            var source = new AdWin.RibbonPanelSource { Title = panelTitle };
            panel = new AdWin.RibbonPanel { Source = source };
            tab.Panels.Add(panel);
        }

        // Hide by default — this panel sits on Revit's shared Modify tab, so
        // if left visible it shows for every selection context (and with no
        // document open). The caller drives it visible only when the relevant
        // element is selected. Evaluate the initial predicate now so the panel
        // shows immediately when it's created during the first matching
        // selection, rather than lagging until the next SelectionChanged.
        try { panel.IsVisible = initiallyVisible?.Invoke() ?? false; } catch { }
        _clonePanels[cloneName] = panel;

        // Clone the visible properties + share the CommandHandler. ICommand
        // is a stateless interface — pointing two buttons at the same handler
        // is fine, both invocations route through the same dispatch path.
        var clone = new AdWin.RibbonButton
        {
            // AutomationName is derived (read-only) — Id + Name drive it.
            Id              = cloneName,
            Name            = cloneName,
            Text            = sourceAdwButton.Text,
            ShowText        = true,
            ShowImage       = true,
            LargeImage      = sourceAdwButton.LargeImage,
            Image           = sourceAdwButton.Image,
            ToolTip         = sourceAdwButton.ToolTip,
            Description     = sourceAdwButton.Description,
            Size            = AdWin.RibbonItemSize.Large,
            Orientation     = System.Windows.Controls.Orientation.Vertical,
            // Prefer overrideHandler when supplied (always-enabled ExternalEvent
            // dispatcher); fall back to source's handler only if the caller
            // didn't pass one. Sharing the source's handler with a clone in a
            // different tab leaves the clone grayed out — Revit's CanExecute
            // does an internal tab-context check that fails.
            CommandHandler  = overrideHandler ?? sourceAdwButton.CommandHandler,
        };

        panel.Source.Items.Add(clone);
    }

    /// <summary>
    /// Reach into the Revit PushButton's private m_RibbonItem field to get
    /// the underlying Autodesk.Windows.RibbonButton. This field name has
    /// been stable across Revit 2018+ but could change in a future release —
    /// if reflection fails, return null and let the caller no-op.
    /// </summary>
    private static AdWin.RibbonButton? GetUnderlyingAdwButton(ARUI.PushButton button)
    {
        try
        {
            var field = typeof(ARUI.RibbonItem).GetField(
                "m_RibbonItem",
                BindingFlags.NonPublic | BindingFlags.Instance);
            return field?.GetValue(button) as AdWin.RibbonButton;
        }
        catch
        {
            return null;
        }
    }
}
