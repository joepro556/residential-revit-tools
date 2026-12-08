// =============================================================================
// CTR Logic Graph — SPA App Controller (Phase 1 stub)
// =============================================================================
// Drives tab activation in the single-page shell (index.html). Each tab's
// content lives in a <section data-tab="..."> inside #app; only the active
// section is visible.
//
// Later phases will:
//   - Lazy-init each tab's JS on first activation
//   - Expose the active tab's public API to window so inline onclick="..."
//     handlers in the migrated tab content resolve correctly
//   - Read the initial tab from URL fragment (#tab=graph) sent by the C# host
//
// For Phase 1 this just toggles section visibility and tab-button active state.
// =============================================================================

'use strict';

window.App = (function() {
    var activeTab = null;
    // Remember which tabs we've initialized once. Lazy init avoids paying the
    // cost of every tab's setup until the user actually switches to it.
    var initialized = Object.create(null);

    // Report to the WPF host (no-op on the standalone website). The host's
    // native tab strip replaced the HTML tab bar inside Revit (2026-09-02),
    // so it needs the active tab (highlight sync) and dirty state (badges).
    function postToHost(msg) {
        try {
            if (window.chrome && window.chrome.webview
                && typeof window.chrome.webview.postMessage === 'function') {
                window.chrome.webview.postMessage(JSON.stringify(msg));
            }
        } catch (e) { /* never break the page over host reporting */ }
    }

    // -------------------------------------------------------------------
    // Dirty-state badges per tab. Subscribes to CTRCache's
    // 'ctr-dirty-change' event; also runs once on init to pick up
    // pre-existing localStorage state.
    // -------------------------------------------------------------------
    function applyDirtyState(state) {
        if (!state) return;
        // HTML badges (standalone website's tab bar; none exist inside Revit)
        var badges = document.querySelectorAll('.dirty-badge[data-dirty-for]');
        for (var i = 0; i < badges.length; i++) {
            var b = badges[i];
            var section = b.dataset.dirtyFor;
            b.hidden = !state[section];
        }
        // WPF badges (Revit host's native tab strip)
        postToHost({ type: 'dirtyState', state: state });
    }

    function refreshDirtyBadges() {
        if (typeof CTRCache !== 'undefined' && CTRCache.getDirtyState) {
            applyDirtyState(CTRCache.getDirtyState());
        }
    }

    // Save-bar status text + Save button disabled state, reflecting the
    // active tab's dirty state. Fires from the same 'ctr-dirty-change'
    // event that drives the per-tab badges.
    function applySaveBarStatus(state) {
        if (!state || !activeTab) return;
        var statusEl = document.getElementById('shell-save-status');
        var saveBtn  = document.getElementById('shell-btn-save');
        var dirty = !!state[activeTab];

        if (statusEl) statusEl.textContent = dirty ? 'Unsaved changes' : 'No unsaved changes';
        if (saveBtn)  saveBtn.disabled = !dirty;
    }

    function refreshSaveBarStatus() {
        if (typeof CTRCache !== 'undefined' && CTRCache.getDirtyState) {
            applySaveBarStatus(CTRCache.getDirtyState());
        }
    }

    // -------------------------------------------------------------------
    // Connection chip + popover. C# host calls App.setConnectionInfo({...})
    // on startup; standalone preview leaves the default 'Disconnected'.
    // -------------------------------------------------------------------
    function setConnectionInfo(info) {
        info = info || {};
        var status = info.status || (info.connected ? 'connected' : 'disconnected');
        var label = info.label
            || (status === 'connected' ? (info.project || 'Connected') : 'Disconnected');

        var dot = document.getElementById('connection-chip-dot');
        var lbl = document.getElementById('connection-chip-label');
        if (dot) dot.className = 'connection-dot ' + status;
        if (lbl) lbl.textContent = label;

        var setText = function(id, val) {
            var el = document.getElementById(id);
            if (el) el.textContent = val || '—';
        };
        setText('info-mode',    info.mode || (status === 'connected' ? 'Revit (WebView2)' : 'Standalone'));
        setText('info-project', info.project);
        setText('info-revit',   info.revitVersion);
        setText('info-status',  status.charAt(0).toUpperCase() + status.slice(1));
    }

    function toggleConnectionInfo(ev) {
        var popover = document.getElementById('connection-info-popover');
        if (!popover) return;
        var willShow = popover.hidden;
        popover.hidden = !willShow;
        if (willShow && ev) {
            // Stop the click from bubbling to the body listener that auto-closes.
            ev.stopPropagation();
        }
    }

    function activateTab(name) {
        if (activeTab === name) return;

        // Flush the outgoing tab's in-memory state to localStorage so the
        // incoming tab can read fresh data. (In standalone HTMLs this happens
        // automatically on page unload; in SPA mode we trigger it explicitly.)
        if (activeTab && typeof CTRCache !== 'undefined' && CTRCache.runTabSave) {
            CTRCache.runTabSave(activeTab);
        }

        // Hide all tab sections; reveal the target.
        var sections = document.querySelectorAll('.tab-content');
        for (var i = 0; i < sections.length; i++) {
            var s = sections[i];
            s.hidden = (s.dataset.tab !== name);
        }

        // Update tab button active state.
        var buttons = document.querySelectorAll('.tab-button[data-target-tab]');
        for (var j = 0; j < buttons.length; j++) {
            var b = buttons[j];
            b.classList.toggle('active', b.dataset.targetTab === name);
        }

        activeTab = name;
        // Persist last-active so reopen returns to the same tab.
        try { localStorage.setItem('ctr-active-tab', name); } catch (e) {}

        // Keep the WPF host's native tab strip in sync.
        postToHost({ type: 'activeTab', tab: name });

        applySaveBarVisibility();
        refreshSaveBarStatus();

        // Tab activation. Each tab JS exposes Tabs.{TabName} = { init, onActivate }.
        // init runs once (first activation); onActivate runs every time (refreshes
        // in-memory state from localStorage so changes from sibling tabs are visible).
        // 'actions' is gone (native WPF window since 2026-09-01)
        var tabKey = ({
            graph: 'Graph',
            tree: 'Tree',
            database: 'Database'
        })[name];
        var tabMod = tabKey && window.Tabs && window.Tabs[tabKey];

        try {
            if (!initialized[name]) {
                initialized[name] = true;
                if (tabMod && typeof tabMod.init === 'function') tabMod.init();
            } else if (tabMod && typeof tabMod.onActivate === 'function') {
                tabMod.onActivate();
            }
        } catch (e) {
            console.error('[App] Tab activation failed for ' + name + ':', e);
        }
    }

    // -------------------------------------------------------------------
    // Shell save-bar — hidden on Database Manager (which has its own
    // per-table save UX). Tab-specific extras render only for matching tabs.
    // Reload/Save delegate to the active tab's registered handlers.
    // -------------------------------------------------------------------
    var saveHandlers = Object.create(null);

    function registerSaveHandlers(tab, handlers) {
        saveHandlers[tab] = handlers || {};
    }

    function tabReload() {
        var h = saveHandlers[activeTab] || {};
        if (typeof h.reload === 'function') return h.reload();
        // Phase 2 fallback: try global function by convention.
        if (typeof loadFromModel === 'function') return loadFromModel();
        if (typeof reloadFromModel === 'function') return reloadFromModel();
    }

    function tabSave() {
        var h = saveHandlers[activeTab] || {};
        if (typeof h.save === 'function') return h.save();
        if (typeof saveToModel === 'function') return saveToModel();
        if (typeof CTRCache !== 'undefined' && CTRCache.saveToModel) {
            return CTRCache.saveToModel();
        }
    }

    function applySaveBarVisibility() {
        var bar = document.getElementById('shell-save-bar');
        if (!bar) return;
        bar.hidden = (activeTab === 'database');
        // Toggle tab-specific extras visibility (data-show-for="tab1,tab2,...")
        var extras = document.querySelectorAll('#shell-save-bar [data-show-for]');
        for (var i = 0; i < extras.length; i++) {
            var el = extras[i];
            // Preserve hidden state from per-button JS (e.g. Clear Graph
            // toggles itself via inline style.display); only flip our own.
            var tabs = el.dataset.showFor.split(',');
            var show = tabs.indexOf(activeTab) !== -1;
            el.hidden = !show;
        }
    }

    function getActiveTab() {
        return activeTab;
    }

    // Parse initial tab from URL fragment (#tab=graph) or fall back to
    // last-active tab in localStorage, else default to 'graph'.
    function resolveInitialTab() {
        var VALID = ['graph', 'tree', 'database'];

        var hash = (window.location.hash || '').replace(/^#/, '');
        var match = hash.match(/(?:^|&)tab=([a-z]+)/);
        if (match && VALID.indexOf(match[1]) !== -1) return match[1];

        try {
            // A stale 'actions' from before the WPF port falls through to graph.
            var saved = localStorage.getItem('ctr-active-tab');
            if (saved && VALID.indexOf(saved) !== -1) return saved;
        } catch (e) {}

        return 'graph';
    }

    // Hoist modals that originally lived inside their tab section but need to
    // remain interactive when other tabs are active (e.g., the Help modal is
    // reachable from the global '?' icon in the shell). [hidden] on the
    // parent section sets display:none on all descendants, so a section-nested
    // modal can't render while its tab is inactive.
    function relocateGlobalModals() {
        var helpModal = document.getElementById('help-modal');
        if (helpModal && helpModal.parentElement !== document.body) {
            document.body.appendChild(helpModal);
        }
    }

    // Help modal fallbacks (the Graph Visualizer's inline script defines its
    // own versions in WebView2 mode; these are the Phase 2/standalone fallback).
    if (typeof window.showHelpModal !== 'function') {
        window.showHelpModal = function() {
            var modal = document.getElementById('help-modal');
            if (modal) modal.classList.remove('hidden');
        };
    }
    if (typeof window.closeHelpModal !== 'function') {
        window.closeHelpModal = function() {
            var modal = document.getElementById('help-modal');
            if (modal) modal.classList.add('hidden');
        };
    }

    document.addEventListener('DOMContentLoaded', function() {
        relocateGlobalModals();
        activateTab(resolveInitialTab());

        // Reflect any pre-existing dirty state, then subscribe for updates.
        refreshDirtyBadges();
        refreshSaveBarStatus();
        window.addEventListener('ctr-dirty-change', function(ev) {
            applyDirtyState(ev.detail);
            applySaveBarStatus(ev.detail);
        });

        // Click anywhere outside the connection-info popover closes it.
        document.addEventListener('click', function(ev) {
            var popover = document.getElementById('connection-info-popover');
            var chip = document.getElementById('connection-chip');
            if (!popover || popover.hidden) return;
            if (chip && chip.contains(ev.target)) return;
            if (popover.contains(ev.target)) return;
            popover.hidden = true;
        });

        // Reveal the app, hide the loading screen.
        if (typeof hideLoadingScreen === 'function') hideLoadingScreen();
    });

    return {
        activateTab: activateTab,
        getActiveTab: getActiveTab,
        setConnectionInfo: setConnectionInfo,
        toggleConnectionInfo: toggleConnectionInfo,
        refreshDirtyBadges: refreshDirtyBadges,
        registerSaveHandlers: registerSaveHandlers,
        tabReload: tabReload,
        tabSave: tabSave
    };
})();
