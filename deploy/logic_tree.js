/*
 * CTR Logic Tree
 * Hierarchical tree view for option dependencies
 * Reads/writes ctr_graph_data_v5 in localStorage (shared with Graph Visualizer)
 *
 * Theme init, toggleTheme, showToast all live in common.js (loaded before this file).
 *
 * IIFE-wrapped to isolate state and functions from the other tabs' JS files
 * (so identical names like `nodes`, `openEditModal`, etc. don't collide on
 * the global scope when all four tab JS files are loaded into the SPA shell).
 * Functions called from inline onclick="..." handlers in index.html are
 * explicitly exported at the bottom of this file.
 */
(function() {
'use strict';

// ============================================================================
// STATE
// ============================================================================

var treeNodes = [];
var treeConnections = [];
var treeGroups = [];
var treeNodeIdCounter = 1;
var treeGroupIdCounter = 1;
var treeConnectionIdCounter = 1;

// Tree-specific state
var selectedParentValue = null;  // { nodeId, valueIndex }
var editingNodeId = null;        // Node being edited in modal
var searchFilter = '';

// ============================================================================
// INIT — dual-mode: SPA shell calls App.activateTab → Tabs.Tree.init();
// standalone logic_tree.html still auto-inits on DOMContentLoaded.
// ============================================================================

function initTree() {
    treeLoadFromLocalStorage();
    treeRenderAll();
    initResizeHandle();
    treeUpdateSaveState();

    // Restore saved panel width
    var savedWidth = localStorage.getItem('ctr_tree_panel_width');
    if (savedWidth) {
        var mc = document.querySelector('.tree-main, .main-content');
        if (mc) mc.style.setProperty('--available-panel-width', savedWidth + 'px');
    }

    if (typeof hideLoadingScreen === 'function') hideLoadingScreen();

    // Register cross-tab save handler (keyed by tab so SPA can flush on switch)
    if (typeof CTRCache !== 'undefined') {
        CTRCache.registerTabSave(treeSaveToLocalStorage, 'tree');
    }

    // Register shell save-bar handlers (no-op outside SPA)
    if (typeof App !== 'undefined' && App.registerSaveHandlers) {
        App.registerSaveHandlers('tree', {
            save: treeSaveToModel,
            reload: typeof loadFromModel === 'function' ? loadFromModel : null
        });
    }
}

// On every activation (not just first), reload Tree's in-memory state from
// localStorage so changes made in other tabs since the last visit are picked up.
function refreshTreeFromStorage() {
    treeLoadFromLocalStorage();
    treeRenderAll();
    treeUpdateSaveState();
}

if (typeof App !== 'undefined' && typeof App.activateTab === 'function') {
    // SPA mode — register for lazy init on tab activation.
    window.Tabs = window.Tabs || {};
    window.Tabs.Tree = { init: initTree, onActivate: refreshTreeFromStorage };
} else {
    // Standalone mode — auto-init on DOMContentLoaded.
    document.addEventListener('DOMContentLoaded', initTree);
}

// ============================================================================
// LOCAL STORAGE
// ============================================================================

function treeLoadFromLocalStorage() {
    try {
        var raw = localStorage.getItem('ctr_graph_data_v5');
        if (!raw) return;
        var data = JSON.parse(raw);
        treeNodes = data.nodes || [];
        treeConnections = data.connections || [];
        treeGroups = data.groups || [];
        treeNodeIdCounter = data.nodeIdCounter || (treeNodes.length + 1);
        treeGroupIdCounter = data.groupIdCounter || (treeGroups.length + 1);
        treeConnectionIdCounter = data.connectionIdCounter || (treeConnections.length + 1);
    } catch (e) {
        console.error('Failed to load graph data:', e);
    }
}

/**
 * Called by interop_bridge.js when C# sends registry data from the Revit model.
 * Extracts treeNodes/treeConnections/treeGroups from the registry and populates the tree.
 */
function treeLoadFromRegistry(registry) {
    if (!registry) return;

    // Prefer GraphLayout (saved by Graph Visualizer with full node/connection data)
    if (registry.GraphLayout && registry.GraphLayout.nodes && registry.GraphLayout.nodes.length > 0) {
        treeNodes = (registry.GraphLayout.nodes || []).map(function(n) { return Object.assign({}, n); });
        treeGroups = (registry.GraphLayout.groups || []).map(function(g) { return Object.assign({}, g); });
        treeConnections = (registry.GraphLayout.connections || []).map(function(c) { return Object.assign({}, c); });
        treeNodeIdCounter = registry.GraphLayout.nodeIdCounter || treeNodes.length + 1;
        treeGroupIdCounter = registry.GraphLayout.groupIdCounter || treeGroups.length + 1;
        treeConnectionIdCounter = registry.GraphLayout.connectionIdCounter || treeConnections.length + 1;
    } else {
        // No GraphLayout — build treeNodes from Options/SubOptions sections
        treeNodes = [];
        treeConnections = [];
        treeGroups = [];
        var counter = 1;

        ['Options', 'SubOptions'].forEach(function(section) {
            var type = section === 'Options' ? 'option' : 'suboption';
            var opts = registry[section] || {};
            Object.keys(opts).forEach(function(code) {
                var opt = opts[code];
                var values = [];
                var optionValues = opt.OptionValues || {};
                Object.keys(optionValues).forEach(function(valName) {
                    values.push({ name: valName, outputPorts: 1 });
                });
                if (values.length === 0) {
                    values.push({ name: 'Value 1', outputPorts: 1 });
                }
                treeNodes.push({
                    id: type + '-' + (counter++),
                    type: type,
                    x: 100, y: 100,
                    code: code,
                    description: opt.Description || '',
                    category: opt.Category || 'STR',
                    required: !!opt.Required,
                    dependent: false,
                    values: values
                });
            });
        });

        treeNodeIdCounter = counter;
        treeGroupIdCounter = 1;
        treeConnectionIdCounter = 1;
    }

    // Save to localStorage as backup (but don't mark dirty — this is a model load)
    // Preserve Actions and Containers from other tabs
    try {
        var existing = {};
        try {
            var rawExisting = localStorage.getItem('ctr_graph_data_v5');
            if (rawExisting) existing = JSON.parse(rawExisting);
        } catch (e2) { /* ignore */ }

        var data = {
            nodes: treeNodes,
            connections: treeConnections,
            groups: treeGroups,
            nodeIdCounter: treeNodeIdCounter,
            groupIdCounter: treeGroupIdCounter,
            connectionIdCounter: treeConnectionIdCounter
        };

        // Preserve Containers/Actions from localStorage OR from the incoming registry
        data.Containers = (registry && registry.Containers) || existing.Containers || undefined;
        data.Actions = (registry && registry.Actions) || existing.Actions || undefined;
        data.Categories = (registry && registry.Categories) || existing.Categories || undefined;
        data.Locations = (registry && registry.Locations) || existing.Locations || undefined;

        localStorage.setItem('ctr_graph_data_v5', JSON.stringify(data));
    } catch (e) {
        console.error('Failed to save graph data:', e);
    }

    treeRenderAll();
    // Fresh load from model — tree starts clean
    if (typeof CTRCache !== 'undefined') {
        CTRCache.markClean('tree');
        treeUpdateSaveState();
    }
}

function treeSaveToLocalStorage() {
    try {
        // Read existing data first to preserve Actions & Containers
        // (managed by other tabs, must not be overwritten)
        var existing = {};
        try {
            var raw = localStorage.getItem('ctr_graph_data_v5');
            if (raw) existing = JSON.parse(raw);
        } catch (e) { /* ignore */ }

        var data = {
            nodes: treeNodes,
            connections: treeConnections,
            groups: treeGroups,
            nodeIdCounter: treeNodeIdCounter,
            groupIdCounter: treeGroupIdCounter,
            connectionIdCounter: treeConnectionIdCounter
        };

        // Preserve Actions and Containers from other tabs (+ the graph's
        // project catalogues)
        if (existing.Actions) data.Actions = existing.Actions;
        if (existing.Containers) data.Containers = existing.Containers;
        if (existing.Categories) data.Categories = existing.Categories;
        if (existing.Locations) data.Locations = existing.Locations;

        localStorage.setItem('ctr_graph_data_v5', JSON.stringify(data));
        // Mark tree as having unsaved changes (not yet saved to model)
        if (typeof CTRCache !== 'undefined') CTRCache.markDirty('tree');
        treeUpdateSaveState();
    } catch (e) {
        console.error('Failed to save graph data:', e);
    }
}

// ============================================================================
// SAVE TO MODEL / LOAD FROM MODEL
// ============================================================================

function treeUpdateSaveState() {
    var saveBtn = document.getElementById('shell-btn-save');
    var statusEl = document.getElementById('shell-save-status');
    if (!saveBtn || !statusEl) return;

    var treeDirty = typeof CTRCache !== 'undefined' && CTRCache.isSectionDirty('tree');
    if (treeDirty) {
        saveBtn.disabled = false;
        statusEl.textContent = 'Unsaved tree changes';
        statusEl.style.color = 'var(--warning)';
    } else {
        saveBtn.disabled = true;
        statusEl.textContent = 'No unsaved changes';
        statusEl.style.color = '';
    }
}

function treeSaveToModel() {
    if (typeof CTRCache !== 'undefined') {
        CTRCache.saveToModel();
    } else {
        showToast('Save not available in standalone mode', 'warning');
    }
    treeUpdateSaveState();
}

function loadFromModel() {
    if (typeof CTRCache !== 'undefined' && CTRCache.isDirty()) {
        if (!confirm('You have unsaved changes. Load from model and lose changes?')) {
            return;
        }
    }

    if (window.chrome && window.chrome.webview) {
        window.chrome.webview.postMessage(JSON.stringify({ type: 'loadFromModel' }));
        showToast('Loading from Revit model...', 'info');
    } else {
        treeLoadFromLocalStorage();
        treeRenderAll();
        showToast('Reloaded from localStorage (standalone mode)', 'info');
    }
}

// ============================================================================
// UTILITIES
// ============================================================================

function treeNormalizeValues(values) {
    if (!values) return [];
    return values.map(function(v) {
        if (typeof v === 'string') {
            return { name: v, outputPorts: 1 };
        }
        return { name: v.name || v, outputPorts: v.outputPorts || 1 };
    });
}

function getOptionNodes() {
    return treeNodes.filter(function(n) {
        return n.type === 'option' || n.type === 'suboption';
    });
}

function findNode(nodeId) {
    return treeNodes.find(function(n) { return n.id === nodeId; });
}

// ============================================
// OPTION LOCATION (F/R/G/I) — mirrors the helper in option_graph_editor.html
// ============================================
var TREE_LOCATION_VALUES = ['F', 'R', 'G', 'I'];
var TREE_LOCATION_NAMES = {
    'F': 'Front',
    'R': 'Rear',
    'G': 'Garage',
    'I': 'Interior'
};

// Walk back through dependent treeConnections to resolve the effective Location.
// Returns: { location, inherited, conflict, sourceCode }
function treeResolveEffectiveLocation(nodeId, visited) {
    visited = visited || {};
    var node = findNode(nodeId);
    if (!node) {
        return { location: 'F', inherited: false, conflict: false, sourceCode: null };
    }
    if (visited[nodeId]) {
        return {
            location: TREE_LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F',
            inherited: false,
            conflict: false,
            sourceCode: null
        };
    }
    visited[nodeId] = true;

    var depConns = treeConnections.filter(function(c) {
        return c.to.nodeId === nodeId && c.type === 'dependent';
    });

    if (depConns.length === 0) {
        return {
            location: TREE_LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F',
            inherited: false,
            conflict: false,
            sourceCode: null
        };
    }

    var parentLocs = [];
    depConns.forEach(function(c) {
        var src = findNode(c.from.nodeId);
        if (!src) return;
        var info = treeResolveEffectiveLocation(c.from.nodeId, visited);
        parentLocs.push({ loc: info.location, code: src.code });
    });

    if (parentLocs.length === 0) {
        return {
            location: TREE_LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F',
            inherited: false,
            conflict: false,
            sourceCode: null
        };
    }

    var unique = {};
    parentLocs.forEach(function(p) { unique[p.loc] = true; });
    var uniqueCount = Object.keys(unique).length;

    if (uniqueCount === 1) {
        return {
            location: parentLocs[0].loc,
            inherited: true,
            conflict: false,
            sourceCode: parentLocs[0].code
        };
    }

    return {
        location: TREE_LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F',
        inherited: false,
        conflict: true,
        sourceCode: null
    };
}

// showToast + toggleTheme live in common.js

// ============================================================================
// TREE DATA BUILDING
// ============================================================================

/**
 * Get the set of node IDs that are "placed" in the tree.
 * A node is placed if it's either a root (no incoming dependent) with at least
 * one outgoing dependent, OR if it has an incoming dependent connection,
 * OR if it was explicitly added as a root.
 *
 * For simplicity: all treeNodes that participate in any dependent connection chain,
 * plus any root treeNodes. We treat ALL option treeNodes as available - the tree shows
 * which ones have dependent relationships.
 */
function getPlacedNodeIds() {
    var placed = new Set();
    treeConnections.forEach(function(c) {
        if (c.type === 'dependent') {
            placed.add(c.from.nodeId);
            placed.add(c.to.nodeId);
        }
    });
    return placed;
}

/**
 * Build a map: parentKey ("nodeId:valueIndex") → [childNodeId, ...]
 * Only considers 'dependent' type treeConnections.
 */
function buildChildrenMap() {
    var map = {};
    treeConnections.forEach(function(c) {
        if (c.type !== 'dependent') return;
        var fromNode = findNode(c.from.nodeId);
        if (!fromNode) return;

        if (c.from.valueIndex === 'node') {
            // Node-level connection: expand to all parent values
            var vals = treeNormalizeValues(fromNode.values);
            for (var vi = 0; vi < vals.length; vi++) {
                var key = c.from.nodeId + ':' + vi;
                if (!map[key]) map[key] = [];
                if (map[key].indexOf(c.to.nodeId) === -1) {
                    map[key].push(c.to.nodeId);
                }
            }
        } else {
            var key = c.from.nodeId + ':' + c.from.valueIndex;
            if (!map[key]) map[key] = [];
            // Avoid duplicates
            if (map[key].indexOf(c.to.nodeId) === -1) {
                map[key].push(c.to.nodeId);
            }
        }
    });
    return map;
}

/**
 * Get IDs of treeNodes that have an incoming dependent connection (they are children of something).
 */
function getChildNodeIds() {
    var childIds = new Set();
    treeConnections.forEach(function(c) {
        if (c.type === 'dependent') {
            childIds.add(c.to.nodeId);
        }
    });
    return childIds;
}

/**
 * Get root nodes: treeNodes involved in dependent treeConnections but not as children.
 */
function getRootNodes() {
    var placed = getPlacedNodeIds();
    var childIds = getChildNodeIds();
    var roots = [];
    placed.forEach(function(nodeId) {
        if (!childIds.has(nodeId)) {
            var node = findNode(nodeId);
            if (node) roots.push(node);
        }
    });
    // Sort by code
    roots.sort(function(a, b) { return (a.code || '').localeCompare(b.code || ''); });
    return roots;
}

// ============================================================================
// CYCLE DETECTION
// ============================================================================

function wouldCreateCycle(parentNodeId, parentValueIndex, childNodeId) {
    // Walk up from parentNode through dependent treeConnections
    // If we reach childNodeId, it would create a cycle
    var visited = new Set();
    var current = parentNodeId;

    while (current) {
        if (visited.has(current)) return true;
        if (current === childNodeId) return true;
        visited.add(current);

        // Find if this node has an incoming dependent connection
        var depConn = null;
        for (var i = 0; i < treeConnections.length; i++) {
            var c = treeConnections[i];
            if (c.to.nodeId === current && c.type === 'dependent') {
                depConn = c;
                break;
            }
        }
        if (!depConn) break;
        current = depConn.from.nodeId;
    }
    return false;
}

// ============================================================================
// CONNECTION MANAGEMENT
// ============================================================================

function addAsRoot(nodeId) {
    // A root node just needs to exist in a dependent chain.
    // If it has no outgoing dependent treeConnections yet, it still shows as a root.
    // We mark it by ensuring it's in the placed set.
    // Actually, for a node to appear in the tree as root, it just needs to NOT have
    // an incoming dependent. If it has no dependent treeConnections at all,
    // we need a way to mark it as "placed in tree."
    // Solution: We create a special localStorage key for explicitly placed roots.
    var placedRoots = getExplicitRoots();
    if (placedRoots.indexOf(nodeId) === -1) {
        placedRoots.push(nodeId);
        saveExplicitRoots(placedRoots);
    }
    showToast('Added as root node');
    treeRenderAll();
}

function addAsChild(childNodeId, parentNodeId, parentValueIndex) {
    if (wouldCreateCycle(parentNodeId, parentValueIndex, childNodeId)) {
        showToast('Cannot add: would create circular dependency', 'error');
        return;
    }

    var childNode = findNode(childNodeId);
    var isSubOption = childNode && childNode.type === 'suboption';

    // Check for duplicate connection (same parent value → same child)
    var alreadyConnected = treeConnections.some(function(c) {
        return c.type === 'dependent' &&
            c.from.nodeId === parentNodeId &&
            c.from.valueIndex === parentValueIndex &&
            c.to.nodeId === childNodeId;
    });
    if (alreadyConnected) {
        showToast(childNode.code + ' is already a child of this value', 'warning');
        return;
    }

    if (isSubOption) {
        // SubOptions can have multiple parents — don't remove existing treeConnections
        // Just remove from explicit roots (it's now a child somewhere)
        removeExplicitRoot(childNodeId);
    } else {
        // Options can only have one parent — remove existing dependent treeConnections
        removeDependentConnectionsTo(childNodeId);
        removeExplicitRoot(childNodeId);
    }

    // Create dependent connection
    treeConnections.push({
        id: 'conn-' + (treeConnectionIdCounter++),
        type: 'dependent',
        required: false,
        from: { nodeId: parentNodeId, valueIndex: parentValueIndex, portIndex: 0 },
        to: { nodeId: childNodeId, valueIndex: 'node', portIndex: 0 }
    });

    treeSaveToLocalStorage();
    showToast('Added ' + (childNode ? childNode.code : 'node') + ' as child');
    clearParentSelection();
    treeRenderAll();
}

/**
 * Remove a SubOption's connection from a specific parent value only.
 * If it's the last connection, fully removes from tree.
 */
function removeFromParent(childNodeId, parentNodeId, parentValueIndex) {
    treeConnections = treeConnections.filter(function(c) {
        return !(c.type === 'dependent' &&
            c.from.nodeId === parentNodeId &&
            c.from.valueIndex === parentValueIndex &&
            c.to.nodeId === childNodeId);
    });

    // Check if this child still has any parent treeConnections
    var stillHasParent = treeConnections.some(function(c) {
        return c.type === 'dependent' && c.to.nodeId === childNodeId;
    });

    if (!stillHasParent) {
        // No parents left — also remove outgoing treeConnections and clean up
        var orphanedChildren = [];
        treeConnections = treeConnections.filter(function(c) {
            if (c.type === 'dependent' && c.from.nodeId === childNodeId) {
                orphanedChildren.push(c.to.nodeId);
                return false;
            }
            return true;
        });

        // Move orphaned grandchildren to explicit roots
        if (orphanedChildren.length > 0) {
            var placedRoots = getExplicitRoots();
            orphanedChildren.forEach(function(id) {
                if (placedRoots.indexOf(id) === -1) placedRoots.push(id);
            });
            saveExplicitRoots(placedRoots);
        }
    }

    treeSaveToLocalStorage();
    showToast('Removed from this parent');
    treeRenderAll();
}

/**
 * Toggle the 'required' flag on a specific dependent connection.
 * When enabling, prompts user to pick which child value is required.
 */
function toggleConnectionRequired(childNodeId, parentNodeId, parentValueIndex) {
    var conn = findParentConnection(childNodeId, parentNodeId, parentValueIndex);
    if (!conn) return;

    // If this is a node-level connection, split it into value-level treeConnections first
    // so each parent value can have independent required state
    if (conn.from.valueIndex === 'node') {
        conn = splitNodeLevelConnection(conn, parentValueIndex);
        if (!conn) return;
    }

    var childNode = findNode(childNodeId);
    var label = childNode ? childNode.code : 'node';

    if (conn.required) {
        // Turn off required
        conn.required = false;
        delete conn.requiredValue;
        if (conn._origToValueIndex !== undefined) {
            conn.to.valueIndex = conn._origToValueIndex;
            delete conn._origToValueIndex;
        } else {
            conn.to.valueIndex = 'node';
        }
        treeSaveToLocalStorage();
        showToast(label + ' is now optional');
        treeRenderAll();
    } else {
        // Show value picker to select which child value is required
        var values = treeNormalizeValues(childNode ? childNode.values : []);
        if (values.length === 1) {
            // Only one value — auto-select and retarget to value port
            conn.required = true;
            conn.requiredValue = values[0].name;
            conn._origToValueIndex = conn.to.valueIndex;
            conn.to.valueIndex = 0;
            treeSaveToLocalStorage();
            showToast(label + ':' + values[0].name + ' is now required');
            treeRenderAll();
        } else {
            // Show the required value picker modal
            showRequiredValuePicker(conn, childNode, values);
        }
    }
}

/**
 * Split a node-level connection into individual value-level treeConnections.
 * Returns the connection for the specified parentValueIndex.
 */
function splitNodeLevelConnection(nodeLevelConn, targetValueIndex) {
    var parentNode = findNode(nodeLevelConn.from.nodeId);
    if (!parentNode) return null;

    var parentValues = treeNormalizeValues(parentNode.values);

    // Remove the node-level connection
    treeConnections = treeConnections.filter(function(c) { return c.id !== nodeLevelConn.id; });

    // Create individual value-level treeConnections for each parent value
    var targetConn = null;
    for (var i = 0; i < parentValues.length; i++) {
        // Check if a value-level connection already exists for this value
        var existing = treeConnections.find(function(c) {
            return c.type === 'dependent' &&
                c.from.nodeId === nodeLevelConn.from.nodeId &&
                c.from.valueIndex === i &&
                c.to.nodeId === nodeLevelConn.to.nodeId;
        });
        if (existing) {
            if (i === targetValueIndex) targetConn = existing;
            continue;
        }

        var newConn = {
            id: 'conn-' + (treeConnectionIdCounter++),
            type: 'dependent',
            required: false,
            from: { nodeId: nodeLevelConn.from.nodeId, valueIndex: i, portIndex: 0 },
            to: { nodeId: nodeLevelConn.to.nodeId, valueIndex: nodeLevelConn.to.valueIndex, portIndex: 0 }
        };
        treeConnections.push(newConn);
        if (i === targetValueIndex) targetConn = newConn;
    }

    return targetConn;
}

/**
 * Show a modal to pick which child value is required for this connection.
 */
function showRequiredValuePicker(conn, childNode, values) {
    var overlay = document.getElementById('required-value-modal');
    if (!overlay) return;

    var list = document.getElementById('required-value-list');
    var titleEl = document.getElementById('required-value-title');
    if (titleEl) titleEl.textContent = 'Which ' + childNode.code + ' value is required?';

    var html = '';
    values.forEach(function(val) {
        html += '<button class="required-value-option" onclick="selectRequiredValue(\'' +
            conn.id + '\', \'' + escapeAttr(val.name) + '\')">' +
            escapeHtml(val.name) + '</button>';
    });
    list.innerHTML = html;

    overlay.classList.remove('hidden');
}

function selectRequiredValue(connId, valueName) {
    var conn = treeConnections.find(function(c) { return c.id === connId; });
    if (!conn) return;

    conn.required = true;
    conn.requiredValue = valueName;

    // Retarget connection to the specific child value port
    var childNode = findNode(conn.to.nodeId);
    if (childNode) {
        var vals = treeNormalizeValues(childNode.values);
        for (var vi = 0; vi < vals.length; vi++) {
            if (vals[vi].name === valueName) {
                conn._origToValueIndex = conn.to.valueIndex; // save original for revert
                conn.to.valueIndex = vi;
                break;
            }
        }
    }

    treeSaveToLocalStorage();

    var label = childNode ? childNode.code : 'node';
    showToast(label + ':' + valueName + ' is now required');

    closeRequiredValuePicker();
    treeRenderAll();
}

function closeRequiredValuePicker() {
    var overlay = document.getElementById('required-value-modal');
    if (overlay) overlay.classList.add('hidden');
}

/**
 * Find the specific dependent connection for a child under a parent value.
 * Handles both value-level and node-level treeConnections.
 */
function findParentConnection(childNodeId, parentNodeId, parentValueIndex) {
    // First try exact value-level match
    var conn = treeConnections.find(function(c) {
        return c.type === 'dependent' &&
            c.from.nodeId === parentNodeId &&
            c.from.valueIndex === parentValueIndex &&
            c.to.nodeId === childNodeId;
    });
    if (conn) return conn;

    // Fall back to node-level connection
    return treeConnections.find(function(c) {
        return c.type === 'dependent' &&
            c.from.nodeId === parentNodeId &&
            c.from.valueIndex === 'node' &&
            c.to.nodeId === childNodeId;
    }) || null;
}

/**
 * Check if a specific dependent connection is marked as required.
 */
function isConnectionRequired(childNodeId, parentNodeId, parentValueIndex) {
    var conn = findParentConnection(childNodeId, parentNodeId, parentValueIndex);
    return conn ? !!conn.required : false;
}

/**
 * Get the required value name for a specific connection, or null if not required.
 */
function getConnectionRequiredValue(childNodeId, parentNodeId, parentValueIndex) {
    var conn = findParentConnection(childNodeId, parentNodeId, parentValueIndex);
    return (conn && conn.required) ? (conn.requiredValue || null) : null;
}

/**
 * Check if a child value is disabled (N/A) for a specific parent connection.
 */
function isValueDisabledForParent(childNodeId, valueName, parentNodeId, parentValueIndex) {
    var conn = findParentConnection(childNodeId, parentNodeId, parentValueIndex);
    if (!conn || !conn.disabledValues) return false;
    return conn.disabledValues.indexOf(valueName) !== -1;
}

/**
 * Toggle a child value as disabled/N/A for a specific parent connection.
 */
function toggleValueDisabled(childNodeId, valueName, parentNodeId, parentValueIndex) {
    var conn = findParentConnection(childNodeId, parentNodeId, parentValueIndex);
    if (!conn) return;

    if (!conn.disabledValues) conn.disabledValues = [];

    var idx = conn.disabledValues.indexOf(valueName);
    if (idx === -1) {
        conn.disabledValues.push(valueName);
        showToast(valueName + ' marked as N/A');
    } else {
        conn.disabledValues.splice(idx, 1);
        showToast(valueName + ' re-enabled');
    }

    treeSaveToLocalStorage();
    treeRenderAll();
}

function removeDependentConnectionsTo(nodeId) {
    treeConnections = treeConnections.filter(function(c) {
        return !(c.type === 'dependent' && c.to.nodeId === nodeId);
    });
}

function removeFromTree(nodeId) {
    // Remove incoming dependent treeConnections
    removeDependentConnectionsTo(nodeId);

    // Also remove from explicit roots
    removeExplicitRoot(nodeId);

    // Also remove outgoing dependent treeConnections from this node's values
    // (children become orphaned — move them to explicit roots)
    var orphanedChildren = [];
    treeConnections = treeConnections.filter(function(c) {
        if (c.type === 'dependent' && c.from.nodeId === nodeId) {
            orphanedChildren.push(c.to.nodeId);
            return false;
        }
        return true;
    });

    // Add orphaned children as explicit roots so they don't disappear
    var placedRoots = getExplicitRoots();
    orphanedChildren.forEach(function(childId) {
        if (placedRoots.indexOf(childId) === -1) {
            placedRoots.push(childId);
        }
    });
    saveExplicitRoots(placedRoots);

    treeSaveToLocalStorage();
    showToast('Removed from tree');
    treeRenderAll();
}

// Explicit roots: treeNodes placed in tree that have no dependent treeConnections
function getExplicitRoots() {
    try {
        var raw = localStorage.getItem('ctr_tree_roots');
        return raw ? JSON.parse(raw) : [];
    } catch (e) {
        return [];
    }
}

function saveExplicitRoots(roots) {
    localStorage.setItem('ctr_tree_roots', JSON.stringify(roots));
}

function removeExplicitRoot(nodeId) {
    var roots = getExplicitRoots();
    roots = roots.filter(function(id) { return id !== nodeId; });
    saveExplicitRoots(roots);
}

// ============================================================================
// RENDERING
// ============================================================================

function treeRenderAll() {
    _valueStatusCache = null; // Invalidate status cache for fresh render
    renderAvailablePanel();
    renderTree();
}

// --- Available Panel ---

function renderAvailablePanel() {
    var container = document.getElementById('available-list');
    if (!container) return;

    var optionNodes = getOptionNodes();
    var placed = getPlacedNodeIds();
    var explicitRoots = getExplicitRoots();

    // Also consider explicit roots as placed
    explicitRoots.forEach(function(id) { placed.add(id); });

    // Filter by search
    if (searchFilter) {
        var lower = searchFilter.toLowerCase();
        optionNodes = optionNodes.filter(function(n) {
            return (n.code || '').toLowerCase().indexOf(lower) >= 0 ||
                   (n.description || '').toLowerCase().indexOf(lower) >= 0;
        });
    }

    // Sort by code
    optionNodes.sort(function(a, b) { return (a.code || '').localeCompare(b.code || ''); });

    if (optionNodes.length === 0) {
        container.innerHTML = '<div style="padding:20px;text-align:center;color:var(--text-muted);font-size:12px;">' +
            (searchFilter ? 'No matching options' : 'No options defined yet. Create one with the + New button.') +
            '</div>';
        return;
    }

    // Separate into Options and SubOptions
    var options = optionNodes.filter(function(n) { return n.type !== 'suboption'; });
    var subOptions = optionNodes.filter(function(n) { return n.type === 'suboption'; });

    var html = '';

    if (options.length > 0) {
        html += '<div class="available-section-label">Options</div>';
        options.forEach(function(node) {
            var isPlaced = placed.has(node.id);
            html += '<div class="available-item' + (isPlaced ? ' placed' : '') + '" data-node-id="' + node.id + '" onclick="onAvailableClick(\'' + node.id + '\')">';
            html += '<span class="placed-dot"></span>';
            html += '<span class="item-code">' + escapeHtml(node.code || 'Unnamed') + '</span>';
            if (node.description) {
                html += '<span class="item-desc">' + escapeHtml(node.description) + '</span>';
            }
            html += '<span class="item-type type-opt">OPT</span>';
            html += '</div>';
        });
    }

    if (subOptions.length > 0) {
        html += '<div class="available-section-label">SubOptions</div>';
        subOptions.forEach(function(node) {
            var isPlaced = placed.has(node.id);
            html += '<div class="available-item suboption-item' + (isPlaced ? ' placed' : '') + '" data-node-id="' + node.id + '" onclick="onAvailableClick(\'' + node.id + '\')">';
            html += '<span class="placed-dot"></span>';
            html += '<span class="item-code">' + escapeHtml(node.code || 'Unnamed') + '</span>';
            if (node.description) {
                html += '<span class="item-desc">' + escapeHtml(node.description) + '</span>';
            }
            html += '<span class="item-type type-sub">SUB</span>';
            html += '</div>';
        });
    }

    container.innerHTML = html;
}

function filterAvailable(text) {
    searchFilter = (text || '').trim();
    renderAvailablePanel();
}

function onAvailableClick(nodeId) {
    var node = findNode(nodeId);
    if (!node) return;

    var isSubOption = node.type === 'suboption';
    var placed = getPlacedNodeIds();
    var explicitRoots = getExplicitRoots();
    var isAlreadyPlaced = placed.has(nodeId) || explicitRoots.indexOf(nodeId) !== -1;

    if (selectedParentValue) {
        // Adding as child of selected parent value
        if (!isSubOption && isAlreadyPlaced) {
            // Options can only be placed once in the tree
            showToast(node.code + ' is already placed. Convert to SubOption if you need to reuse it.', 'warning');
            return;
        }
        addAsChild(nodeId, selectedParentValue.nodeId, selectedParentValue.valueIndex);
    } else {
        // Adding as root
        if (isAlreadyPlaced) {
            showToast(node.code + ' is already in the tree', 'warning');
            return;
        }
        addAsRoot(nodeId);
    }
}

// --- Tree Panel ---

function renderTree() {
    var container = document.getElementById('tree-content');
    if (!container) return;

    var childrenMap = buildChildrenMap();
    var childIds = getChildNodeIds();
    var explicitRoots = getExplicitRoots();

    // Root treeNodes: explicitly placed + part of dependent chain but not children
    var rootNodeIds = new Set();

    // Nodes that are parents in dependent treeConnections but not children
    treeConnections.forEach(function(c) {
        if (c.type === 'dependent') {
            if (!childIds.has(c.from.nodeId)) {
                rootNodeIds.add(c.from.nodeId);
            }
        }
    });

    // Explicit roots
    explicitRoots.forEach(function(id) {
        if (findNode(id)) rootNodeIds.add(id);
    });

    if (rootNodeIds.size === 0) {
        container.innerHTML = '<div class="empty-state">' +
            '<div style="font-size:32px;opacity:0.4;">&#127795;</div>' +
            '<h2>No Tree Built Yet</h2>' +
            '<p>Click an option from the left panel to add it as a root node. Then click a value to select it as a parent, and add child options underneath.</p>' +
            '</div>';
        return;
    }

    // Sort roots by code
    var roots = [];
    rootNodeIds.forEach(function(id) {
        var node = findNode(id);
        if (node) roots.push(node);
    });
    roots.sort(function(a, b) { return (a.code || '').localeCompare(b.code || ''); });

    var html = '';
    roots.forEach(function(root) {
        html += renderTreeNode(root, childrenMap, 0);
    });

    container.innerHTML = html;
}

// Cache value status once per render cycle (avoid repeated localStorage reads)
var _valueStatusCache = null;
function getValueStatusCached() {
    if (!_valueStatusCache && typeof CTRCache !== 'undefined') {
        _valueStatusCache = CTRCache.getValueStatus();
    }
    return _valueStatusCache || {};
}

function renderTreeNode(node, childrenMap, depth, parentContext) {
    var values = treeNormalizeValues(node.values);
    var typeLabel = node.type === 'suboption' ? 'SUB' : 'OPT';
    var badgeClass = node.type === 'suboption' ? 'sub' : 'opt';
    var isSubOption = node.type === 'suboption';

    // Count how many parent treeConnections this node has
    var parentCount = treeConnections.filter(function(c) {
        return c.type === 'dependent' && c.to.nodeId === node.id;
    }).length;

    var html = '<div class="tree-root">';
    html += '<div class="tree-node' + (isSubOption && parentCount > 1 ? ' multi-parent' : '') + '">';

    // Node header
    html += '<div class="tree-node-header">';
    html += '<span class="node-code">' + escapeHtml(node.code || 'Unnamed') + '</span>';
    if (node.description) {
        html += '<span class="node-desc">- ' + escapeHtml(node.description) + '</span>';
    }
    if (node.required) {
        html += '<span class="node-badge req">REQ</span>';
    }
    html += '<span class="node-badge ' + badgeClass + '">' + typeLabel + '</span>';
    if (isSubOption && parentCount > 1) {
        html += '<span class="node-badge shared" title="Shared across ' + parentCount + ' parent values">&#128279; ' + parentCount + '</span>';
    }

    // Connection-level required: get the required value name (shown per-value below, not on header)
    var _connReqValue = null;
    if (parentContext && isConnectionRequired(node.id, parentContext.nodeId, parentContext.valueIndex)) {
        _connReqValue = getConnectionRequiredValue(node.id, parentContext.nodeId, parentContext.valueIndex);
    }

    // Action buttons
    html += '<span class="tree-node-actions">';

    // Required/Optional toggle (only for child treeNodes with a parent context)
    if (parentContext) {
        var connReq = isConnectionRequired(node.id, parentContext.nodeId, parentContext.valueIndex);
        html += '<button class="' + (connReq ? 'req-active' : '') + '" onclick="toggleConnectionRequired(\'' + node.id + '\', \'' + parentContext.nodeId + '\', ' + parentContext.valueIndex + ')" title="' + (connReq ? 'Click to make optional' : 'Click to make required') + '">&#9733;</button>';
    }

    html += '<button onclick="treeOpenEditModal(\'' + node.id + '\')" title="Edit">&#9998;</button>';

    // For SubOptions with multiple parents and a parent context, offer "remove from this parent"
    if (isSubOption && parentCount > 1 && parentContext) {
        html += '<button class="danger" onclick="removeFromParent(\'' + node.id + '\', \'' + parentContext.nodeId + '\', ' + parentContext.valueIndex + ')" title="Remove from this parent">&times;</button>';
    } else {
        html += '<button class="danger" onclick="removeFromTree(\'' + node.id + '\')" title="Remove from tree">&times;</button>';
    }
    html += '</span>';

    html += '</div>'; // end header

    // Values
    if (values.length > 0) {
        html += '<div class="tree-values">';
        values.forEach(function(val, idx) {
            var key = node.id + ':' + idx;
            var children = childrenMap[key] || [];
            var isSelected = selectedParentValue &&
                selectedParentValue.nodeId === node.id &&
                selectedParentValue.valueIndex === idx;

            // Value status indicators (container + action linkage)
            var statusKey = node.code + ':' + val.name;
            var vStatus = getValueStatusCached()[statusKey];
            var indicators = '';
            if (vStatus) {
                if (vStatus.hasContainer) {
                    indicators += '<span class="value-indicator container" title="Has container">&#9632;</span>';
                }
                if (vStatus.hasActions) {
                    indicators += '<span class="value-indicator actions" title="' + vStatus.actionCount + ' action(s)">&#9889; ' + vStatus.actionCount + '</span>';
                }
            }

            // Check if this specific value is the required one for this connection
            var isReqValue = _connReqValue !== null && _connReqValue === val.name;

            // Check if this value is disabled (N/A) for the current parent
            var isDisabled = parentContext && isValueDisabledForParent(node.id, val.name, parentContext.nodeId, parentContext.valueIndex);

            var valueClasses = 'tree-value';
            if (isSelected) valueClasses += ' selected';
            if (isReqValue) valueClasses += ' value-required';
            if (isDisabled) valueClasses += ' value-disabled';

            html += '<div class="' + valueClasses + '"' + (!isDisabled ? ' onclick="onValueClick(\'' + node.id + '\', ' + idx + ')"' : '') + '>';
            html += '<span class="value-name">' + escapeHtml(val.name) + '</span>';
            if (isReqValue) {
                html += '<span class="value-indicator req-value" title="This value is auto-selected when parent is chosen">REQ</span>';
            }
            if (isDisabled) {
                html += '<span class="value-indicator na-value" title="Not available under this parent">N/A</span>';
            }
            // N/A toggle button (only when under a parent context)
            if (parentContext) {
                html += '<button class="na-toggle' + (isDisabled ? ' na-active' : '') + '" onclick="event.stopPropagation(); toggleValueDisabled(\'' + node.id + '\', \'' + escapeHtml(val.name).replace(/'/g, "\\'") + '\', \'' + parentContext.nodeId + '\', ' + parentContext.valueIndex + ')" title="' + (isDisabled ? 'Re-enable this value' : 'Mark as N/A for this parent') + '">&#8856;</button>';
            }
            html += indicators;
            if (children.length > 0) {
                html += '<span class="child-count">' + children.length + ' child' + (children.length > 1 ? 'ren' : '') + '</span>';
            }
            html += '</div>';

            // Render children under this value
            if (children.length > 0) {
                html += '<div class="tree-children">';
                children.forEach(function(childId) {
                    var childNode = findNode(childId);
                    if (childNode) {
                        // Pass parent context so SubOptions know which parent they're under
                        html += renderTreeNode(childNode, childrenMap, depth + 1, {
                            nodeId: node.id,
                            valueIndex: idx
                        });
                    }
                });
                html += '</div>';
            }
        });
        html += '</div>';
    }

    html += '</div>'; // end tree-node
    html += '</div>'; // end tree-root
    return html;
}

// --- Parent Selection ---

function onValueClick(nodeId, valueIndex) {
    // Toggle selection
    if (selectedParentValue &&
        selectedParentValue.nodeId === nodeId &&
        selectedParentValue.valueIndex === valueIndex) {
        clearParentSelection();
        return;
    }

    var node = findNode(nodeId);
    var values = treeNormalizeValues(node ? node.values : []);
    var valueName = values[valueIndex] ? values[valueIndex].name : 'Value ' + valueIndex;

    selectedParentValue = { nodeId: nodeId, valueIndex: valueIndex };

    // Update indicator
    var indicator = document.getElementById('parent-indicator');
    var label = document.getElementById('parent-label');
    if (indicator) indicator.classList.add('active');
    if (label) label.textContent = (node ? node.code : nodeId) + ' : ' + valueName;

    treeRenderAll();
}

function clearParentSelection() {
    selectedParentValue = null;
    var indicator = document.getElementById('parent-indicator');
    if (indicator) indicator.classList.remove('active');
    treeRenderAll();
}

// --- Expand/Collapse ---

function expandAll() {
    // Tree is always expanded in this implementation (no collapsible sections)
    showToast('Tree fully expanded', 'info');
}

function collapseAll() {
    showToast('Collapse not implemented for flat tree', 'info');
}

// ============================================================================
// CRUD - CREATE / EDIT / DELETE
// ============================================================================

function openCreateModal() {
    editingNodeId = null;

    var modal = document.getElementById('tree-edit-modal');
    var content = document.getElementById('tree-modal-content');
    var title = document.getElementById('tree-modal-title');
    var deleteBtn = document.getElementById('tree-modal-delete-btn');

    title.textContent = 'Create New Option';
    if (deleteBtn) deleteBtn.style.display = 'none';
    modal.dataset.createType = 'option';   // saveEditModal reads this for new-node type

    content.innerHTML = buildModalFields({
        code: '',
        description: '',
        category: 'STR',
        type: 'option',
        required: false,
        values: [{ name: 'Value 1', outputPorts: 1 }, { name: 'Value 2', outputPorts: 1 }]
    });

    modal.classList.remove('hidden');
}

function openCreateSubOptionModal() {
    editingNodeId = null;

    var modal = document.getElementById('tree-edit-modal');
    var content = document.getElementById('tree-modal-content');
    var title = document.getElementById('tree-modal-title');
    var deleteBtn = document.getElementById('tree-modal-delete-btn');

    title.textContent = 'Create New SubOption';
    if (deleteBtn) deleteBtn.style.display = 'none';
    modal.dataset.createType = 'suboption';   // saveEditModal reads this for new-node type

    content.innerHTML = buildModalFields({
        code: '',
        description: '',
        category: 'STR',
        type: 'suboption',
        required: false,
        values: [{ name: 'Value 1', outputPorts: 1 }, { name: 'Value 2', outputPorts: 1 }]
    });

    modal.classList.remove('hidden');
}

function treeOpenEditModal(nodeId) {
    var node = findNode(nodeId);
    if (!node) return;

    editingNodeId = nodeId;

    var content = document.getElementById('tree-modal-content');
    var title = document.getElementById('tree-modal-title');
    var deleteBtn = document.getElementById('tree-modal-delete-btn');

    var typeName = node.type === 'suboption' ? 'SubOption' : 'Option';
    title.textContent = 'Edit ' + typeName;
    if (deleteBtn) deleteBtn.style.display = '';

    content.innerHTML = buildModalFields(node);

    document.getElementById('tree-edit-modal').classList.remove('hidden');
}

function buildModalFields(node) {
    var values = treeNormalizeValues(node.values);
    var categories = [
        { value: 'STR', label: 'STR - Structural' },
        { value: 'CAB', label: 'CAB - Cabinetry' },
        { value: 'PLB', label: 'PLB - Plumbing' },
        { value: 'ELC', label: 'ELC - Electrical' },
        { value: 'WIN', label: 'WIN - Windows' },
        { value: 'EXT', label: 'EXT - Exterior' }
    ];

    var html = '';

    // (Type selector removed — the `+ Option` and `+ Sub` sidebar buttons
    //  pre-select the type via openCreateModal vs openCreateSubOptionModal,
    //  so the dropdown was redundant.)

    // Code
    html += '<div class="modal-field">';
    html += '<label>Option Code</label>';
    html += '<input type="text" id="edit-code" value="' + escapeAttr(node.code || '') + '" placeholder="e.g. STR-WALLS">';
    html += '</div>';

    // Description
    html += '<div class="modal-field">';
    html += '<label>Description</label>';
    html += '<input type="text" id="edit-description" value="' + escapeAttr(node.description || '') + '" placeholder="Description">';
    html += '</div>';

    // Category
    html += '<div class="modal-field">';
    html += '<label>Category</label>';
    html += '<select id="edit-category">';
    categories.forEach(function(cat) {
        html += '<option value="' + cat.value + '"' + (node.category === cat.value ? ' selected' : '') + '>' + cat.label + '</option>';
    });
    html += '</select>';
    html += '</div>';

    // Required
    html += '<div class="modal-field">';
    html += '<label class="checkbox-label"><input type="checkbox" id="edit-required"' + (node.required ? ' checked' : '') + '> Required</label>';
    html += '</div>';

    // Location (F/R/G/I) — disabled when inherited from a dependent parent
    html += '<div class="modal-field">';
    html += '<label>Container Location</label>';
    var locInfo = editingNodeId
        ? treeResolveEffectiveLocation(editingNodeId)
        : { location: TREE_LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F', inherited: false, conflict: false, sourceCode: null };
    var curLoc = locInfo.location;
    var locDisabled = locInfo.inherited ? ' disabled' : '';
    html += '<select id="edit-location"' + locDisabled + '>';
    html += '<option value="F"' + (curLoc === 'F' ? ' selected' : '') + '>F — Front</option>';
    html += '<option value="R"' + (curLoc === 'R' ? ' selected' : '') + '>R — Rear</option>';
    html += '<option value="G"' + (curLoc === 'G' ? ' selected' : '') + '>G — Garage</option>';
    html += '<option value="I"' + (curLoc === 'I' ? ' selected' : '') + '>I — Interior</option>';
    html += '</select>';
    if (locInfo.inherited) {
        html += '<em style="font-size: 10px; color: var(--text-tertiary);">Inherited from ' + locInfo.sourceCode + '</em>';
    } else if (locInfo.conflict) {
        html += '<em style="font-size: 10px; color: #f97316;">⚠ Parents disagree — set explicitly</em>';
    }
    html += '</div>';

    // Values
    html += '<div class="modal-field">';
    html += '<label>Values</label>';
    html += '<div class="values-editor" id="values-editor">';
    values.forEach(function(val, idx) {
        html += '<div class="value-row" data-index="' + idx + '">';
        html += '<input type="text" value="' + escapeAttr(val.name) + '" data-value-index="' + idx + '">';
        html += '<button type="button" class="remove-value-btn" onclick="treeRemoveValueRow(this)">&times;</button>';
        html += '</div>';
    });
    html += '<button type="button" class="add-value-btn" onclick="treeAddValueRow()">+ Add Value</button>';
    html += '</div>';
    html += '</div>';

    return html;
}

function treeAddValueRow() {
    var editor = document.getElementById('values-editor');
    if (!editor) return;
    var addBtn = editor.querySelector('.add-value-btn');
    var existingRows = editor.querySelectorAll('.value-row');
    var newIndex = existingRows.length;

    var row = document.createElement('div');
    row.className = 'value-row';
    row.dataset.index = newIndex;
    row.innerHTML = '<input type="text" value="New Value" data-value-index="' + newIndex + '">' +
        '<button type="button" class="remove-value-btn" onclick="treeRemoveValueRow(this)">&times;</button>';

    editor.insertBefore(row, addBtn);
    row.querySelector('input').select();
}

function treeRemoveValueRow(btn) {
    var row = btn.parentElement;
    row.remove();

    // Re-index
    var editor = document.getElementById('values-editor');
    editor.querySelectorAll('.value-row').forEach(function(r, idx) {
        r.dataset.index = idx;
        r.querySelector('input[data-value-index]').dataset.valueIndex = idx;
    });
}

function saveEditModal() {
    try {
    var code = (document.getElementById('edit-code').value || '').trim();
    var description = (document.getElementById('edit-description').value || '').trim();
    var category = document.getElementById('edit-category').value;
    var required = document.getElementById('edit-required').checked;
    var locSelect = document.getElementById('edit-location');
    var location = (locSelect && TREE_LOCATION_VALUES.indexOf(locSelect.value) >= 0)
        ? locSelect.value : 'F';
    var locationWritable = locSelect && !locSelect.disabled;

    if (!code) {
        showToast('Option code is required', 'error');
        return;
    }

    // Gather values
    var valueInputs = document.querySelectorAll('#values-editor input[data-value-index]');
    var newValues = [];
    valueInputs.forEach(function(input) {
        var name = input.value.trim();
        if (name) {
            newValues.push({ name: name, outputPorts: 1 });
        }
    });

    if (newValues.length === 0) {
        showToast('At least one value is required', 'error');
        return;
    }

    if (editingNodeId) {
        // UPDATE existing node
        var node = findNode(editingNodeId);
        if (!node) return;

        // Capture old code/values before editing (for correlation)
        var oldCode = node.code;
        var oldValues = treeNormalizeValues(node.values).map(function(v) { return v.name; });
        var oldValueCount = oldValues.length;

        node.code = code;
        node.description = description;
        node.category = category;
        node.required = required;
        if (locationWritable) {
            node.location = location;
        }

        // Clean up treeConnections if values were removed
        if (newValues.length < oldValueCount) {
            treeConnections = treeConnections.filter(function(c) {
                if (c.from.nodeId === node.id && typeof c.from.valueIndex === 'number' && c.from.valueIndex >= newValues.length) return false;
                if (c.to.nodeId === node.id && typeof c.to.valueIndex === 'number' && c.to.valueIndex >= newValues.length) return false;
                return true;
            });
        }

        node.values = newValues;
        showToast('Option updated');

        // Propagate renames/deletes to Actions (Graph↔Tree↔Action correlation)
        if (typeof CTRCache !== 'undefined') {
            var newValueNames = newValues.map(function(v) { return v.name; });

            // Option code renamed
            if (code !== oldCode) {
                var renamed = CTRCache.propagateOptionRename(oldCode, code);
                if (renamed > 0) showToast('Updated ' + renamed + ' action(s) with new code: ' + code);
            }

            // Value renames (same index, different name)
            for (var ri = 0; ri < Math.min(oldValues.length, newValueNames.length); ri++) {
                if (oldValues[ri] !== newValueNames[ri]) {
                    CTRCache.propagateValueRename(code, oldValues[ri], newValueNames[ri]);
                }
            }

            // Value deletes (old values gone, not just renamed at same index)
            for (var di = 0; di < oldValues.length; di++) {
                if (newValueNames.indexOf(oldValues[di]) === -1 && di >= newValueNames.length) {
                    CTRCache.propagateValueDelete(code, oldValues[di]);
                }
            }
        }
    } else {
        // CREATE new node — type was pre-selected by which button opened the
        // dialog (openCreateModal vs openCreateSubOptionModal), stored on the
        // modal's data-create-type attribute.
        var modal = document.getElementById('tree-edit-modal');
        var nodeType = (modal && modal.dataset.createType) || 'option';

        // Compute position using estimated node bounds.
        //   - With selectedParentValue: place to the right of that parent
        //   - Otherwise: stack vertically in the default column, finding the
        //     bottom-most existing node in the column and placing below it
        var DEFAULT_COLUMN_X = 100;
        var GAP = 50;                      // pixel gap between treeNodes
        var NODE_WIDTH = 280;              // matches .graph-node min-width
        var NODE_HEADER_PX = 50;
        var NODE_DESC_PX = 28;
        var NODE_VALUE_ROW_PX = 32;
        var NODE_PAD_PX = 20;

        function estimateNodeBounds(n) {
            var vals = treeNormalizeValues(n.values || []);
            var h = NODE_HEADER_PX + NODE_DESC_PX + (vals.length * NODE_VALUE_ROW_PX) + NODE_PAD_PX;
            var x = n.x || 0;
            var y = n.y || 0;
            return { left: x, top: y, right: x + NODE_WIDTH, bottom: y + h };
        }

        function rectsOverlap(a, b) {
            return !(a.right <= b.left || b.right <= a.left || a.bottom <= b.top || b.bottom <= a.top);
        }

        var newH = NODE_HEADER_PX + NODE_DESC_PX + (newValues.length * NODE_VALUE_ROW_PX) + NODE_PAD_PX;
        var newX = DEFAULT_COLUMN_X;
        var newY = 100;

        if (selectedParentValue) {
            var parentNode = findNode(selectedParentValue.nodeId);
            if (parentNode) {
                var pb = estimateNodeBounds(parentNode);
                newX = pb.right + GAP;
                newY = pb.top;
            }
        } else {
            // Find bottom of the lowest existing node whose horizontal range
            // overlaps the new column [newX .. newX + NODE_WIDTH]
            var maxBottom = 0;
            treeNodes.forEach(function(n) {
                var b = estimateNodeBounds(n);
                var horizOverlap = !(b.right <= newX || (newX + NODE_WIDTH) <= b.left);
                if (horizOverlap && b.bottom > maxBottom) maxBottom = b.bottom;
            });
            newY = (maxBottom > 0) ? (maxBottom + GAP) : 100;
        }

        // Final collision pass: if anything still overlaps, push down until clear
        var newRect = { left: newX, top: newY, right: newX + NODE_WIDTH, bottom: newY + newH };
        var safetyLimit = 50;
        while (safetyLimit-- > 0 && treeNodes.some(function(n) {
            return rectsOverlap(newRect, estimateNodeBounds(n));
        })) {
            newY = newRect.bottom + GAP;
            newRect = { left: newX, top: newY, right: newX + NODE_WIDTH, bottom: newY + newH };
        }

        var newNode = {
            id: nodeType + '-' + (treeNodeIdCounter++),
            type: nodeType,
            x: newX,
            y: newY,
            code: code,
            description: description,
            category: category,
            required: required,
            dependent: false,
            location: location,
            values: newValues
        };

        if (nodeType === 'suboption') {
            newNode.universal = true;
        }

        treeNodes.push(newNode);

        // If created under a selected parent, auto-attach as child.
        // addAsChild() also clears the parent selection and saves.
        if (selectedParentValue) {
            addAsChild(newNode.id, selectedParentValue.nodeId, selectedParentValue.valueIndex);
        }

        showToast('Option created');
    }

    treeSaveToLocalStorage();
    closeEditModal();
    treeRenderAll();
    } catch (e) {
        console.error('[Tree] saveEditModal failed:', e);
        if (typeof showToast === 'function') showToast('Save failed — see console', 'error');
    }
}

function deleteCurrentOption() {
    if (!editingNodeId) return;

    var node = findNode(editingNodeId);
    if (!node) return;

    if (!confirm('Delete "' + node.code + '"? This will remove the node and all its treeConnections.')) {
        return;
    }

    // Capture code before deletion (for correlation)
    var deletedCode = node.code;

    // Remove node
    treeNodes = treeNodes.filter(function(n) { return n.id !== editingNodeId; });

    // Remove all treeConnections involving this node
    treeConnections = treeConnections.filter(function(c) {
        return c.from.nodeId !== editingNodeId && c.to.nodeId !== editingNodeId;
    });

    // Remove from treeGroups
    treeGroups.forEach(function(g) {
        g.nodeIds = (g.nodeIds || []).filter(function(id) { return id !== editingNodeId; });
    });

    // Remove from explicit roots
    removeExplicitRoot(editingNodeId);

    treeSaveToLocalStorage();
    closeEditModal();
    showToast('Option deleted');
    treeRenderAll();

    // Remove orphaned actions for the deleted option
    if (deletedCode && typeof CTRCache !== 'undefined') {
        var removed = CTRCache.propagateOptionDelete(deletedCode);
        if (removed > 0) showToast('Removed ' + removed + ' orphaned action(s) for ' + deletedCode);
    }
}

function closeEditModal() {
    editingNodeId = null;
    document.getElementById('tree-edit-modal').classList.add('hidden');
}

// ============================================================================
// RESIZE HANDLE
// ============================================================================

function initResizeHandle() {
    var handle = document.getElementById('resize-handle');
    var panel = document.querySelector('.available-panel');
    var container = document.querySelector('.main-content');
    if (!handle || !panel || !container) return;

    var startX, startWidth;

    handle.addEventListener('mousedown', function(e) {
        e.preventDefault();
        startX = e.clientX;
        startWidth = panel.getBoundingClientRect().width;
        handle.classList.add('dragging');
        document.body.classList.add('resizing');
        document.addEventListener('mousemove', onMouseMove);
        document.addEventListener('mouseup', onMouseUp);
    });

    function onMouseMove(e) {
        var dx = e.clientX - startX;
        var newWidth = Math.max(180, Math.min(startWidth + dx, window.innerWidth * 0.5));
        container.style.setProperty('--available-panel-width', newWidth + 'px');
    }

    function onMouseUp() {
        handle.classList.remove('dragging');
        document.body.classList.remove('resizing');
        document.removeEventListener('mousemove', onMouseMove);
        document.removeEventListener('mouseup', onMouseUp);

        // Persist width
        var width = panel.getBoundingClientRect().width;
        localStorage.setItem('ctr_tree_panel_width', Math.round(width));
    }
}

// ============================================================================
// HTML HELPERS
// ============================================================================

function escapeHtml(str) {
    var div = document.createElement('div');
    div.textContent = str;
    return div.innerHTML;
}

function escapeAttr(str) {
    return (str || '').replace(/&/g, '&amp;').replace(/"/g, '&quot;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
}

// ============================================================================
// PUBLIC API — functions called from inline onclick handlers in the HTML,
// the C# host (interop_bridge.js), or the shell save-bar. Everything else
// stays inside this IIFE and is invisible to other tabs' code.
// ============================================================================
Object.assign(window, {
    // Static onclicks in index.html tree section
    openCreateModal: openCreateModal,
    openCreateSubOptionModal: openCreateSubOptionModal,
    filterAvailable: filterAvailable,
    expandAll: expandAll,
    collapseAll: collapseAll,
    clearParentSelection: clearParentSelection,
    closeEditModal: closeEditModal,
    deleteCurrentOption: deleteCurrentOption,
    saveEditModal: saveEditModal,
    closeRequiredValuePicker: closeRequiredValuePicker,
    // Onclicks emitted by tree render code
    onAvailableClick: onAvailableClick,
    onValueClick: onValueClick,
    removeFromParent: removeFromParent,
    removeFromTree: removeFromTree,
    selectRequiredValue: selectRequiredValue,
    toggleConnectionRequired: toggleConnectionRequired,
    toggleValueDisabled: toggleValueDisabled,
    treeAddValueRow: treeAddValueRow,
    treeOpenEditModal: treeOpenEditModal,
    treeRemoveValueRow: treeRemoveValueRow,
    // Callable from C# bridge / shell save-bar
    loadFromModel: loadFromModel,
    treeSaveToModel: treeSaveToModel,
    treeLoadFromRegistry: treeLoadFromRegistry
});

})();
