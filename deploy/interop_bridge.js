// =============================================================================
// CTR Logic Graph — WebView2 Interop Bridge
// =============================================================================
// This script is injected into the HTML graph editor by the WPF host AFTER the
// page has loaded. It detects the WebView2 environment and replaces file-based
// Save/Import buttons with model-based Save/Load operations.
//
// The bridge communicates via:
//   JS → C#:  window.chrome.webview.postMessage(JSON.stringify({...}))
//   C# → JS:  receiveFromRevit(data), receiveStatus(msg, type), receiveDataCheck(bool)
//
// The original HTML needs two small additions:
//   1. id="btn-save" on the Save JSON button
//   2. id="btn-load" on the Import JSON button
//   (see HTML_MODIFICATIONS.md for details)
// =============================================================================

(function() {
    'use strict';

    // -------------------------------------------------------------------------
    // Guard: only run inside WebView2
    // -------------------------------------------------------------------------
    if (!window.chrome || !window.chrome.webview) {
        console.log('[CTR Bridge] Not running in WebView2 — bridge skipped.');
        return;
    }

    // Guard: skip on DB Manager page — db_revit_bridge.js handles Revit communication
    // Running interop_bridge.js here would overwrite receiveFromRevit with the
    // Visualizer version, breaking the DB Manager's data loading.
    if (typeof DB !== 'undefined' && DB._revitMode) {
        console.log('[CTR Bridge] DB Manager detected — skipping interop bridge.');
        return;
    }

    // Guard: skip on Action Builder page — action_builder.js handles its own bridge
    if (typeof ActionBuilder !== 'undefined') {
        console.log('[CTR Bridge] Action Builder detected — skipping interop bridge.');
        return;
    }

    console.log('[CTR Bridge] Initializing Revit interop bridge...');

    // -------------------------------------------------------------------------
    // 1. SWAP SIDEBAR BUTTONS
    // -------------------------------------------------------------------------

    // Find the Save button by ID (requires id="btn-save" in HTML)
    const saveBtn = document.getElementById('btn-save');
    if (saveBtn) {
        saveBtn.innerHTML = '💾 Save to Model';
        saveBtn.onclick = function(e) {
            e.preventDefault();
            saveToModel();
        };
    } else {
        console.warn('[CTR Bridge] Save button (id="btn-save") not found.');
    }

    // Find the Import/Load button by ID (requires id="btn-load" in HTML)
    const loadBtn = document.getElementById('btn-load');
    if (loadBtn) {
        loadBtn.innerHTML = '📥 Load from Model';
        loadBtn.onclick = function(e) {
            e.preventDefault();
            loadFromModel();
        };
    } else {
        console.warn('[CTR Bridge] Load button (id="btn-load") not found.');
    }

    // Add an "Import JSON" button after Load from Model (for file-based import)
    if (loadBtn && loadBtn.parentNode) {
        const importBtn = document.createElement('button');
        importBtn.className = loadBtn.className;  // Copy the same styling
        importBtn.innerHTML = '📂 Import JSON';
        importBtn.onclick = function(e) {
            e.preventDefault();
            if (typeof importJSON === 'function') {
                importJSON();
            }
        };
        // Insert after the Load button
        loadBtn.parentNode.insertBefore(importBtn, loadBtn.nextSibling);
    }

    // -------------------------------------------------------------------------
    // 2. SAVE TO MODEL
    // -------------------------------------------------------------------------

    window.saveToModel = function() {
        // Block save when the active Revit project doesn't match this editor
        if (window._ctr_documentMismatch) {
            if (typeof showToast === 'function') {
                showToast('Save blocked — active project does not match this editor. Switch back to the original project.', 'error');
            }
            return;
        }

        // If exportToRegistry exists (Graph Visualizer), use it directly with
        // duplicate checking. Otherwise fall back to CTRCache.saveToModel()
        // which builds a full registry from localStorage (safe for all tabs).
        if (typeof exportToRegistry === 'function') {
            // Run duplicate check (graph editor only)
            if (typeof checkForDuplicates === 'function') {
                const duplicates = checkForDuplicates();
                if (duplicates.length > 0) {
                    if (typeof openDuplicateModal === 'function') {
                        const registry = exportToRegistry();
                        window._pendingModelSave = registry;
                        openDuplicateModal(duplicates);
                        return;
                    }
                }
            }

            const registry = exportToRegistry();
            if (typeof showToast === 'function') {
                showToast('Saving to Revit model...', 'info');
            }

            window.chrome.webview.postMessage(JSON.stringify({
                type: 'saveToModel',
                data: registry
            }));

            if (typeof CTRCache !== 'undefined') CTRCache.markAllClean();
        } else if (typeof CTRCache !== 'undefined') {
            // Non-graph tab (Logic Tree, etc.) — use CTRCache for full registry
            CTRCache.saveToModel();
        }
    };

    // -------------------------------------------------------------------------
    // 3. LOAD FROM MODEL
    // -------------------------------------------------------------------------

    window.loadFromModel = function() {
        // Block load when the active Revit project doesn't match this editor
        if (window._ctr_documentMismatch) {
            if (typeof showToast === 'function') {
                showToast('Load blocked — active project does not match this editor. Switch back to the original project.', 'error');
            }
            return;
        }

        if (typeof showToast === 'function') {
            showToast('Loading from Revit model...', 'info');
        }

        window.chrome.webview.postMessage(JSON.stringify({
            type: 'loadFromModel'
        }));
    };

    // -------------------------------------------------------------------------
    // 4. RECEIVE FUNCTIONS (called by C# via ExecuteScriptAsync)
    // -------------------------------------------------------------------------

    /**
     * Called by C# when graph data is loaded from Extensible Storage.
     * @param {Object} data - The parsed registry object (Options, SubOptions, Groups, GraphLayout)
     */
    window.receiveFromRevit = function(data) {
        if (!data) {
            if (typeof showToast === 'function') {
                showToast('No Logic Graph data found in model.', 'warning');
            }
            return;
        }

        // Use the existing loadFromRegistry function
        if (typeof loadFromRegistry === 'function') {
            loadFromRegistry(data);
            // Save to localStorage so other tabs can pick up the full state
            // (loadFromRegistry persists Containers/Actions, but we also need
            // the graph nodes/connections stored for _buildRegistryFromLocalStorage)
            if (typeof saveToLocalStorage === 'function') {
                saveToLocalStorage();
            }
            if (typeof showToast === 'function') {
                showToast('Loaded from Revit model!', 'success');
            }
            // Auto-center nodes after loading (graph visualizer only)
            if (typeof fitToView === 'function') {
                requestAnimationFrame(function() { fitToView(); });
            }
            // Fresh load from model — all sections start clean
            if (typeof CTRCache !== 'undefined') {
                CTRCache.markAllClean();
                // Refresh save bar UI if present (Logic Tree / Action Builder)
                if (typeof updateSaveState === 'function') updateSaveState();
            }
        } else {
            console.error('[CTR Bridge] loadFromRegistry function not found.');
        }
    };

    /**
     * Called by C# to display status messages (success, error, warning, info).
     * @param {string} message - The status message
     * @param {string} type    - One of: 'success', 'error', 'warning', 'info'
     */
    window.receiveStatus = function(message, type) {
        type = type || 'info';
        if (typeof showToast === 'function') {
            showToast(message, type);
        } else {
            console.log('[CTR Status]', type + ':', message);
        }
    };

    /**
     * Called by C# after checking whether data exists in the model.
     * Used on startup to show an indicator or auto-load.
     * @param {boolean} hasData   - True if logic graph data exists in the model
     * @param {string}  projectId - Document path (or title for unsaved docs)
     */
    window.receiveDataCheck = function(hasData, projectId) {
        // Clear stale localStorage when the user switches to a different project
        var storedProject = localStorage.getItem('ctr_project_id');
        if (projectId) {
            if (storedProject && storedProject !== projectId) {
                console.log('[CTR Bridge] Project changed from', storedProject, 'to', projectId, '— clearing stale data.');
                localStorage.removeItem('ctr_graph_data_v5');
                localStorage.removeItem('ctr_dirty_state');
            }
            localStorage.setItem('ctr_project_id', projectId);
        }

        if (hasData) {
            // Check if localStorage already has data (e.g., from a tab switch).
            // If it does, the local data is more recent than the model and we
            // should NOT overwrite it with a model load.  Only auto-load from
            // the model on a fresh window open (no localStorage data yet).
            var existingLocal = localStorage.getItem('ctr_graph_data_v5');
            var hasLocalData = false;
            if (existingLocal) {
                try {
                    var parsed = JSON.parse(existingLocal);
                    hasLocalData = parsed.nodes && parsed.nodes.length > 0;
                } catch (e) { /* ignore parse errors */ }
            }

            if (hasLocalData) {
                // Tab switch or page reload — keep local data, skip model load
                console.log('[CTR Bridge] Local data exists — skipping auto-load from model.');
                // Auto-center nodes (graph visualizer only)
                if (typeof fitToView === 'function') {
                    requestAnimationFrame(function() { fitToView(); });
                }
                if (typeof CTRCache !== 'undefined') {
                    CTRCache.markAllClean();
                }
            } else {
                // Fresh window open with no local data — load from model
                if (typeof CTRCache !== 'undefined') {
                    CTRCache.markAllClean();
                }
                window.chrome.webview.postMessage(JSON.stringify({ type: 'loadFromModel' }));
            }
        } else {
            // New project with no data — clear any leftover data from previous project
            localStorage.removeItem('ctr_graph_data_v5');
            localStorage.removeItem('ctr_dirty_state');
            if (typeof CTRCache !== 'undefined') {
                CTRCache.markAllClean();
            }
        }
    };

    // -------------------------------------------------------------------------
    // 5. INTERCEPT DUPLICATE MODAL "Continue" TO SAVE TO MODEL
    // -------------------------------------------------------------------------

    // If the user previously clicked "Save to Model" and got a duplicate warning,
    // the duplicate modal's "Continue" button should save to model instead of file.
    const origContinueFn = window.continueSaveWithDuplicates;
    if (typeof origContinueFn === 'function') {
        window.continueSaveWithDuplicates = function() {
            if (window._pendingModelSave) {
                const registry = window._pendingModelSave;
                window._pendingModelSave = null;

                if (typeof showToast === 'function') {
                    showToast('Saving to Revit model (with duplicates)...', 'info');
                }

                window.chrome.webview.postMessage(JSON.stringify({
                    type: 'saveToModel',
                    data: registry
                }));

                // Close the duplicate modal
                if (typeof closeDuplicateModal === 'function') {
                    closeDuplicateModal();
                }
            } else {
                // Fall back to original file-based save
                origContinueFn();
            }
        };
    }

    // -------------------------------------------------------------------------
    // 6. LISTEN FOR MESSAGES FROM C# (optional, for future commands)
    // -------------------------------------------------------------------------

    window.chrome.webview.addEventListener('message', function(event) {
        try {
            const msg = JSON.parse(event.data);
            switch (msg.type) {
                case 'loadData':
                    receiveFromRevit(msg.data);
                    break;
                case 'status':
                    receiveStatus(msg.message, msg.statusType);
                    break;
                default:
                    console.log('[CTR Bridge] Received:', msg.type);
            }
        } catch (e) {
            console.warn('[CTR Bridge] Failed to parse message:', e);
        }
    });

    // -------------------------------------------------------------------------
    // 7. NOTIFY C# THAT THE BRIDGE IS READY
    // -------------------------------------------------------------------------

    window.chrome.webview.postMessage(JSON.stringify({ type: 'bridgeReady' }));
    console.log('[CTR Bridge] Revit interop bridge initialized successfully.');

})();
