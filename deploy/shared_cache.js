// =============================================================================
// CTR Shared Cache — Cross-Tab Dirty Tracking & Universal Save
// =============================================================================
// Included by ALL tabs (Graph Visualizer, Logic Tree, DB Manager).
// Provides:
//   1. Dirty-state tracking per section (graph, database, tree)
//   2. A universal save function any tab can trigger
//   3. Global hooks for C# close-check handshake (checkDirtyState / saveAllDirty)
//
// Data flow:
//   - All tabs share `ctr_graph_data_v5` in localStorage (same WebView2 origin)
//   - Each tab marks its section dirty on edit via CTRCache.markDirty(section)
//   - On model save, CTRCache.markClean(section) clears the flag
//   - On window close, C# calls checkDirtyState() → returns JSON dirty map
//   - If dirty, C# shows WPF dialog → user picks Save/Discard/Cancel
//   - Save: C# calls saveAllDirty() → JS builds registry + sends saveToModel
//
// ACTIONS OWNERSHIP (2026-09-01): the Action Builder is a native WPF window
// now and the MODEL owns the Actions section — C#'s ExecuteSave replaces
// whatever Actions this page sends with the model's stored copy. The blob's
// data.Actions here is only a read-only MIRROR for badges/status
// (getActionCounts / getValueStatus), refreshed on model load and via
// window.refreshActionsMirror() after the WPF window saves. Logic Tree
// rename/delete propagation queues ops (queuePendingActionOp) that ride the
// next saveToModel message and are applied to the model-owned Actions in C#.
// =============================================================================

var CTRCache = (function() {
    'use strict';

    var CACHE_KEY = 'ctr_dirty_state';
    var DATA_KEY  = 'ctr_graph_data_v5';

    // Valid section names ('actions' retired 2026-09-01 — native WPF window;
    // stray markDirty('actions') calls fall through the indexOf guard as no-ops)
    var SECTIONS = ['graph', 'database', 'tree'];

    // -------------------------------------------------------------------------
    // Categories — project-scoped trade-prefix catalogue.
    //
    // Stored under data.categories in the localStorage blob and round-tripped
    // through the saved registry as `Categories: [...]`. When the project
    // hasn't customised the list (empty/missing), callers see DEFAULT_CATEGORIES.
    //
    // ZonePositionDx/Dy are direction multipliers from the Core (Y is north),
    // matching CTR.Core.Layout.LayoutConstants.ZonePositions. "Other" is
    // always present and non-removable — it's the catch-all when a category
    // gets deleted but Options still reference it.
    // -------------------------------------------------------------------------
    var DEFAULT_CATEGORIES = [
        { Code: 'STR',   DisplayName: 'Structural',   ZonePositionDx:  0, ZonePositionDy:  1 },
        { Code: 'CAB',   DisplayName: 'Cabinetry',    ZonePositionDx:  1, ZonePositionDy:  1 },
        { Code: 'PLB',   DisplayName: 'Plumbing',     ZonePositionDx:  1, ZonePositionDy:  0 },
        { Code: 'ELC',   DisplayName: 'Electrical',   ZonePositionDx:  1, ZonePositionDy: -1 },
        { Code: 'HVC',   DisplayName: 'HVAC',         ZonePositionDx:  0, ZonePositionDy: -1 },
        { Code: 'LVT',   DisplayName: 'Low Voltage',  ZonePositionDx: -1, ZonePositionDy: -1 },
        { Code: 'WIN',   DisplayName: 'Windows',      ZonePositionDx: -1, ZonePositionDy:  0 },
        { Code: 'EXT',   DisplayName: 'Exterior',     ZonePositionDx: -1, ZonePositionDy:  1 },
        { Code: 'Other', DisplayName: 'Other',        ZonePositionDx:  0, ZonePositionDy:  2 }
    ];

    function _cloneCategories(arr) {
        var out = [];
        for (var i = 0; i < (arr || []).length; i++) {
            var c = arr[i] || {};
            out.push({
                Code:           String(c.Code || '').trim(),
                DisplayName:    String(c.DisplayName || c.Code || '').trim(),
                ZonePositionDx: (typeof c.ZonePositionDx === 'number') ? c.ZonePositionDx : 0,
                ZonePositionDy: (typeof c.ZonePositionDy === 'number') ? c.ZonePositionDy : 0
            });
        }
        return out;
    }

    function _ensureOther(arr) {
        for (var i = 0; i < arr.length; i++) {
            if ((arr[i].Code || '').toLowerCase() === 'other') return arr;
        }
        // Append the default Other entry so the catch-all is always present.
        for (var d = 0; d < DEFAULT_CATEGORIES.length; d++) {
            if (DEFAULT_CATEGORIES[d].Code === 'Other') {
                arr.push(_cloneCategories([DEFAULT_CATEGORIES[d]])[0]);
                break;
            }
        }
        return arr;
    }

    // -------------------------------------------------------------------------
    // Locations — project-wide names for the four Container Location
    // directions. The CODES (F/R/G/I) are fixed — the C# layout engine reads
    // them — only the display names are editable; the node spinner shows the
    // first character of the name. Round-tripped through the saved registry
    // as `Locations: [...]` only when customised.
    // -------------------------------------------------------------------------
    var DEFAULT_LOCATIONS = [
        { Code: 'F', DisplayName: 'Front' },
        { Code: 'R', DisplayName: 'Rear' },
        { Code: 'G', DisplayName: 'Garage' },
        { Code: 'I', DisplayName: 'Interior' }
    ];

    /** Always the four fixed codes in canonical order; a missing/blank name
     *  falls back to the default for that code. */
    function _cloneLocations(arr) {
        var byCode = {};
        for (var i = 0; i < (arr || []).length; i++) {
            var l = arr[i] || {};
            var code = String(l.Code || '').trim().toUpperCase();
            var name = String(l.DisplayName || '').trim();
            if (code && name) byCode[code] = name;
        }
        var out = [];
        for (var d = 0; d < DEFAULT_LOCATIONS.length; d++) {
            var def = DEFAULT_LOCATIONS[d];
            out.push({ Code: def.Code, DisplayName: byCode[def.Code] || def.DisplayName });
        }
        return out;
    }

    function _locationsAreDefault(arr) {
        for (var i = 0; i < DEFAULT_LOCATIONS.length; i++) {
            if (!arr[i] || arr[i].DisplayName !== DEFAULT_LOCATIONS[i].DisplayName) return false;
        }
        return true;
    }

    // -------------------------------------------------------------------------
    // Internal helpers
    // -------------------------------------------------------------------------

    function _loadState() {
        try {
            var raw = localStorage.getItem(CACHE_KEY);
            if (raw) return JSON.parse(raw);
        } catch (e) { /* ignore */ }
        return { graph: false, database: false, tree: false };
    }

    function _saveState(state) {
        try {
            localStorage.setItem(CACHE_KEY, JSON.stringify(state));
        } catch (e) { /* ignore */ }
    }

    // Notify subscribers (typically the SPA shell) that dirty state changed.
    // Listeners subscribe via window.addEventListener('ctr-dirty-change', fn).
    function _fireDirtyChange(state) {
        try {
            var ev = new CustomEvent('ctr-dirty-change', { detail: state });
            window.dispatchEvent(ev);
        } catch (e) { /* ignore — older browsers without CustomEvent */ }
    }

    // -------------------------------------------------------------------------
    // Internal: normalize values array
    // -------------------------------------------------------------------------
    function _normalizeValues(values) {
        if (!values) return [];
        return values.map(function(v) {
            if (typeof v === 'string') return { name: v, outputPorts: 1 };
            return { name: v.name || v, outputPorts: v.outputPorts || 1 };
        });
    }

    // -------------------------------------------------------------------------
    // Internal: build registry from raw nodes/connections in localStorage
    // Mirrors the Graph Visualizer's exportToRegistry() but works without
    // the graph editor's in-memory state or _loadedOptionValues.
    // -------------------------------------------------------------------------
    function _buildRegistryFromLocalStorage() {
        try {
            var raw = localStorage.getItem(DATA_KEY);
            if (!raw) return null;
            var data = JSON.parse(raw);

            // If data already has Options/SubOptions keys, it's already a registry
            if (data.Options || data.SubOptions) return data;

            // Raw format: { nodes, connections, groups, ... }
            var rawNodes = data.nodes || [];
            var rawConns = data.connections || [];
            var rawGroups = data.groups || [];
            if (rawNodes.length === 0) return null;

            var registry = {
                Options: {},
                SubOptions: {},
                Groups: {},
                GraphLayout: {
                    nodes: rawNodes.map(function(n) { var c = {}; for (var k in n) c[k] = n[k]; return c; }),
                    groups: rawGroups.map(function(g) { var c = {}; for (var k in g) c[k] = g[k]; return c; }),
                    connections: rawConns.map(function(c) { var o = {}; for (var k in c) o[k] = c[k]; return o; }),
                    nodeIdCounter: data.nodeIdCounter || rawNodes.length + 1,
                    groupIdCounter: data.groupIdCounter || rawGroups.length + 1,
                    connectionIdCounter: data.connectionIdCounter || rawConns.length + 1
                }
            };

            // Helper: find a node by id
            function findNode(id) {
                for (var i = 0; i < rawNodes.length; i++) {
                    if (rawNodes[i].id === id) return rawNodes[i];
                }
                return null;
            }

            // Helper: find parent value string for a dependent connection target
            function findParentValue(nodeId, valueIndex) {
                for (var i = 0; i < rawConns.length; i++) {
                    var c = rawConns[i];
                    if (c.type !== 'dependent') continue;
                    if (c.to.nodeId !== nodeId) continue;
                    if (c.to.valueIndex !== valueIndex && c.to.valueIndex !== 'node') continue;
                    var src = findNode(c.from.nodeId);
                    if (!src) continue;
                    var vals = _normalizeValues(src.values);
                    var pvName = vals[c.from.valueIndex] ? vals[c.from.valueIndex].name : null;
                    if (pvName) return src.code + ':' + pvName;
                }
                return null;
            }

            // Helper: find ALL parent values for a node (multi-parent SubOptions)
            function findAllParentValues(nodeId) {
                var parents = [];
                for (var i = 0; i < rawConns.length; i++) {
                    var c = rawConns[i];
                    if (c.type !== 'dependent' || c.to.nodeId !== nodeId) continue;
                    var src = findNode(c.from.nodeId);
                    if (!src) continue;
                    var vals = _normalizeValues(src.values);
                    var pvName = vals[c.from.valueIndex] ? vals[c.from.valueIndex].name : null;
                    if (pvName) {
                        var pv = src.code + ':' + pvName;
                        if (parents.indexOf(pv) === -1) parents.push(pv);
                    }
                }
                return parents;
            }

            // Helper: build ancestor chain and depth for a value
            function buildAncestorChain(nodeId, valueIndex) {
                var chain = [];
                var visited = {};
                var curNodeId = nodeId;
                var curValueIndex = valueIndex;

                while (true) {
                    var key = curNodeId + ':' + curValueIndex;
                    if (visited[key]) return { chain: [], depth: 0 };
                    visited[key] = true;
                    if (chain.length >= 50) return { chain: [], depth: 0 };

                    var depConn = null;
                    for (var i = 0; i < rawConns.length; i++) {
                        var c = rawConns[i];
                        if (c.type === 'dependent' && c.to.nodeId === curNodeId &&
                            (c.to.valueIndex === curValueIndex || c.to.valueIndex === 'node')) {
                            depConn = c;
                            break;
                        }
                    }
                    if (!depConn) break;

                    var src = findNode(depConn.from.nodeId);
                    if (!src || (src.type !== 'option' && src.type !== 'suboption')) break;
                    if (depConn.from.valueIndex === undefined) break;

                    var vals = _normalizeValues(src.values);
                    var pvName = vals[depConn.from.valueIndex] ? vals[depConn.from.valueIndex].name : null;
                    if (!pvName) break;

                    chain.push(src.code + ':' + pvName);
                    curNodeId = depConn.from.nodeId;
                    curValueIndex = depConn.from.valueIndex;
                }
                return { chain: chain, depth: chain.length };
            }

            // Helper: check if a value has a dependent incoming connection
            function isValueDependent(nodeId, valueIndex) {
                for (var i = 0; i < rawConns.length; i++) {
                    var c = rawConns[i];
                    if (c.type === 'dependent' && c.to.nodeId === nodeId) {
                        if (c.to.valueIndex === valueIndex || c.to.valueIndex === 'node' || c.to.valueIndex === undefined) {
                            return true;
                        }
                    }
                }
                return false;
            }

            // Process option nodes
            for (var ni = 0; ni < rawNodes.length; ni++) {
                var node = rawNodes[ni];
                if (node.type !== 'option') continue;

                var optionValues = {};
                var values = _normalizeValues(node.values);

                for (var vi = 0; vi < values.length; vi++) {
                    var val = values[vi];
                    var dep = isValueDependent(node.id, vi);
                    var parentValue = dep ? findParentValue(node.id, vi) : null;
                    var ancestorInfo = dep ? buildAncestorChain(node.id, vi) : { chain: [], depth: 0 };

                    optionValues[val.name] = {
                        Dependent: dep,
                        ParentValue: parentValue,
                        AncestorChain: ancestorInfo.chain,
                        Depth: ancestorInfo.depth,
                        OutputPorts: val.outputPorts || 1
                    };
                }

                registry.Options[node.code] = {
                    Description: node.description || '',
                    Required: node.required || false,
                    Category: node.category || '',
                    OptionValues: optionValues
                };
            }

            // Process suboption nodes
            for (var si = 0; si < rawNodes.length; si++) {
                var subNode = rawNodes[si];
                if (subNode.type !== 'suboption') continue;

                var subValues = {};
                var svals = _normalizeValues(subNode.values);
                var allParentValues = findAllParentValues(subNode.id);

                for (var svi = 0; svi < svals.length; svi++) {
                    var sv = svals[svi];
                    var sDep = isValueDependent(subNode.id, svi);
                    var sParentValue = sDep ? findParentValue(subNode.id, svi) : null;
                    var sAncestorInfo = sDep ? buildAncestorChain(subNode.id, svi) : { chain: [], depth: 0 };

                    subValues[sv.name] = {
                        Dependent: sDep,
                        ParentValue: sParentValue,
                        ParentValues: allParentValues.length > 0 ? allParentValues : (sParentValue ? [sParentValue] : []),
                        AncestorChain: sAncestorInfo.chain,
                        Depth: sAncestorInfo.depth,
                        OutputPorts: sv.outputPorts || 1
                    };
                }

                // Find parent option codes
                var parentOptions = [];
                for (var pi = 0; pi < rawConns.length; pi++) {
                    var pc = rawConns[pi];
                    if (pc.type === 'dependent' && pc.to.nodeId === subNode.id) {
                        var pNode = findNode(pc.from.nodeId);
                        if (pNode && parentOptions.indexOf(pNode.code) === -1) {
                            parentOptions.push(pNode.code);
                        }
                    }
                }

                registry.SubOptions[subNode.code] = {
                    Description: subNode.description || '',
                    Category: subNode.category || '',
                    ParentOption: parentOptions.length > 0 ? parentOptions[0] : null,
                    ParentOptions: parentOptions.length > 1 ? parentOptions : undefined,
                    Universal: subNode.universal !== false,
                    Required: subNode.required || false,
                    OptionValues: subValues
                };
            }

            // Process groups
            for (var gi = 0; gi < rawGroups.length; gi++) {
                var grp = rawGroups[gi];
                if (!grp.code) continue;
                registry.Groups[grp.code] = {
                    Description: grp.description || '',
                    Category: grp.category || '',
                    Value: grp.value || '',
                    ContainedOptions: grp.nodeIds || [],
                    ContainedGroups: grp.childGroupIds || [],
                    x: grp.x, y: grp.y,
                    width: grp.width, height: grp.height
                };
            }

            // Preserve Actions and Containers from localStorage if they exist
            if (data.Actions) registry.Actions = data.Actions;
            if (data.Containers) registry.Containers = data.Containers;

            // Categories — project-scoped catalogue. Only persist if it's been
            // customised; otherwise leave the field off so a project still
            // tracks the C# defaults if those evolve later.
            if (data.Categories && data.Categories.length > 0) {
                registry.Categories = _cloneCategories(data.Categories);
            }

            // Location names — same rule: only persisted when customised.
            if (data.Locations && data.Locations.length > 0) {
                var locs = _cloneLocations(data.Locations);
                if (!_locationsAreDefault(locs)) registry.Locations = locs;
            }

            return registry;
        } catch (e) {
            console.error('[CTRCache] _buildRegistryFromLocalStorage failed:', e);
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    return {
        /**
         * Mark a section as having unsaved changes.
         * @param {string} section - One of: 'graph', 'actions', 'database', 'tree'
         */
        markDirty: function(section) {
            if (SECTIONS.indexOf(section) === -1) return;
            // Suppress during SPA tab-switch flush — that's pure persistence,
            // not a user change. Without this, every tab switch incorrectly
            // marks the outgoing tab dirty even when nothing was modified.
            if (typeof CTRCache !== 'undefined'
                && CTRCache.isFlushing && CTRCache.isFlushing()) return;
            var state = _loadState();
            if (state[section] === true) return;       // no-op if already dirty
            state[section] = true;
            _saveState(state);
            _fireDirtyChange(state);
        },

        /**
         * Mark a section as clean (saved to model).
         * @param {string} section - One of: 'graph', 'actions', 'database', 'tree'
         */
        markClean: function(section) {
            if (SECTIONS.indexOf(section) === -1) return;
            var state = _loadState();
            if (state[section] === false) return;      // no-op if already clean
            state[section] = false;
            _saveState(state);
            _fireDirtyChange(state);
        },

        /**
         * Mark ALL sections as clean (after a full save to model).
         */
        markAllClean: function() {
            var state = { graph: false, database: false, tree: false };
            _saveState(state);
            _fireDirtyChange(state);
        },

        /**
         * Check if any section has unsaved changes.
         * @returns {boolean}
         */
        isDirty: function() {
            var state = _loadState();
            return !!(state.graph || state.database || state.tree);
        },

        /**
         * Check if a specific section has unsaved changes.
         * @param {string} section
         * @returns {boolean}
         */
        isSectionDirty: function(section) {
            var state = _loadState();
            return !!state[section];
        },

        /**
         * Get the full dirty state object.
         * @returns {{ graph: boolean, actions: boolean, database: boolean, tree: boolean }}
         */
        getDirtyState: function() {
            return _loadState();
        },

        /**
         * Build the full registry from current localStorage data.
         * Used by the universal save so ANY tab can trigger a model save.
         *
         * If the Graph Visualizer's exportToRegistry() is available (i.e., we're
         * on the graph tab), use it — it's the most complete builder.
         * Otherwise, build the registry from raw nodes/connections in localStorage.
         *
         * @returns {Object} The full registry for saveToModel
         */
        buildRegistry: function() {
            // If we're on the Graph Visualizer tab, use its full export
            if (typeof exportToRegistry === 'function') {
                return exportToRegistry();
            }

            // Build registry from raw node/connection data in localStorage
            return _buildRegistryFromLocalStorage();
        },

        /**
         * Send the current data to the Revit model via WebView2.
         * Works from any tab. Marks all sections clean on success.
         * @returns {boolean} true if save was initiated
         */
        saveToModel: function() {
            if (!window.chrome || !window.chrome.webview) {
                // Standalone mode — save to localStorage only
                if (typeof showToast === 'function') {
                    showToast('Saved to localStorage (standalone mode).', 'info');
                }
                this.markAllClean();
                return true;
            }

            var registry = this.buildRegistry();
            if (!registry) {
                if (typeof showToast === 'function') {
                    showToast('No data to save.', 'warning');
                }
                return false;
            }

            var saveMsg = { type: 'saveToModel', data: registry };
            var pendingOps = CTRCache.getPendingActionOps();
            if (pendingOps.length > 0) saveMsg.actionOps = pendingOps;
            window.chrome.webview.postMessage(JSON.stringify(saveMsg));

            this.markAllClean();

            if (typeof showToast === 'function') {
                showToast('Saved all changes to Revit model.', 'success');
            }

            return true;
        },

        /**
         * Get a human-readable summary of what's dirty.
         * @returns {string} e.g., "Graph, Actions" or "" if clean
         */
        getDirtySummary: function() {
            var state = _loadState();
            var dirty = [];
            if (state.graph)    dirty.push('Graph');
            if (state.database) dirty.push('Database');
            if (state.tree)     dirty.push('Tree');
            return dirty.join(', ');
        },

        // ---------------------------------------------------------------------
        // Categories — project-scoped trade-prefix catalogue.
        // ---------------------------------------------------------------------

        /** Effective category list. Returns the project-customised list if
         *  present, else the hardcoded defaults. Always includes "Other". */
        getCategories: function() {
            try {
                var raw = localStorage.getItem(DATA_KEY);
                if (raw) {
                    var data = JSON.parse(raw);
                    if (data && data.Categories && data.Categories.length > 0) {
                        return _ensureOther(_cloneCategories(data.Categories));
                    }
                }
            } catch (e) { /* fall through to defaults */ }
            return _cloneCategories(DEFAULT_CATEGORIES);
        },

        /** Save the project-customised category list. Pass null/[] to revert
         *  to defaults (next getCategories() call returns DEFAULT_CATEGORIES).
         *  Marks the graph section dirty. */
        setCategories: function(arr) {
            try {
                var raw = localStorage.getItem(DATA_KEY);
                var data = raw ? JSON.parse(raw) : {};
                if (!arr || arr.length === 0) {
                    delete data.Categories;
                } else {
                    data.Categories = _ensureOther(_cloneCategories(arr));
                }
                localStorage.setItem(DATA_KEY, JSON.stringify(data));
                var state = _loadState();
                state.graph = true;
                _saveState(state);
            } catch (e) {
                console.error('[CTRCache] setCategories failed:', e);
            }
        },

        /** Read-only copy of the hardcoded defaults — for the "Reset to
         *  defaults" button in the categories editor. */
        getDefaultCategories: function() {
            return _cloneCategories(DEFAULT_CATEGORIES);
        },

        /** Display name for a category code. Returns "(unknown: CODE)" for
         *  orphan codes — e.g. an Option references a category that was
         *  removed from the catalogue. */
        getCategoryLabel: function(code) {
            var cats = this.getCategories();
            for (var i = 0; i < cats.length; i++) {
                if (cats[i].Code === code) return cats[i].DisplayName;
            }
            return '(unknown: ' + code + ')';
        },

        // ---------------------------------------------------------------------
        // Locations — project-wide names for the F/R/G/I container directions.
        // ---------------------------------------------------------------------

        /** Effective location list (always four entries, F/R/G/I order). */
        getLocations: function() {
            try {
                var raw = localStorage.getItem(DATA_KEY);
                if (raw) {
                    var data = JSON.parse(raw);
                    if (data && data.Locations && data.Locations.length > 0) {
                        return _cloneLocations(data.Locations);
                    }
                }
            } catch (e) { /* fall through to defaults */ }
            return _cloneLocations(DEFAULT_LOCATIONS);
        },

        /** Save the project's location names. Default names (or null/[])
         *  drop the field so the project tracks the defaults. Marks the
         *  graph section dirty. */
        setLocations: function(arr) {
            try {
                var raw = localStorage.getItem(DATA_KEY);
                var data = raw ? JSON.parse(raw) : {};
                var cleaned = _cloneLocations(arr);
                if (!arr || arr.length === 0 || _locationsAreDefault(cleaned)) {
                    delete data.Locations;
                } else {
                    data.Locations = cleaned;
                }
                localStorage.setItem(DATA_KEY, JSON.stringify(data));
                var state = _loadState();
                state.graph = true;
                _saveState(state);
            } catch (e) {
                console.error('[CTRCache] setLocations failed:', e);
            }
        },

        getDefaultLocations: function() {
            return _cloneLocations(DEFAULT_LOCATIONS);
        },

        /** Display name for a location code ("F" → "Front"), the code itself
         *  when unknown. */
        getLocationLabel: function(code) {
            var locs = this.getLocations();
            for (var i = 0; i < locs.length; i++) {
                if (locs[i].Code === code) return locs[i].DisplayName;
            }
            return code;
        }
    };
})();

// =============================================================================
// TAB NAVIGATION — Save current tab's state before switching pages
// =============================================================================
// Each tab registers a save callback on load. Before navigating away,
// navigateToTab() calls that callback so in-memory state is flushed to
// localStorage (synchronous) and survives the page unload.

(function() {
    // Per-tab save handlers. In standalone mode only one tab is loaded, so
    // the keyed approach degrades gracefully to a single entry. In SPA mode,
    // all 4 tabs register simultaneously and we need to dispatch per-tab.
    var _tabSaveHandlers = {};

    // True while a tab-switch flush is in progress. Used to suppress markDirty
    // when the SPA flushes an outgoing tab's state to localStorage — that's
    // pure persistence, not a user change.
    var _flushing = false;
    CTRCache.isFlushing = function() { return _flushing; };

    // URL → tab key mapping used by navigateToTab() to bridge legacy callsites
    // (window.location.href) into App.activateTab() when the SPA shell is loaded.
    var URL_TO_TAB = {
        'option_graph_editor.html': 'graph',
        'logic_tree.html':          'tree',
        'database_manager.html':    'database'
    };

    /**
     * Register a save-to-localStorage function for a tab. Pass a tab name
     * (`graph`, `tree`, `database`, `actions`) so the SPA shell can flush
     * the outgoing tab's state on tab switch. The tab arg is optional for
     * backward compat with standalone tab pages.
     */
    CTRCache.registerTabSave = function(fn, tab) {
        if (typeof fn !== 'function') return;
        _tabSaveHandlers[tab || '_default'] = fn;
    };

    /** Run the save handler for a single tab. Set `_flushing` so the save
     *  function's internal localStorage write doesn't get treated as a user
     *  change (i.e., markDirty is suppressed for the duration of the flush). */
    CTRCache.runTabSave = function(tab) {
        var fn = _tabSaveHandlers[tab] || _tabSaveHandlers['_default'];
        if (typeof fn !== 'function') return;
        _flushing = true;
        try { fn(); } catch (e) {
            console.error('[CTRCache] Tab save failed for ' + tab + ':', e);
        } finally { _flushing = false; }
    };

    /** Run every registered save handler (used on beforeunload as a safety net). */
    CTRCache.runAllTabSaves = function() {
        _flushing = true;
        try {
            Object.keys(_tabSaveHandlers).forEach(function(tab) {
                try { _tabSaveHandlers[tab](); } catch (e) { /* best effort */ }
            });
        } finally { _flushing = false; }
    };

    /**
     * Legacy: full-page navigation to another tab HTML. In SPA mode, route
     * to App.activateTab() instead so we don't reload the shell.
     */
    CTRCache.navigateToTab = function(url) {
        CTRCache.runAllTabSaves();
        if (typeof App !== 'undefined' && typeof App.activateTab === 'function') {
            var key = URL_TO_TAB[url];
            if (key) { App.activateTab(key); return; }
        }
        window.location.href = url;
    };

    window.addEventListener('beforeunload', CTRCache.runAllTabSaves);
})();

// =============================================================================
// ACTION ↔ GRAPH CORRELATION
// =============================================================================
// When graph options/values are renamed or deleted, propagate to Actions.
// Called from the Logic Tree's rename/delete flows.
//
// Since 2026-09-01 the MODEL owns Actions (native WPF Action Builder), so the
// propagate* functions do two things:
//   1. Update the read-only localStorage MIRROR (keeps badges/status accurate)
//   2. Queue an op (queuePendingActionOp) that rides the next saveToModel
//      message; C# applies it to the model-owned Actions. Ops are idempotent,
//      so re-sending after a failed save is safe. The interop bridge clears
//      the queue on the C# 'modelSaved' success ack and on every model load.

/** localStorage key holding the pending action-propagation op queue. */
var ACTION_OPS_KEY = 'ctr_action_ops_v1';

/**
 * Queue one action-propagation op for the next model save.
 * Shapes: {op:'renameOption',oldCode,newCode} | {op:'renameValue',code,oldValue,newValue}
 *       | {op:'deleteOption',code} | {op:'deleteValue',code,value}
 */
CTRCache.queuePendingActionOp = function(op) {
    try {
        var raw = localStorage.getItem(ACTION_OPS_KEY);
        var ops = raw ? JSON.parse(raw) : [];
        if (!Array.isArray(ops)) ops = [];
        ops.push(op);
        if (ops.length > 500) ops = ops.slice(ops.length - 500); // runaway guard
        localStorage.setItem(ACTION_OPS_KEY, JSON.stringify(ops));
    } catch (e) {
        console.error('[CTRCache] queuePendingActionOp failed:', e);
    }
};

/** @returns {Array} The queued ops (empty array when none). */
CTRCache.getPendingActionOps = function() {
    try {
        var raw = localStorage.getItem(ACTION_OPS_KEY);
        var ops = raw ? JSON.parse(raw) : [];
        return Array.isArray(ops) ? ops : [];
    } catch (e) { return []; }
};

/** Clears the op queue (successful save ack, or fresh model load). */
CTRCache.clearPendingActionOps = function() {
    try { localStorage.removeItem(ACTION_OPS_KEY); } catch (e) { /* ignore */ }
};

/**
 * Propagate an option code rename to all Actions in localStorage.
 * @param {string} oldCode - The old option code
 * @param {string} newCode - The new option code
 * @returns {number} Number of actions updated
 */
CTRCache.propagateOptionRename = function(oldCode, newCode) {
    if (!oldCode || !newCode || oldCode === newCode) return 0;

    try {
        var raw = localStorage.getItem('ctr_graph_data_v5');
        if (!raw) return 0;
        var data = JSON.parse(raw);
        var actions = data.Actions || [];
        var count = 0;

        for (var i = 0; i < actions.length; i++) {
            if (actions[i].OptionCode === oldCode) {
                actions[i].OptionCode = newCode;
                count++;
            }
        }

        if (count > 0) {
            data.Actions = actions;
            localStorage.setItem('ctr_graph_data_v5', JSON.stringify(data));
        }
        // Queue unconditionally: the mirror can be stale — the model may hold
        // matching actions this page hasn't seen. C# applies to model truth.
        this.queuePendingActionOp({ op: 'renameOption', oldCode: oldCode, newCode: newCode });
        return count;
    } catch (e) {
        console.error('[CTRCache] propagateOptionRename failed:', e);
        return 0;
    }
};

/**
 * Propagate a value name rename to all Actions in localStorage.
 * @param {string} optionCode - The option code containing the value
 * @param {string} oldValue - The old value name
 * @param {string} newValue - The new value name
 * @returns {number} Number of actions updated
 */
CTRCache.propagateValueRename = function(optionCode, oldValue, newValue) {
    if (!optionCode || !oldValue || !newValue || oldValue === newValue) return 0;

    try {
        var raw = localStorage.getItem('ctr_graph_data_v5');
        if (!raw) return 0;
        var data = JSON.parse(raw);
        var actions = data.Actions || [];
        var count = 0;

        for (var i = 0; i < actions.length; i++) {
            if (actions[i].OptionCode === optionCode && actions[i].ValueName === oldValue) {
                actions[i].ValueName = newValue;
                count++;
            }
        }

        if (count > 0) {
            data.Actions = actions;
            localStorage.setItem('ctr_graph_data_v5', JSON.stringify(data));
        }
        this.queuePendingActionOp({ op: 'renameValue', code: optionCode, oldValue: oldValue, newValue: newValue });
        return count;
    } catch (e) {
        console.error('[CTRCache] propagateValueRename failed:', e);
        return 0;
    }
};

/**
 * Remove all Actions tied to a deleted option code.
 * @param {string} optionCode - The deleted option code
 * @returns {number} Number of actions removed
 */
CTRCache.propagateOptionDelete = function(optionCode) {
    if (!optionCode) return 0;

    try {
        var raw = localStorage.getItem('ctr_graph_data_v5');
        if (!raw) return 0;
        var data = JSON.parse(raw);
        var actions = data.Actions || [];
        var before = actions.length;

        data.Actions = actions.filter(function(a) {
            return a.OptionCode !== optionCode;
        });

        var removed = before - data.Actions.length;
        if (removed > 0) {
            localStorage.setItem('ctr_graph_data_v5', JSON.stringify(data));
        }
        this.queuePendingActionOp({ op: 'deleteOption', code: optionCode });
        return removed;
    } catch (e) {
        console.error('[CTRCache] propagateOptionDelete failed:', e);
        return 0;
    }
};

/**
 * Remove all Actions tied to a deleted value within an option.
 * @param {string} optionCode - The option code
 * @param {string} valueName - The deleted value name
 * @returns {number} Number of actions removed
 */
CTRCache.propagateValueDelete = function(optionCode, valueName) {
    if (!optionCode || !valueName) return 0;

    try {
        var raw = localStorage.getItem('ctr_graph_data_v5');
        if (!raw) return 0;
        var data = JSON.parse(raw);
        var actions = data.Actions || [];
        var before = actions.length;

        data.Actions = actions.filter(function(a) {
            return !(a.OptionCode === optionCode && a.ValueName === valueName);
        });

        var removed = before - data.Actions.length;
        if (removed > 0) {
            localStorage.setItem('ctr_graph_data_v5', JSON.stringify(data));
        }
        this.queuePendingActionOp({ op: 'deleteValue', code: optionCode, value: valueName });
        return removed;
    } catch (e) {
        console.error('[CTRCache] propagateValueDelete failed:', e);
        return 0;
    }
};

/**
 * Get all option codes and values that have Actions defined.
 * Useful for showing indicators in the graph/tree UI.
 * @returns {Object} Map of "CODE:Value" → action count
 */
CTRCache.getActionCounts = function() {
    try {
        var raw = localStorage.getItem('ctr_graph_data_v5');
        if (!raw) return {};
        var data = JSON.parse(raw);
        var actions = data.Actions || [];
        var counts = {};

        for (var i = 0; i < actions.length; i++) {
            var key = actions[i].OptionCode + ':' + actions[i].ValueName;
            counts[key] = (counts[key] || 0) + 1;
        }
        return counts;
    } catch (e) {
        return {};
    }
};

// =============================================================================
// CONTAINER LINKAGE
// =============================================================================
// Containers use key: optionCode.toLowerCase() + "__" + sanitizedValueName
// These utilities make the link queryable across tabs.

/**
 * Build a container key from option code + value name.
 * Matches the convention used by the container generator.
 * @param {string} optionCode
 * @param {string} valueName
 * @returns {string} Container key, e.g. "str-bed-loft__master_bed"
 */
CTRCache.buildContainerKey = function(optionCode, valueName) {
    if (!optionCode || !valueName) return '';
    var sanitized = valueName.toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_|_$/g, '');
    return optionCode.toLowerCase() + '__' + sanitized;
};

/**
 * Get a map of container keys → container data (coordinates) from localStorage.
 * @returns {Object} Map of containerKey → { X, Y, Z, ... }
 */
CTRCache.getContainers = function() {
    try {
        var raw = localStorage.getItem('ctr_graph_data_v5');
        if (!raw) return {};
        var data = JSON.parse(raw);
        return data.Containers || {};
    } catch (e) {
        return {};
    }
};

/**
 * Check if a specific option:value has a container assigned.
 * @param {string} optionCode
 * @param {string} valueName
 * @returns {boolean}
 */
CTRCache.hasContainer = function(optionCode, valueName) {
    var key = this.buildContainerKey(optionCode, valueName);
    var containers = this.getContainers();
    return !!containers[key];
};

/**
 * Get a summary map: "CODE:Value" → { hasContainer, hasActions, actionCount }
 * Useful for showing indicators in the tree or graph UI.
 * @returns {Object}
 */
CTRCache.getValueStatus = function() {
    try {
        var raw = localStorage.getItem('ctr_graph_data_v5');
        if (!raw) return {};
        var data = JSON.parse(raw);
        var containers = data.Containers || {};
        var actions = data.Actions || [];
        var status = {};

        // Count actions per option:value
        var actionCounts = {};
        for (var i = 0; i < actions.length; i++) {
            var aKey = actions[i].OptionCode + ':' + actions[i].ValueName;
            actionCounts[aKey] = (actionCounts[aKey] || 0) + 1;
        }

        // Check each option and suboption
        var sections = ['Options', 'SubOptions'];
        for (var s = 0; s < sections.length; s++) {
            var opts = data[sections[s]] || {};
            for (var code in opts) {
                if (!opts.hasOwnProperty(code)) continue;
                var optValues = opts[code].OptionValues || {};
                for (var valName in optValues) {
                    if (!optValues.hasOwnProperty(valName)) continue;
                    var displayKey = code + ':' + valName;
                    var containerKey = this.buildContainerKey(code, valName);
                    var count = actionCounts[displayKey] || 0;
                    status[displayKey] = {
                        hasContainer: !!containers[containerKey],
                        hasActions: count > 0,
                        actionCount: count
                    };
                }
            }
        }
        return status;
    } catch (e) {
        return {};
    }
};

// =============================================================================
// GLOBAL HOOKS — Called by C# via ExecuteScriptAsync for close-check handshake
// =============================================================================

/**
 * Called by C# to check if there are unsaved changes.
 * Returns a JSON string: { dirty: bool, sections: {...}, summary: "..." }
 */
window.checkDirtyState = function() {
    return JSON.stringify({
        dirty: CTRCache.isDirty(),
        sections: CTRCache.getDirtyState(),
        summary: CTRCache.getDirtySummary()
    });
};

/**
 * Called by C# to save all dirty sections to the model before closing.
 * Returns "ok" on success or an error message.
 */
window.saveAllDirty = function() {
    try {
        var ok = CTRCache.saveToModel();
        return ok ? 'ok' : 'no_data';
    } catch (e) {
        return 'error: ' + e.message;
    }
};

/**
 * Called by C# to discard all changes (clear dirty state without saving).
 */
window.discardAllChanges = function() {
    CTRCache.markAllClean();
    return 'ok';
};

/**
 * Called by C# (via ExecuteScriptAsync) after the native Action Builder window
 * saved actions to the model — refresh the localStorage MIRROR so
 * getActionCounts / getValueStatus badges stay accurate without a reload.
 * @param {Array} actions - The full Actions array just saved.
 */
window.refreshActionsMirror = function(actions) {
    try {
        if (!Array.isArray(actions)) return;
        var raw = localStorage.getItem('ctr_graph_data_v5');
        var data = raw ? JSON.parse(raw) : {};
        data.Actions = actions;
        localStorage.setItem('ctr_graph_data_v5', JSON.stringify(data));
    } catch (e) {
        console.error('[CTRCache] refreshActionsMirror failed:', e);
    }
};

// =============================================================================
// DOCUMENT MISMATCH BANNER — Called by C# when active Revit project changes
// =============================================================================

/** @type {boolean} Global flag checked by saveToModel to block cross-project writes. */
window._ctr_documentMismatch = false;

/**
 * Called by C# (via ExecuteScriptAsync) when the user switches to a different
 * Revit project while this Logic Graph window is open.
 * Disables save/load buttons. The visible warning banner is handled by WPF.
 * @param {string} activeProjectName - Title of the now-active (wrong) project
 */
window.showDocumentMismatch = function(activeProjectName) {
    window._ctr_documentMismatch = true;

    // Disable save/load buttons visually
    var btns = document.querySelectorAll('#btn-save, #btn-load, #btn-save-graph, #btn-load-graph');
    for (var i = 0; i < btns.length; i++) {
        btns[i].disabled = true;
        btns[i].style.opacity = '0.4';
        btns[i].style.pointerEvents = 'none';
    }
};

/**
 * Called by C# when the user switches back to the original project.
 * Hides the warning banner and re-enables save/load.
 */
window.hideDocumentMismatch = function() {
    window._ctr_documentMismatch = false;

    // Re-enable save/load buttons
    var btns = document.querySelectorAll('#btn-save, #btn-load, #btn-save-graph, #btn-load-graph');
    for (var i = 0; i < btns.length; i++) {
        btns[i].disabled = false;
        btns[i].style.opacity = '';
        btns[i].style.pointerEvents = '';
    }
};
