// =============================================================================
// CTR Option Graph Editor — Main Script
// =============================================================================
// Extracted from the original inline <script> block in option_graph_editor.html.
// Defines the graph editor state, rendering, node/connection logic, and modals.
//
// NOT IIFE-wrapped — database_integration.js and option_graph_editor_enhancements.js
// patch this file's top-level functions (renderAll, pushUndo, etc.). That only
// works while those functions live at script scope. The other three tabs (Tree,
// Database Manager, Action Builder) ARE IIFE-wrapped to isolate their identifiers
// from each other; this file is the intentional exception. Its `let`-declared
// names (nodes, openEditModal, etc.) live at script scope but no longer collide
// with anyone because the other tabs' equivalents are now contained inside IIFEs.
//
// Companion files (load order matters):
//   1. option_graph_editor.js                    ← this file
//   2. database_integration.js                   ← uses functions defined above
//   3. option_graph_editor_enhancements.js       ← Undo/Redo, magnetic snap, ELK layout
// =============================================================================

        // ============================================
        // SIDEBAR ACCORDION
        // ============================================
        function toggleSidebarSection(id) {
            const section = document.getElementById(id);
            if (section) section.classList.toggle('collapsed');
        }

        // ============================================
        // FILE DROPDOWN MENU (top-left of the Graph toolbar)
        // ============================================
        // The five inline handlers below are the menu items. Each runs its
        // action and closes the dropdown. menuLoadFromModel / menuSaveToModel
        // resolve to the bridge-defined window.{load,save}ToModel which only
        // exist in WebView2 — in standalone mode they show a friendly toast.
        function toggleFileMenu(ev) {
            const dd = document.getElementById('file-menu-dropdown');
            if (!dd) return;
            dd.hidden = !dd.hidden;
            if (ev) ev.stopPropagation();
        }
        function closeFileMenu() {
            const dd = document.getElementById('file-menu-dropdown');
            if (dd) dd.hidden = true;
        }
        function menuLoadFromModel() {
            closeFileMenu();
            if (typeof window.loadFromModel === 'function') {
                window.loadFromModel();
            } else {
                showToast('Load from Model is only available inside Revit.', 'warning');
            }
        }
        function menuSaveToModel() {
            closeFileMenu();
            if (typeof window.saveToModel === 'function') {
                window.saveToModel();
            } else if (typeof CTRCache !== 'undefined' && CTRCache.saveToModel) {
                CTRCache.saveToModel();
            } else {
                showToast('Save to Model is only available inside Revit.', 'warning');
            }
        }
        function menuImportJSON() {
            closeFileMenu();
            // Always file-system import — the bridge no longer remaps this.
            const input = document.getElementById('file-input');
            if (input) input.click();
        }
        function menuExportJSON() {
            closeFileMenu();
            // Force the file-system download path even in WebView2 (the
            // original saveToFile() short-circuits to Save-to-Model when
            // isWebView2() is true, which is what menuSaveToModel handles).
            try {
                const duplicates = (typeof checkForDuplicates === 'function')
                    ? checkForDuplicates() : [];
                const registry = exportToRegistry();
                if (duplicates.length > 0) {
                    pendingExport = registry;
                    if (typeof openDuplicateModal === 'function') openDuplicateModal(duplicates);
                    return;
                }
                const json = JSON.stringify(registry, null, 2);
                const blob = new Blob([json], { type: 'application/json' });
                const url = URL.createObjectURL(blob);
                const a = document.createElement('a');
                a.href = url;
                a.download = currentFileName || 'ctr-graph.json';
                a.click();
                URL.revokeObjectURL(url);
                showToast('Exported: ' + (currentFileName || 'ctr-graph.json'), 'success');
                if (typeof saveToLocalStorage === 'function') saveToLocalStorage();
            } catch (e) {
                console.error('Export JSON failed:', e);
                showToast('Export failed — see console.', 'error');
            }
        }
        function menuClearGraph() {
            closeFileMenu();
            if (typeof closeGraph === 'function') closeGraph();
        }
        // Close the menu when clicking outside or on any item.
        document.addEventListener('click', function(e) {
            const dd = document.getElementById('file-menu-dropdown');
            if (!dd || dd.hidden) return;
            const menu = document.getElementById('file-menu');
            if (!menu) return;
            if (e.target.closest('.menu-item') || !menu.contains(e.target)) {
                closeFileMenu();
            }
        });

        // ============================================
        // STATE
        // ============================================
        
        let nodes = [];
        let groups = [];  // v5: Group containers
        let connections = [];
        let _loadedOptionValues = {};  // Preserves DB Manager fields (HostElementId, Width, Height) across saves
        let selectedNode = null;
        let selectedNodes = []; // Multi-select array
        let selectedGroup = null;  // v5: Currently selected group
        let selectedConnection = null;
        let editingNode = null;
        let editingGroup = null;  // v5: Group being edited
        let editingConnection = null;
        let draggingNode = null;
        let draggingGroup = null;  // v5: Group being dragged
        let resizingGroup = null;  // v5: Group being resized
        let draggingPort = null;
        let dragOffset = { x: 0, y: 0 };
        let dragOffsets = {}; // Store offsets for each selected node during multi-drag
        let canvasOffset = { x: 0, y: 0 };
        let canvasZoom = 1;
        let isPanning = false;
        let panStart = { x: 0, y: 0 };
        let nodeIdCounter = 1;
        let groupIdCounter = 1;  // v5: Counter for groups
        let connectionIdCounter = 1;
        let previewLine = { active: false, startX: 0, startY: 0 };
        
        // Marquee selection state
        let isMarqueeSelecting = false;
        let justFinishedMarquee = false;  // Flag to prevent click from clearing selection
        let marqueeStart = { x: 0, y: 0 };
        let marqueeEnd = { x: 0, y: 0 };
        
        // v5: Clipboard for copy/paste
        let clipboard = { nodes: [], connections: [], groups: [] };
        
        // v5: Pending export for duplicate warning
        let pendingExport = null;
        
        // File handle for saving back to original file
        let currentFileName = 'options_registry.json';
        
        // ============================================
        // INITIALIZATION
        // ============================================
        
        function init() {
            try {
                // Load saved theme preference
                loadTheme();
                
                setupCanvasInteraction();
                setupKeyboardShortcuts();  // v5: Add keyboard shortcuts
                
                // Check for initial data from pyRevit
                if (window.INITIAL_REGISTRY) {
                    loadFromRegistry(window.INITIAL_REGISTRY);
                    if (window.INITIAL_FILENAME) {
                        currentFileName = window.INITIAL_FILENAME;
                    }
                }
                
                // Try loading from localStorage (v5 format)
                const saved = localStorage.getItem('ctr_graph_data_v5');
                if (saved && nodes.length === 0) {
                    try {
                        const data = JSON.parse(saved);
                        // Filter out any legacy value nodes
                        nodes = (data.nodes || []).filter(n => n.type !== 'value');
                        groups = data.groups || [];  // v5: Load groups
                        // Filter out connections that reference value nodes
                        const nodeIds = new Set(nodes.map(n => n.id));
                        const rawConns = data.connections || [];
                        connections = collapseToNodeLevelConnections(
                            rawConns.filter(c =>
                                nodeIds.has(c.from.nodeId) && nodeIds.has(c.to.nodeId)
                            )
                        );
                        console.log('[Graph init] Loaded from localStorage:', nodes.length, 'nodes,', rawConns.length, 'raw connections,', connections.length, 'valid connections');
                        if (rawConns.length !== connections.length) {
                            console.warn('[Graph init] Filtered out', rawConns.length - connections.length, 'connections with invalid node refs');
                            rawConns.forEach(function(c) {
                                if (!nodeIds.has(c.from.nodeId) || !nodeIds.has(c.to.nodeId)) {
                                    console.warn('  Dropped:', c.id, 'from:', c.from.nodeId, 'to:', c.to.nodeId);
                                }
                            });
                        }
                        nodeIdCounter = data.nodeIdCounter || nodes.length + 1;
                        groupIdCounter = data.groupIdCounter || groups.length + 1;  // v5
                        connectionIdCounter = data.connectionIdCounter || connections.length + 1;
                        renderAll();
                    } catch (e) {
                        console.warn('Failed to load saved data:', e);
                    }
                }
                
                // Update button labels for WebView2 mode and add Import JSON button
                if (isWebView2()) {
                    const saveBtn = document.getElementById('btn-save-graph');
                    if (saveBtn) saveBtn.textContent = '\uD83D\uDCBE Save to Model';
                    const loadBtn = document.getElementById('btn-load-graph');
                    if (loadBtn) {
                        loadBtn.textContent = '\uD83D\uDCE5 Load from Model';
                        // Add a separate Import JSON button for file-based import
                        const importBtn = document.createElement('button');
                        importBtn.className = loadBtn.className;
                        importBtn.textContent = '\uD83D\uDCC2 Import JSON';
                        importBtn.onclick = function() { document.getElementById('file-input').click(); };
                        loadBtn.parentNode.insertBefore(importBtn, loadBtn.nextSibling);
                    }
                }

                // Hide loading, show app
                document.getElementById('loading-screen').classList.add('hidden');
                document.getElementById('app').style.display = 'flex';

                renderAll();
                updateCloseButton();
                addFlowToggleButton();
                // Auto-center nodes after layout is computed (double rAF ensures paint)
                requestAnimationFrame(function() {
                    requestAnimationFrame(function() { fitToView(); });
                });

                // Register save handler so tab switches persist in-memory state
                if (typeof CTRCache !== 'undefined') {
                    CTRCache.registerTabSave(saveToLocalStorage, 'graph');
                }

            } catch (error) {
                console.error('Init error:', error);
                document.getElementById('loading-screen').innerHTML =
                    '<div style="color: #ef4444;">Error: ' + error.message + '</div>';
            }
        }
		
		// ============================================
		// REVIT INTEROP: Receive data from C# host
		// ============================================

		/**
		 * Called by the C# WebView2 host when loading data from Extensible Storage.
		 * @param {Object} data - The registry object (Options, SubOptions, Groups, GraphLayout)
		 */
		function receiveFromRevit(data) {
			if (!data) {
				showToast('No Logic Graph data found in model.', 'warning');
				return;
			}

			if (data.Options || data.GraphLayout) {
				loadFromRegistry(data);
				hideImportIndicator();
				showToast('Loaded from Revit model!', 'success');
				saveToLocalStorage();
				requestAnimationFrame(function() { fitToView(); });
			} else {
				showToast('Invalid data received from model.', 'error');
			}
		}

		/**
		 * Called by the C# host to display status/error messages.
		 * @param {string} message - The status message
		 * @param {string} type    - 'success' | 'error' | 'warning' | 'info'
		 */
		function receiveStatus(message, type) {
			showToast(message, type || 'info');
		}

		/**
		 * Called by the C# host on startup to indicate whether data exists in the model.
		 * In SPA mode interop_bridge.js overrides window.receiveDataCheck with the
		 * auto-load variant, but it injects after page navigation so there is a brief
		 * window where this function is what's on window. Kept as a no-op so the
		 * old "click Load from Model" toast doesn't fire — the bridge auto-loads.
		 * @param {boolean} hasData - True if logic graph data exists in the current model
		 */
		function receiveDataCheck(hasData) {
			// no-op — bridge handles the real flow
		}
        
        // ============================================
        // THEME MANAGEMENT
        // ============================================
        
        function loadTheme() {
            const savedTheme = localStorage.getItem('ctr-theme');
            if (savedTheme === 'dark') {
                document.documentElement.setAttribute('data-theme', 'dark');
            }
        }
        
        function toggleTheme() {
            const currentTheme = document.documentElement.getAttribute('data-theme');
            const newTheme = currentTheme === 'dark' ? 'light' : 'dark';
            
            if (newTheme === 'dark') {
                document.documentElement.setAttribute('data-theme', 'dark');
            } else {
                document.documentElement.removeAttribute('data-theme');
            }
            
            localStorage.setItem('ctr-theme', newTheme);
            renderAll();
        }
        
        // ============================================
        // KEYBOARD SHORTCUTS (v5)
        // ============================================
        
        function setupKeyboardShortcuts() {
            document.addEventListener('keydown', (e) => {
                // Ignore if typing in input
                if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA' || e.target.tagName === 'SELECT') {
                    return;
                }
                
                // Ctrl+C - Copy
                if ((e.ctrlKey || e.metaKey) && e.key === 'c') {
                    e.preventDefault();
                    copySelectedNodes();
                }
                
                // Ctrl+V - Paste
                if ((e.ctrlKey || e.metaKey) && e.key === 'v') {
                    e.preventDefault();
                    pasteNodes();
                }
                
                // Ctrl+G - Group
                if ((e.ctrlKey || e.metaKey) && e.key === 'g') {
                    e.preventDefault();
                    groupSelectedNodes();
                }
                
                // Ctrl+A - Select All
                if ((e.ctrlKey || e.metaKey) && e.key === 'a') {
                    e.preventDefault();
                    selectedNodes = [...nodes];
                    if (nodes.length > 0) selectedNode = nodes[0];
                    renderAll();
                    showToast(`Selected ${nodes.length} nodes`);
                }
                
                // Delete/Backspace
                if (e.key === 'Delete' || e.key === 'Backspace') {
                    if (selectedNodes.length > 0 || selectedNode || selectedGroup) {
                        e.preventDefault();
                        deleteSelectedNode();
                    }
                }
                
                // Escape - Deselect
                if (e.key === 'Escape') {
                    selectedNode = null;
                    selectedNodes = [];
                    selectedGroup = null;
                    selectedConnection = null;
                    hideContextMenu();
                    renderAll();
                }
            });
        }
        
        // ============================================
        // COPY / PASTE (v5)
        // ============================================
        
        function copySelectedNodes() {
            const nodesToCopy = selectedNodes.length > 0 ? selectedNodes : (selectedNode ? [selectedNode] : []);
            
            if (nodesToCopy.length === 0) {
                showToast('No nodes selected to copy');
                return;
            }
            
            const nodeIds = new Set(nodesToCopy.map(n => n.id));
            
            // Copy nodes
            clipboard.nodes = nodesToCopy.map(n => JSON.parse(JSON.stringify(n)));
            
            // Copy connections between selected nodes (preserves logic status)
            clipboard.connections = connections
                .filter(c => nodeIds.has(c.from.nodeId) && nodeIds.has(c.to.nodeId))
                .map(c => JSON.parse(JSON.stringify(c)));
            
            showClipboardIndicator(`Copied ${clipboard.nodes.length} node(s)`);
            showToast(`Copied ${clipboard.nodes.length} node(s) with ${clipboard.connections.length} connection(s)`);
        }
        
        function pasteNodes() {
            if (clipboard.nodes.length === 0) {
                showToast('Clipboard is empty');
                return;
            }
            
            const idMapping = {}; // Old ID -> New ID
            const newNodes = [];
            
            // Create new nodes with offset
            clipboard.nodes.forEach(origNode => {
                const newNode = JSON.parse(JSON.stringify(origNode));
                const newId = origNode.type + '-' + (nodeIdCounter++);
                idMapping[origNode.id] = newId;
                
                newNode.id = newId;
                newNode.x += 40;
                newNode.y += 40;
                newNode.code = newNode.code + '-Copy';
                
                nodes.push(newNode);
                newNodes.push(newNode);
            });
            
            // Create new connections with mapped IDs (preserves type/logic)
            clipboard.connections.forEach(origConn => {
                const newConn = JSON.parse(JSON.stringify(origConn));
                newConn.id = 'conn-' + (connectionIdCounter++);
                newConn.from.nodeId = idMapping[origConn.from.nodeId];
                newConn.to.nodeId = idMapping[origConn.to.nodeId];
                
                if (newConn.from.nodeId && newConn.to.nodeId) {
                    connections.push(newConn);
                }
            });
            
            // Select pasted nodes
            selectedNodes = newNodes;
            selectedNode = newNodes[0];
            
            renderAll();
            saveToLocalStorage();
            showToast(`Pasted ${newNodes.length} node(s)`);
        }
        
        function showClipboardIndicator(message) {
            const indicator = document.getElementById('clipboard-indicator');
            indicator.textContent = message;
            indicator.classList.add('show');
            
            setTimeout(() => {
                indicator.classList.remove('show');
            }, 2000);
        }
        
        // ============================================
        // CANVAS INTERACTION
        // ============================================
        
        function setupCanvasInteraction() {
            const canvas = document.getElementById('graph-canvas');
            const inner = document.getElementById('canvas-inner');
            
            // Pan with middle mouse, marquee select with left click on empty space
            canvas.addEventListener('mousedown', (e) => {
                // Middle mouse button always pans
                if (e.button === 1) {
                    isPanning = true;
                    panStart = { x: e.clientX - canvasOffset.x, y: e.clientY - canvasOffset.y };
                    canvas.style.cursor = 'grabbing';
                    e.preventDefault();
                    return;
                }
                
                // Left click on empty space - start marquee selection
                if (e.button === 0 && (e.target === inner || e.target === canvas || e.target.tagName === 'svg' || e.target.classList.contains('connections-layer'))) {
                    const rect = canvas.getBoundingClientRect();
                    const x = (e.clientX - rect.left - canvasOffset.x) / canvasZoom;
                    const y = (e.clientY - rect.top - canvasOffset.y) / canvasZoom;
                    
                    isMarqueeSelecting = true;
                    marqueeStart = { x, y };
                    marqueeEnd = { x, y };
                    
                    // Clear selection unless Ctrl is held
                    if (!e.ctrlKey && !e.metaKey) {
                        selectedNodes = [];
                        selectedNode = null;
                    }
                    
                    updateMarqueeRect();
                    e.preventDefault();
                }
            });
            
            canvas.addEventListener('mousemove', (e) => {
                if (isPanning) {
                    canvasOffset.x = e.clientX - panStart.x;
                    canvasOffset.y = e.clientY - panStart.y;
                    updateCanvasTransform();
                }
                
                if (isMarqueeSelecting) {
                    const rect = canvas.getBoundingClientRect();
                    const x = (e.clientX - rect.left - canvasOffset.x) / canvasZoom;
                    const y = (e.clientY - rect.top - canvasOffset.y) / canvasZoom;
                    marqueeEnd = { x, y };
                    updateMarqueeRect();
                    highlightNodesInMarquee();
                }
                
                // v5: Group dragging
                if (draggingGroup) {
                    const rect = canvas.getBoundingClientRect();
                    const x = (e.clientX - rect.left - canvasOffset.x) / canvasZoom - dragOffset.x;
                    const y = (e.clientY - rect.top - canvasOffset.y) / canvasZoom - dragOffset.y;
                    
                    const newX = Math.round(x / 10) * 10;
                    const newY = Math.round(y / 10) * 10;
                    const deltaX = newX - draggingGroup.x;
                    const deltaY = newY - draggingGroup.y;
                    
                    // Move group
                    draggingGroup.x = newX;
                    draggingGroup.y = newY;
                    
                    // Move contained nodes with the group
                    (draggingGroup.nodeIds || []).forEach(nodeId => {
                        const node = nodes.find(n => n.id === nodeId);
                        if (node) {
                            node.x += deltaX;
                            node.y += deltaY;
                        }
                    });
                    
                    renderAll();
                }
                
                // v5: Group resizing
                if (resizingGroup) {
                    const rect = canvas.getBoundingClientRect();
                    const x = (e.clientX - rect.left - canvasOffset.x) / canvasZoom;
                    const y = (e.clientY - rect.top - canvasOffset.y) / canvasZoom;
                    
                    resizingGroup.width = Math.max(200, Math.round((x - resizingGroup.x) / 10) * 10);
                    resizingGroup.height = Math.max(100, Math.round((y - resizingGroup.y) / 10) * 10);
                    
                    renderAll();
                }
                
                if (draggingNode) {
                    const rect = canvas.getBoundingClientRect();
                    const x = (e.clientX - rect.left - canvasOffset.x) / canvasZoom - dragOffset.x;
                    const y = (e.clientY - rect.top - canvasOffset.y) / canvasZoom - dragOffset.y;

                    // Calculate delta from dragging node's original position
                    const newX = Math.round(x / 10) * 10;
                    const newY = Math.round(y / 10) * 10;
                    const deltaX = newX - draggingNode.x;
                    const deltaY = newY - draggingNode.y;

                    // Move all selected nodes together
                    if (selectedNodes.length > 1 && selectedNodes.includes(draggingNode)) {
                        selectedNodes.forEach(node => {
                            node.x += deltaX;
                            node.y += deltaY;
                        });
                    } else {
                        draggingNode.x = newX;
                        draggingNode.y = newY;
                    }
                    renderAll();
                }
                
                if (previewLine.active) {
                    updatePreviewLine(e);
                }
            });
            
            canvas.addEventListener('mouseup', (e) => {
                isPanning = false;
                canvas.style.cursor = 'default';
                
                if (isMarqueeSelecting) {
                    finishMarqueeSelection();
                    isMarqueeSelecting = false;
                    justFinishedMarquee = true;  // Prevent click from clearing selection
                    document.getElementById('marquee-selection').classList.remove('active');
                }
                
                if (draggingNode) {
                    // v5: Check if node should be added to or removed from groups
                    updateNodeGroupMembership(draggingNode);
                    draggingNode = null;
                    saveToLocalStorage();
                    renderAll();
                }
                
                // v5: Clean up group dragging/resizing
                if (draggingGroup) {
                    draggingGroup = null;
                    saveToLocalStorage();
                }
                
                if (resizingGroup) {
                    resizingGroup = null;
                    saveToLocalStorage();
                }
                
                if (previewLine.active) {
                    previewLine.active = false;
                    document.getElementById('preview-line').setAttribute('d', '');
                    draggingPort = null;
                }
            });
            
            canvas.addEventListener('mouseleave', () => {
                if (previewLine.active) {
                    previewLine.active = false;
                    document.getElementById('preview-line').setAttribute('d', '');
                    draggingPort = null;
                }
                if (isMarqueeSelecting) {
                    finishMarqueeSelection();
                    isMarqueeSelecting = false;
                    justFinishedMarquee = true;
                    document.getElementById('marquee-selection').classList.remove('active');
                }
            });
            
            // Zoom with scroll - centered on mouse cursor
            canvas.addEventListener('wheel', (e) => {
                e.preventDefault();
                
                const rect = canvas.getBoundingClientRect();
                // Mouse position relative to canvas viewport
                const mouseX = e.clientX - rect.left;
                const mouseY = e.clientY - rect.top;
                
                // Calculate the point in world coordinates (before zoom)
                const worldX = (mouseX - canvasOffset.x) / canvasZoom;
                const worldY = (mouseY - canvasOffset.y) / canvasZoom;
                
                // Apply zoom
                const delta = e.deltaY > 0 ? 0.9 : 1.1;
                const newZoom = Math.max(0.01, Math.min(2, canvasZoom * delta));
                
                // Adjust offset to keep the world point under the mouse
                canvasOffset.x = mouseX - worldX * newZoom;
                canvasOffset.y = mouseY - worldY * newZoom;
                
                canvasZoom = newZoom;
                updateCanvasTransform();
                updateZoomIndicator();
            });
            
            // Context menu
            canvas.addEventListener('contextmenu', (e) => {
                e.preventDefault();
                // Show context menu if anything is selected
                if (selectedNode || selectedNodes.length > 0 || selectedGroup) {
                    showContextMenu(e.clientX, e.clientY);
                } else {
                    // Show empty canvas context menu
                    showContextMenu(e.clientX, e.clientY);
                }
            });
            
            // Click to deselect
            canvas.addEventListener('click', (e) => {
                // Skip deselect if we just finished marquee selection
                if (justFinishedMarquee) {
                    justFinishedMarquee = false;
                    return;
                }
                
                if (e.target === inner || e.target === canvas || e.target.tagName === 'svg') {
                    selectedNode = null;
                    selectedNodes = [];
                    selectedGroup = null;
                    selectedConnection = null;
                    hideContextMenu();
                    renderAll();
                }
            });
            
            // Keyboard shortcuts
            document.addEventListener('keydown', (e) => {
                if (e.key === 'Delete') {
                    if (selectedConnection && !editingNode && !editingConnection) {
                        deleteConnection(selectedConnection.id);
                        selectedConnection = null;
                        showToast('Connection deleted');
                    } else if ((selectedNode || selectedNodes.length > 0) && !editingNode && !editingConnection) {
                        deleteSelectedNode();
                    }
                }
                if (e.key === 'Escape') {
                    // Inside a flyout field Escape just leaves the field —
                    // closing the flyout (and losing edits) takes Cancel.
                    const tag = e.target && e.target.tagName;
                    if (editingNode && (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT')) {
                        e.target.blur();
                    } else {
                        closeModal();
                    }
                    closeConnectionModal();
                    hideContextMenu();
                    if (previewLine.active) {
                        previewLine.active = false;
                        document.getElementById('preview-line').setAttribute('d', '');
                        draggingPort = null;
                    }
                    // Clear selection
                    if (!editingNode && !editingConnection) {
                        selectedNodes = [];
                        selectedNode = null;
                        selectedConnection = null;
                        renderAll();
                    }
                }
                // Ctrl+A to select all
                if ((e.ctrlKey || e.metaKey) && e.key === 'a' && !editingNode && !editingConnection) {
                    e.preventDefault();
                    selectedNodes = [...nodes];
                    selectedNode = nodes.length > 0 ? nodes[0] : null;
                    renderAll();
                }
            });
        }
        
        function updateCanvasTransform() {
            const inner = document.getElementById('canvas-inner');
            inner.style.transform = `translate(${canvasOffset.x}px, ${canvasOffset.y}px) scale(${canvasZoom})`;
            // Keep the viewport grid synced with the canvas pan/zoom so the
            // cells appear to stick to world coordinates instead of the screen.
            // Grid lives on .graph-canvas (static viewport) so it tiles
            // infinitely as the user pans.
            const canvasEl = document.getElementById('graph-canvas');
            if (canvasEl) {
                const cell = 40 * canvasZoom;
                canvasEl.style.backgroundSize = `${cell}px ${cell}px`;
                canvasEl.style.backgroundPosition =
                    `${canvasOffset.x}px ${canvasOffset.y}px`;
            }
            // Dynamically expand canvas to cover all nodes plus generous padding
            if (nodes.length > 0) {
                const nodeW = 280;
                let maxX = 0, maxY = 0;
                nodes.forEach(n => {
                    const nh = 100 + (n.values ? n.values.length : 0) * 35;
                    if (n.x + nodeW > maxX) maxX = n.x + nodeW;
                    if (n.y + nh > maxY) maxY = n.y + nh;
                });
                const needed = Math.max(maxX, maxY) + 5000;
                const current = parseInt(inner.style.width) || 20000;
                if (needed > current) {
                    inner.style.width = needed + 'px';
                    inner.style.height = needed + 'px';
                    // Also resize the SVG overlay
                    const svg = document.getElementById('connections-svg');
                    if (svg) {
                        svg.setAttribute('width', needed);
                        svg.setAttribute('height', needed);
                    }
                }
            }
        }
        
        function updateZoomIndicator() {
            // zoom percentage display removed
        }
        
        // ============================================
        // MARQUEE SELECTION
        // ============================================
        
        function updateMarqueeRect() {
            const marquee = document.getElementById('marquee-selection');
            const left = Math.min(marqueeStart.x, marqueeEnd.x);
            const top = Math.min(marqueeStart.y, marqueeEnd.y);
            const width = Math.abs(marqueeEnd.x - marqueeStart.x);
            const height = Math.abs(marqueeEnd.y - marqueeStart.y);
            
            marquee.style.left = left + 'px';
            marquee.style.top = top + 'px';
            marquee.style.width = width + 'px';
            marquee.style.height = height + 'px';
            marquee.classList.add('active');
        }
        
        function highlightNodesInMarquee() {
            const left = Math.min(marqueeStart.x, marqueeEnd.x);
            const right = Math.max(marqueeStart.x, marqueeEnd.x);
            const top = Math.min(marqueeStart.y, marqueeEnd.y);
            const bottom = Math.max(marqueeStart.y, marqueeEnd.y);
            
            // Temporarily highlight nodes in marquee during drag
            nodes.forEach(node => {
                const el = document.querySelector(`[data-node-id="${node.id}"]`);
                if (!el) return;
                
                const nodeRight = node.x + el.offsetWidth;
                const nodeBottom = node.y + el.offsetHeight;
                
                // Check if node intersects with marquee
                const intersects = node.x < right && nodeRight > left && node.y < bottom && nodeBottom > top;
                
                if (intersects) {
                    el.classList.add('multi-selected');
                } else if (!selectedNodes.includes(node)) {
                    el.classList.remove('multi-selected');
                }
            });
        }
        
        function finishMarqueeSelection() {
            const left = Math.min(marqueeStart.x, marqueeEnd.x);
            const right = Math.max(marqueeStart.x, marqueeEnd.x);
            const top = Math.min(marqueeStart.y, marqueeEnd.y);
            const bottom = Math.max(marqueeStart.y, marqueeEnd.y);
            
            // Only select if marquee has some size
            if (Math.abs(marqueeEnd.x - marqueeStart.x) < 5 && Math.abs(marqueeEnd.y - marqueeStart.y) < 5) {
                // Treat as a click - clear selection
                selectedNodes = [];
                selectedNode = null;
                renderAll();
                return;
            }
            
            nodes.forEach(node => {
                const el = document.querySelector(`[data-node-id="${node.id}"]`);
                if (!el) return;
                
                const nodeRight = node.x + el.offsetWidth;
                const nodeBottom = node.y + el.offsetHeight;
                
                // Check if node intersects with marquee
                const intersects = node.x < right && nodeRight > left && node.y < bottom && nodeBottom > top;
                
                if (intersects && !selectedNodes.includes(node)) {
                    selectedNodes.push(node);
                }
            });
            
            // Set primary selectedNode to first in array
            if (selectedNodes.length > 0) {
                selectedNode = selectedNodes[0];
            }
            
            renderAll();
        }
        
        function isNodeSelected(node) {
            return selectedNodes.includes(node) || selectedNode === node;
        }
        
        // ============================================
        // NODE MANAGEMENT
        // ============================================
        
        function getViewCenter() {
            const canvas = document.getElementById('graph-canvas');
            const rect = canvas.getBoundingClientRect();
            // Calculate center of visible viewport in world coordinates
            const centerX = (rect.width / 2 - canvasOffset.x) / canvasZoom;
            const centerY = (rect.height / 2 - canvasOffset.y) / canvasZoom;
            return { x: centerX, y: centerY };
        }

        // Cascade new nodes diagonally when the target spot is already taken,
        // so rapid-fire Add Option / Add SubOption / Add Group don't stack on
        // top of each other. Snapped to the 10px grid.
        function findFreePlacementSlot(baseX, baseY) {
            const SNAP = 10;
            const STEP = 30;
            const MAX_TRIES = 30;
            const COLLISION_RADIUS = 40;
            const snap = (v) => Math.round(v / SNAP) * SNAP;
            for (let i = 0; i < MAX_TRIES; i++) {
                const x = snap(baseX + i * STEP);
                const y = snap(baseY + i * STEP);
                const hitNode = nodes.some(n =>
                    Math.abs(n.x - x) < COLLISION_RADIUS &&
                    Math.abs(n.y - y) < COLLISION_RADIUS
                );
                const hitGroup = groups.some(g =>
                    Math.abs(g.x - x) < COLLISION_RADIUS &&
                    Math.abs(g.y - y) < COLLISION_RADIUS
                );
                if (!hitNode && !hitGroup) return { x, y };
            }
            return { x: snap(baseX), y: snap(baseY) };
        }

        function addOptionNode() {
            const center = getViewCenter();
            const slot = findFreePlacementSlot(center.x - 110, center.y - 60);
            const node = {
                id: 'option-' + (nodeIdCounter++),
                type: 'option',
                x: slot.x,
                y: slot.y,
                code: 'NEW-OPTION',
                description: 'Option Description',
                category: 'STR',
                required: false,
                dependent: false,
                location: 'F',
                values: [
                    { name: 'Value 1', outputPorts: 1 },
                    { name: 'Value 2', outputPorts: 1 }
                ]
            };
            nodes.push(node);
            selectedNode = node;
            selectedNodes = [node];
            renderAll();
            saveToLocalStorage();
            showToast('Option node added');
        }

        function addSubOptionNode() {
            const center = getViewCenter();
            const slot = findFreePlacementSlot(center.x - 110, center.y - 60);
            const node = {
                id: 'suboption-' + (nodeIdCounter++),
                type: 'suboption',
                x: slot.x,
                y: slot.y,
                code: 'NEW-SUBOPTION',
                description: 'SubOption Description',
                category: 'STR',
                universal: true,
                required: false,
                dependent: false,
                location: 'F',
                values: [
                    { name: 'Value 1', outputPorts: 1 },
                    { name: 'Value 2', outputPorts: 1 }
                ]
            };
            nodes.push(node);
            selectedNode = node;
            selectedNodes = [node];
            renderAll();
            saveToLocalStorage();
            showToast('SubOption node added');
        }
        
        // ============================================
        // GROUP MANAGEMENT (v5)
        // ============================================
        
        function addGroupNode() {
            const center = getViewCenter();
            const slot = findFreePlacementSlot(center.x - 150, center.y - 100);
            const group = {
                id: 'group-' + (groupIdCounter++),
                type: 'group',
                x: slot.x,
                y: slot.y,
                width: 400,
                height: 300,
                code: 'NEW-GROUP',
                description: 'Group Description',
                category: 'STR',
                value: 'Group Value',
                nodeIds: [],
                childGroupIds: []
            };
            groups.push(group);
            selectedGroup = group;
            selectedNode = null;
            selectedNodes = [];
            renderAll();
            saveToLocalStorage();
            showToast('Group container added');
        }
        
        function groupSelectedNodes() {
            const nodesToGroup = selectedNodes.length > 0 ? selectedNodes : (selectedNode ? [selectedNode] : []);
            
            if (nodesToGroup.length === 0) {
                showToast('Select nodes to group first');
                hideContextMenu();
                return;
            }
            
            // Calculate bounding box
            let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
            nodesToGroup.forEach(node => {
                const values = normalizeValues(node.values);
                let nodeHeight = 80;
                values.forEach(v => {
                    const ports = v.outputPorts || 1;
                    nodeHeight += ports > 1 ? (ports * 24 + 16) : 35;
                });
                
                minX = Math.min(minX, node.x);
                minY = Math.min(minY, node.y);
                maxX = Math.max(maxX, node.x + 280);
                maxY = Math.max(maxY, node.y + nodeHeight);
            });
            
            const padding = 20;
            const group = {
                id: 'group-' + (groupIdCounter++),
                type: 'group',
                x: minX - padding,
                y: minY - padding,
                width: maxX - minX + padding * 2,
                height: maxY - minY + padding * 2 + 25, // Extra space for label at bottom
                code: 'NEW-GROUP',
                description: '',
                category: 'STR',
                value: '',
                nodeIds: nodesToGroup.map(n => n.id),
                childGroupIds: []
            };
            
            groups.push(group);
            selectedGroup = group;
            selectedNode = null;
            selectedNodes = [];
            renderAll();
            saveToLocalStorage();
            showToast(`Grouped ${nodesToGroup.length} node${nodesToGroup.length > 1 ? 's' : ''}`);
            hideContextMenu();
        }
        
        function ungroupSelectedNode() {
            if (!selectedGroup) {
                showToast('Select a group to ungroup');
                return;
            }
            
            groups = groups.filter(g => g.id !== selectedGroup.id);
            selectedGroup = null;
            renderAll();
            saveToLocalStorage();
            showToast('Group removed');
            hideContextMenu();
        }
        
        function deleteGroup(groupId) {
            groups = groups.filter(g => g.id !== groupId);
            if (selectedGroup && selectedGroup.id === groupId) {
                selectedGroup = null;
            }
            renderAll();
            saveToLocalStorage();
        }
        
        // ============================================
        // PORT MANAGEMENT (v5)
        // ============================================
        
        function normalizeValues(values) {
            if (!values) return [];
            return values.map(v => {
                if (typeof v === 'string') {
                    return { name: v, outputPorts: 1, inputPorts: 1, isBase: false };
                }
                return { name: v.name || v, outputPorts: v.outputPorts || 1, inputPorts: v.inputPorts || 1, isBase: v.isBase === true };
            });
        }
        
        function addOutputPort(nodeId, valueIndex) {
            const node = nodes.find(n => n.id === nodeId);
            if (!node || !node.values[valueIndex]) return;
            
            // Ensure value has proper structure
            if (typeof node.values[valueIndex] === 'string') {
                node.values[valueIndex] = { name: node.values[valueIndex], outputPorts: 1, inputPorts: 1 };
            }
            
            node.values[valueIndex].outputPorts = (node.values[valueIndex].outputPorts || 1) + 1;
            renderAll();
            saveToLocalStorage();
        }
        
        function removeOutputPort(nodeId, valueIndex) {
            const node = nodes.find(n => n.id === nodeId);
            if (!node || !node.values[valueIndex]) return;
            
            const currentPorts = node.values[valueIndex].outputPorts || 1;
            if (currentPorts <= 1) return;
            
            // Remove connections from the last port
            const lastPortIndex = currentPorts - 1;
            connections = connections.filter(c => {
                if (c.from.nodeId === nodeId && 
                    c.from.valueIndex === valueIndex && 
                    c.from.portIndex === lastPortIndex) {
                    return false;
                }
                return true;
            });
            
            node.values[valueIndex].outputPorts = currentPorts - 1;
            renderAll();
            saveToLocalStorage();
        }
        
        function addInputPort(nodeId, valueIndex) {
            const node = nodes.find(n => n.id === nodeId);
            if (!node || !node.values[valueIndex]) return;
            
            // Ensure value has proper structure
            if (typeof node.values[valueIndex] === 'string') {
                node.values[valueIndex] = { name: node.values[valueIndex], outputPorts: 1, inputPorts: 1 };
            }
            
            node.values[valueIndex].inputPorts = (node.values[valueIndex].inputPorts || 1) + 1;
            renderAll();
            saveToLocalStorage();
        }
        
        function removeInputPort(nodeId, valueIndex) {
            const node = nodes.find(n => n.id === nodeId);
            if (!node || !node.values[valueIndex]) return;
            
            const currentPorts = node.values[valueIndex].inputPorts || 1;
            if (currentPorts <= 1) return;
            
            // Remove connections to the last port
            const lastPortIndex = currentPorts - 1;
            connections = connections.filter(c => {
                if (c.to.nodeId === nodeId && 
                    c.to.valueIndex === valueIndex && 
                    c.to.portIndex === lastPortIndex) {
                    return false;
                }
                return true;
            });
            
            node.values[valueIndex].inputPorts = currentPorts - 1;
            renderAll();
            saveToLocalStorage();
        }
        
        // ============================================
        // NODE DELETION & UTILITIES
        // ============================================
        
        function deleteNode(nodeId) {
            nodes = nodes.filter(n => n.id !== nodeId);
            connections = connections.filter(c => c.from.nodeId !== nodeId && c.to.nodeId !== nodeId);
            
            // Remove from groups
            groups.forEach(g => {
                g.nodeIds = (g.nodeIds || []).filter(id => id !== nodeId);
            });
            
            if (selectedNode && selectedNode.id === nodeId) {
                selectedNode = null;
            }
            selectedNodes = selectedNodes.filter(n => n.id !== nodeId);
            renderAll();
            saveToLocalStorage();
        }
        
        function deleteConnection(connId) {
            connections = connections.filter(c => c.id !== connId);
            renderAll();
            saveToLocalStorage();
        }
        
        // Permutate: Connect matching outputs to inputs across 2 selected nodes
        function permutateConnections() {
            if (selectedNodes.length !== 2) {
                showToast('Select exactly 2 nodes to permutate', 'error');
                return;
            }

            // Determine which node is "from" (left/source) and which is "to" (right/target)
            // Based on x position - leftmost is source
            const [nodeA, nodeB] = selectedNodes;
            const fromNode = nodeA.x < nodeB.x ? nodeA : nodeB;
            const toNode = nodeA.x < nodeB.x ? nodeB : nodeA;

            // Check if node-level connection already exists between these two nodes
            const existingNodeLevel = connections.find(c =>
                c.from.valueIndex === 'node' && c.to.valueIndex === 'node' &&
                ((c.from.nodeId === fromNode.id && c.to.nodeId === toNode.id) ||
                 (c.from.nodeId === toNode.id && c.to.nodeId === fromNode.id))
            );
            if (existingNodeLevel) {
                showToast('Node-level connection already covers all values', 'info');
                return;
            }
            
            const fromValues = normalizeValues(fromNode.values);
            const toValues = normalizeValues(toNode.values);
            
            // Get the minimum count to connect
            const connectCount = Math.min(fromValues.length, toValues.length);
            
            if (connectCount === 0) {
                showToast('Nodes have no values to connect', 'error');
                return;
            }
            
            let connectionsCreated = 0;
            
            // Create connections for each matching value index
            for (let i = 0; i < connectCount; i++) {
                const fromVal = fromValues[i];
                const toVal = toValues[i];
                
                // Get port counts
                const fromOutputPorts = fromVal.outputPorts || 1;
                const toInputPorts = toVal.inputPorts || 1;
                
                // Connect matching ports (use minimum of available ports)
                const portConnectCount = Math.min(fromOutputPorts, toInputPorts);
                
                for (let p = 0; p < portConnectCount; p++) {
                    // Check if this connection already exists
                    const existingConn = connections.find(c => 
                        c.from.nodeId === fromNode.id && 
                        c.from.valueIndex === i &&
                        (c.from.portIndex || 0) === p &&
                        c.to.nodeId === toNode.id && 
                        c.to.valueIndex === i &&
                        (c.to.portIndex || 0) === p
                    );
                    
                    if (!existingConn) {
                        const conn = {
                            id: 'conn-' + (connectionIdCounter++),
                            type: 'default',
                            from: {
                                nodeId: fromNode.id,
                                valueIndex: i,
                                portIndex: p
                            },
                            to: {
                                nodeId: toNode.id,
                                valueIndex: i,
                                portIndex: p
                            }
                        };
                        connections.push(conn);
                        connectionsCreated++;
                    }
                }
            }
            
            if (connectionsCreated > 0) {
                renderAll();
                saveToLocalStorage();
                showToast(`Created ${connectionsCreated} connection${connectionsCreated > 1 ? 's' : ''}`);
            } else {
                showToast('All matching connections already exist', 'info');
            }
        }
        
        function toggleRequired() {
            if (selectedNode) {
                selectedNode.required = !selectedNode.required;
                renderAll();
                saveToLocalStorage();
                showToast(selectedNode.required ? 'Marked as Required' : 'Removed Required status');
            }
            hideContextMenu();
        }
        
        // Calculate connection status for individual value inputs within a node
        function getValueConnectionStatus(nodeId, valueIndex) {
            // Find connections targeting this specific value index, node-level (covers all values), or the node's main input
            const incomingConns = connections.filter(c => {
                if (c.to.nodeId !== nodeId) return false;
                // Match specific value index, node-level connections (cover all values), or include if targeting node generally
                if (valueIndex !== undefined) {
                    return c.to.valueIndex === valueIndex || c.to.valueIndex === undefined || c.to.valueIndex === 'node';
                }
                return true;
            });
            
            let isDependent = false;
            let hasAnd = false;
            let hasOr = false;
            
            incomingConns.forEach(conn => {
                if (conn.type === 'dependent') isDependent = true;
                if (conn.type === 'and') hasAnd = true;
                if (conn.type === 'or') hasOr = true;
            });
            
            return {
                dependent: isDependent,
                hasAnd: hasAnd,
                hasOr: hasOr
            };
        }
        
        // Calculate overall node status (any value has status)
        function getNodeConnectionStatus(nodeId) {
            const incomingConns = connections.filter(c => c.to.nodeId === nodeId);
            
            let isDependent = false;
            let hasAnd = false;
            let hasOr = false;
            
            incomingConns.forEach(conn => {
                if (conn.type === 'dependent') isDependent = true;
                if (conn.type === 'and') hasAnd = true;
                if (conn.type === 'or') hasOr = true;
            });
            
            return {
                dependent: isDependent,
                hasAnd: hasAnd,
                hasOr: hasOr
            };
        }
        
        // Get set of disabled value names for a node (from dependent connections' disabledValues)
        function getDisabledValuesForNode(nodeId) {
            const disabled = new Set();
            connections.forEach(conn => {
                if (conn.to.nodeId === nodeId && conn.type === 'dependent' && conn.disabledValues) {
                    conn.disabledValues.forEach(v => disabled.add(v));
                }
            });
            return disabled;
        }

        // ============================================
        // OPTION LOCATION (F/R/G/I)
        // ============================================
        // F = Front (front of home, per Settings "Front Faces")
        // R = Rear  (opposite of Front)
        // G = Garage (matches Settings "Garage Handing")
        // I = Interior (opposite of Garage)
        // Dependent options inherit Location from their parent (perpendicular
        // placement is handled by Generate Containers, not stored per-node).
        const LOCATION_VALUES = ['F', 'R', 'G', 'I'];
        // Fallback names only — the project can rename the four directions
        // (Edit dialog → Container Location "…"); see locationName().
        const LOCATION_NAMES = {
            'F': 'Front',
            'R': 'Rear',
            'G': 'Garage',
            'I': 'Interior'
        };

        // Project-wide display name for a location code. The CODE (F/R/G/I)
        // is what's stored and what the C# layout engine reads; only the name
        // is editable, and the spinner shows its first character.
        function locationName(code) {
            if (window.CTRCache && CTRCache.getLocationLabel) {
                const n = CTRCache.getLocationLabel(code);
                if (n) return n;
            }
            return LOCATION_NAMES[code] || code || 'Front';
        }

        function locationLetter(code) {
            const name = (locationName(code) || '').trim();
            return (name ? name.charAt(0) : (code || 'F')).toUpperCase();
        }

        // Resolve the effective Location for a node, walking back through
        // dependent connections to find the root parent's value.
        // Returns: { location, inherited, conflict, sourceCode }
        //   - inherited: true when value comes from a dependent parent
        //   - conflict:  true when a multi-parent SubOption's parents disagree
        //   - sourceCode: the parent code if inherited, else null
        function resolveEffectiveLocation(nodeId, visited) {
            visited = visited || new Set();
            const node = nodes.find(n => n.id === nodeId);
            if (!node) {
                return { location: 'F', inherited: false, conflict: false, sourceCode: null };
            }
            if (visited.has(nodeId)) {
                // cycle — fall back to own value
                return {
                    location: LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F',
                    inherited: false,
                    conflict: false,
                    sourceCode: null
                };
            }
            visited.add(nodeId);

            const depConns = connections.filter(c =>
                c.to.nodeId === nodeId && c.type === 'dependent'
            );

            if (depConns.length === 0) {
                return {
                    location: LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F',
                    inherited: false,
                    conflict: false,
                    sourceCode: null
                };
            }

            // Collect each parent's effective location
            const parentLocations = [];
            depConns.forEach(c => {
                const sourceNode = nodes.find(n => n.id === c.from.nodeId);
                if (!sourceNode) return;
                const parentInfo = resolveEffectiveLocation(c.from.nodeId, visited);
                parentLocations.push({ loc: parentInfo.location, code: sourceNode.code });
            });

            if (parentLocations.length === 0) {
                return {
                    location: LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F',
                    inherited: false,
                    conflict: false,
                    sourceCode: null
                };
            }

            const uniqueLocs = new Set(parentLocations.map(p => p.loc));
            if (uniqueLocs.size === 1) {
                return {
                    location: parentLocations[0].loc,
                    inherited: true,
                    conflict: false,
                    sourceCode: parentLocations[0].code
                };
            }

            // Multi-parent disagree: editable, mark as conflict
            return {
                location: LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F',
                inherited: false,
                conflict: true,
                sourceCode: null
            };
        }

        function cycleLocation(currentLetter, direction) {
            const idx = LOCATION_VALUES.indexOf(currentLetter);
            const safeIdx = idx === -1 ? 0 : idx;
            const newIdx = (safeIdx + direction + LOCATION_VALUES.length) % LOCATION_VALUES.length;
            return LOCATION_VALUES[newIdx];
        }

        function bumpLocation(nodeId, direction) {
            const node = nodes.find(n => n.id === nodeId);
            if (!node) return;
            const info = resolveEffectiveLocation(nodeId);
            if (info.inherited) return;  // grayed/disabled when inherited
            const current = LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F';
            node.location = cycleLocation(current, direction);
            renderAll();
            saveToLocalStorage();
        }

        function incrementLocation(nodeId) { bumpLocation(nodeId, 1); }
        function decrementLocation(nodeId) { bumpLocation(nodeId, -1); }

        // Render the Location spinner widget (right-aligned next to description).
        // Inherited (dependent) nodes show grayed letter with no arrows.
        // Conflict (multi-parent disagreement) shows a warning marker.
        function renderLocationSpinner(node) {
            const info = resolveEffectiveLocation(node.id);
            const letter = info.location;
            const fullName = locationName(letter);
            let cls = 'node-location-spinner';
            let tooltip = 'Location: ' + fullName + ' (' + letter + ')';
            if (info.inherited) {
                cls += ' inherited';
                tooltip = 'Location: ' + fullName + ' — inherited from ' + info.sourceCode;
            } else if (info.conflict) {
                cls += ' conflict';
                tooltip = 'Location: ' + fullName + ' — parents disagree, set explicitly';
            }
            const upBtn = info.inherited
                ? '<span class="loc-btn loc-up disabled">▲</span>'
                : '<button class="loc-btn loc-up" onclick="event.stopPropagation(); incrementLocation(\'' + node.id + '\')" title="Next">▲</button>';
            const downBtn = info.inherited
                ? '<span class="loc-btn loc-down disabled">▼</span>'
                : '<button class="loc-btn loc-down" onclick="event.stopPropagation(); decrementLocation(\'' + node.id + '\')" title="Previous">▼</button>';
            return '<div class="' + cls + '" title="' + tooltip + '">' +
                   '<span class="loc-display">' + locationLetter(letter) + '</span>' +
                   '<span class="loc-arrows">' + upBtn + downBtn + '</span>' +
                   '</div>';
        }

        function clearCanvas() {
            if (confirm('Are you sure you want to clear all nodes and connections?')) {
                resetGraphState();
                renderAll();
                saveToLocalStorage();
                showToast('Canvas cleared');
            }
        }

        function closeGraph() {
            if (confirm('Close this graph and clear all data? Unsaved changes will be lost.')) {
                resetGraphState();
                renderAll();
                saveToLocalStorage();
                showToast('Graph closed');
            }
        }

        function resetGraphState() {
            nodes = [];
            groups = [];
            connections = [];
            selectedNode = null;
            selectedNodes = [];
            selectedConnection = null;
            nodeIdCounter = 1;
            connectionIdCounter = 1;
            groupIdCounter = 1;
            currentFileName = 'options_registry.json';
            hideImportIndicator();
            updateCloseButton();
        }
        
        // ============================================
        // RENDERING
        // ============================================
        
        function renderGroups() {
            const inner = document.getElementById('canvas-inner');
            
            // Remove old groups
            inner.querySelectorAll('.graph-group').forEach(el => el.remove());
            
            groups.forEach(group => {
                // v5: Auto-resize based on contained nodes
                if (group.nodeIds && group.nodeIds.length > 0) {
                    autoResizeGroup(group);
                }
                
                const el = document.createElement('div');
                el.className = 'graph-group';
                
                if (selectedGroup && selectedGroup.id === group.id) {
                    el.className += ' selected';
                }
                
                el.style.left = group.x + 'px';
                el.style.top = group.y + 'px';
                el.style.width = group.width + 'px';
                el.style.height = group.height + 'px';
                el.dataset.groupId = group.id;
                
                // Bottom strip is the unified title + drag affordance.
                // Label sits inline inside the drag zone so clicking the
                // label's pill still drags the group (mousedown bubbles).
                el.innerHTML = `
                    <div class="group-drag-zone">
                        <div class="group-label">${group.code}</div>
                    </div>
                    <div class="group-resize-handle"></div>
                `;
                
                // Drag zone for moving group
                const dragZone = el.querySelector('.group-drag-zone');
                dragZone.addEventListener('mousedown', (e) => {
                    if (e.button !== 0) return;
                    
                    e.stopPropagation();
                    draggingGroup = group;
                    selectedGroup = group;
                    selectedNode = null;
                    selectedNodes = [];
                    
                    const canvas = document.getElementById('graph-canvas');
                    const rect = canvas.getBoundingClientRect();
                    const worldX = (e.clientX - rect.left - canvasOffset.x) / canvasZoom;
                    const worldY = (e.clientY - rect.top - canvasOffset.y) / canvasZoom;
                    dragOffset.x = worldX - group.x;
                    dragOffset.y = worldY - group.y;
                    
                    renderAll();
                });
                
                // Resize handle
                const resizeHandle = el.querySelector('.group-resize-handle');
                resizeHandle.addEventListener('mousedown', (e) => {
                    e.stopPropagation();
                    resizingGroup = group;
                    selectedGroup = group;
                });
                
                // Double-click on drag zone or label to edit
                dragZone.addEventListener('dblclick', (e) => {
                    openGroupEditModal(group);
                });
                
                el.querySelector('.group-label').addEventListener('dblclick', (e) => {
                    openGroupEditModal(group);
                });
                
                // Right-click on drag zone for context menu
                dragZone.addEventListener('contextmenu', (e) => {
                    e.preventDefault();
                    e.stopPropagation();
                    selectedGroup = group;
                    selectedNode = null;
                    selectedNodes = [];
                    showContextMenu(e.clientX, e.clientY);
                    renderAll();
                });
                
                inner.appendChild(el);
            });
        }
        
        // v5: Auto-resize group to fit contained nodes
        function autoResizeGroup(group) {
            if (!group.nodeIds || group.nodeIds.length === 0) return;
            
            let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
            let hasValidNodes = false;
            
            group.nodeIds.forEach(nodeId => {
                const node = nodes.find(n => n.id === nodeId);
                if (node) {
                    hasValidNodes = true;
                    const values = normalizeValues(node.values);
                    let nodeHeight = 80;
                    values.forEach(v => {
                        const ports = v.outputPorts || 1;
                        nodeHeight += ports > 1 ? (ports * 24 + 16) : 35;
                    });
                    
                    minX = Math.min(minX, node.x);
                    minY = Math.min(minY, node.y);
                    maxX = Math.max(maxX, node.x + 280);
                    maxY = Math.max(maxY, node.y + nodeHeight);
                }
            });
            
            if (hasValidNodes) {
                const padding = 25;
                group.x = minX - padding;
                group.y = minY - padding;
                group.width = maxX - minX + padding * 2;
                group.height = maxY - minY + padding * 2 + 25; // Extra for label
            }
        }
        
        // v5: Check if a node is inside a group's bounds and add it
        function updateGroupMembership() {
            groups.forEach(group => {
                nodes.forEach(node => {
                    const values = normalizeValues(node.values);
                    let nodeHeight = 80;
                    values.forEach(v => {
                        const ports = v.outputPorts || 1;
                        nodeHeight += ports > 1 ? (ports * 24 + 16) : 35;
                    });
                    
                    const nodeRight = node.x + 280;
                    const nodeBottom = node.y + nodeHeight;
                    
                    // Check if node center is inside group
                    const nodeCenterX = node.x + 140;
                    const nodeCenterY = node.y + nodeHeight / 2;
                    
                    const isInside = nodeCenterX >= group.x && 
                                     nodeCenterX <= group.x + group.width &&
                                     nodeCenterY >= group.y && 
                                     nodeCenterY <= group.y + group.height;
                    
                    if (isInside && !group.nodeIds.includes(node.id)) {
                        group.nodeIds.push(node.id);
                    } else if (!isInside && group.nodeIds.includes(node.id)) {
                        group.nodeIds = group.nodeIds.filter(id => id !== node.id);
                    }
                });
            });
        }
        
        function renderAll() {
            renderGroups();  // v5: Render groups first (behind nodes)
            renderNodes();
            updateToolbar();  // v5: Update toolbar state
            requestAnimationFrame(() => {
                renderConnections();
            });
        }
        
        function renderNodes() {
            const inner = document.getElementById('canvas-inner');
            
            // Remove old nodes
            inner.querySelectorAll('.graph-node').forEach(el => el.remove());
            
            // Render each node
            nodes.forEach(node => {
                const el = document.createElement('div');
                el.className = 'graph-node ' + node.type;
                
                // Calculate status from incoming connections
                const connectionStatus = getNodeConnectionStatus(node.id);
                
                // Add required class (manually set)
                if (node.required) el.className += ' required';
                
                // Add dependent class (auto-calculated from connections)
                if (connectionStatus.dependent) el.className += ' dependent';
                
                // Add AND/OR classes (auto-calculated from connections)
                if (connectionStatus.hasAnd) el.className += ' has-and';
                if (connectionStatus.hasOr) el.className += ' has-or';
                
                // Add selected class (single or multi-select)
                if (selectedNode && selectedNode.id === node.id) {
                    el.className += ' selected';
                } else if (selectedNodes.includes(node)) {
                    el.className += ' multi-selected';
                }
                
                el.style.left = node.x + 'px';
                el.style.top = node.y + 'px';
                el.dataset.nodeId = node.id;
                
                // Pass connection status to render functions
                if (node.type === 'option') {
                    el.innerHTML = renderOptionNode(node, connectionStatus);
                } else if (node.type === 'suboption') {
                    el.innerHTML = renderSubOptionNode(node, connectionStatus);
                }
                
                // Events
                el.addEventListener('mousedown', (e) => onNodeMouseDown(e, node));
                el.addEventListener('dblclick', (e) => {
                    if (!e.target.classList.contains('port') && !e.target.classList.contains('port-btn') && !e.target.classList.contains('loc-btn')) {
                        openEditModal(node);
                    }
                });
                el.addEventListener('click', (e) => {
                    // Ignore clicks on ports and port control buttons
                    if (!e.target.classList.contains('port') && !e.target.classList.contains('port-btn') && !e.target.classList.contains('loc-btn')) {
                        e.stopPropagation();
                        
                        // Ctrl+click or Shift+click to add/remove from multi-select
                        if (e.ctrlKey || e.metaKey || e.shiftKey) {
                            if (selectedNodes.includes(node)) {
                                // Remove from selection
                                selectedNodes = selectedNodes.filter(n => n !== node);
                                if (selectedNode === node) {
                                    selectedNode = selectedNodes.length > 0 ? selectedNodes[0] : null;
                                }
                            } else {
                                // Add to selection
                                selectedNodes.push(node);
                                if (!selectedNode) selectedNode = node;
                            }
                        } else {
                            // Regular click - select only this node
                            selectedNodes = [node];
                            selectedNode = node;
                        }
                        
                        selectedConnection = null;
                        hideContextMenu();
                        renderAll();
                    }
                });
                
                inner.appendChild(el);
                
                // Add port events
                el.querySelectorAll('.port').forEach(port => {
                    port.addEventListener('mousedown', (e) => onPortMouseDown(e, node, port.dataset));
                    port.addEventListener('mouseup', (e) => onPortMouseUp(e, node, port.dataset));
                    port.addEventListener('mouseenter', (e) => {
                        if (previewLine.active && port.dataset.portType === 'input') {
                            // Only highlight if same level (both node-level or both value-level)
                            const isNodePort = port.dataset.valueIndex === 'node';
                            const isDraggingNodePort = draggingPort && draggingPort.valueIndex === 'node';
                            if (isNodePort === !!isDraggingNodePort) {
                                port.style.transform = 'scale(1.6)';
                            }
                        }
                    });
                    port.addEventListener('mouseleave', (e) => {
                        port.style.transform = '';
                    });
                });
            });
        }
        
        function renderOptionNode(node, connectionStatus) {
            let valuesHtml = '';
            const values = normalizeValues(node.values);
            const disabledValues = getDisabledValuesForNode(node.id);

            values.forEach((val, idx) => {
                const valueStatus = getValueConnectionStatus(node.id, idx);
                const outputPorts = val.outputPorts || 1;
                const inputPorts = val.inputPorts || 1;
                const isDisabled = disabledValues.has(val.name);

                let rowClasses = 'node-value-row';
                if (isDisabled) rowClasses += ' value-disabled';
                if (valueStatus.dependent) rowClasses += ' value-dependent';
                if (valueStatus.hasAnd) rowClasses += ' value-and';
                if (valueStatus.hasOr) rowClasses += ' value-or';
                if (outputPorts > 1 || inputPorts > 1) rowClasses += ' has-multi-ports';
                
                let valueBadges = '';
                if (isDisabled) valueBadges += '<span class="value-badge disabled-badge">N/A</span>';
                if (valueStatus.dependent) valueBadges += '<span class="value-badge dependent">DEP</span>';
                if (valueStatus.hasAnd) valueBadges += '<span class="value-badge and-badge">AND</span>';
                if (valueStatus.hasOr) valueBadges += '<span class="value-badge or-badge">OR</span>';

                // Determine port color class based on connection status
                let portColorClass = 'option'; // default blue
                if (node.required) {
                    portColorClass = 'port-required';
                } else if (valueStatus.hasAnd || valueStatus.hasOr) {
                    portColorClass = 'port-logic';
                } else if (valueStatus.dependent) {
                    portColorClass = 'port-dependent';
                }

                // Input port(s) HTML
                let inputPortsHtml = '';
                if (inputPorts === 1) {
                    inputPortsHtml = `<div class="port input ${portColorClass} node-port-left" data-port-type="input" data-value-index="${idx}" data-port-index="0"></div>`;
                } else {
                    inputPortsHtml = `<div class="multi-port-wrapper input-wrapper">`;
                    for (let p = 0; p < inputPorts; p++) {
                        inputPortsHtml += `
                            <div class="port-row">
                                <div class="port input ${portColorClass} multi-port" data-port-type="input" data-value-index="${idx}" data-port-index="${p}"></div>
                                <span class="port-index">${p + 1}</span>
                            </div>
                        `;
                    }
                    inputPortsHtml += `</div>`;
                }

                // Output port(s) HTML
                let outputPortsHtml = '';
                if (outputPorts === 1) {
                    outputPortsHtml = `<div class="port output ${portColorClass} node-port-right" data-port-type="output" data-value-index="${idx}" data-port-index="0"></div>`;
                } else {
                    outputPortsHtml = `<div class="multi-port-wrapper output-wrapper">`;
                    for (let p = 0; p < outputPorts; p++) {
                        outputPortsHtml += `
                            <div class="port-row">
                                <div class="port output ${portColorClass} multi-port" data-port-type="output" data-value-index="${idx}" data-port-index="${p}"></div>
                                <span class="port-index">${p + 1}</span>
                            </div>
                        `;
                    }
                    outputPortsHtml += `</div>`;
                }
                
                // Input port controls (+/- buttons)
                const inputControls = `
                    <div class="port-controls input-controls">
                        ${inputPorts > 1 ? `<button class="port-btn remove-port" onclick="event.stopPropagation(); removeInputPort('${node.id}', ${idx})" title="Remove input port">−</button>` : ''}
                        <button class="port-btn add-port" onclick="event.stopPropagation(); addInputPort('${node.id}', ${idx})" title="Add input port">+</button>
                    </div>
                `;
                
                // Output port controls (+/- buttons)
                const outputControls = `
                    <div class="port-controls output-controls">
                        <button class="port-btn add-port" onclick="event.stopPropagation(); addOutputPort('${node.id}', ${idx})" title="Add output port">+</button>
                        ${outputPorts > 1 ? `<button class="port-btn remove-port" onclick="event.stopPropagation(); removeOutputPort('${node.id}', ${idx})" title="Remove output port">−</button>` : ''}
                    </div>
                `;
                
                // Calculate row height for multi-port (use max of input/output)
                // Height = ports * 14px + (ports-1) * 8px gap + 12px padding
                const maxPorts = Math.max(inputPorts, outputPorts);
                const rowStyle = maxPorts > 1 ? `style="min-height: ${maxPorts * 14 + (maxPorts - 1) * 8 + 12}px;"` : '';
                
                
                // Wrap badges in a container
                const badgeContainer = valueBadges ? `<div class="badge-container">${valueBadges}</div>` : '';
                valuesHtml += `
                    <div class="${rowClasses}" data-value-index="${idx}" ${rowStyle}>
                        ${inputPortsHtml}
                        ${inputControls}
                        <span class="value-text">${val.name}</span>
                        ${badgeContainer}
                        ${outputControls}
                        ${outputPortsHtml}
                    </div>
                `;
            });
            
            let statusBadges = '';
            if (node.required) statusBadges += '<span class="node-status-badge required">REQ</span>';
            if (node.noContainer) statusBadges += '<span class="node-status-badge no-container" title="No Container — Generate Containers skips this node">NO CTR</span>';

            // Determine node-level port color based on connection status
            let nodePortColor = 'option';
            if (node.required) {
                nodePortColor = 'port-required';
            } else if (connectionStatus.hasAnd || connectionStatus.hasOr) {
                nodePortColor = 'port-logic';
            } else if (connectionStatus.dependent) {
                nodePortColor = 'port-dependent';
            }

            return `
                <div class="node-header">
                    <div class="port node-level-port input ${nodePortColor} node-port-header-left" data-port-type="input" data-value-index="node" data-port-index="0"></div>
                    <span class="node-title">${node.code}</span>
                    <div>
                        ${statusBadges}
                        <span class="node-type-badge">Option</span>
                    </div>
                    <div class="port node-level-port output ${nodePortColor} node-port-header-right" data-port-type="output" data-value-index="node" data-port-index="0"></div>
                </div>
                <div class="node-content">
                    <div class="node-desc-row">
                        <div class="node-description">${node.description || ''}</div>
                        ${renderLocationSpinner(node)}
                    </div>
                    ${valuesHtml}
                </div>
            `;
        }

        function renderSubOptionNode(node, connectionStatus) {
            let valuesHtml = '';
            const values = normalizeValues(node.values);
            const disabledValues = getDisabledValuesForNode(node.id);

            values.forEach((val, idx) => {
                const valueStatus = getValueConnectionStatus(node.id, idx);
                const outputPorts = val.outputPorts || 1;
                const inputPorts = val.inputPorts || 1;
                const isDisabled = disabledValues.has(val.name);

                let rowClasses = 'node-value-row';
                if (isDisabled) rowClasses += ' value-disabled';
                if (valueStatus.dependent) rowClasses += ' value-dependent';
                if (valueStatus.hasAnd) rowClasses += ' value-and';
                if (valueStatus.hasOr) rowClasses += ' value-or';
                if (outputPorts > 1 || inputPorts > 1) rowClasses += ' has-multi-ports';

                let valueBadges = '';
                if (isDisabled) valueBadges += '<span class="value-badge disabled-badge">N/A</span>';
                if (valueStatus.dependent) valueBadges += '<span class="value-badge dependent">DEP</span>';
                if (valueStatus.hasAnd) valueBadges += '<span class="value-badge and-badge">AND</span>';
                if (valueStatus.hasOr) valueBadges += '<span class="value-badge or-badge">OR</span>';

                // Determine port color class based on connection status
                let portColorClass = 'suboption'; // default green
                if (node.required) {
                    portColorClass = 'port-required';
                } else if (valueStatus.hasAnd || valueStatus.hasOr) {
                    portColorClass = 'port-logic';
                } else if (valueStatus.dependent) {
                    portColorClass = 'port-dependent';
                }

                // Input port(s) HTML
                let inputPortsHtml = '';
                if (inputPorts === 1) {
                    inputPortsHtml = `<div class="port input ${portColorClass} node-port-left" data-port-type="input" data-value-index="${idx}" data-port-index="0"></div>`;
                } else {
                    inputPortsHtml = `<div class="multi-port-wrapper input-wrapper">`;
                    for (let p = 0; p < inputPorts; p++) {
                        inputPortsHtml += `
                            <div class="port-row">
                                <div class="port input ${portColorClass} multi-port" data-port-type="input" data-value-index="${idx}" data-port-index="${p}"></div>
                                <span class="port-index">${p + 1}</span>
                            </div>
                        `;
                    }
                    inputPortsHtml += `</div>`;
                }

                // Output port(s) HTML
                let outputPortsHtml = '';
                if (outputPorts === 1) {
                    outputPortsHtml = `<div class="port output ${portColorClass} node-port-right" data-port-type="output" data-value-index="${idx}" data-port-index="0"></div>`;
                } else {
                    outputPortsHtml = `<div class="multi-port-wrapper output-wrapper">`;
                    for (let p = 0; p < outputPorts; p++) {
                        outputPortsHtml += `
                            <div class="port-row">
                                <div class="port output ${portColorClass} multi-port" data-port-type="output" data-value-index="${idx}" data-port-index="${p}"></div>
                                <span class="port-index">${p + 1}</span>
                            </div>
                        `;
                    }
                    outputPortsHtml += `</div>`;
                }
                
                // Input port controls (+/- buttons)
                const inputControls = `
                    <div class="port-controls input-controls">
                        ${inputPorts > 1 ? `<button class="port-btn remove-port" onclick="event.stopPropagation(); removeInputPort('${node.id}', ${idx})" title="Remove input port">−</button>` : ''}
                        <button class="port-btn add-port" onclick="event.stopPropagation(); addInputPort('${node.id}', ${idx})" title="Add input port">+</button>
                    </div>
                `;
                
                // Output port controls (+/- buttons)
                const outputControls = `
                    <div class="port-controls output-controls">
                        <button class="port-btn add-port" onclick="event.stopPropagation(); addOutputPort('${node.id}', ${idx})" title="Add output port">+</button>
                        ${outputPorts > 1 ? `<button class="port-btn remove-port" onclick="event.stopPropagation(); removeOutputPort('${node.id}', ${idx})" title="Remove output port">−</button>` : ''}
                    </div>
                `;
                
                // Calculate row height for multi-port (use max of input/output)
                // Height = ports * 14px + (ports-1) * 8px gap + 12px padding
                const maxPorts = Math.max(inputPorts, outputPorts);
                const rowStyle = maxPorts > 1 ? `style="min-height: ${maxPorts * 14 + (maxPorts - 1) * 8 + 12}px;"` : '';
                
                // Wrap badges in a container
                const badgeContainer = valueBadges ? `<div class="badge-container">${valueBadges}</div>` : '';
                
                valuesHtml += `
                    <div class="${rowClasses}" data-value-index="${idx}" ${rowStyle}>
                        ${inputPortsHtml}
                        ${inputControls}
                        <span class="value-text">${val.name}</span>
                        ${badgeContainer}
                        ${outputControls}
                        ${outputPortsHtml}
                    </div>
                `;
            });
            
            let statusBadges = '';
            if (node.required) statusBadges += '<span class="node-status-badge required">REQ</span>';
            if (node.noContainer) statusBadges += '<span class="node-status-badge no-container" title="No Container — Generate Containers skips this node">NO CTR</span>';

            // Determine node-level port color based on connection status
            let nodePortColor = 'suboption';
            if (node.required) {
                nodePortColor = 'port-required';
            } else if (connectionStatus.hasAnd || connectionStatus.hasOr) {
                nodePortColor = 'port-logic';
            } else if (connectionStatus.dependent) {
                nodePortColor = 'port-dependent';
            }

            return `
                <div class="node-header">
                    <div class="port node-level-port input ${nodePortColor} node-port-header-left" data-port-type="input" data-value-index="node" data-port-index="0"></div>
                    <span class="node-title">${node.code}</span>
                    <div>
                        ${statusBadges}
                        <span class="node-type-badge">SubOption</span>
                    </div>
                    <div class="port node-level-port output ${nodePortColor} node-port-header-right" data-port-type="output" data-value-index="node" data-port-index="0"></div>
                </div>
                <div class="node-content">
                    <div class="node-desc-row">
                        <div class="node-description">${node.description || ''}</div>
                        ${renderLocationSpinner(node)}
                    </div>
                    ${valuesHtml}
                </div>
            `;
        }

        function renderConnections() {
            const svg = document.getElementById('connections-svg');
            
            // Clear existing paths (keep defs and preview line)
            svg.querySelectorAll('path:not(#preview-line)').forEach(p => p.remove());
            
            connections.forEach(conn => {
                const fromNode = nodes.find(n => n.id === conn.from.nodeId);
                const toNode = nodes.find(n => n.id === conn.to.nodeId);
                
                if (!fromNode || !toNode) return;
                
                const fromEl = document.querySelector(`[data-node-id="${conn.from.nodeId}"]`);
                const toEl = document.querySelector(`[data-node-id="${conn.to.nodeId}"]`);
                
                if (!fromEl || !toEl) return;
                
                // Find the actual port elements with port index support
                let fromPort, toPort;
                
                if (conn.from.valueIndex !== undefined) {
                    // Check for specific port index (multi-port)
                    const portIndex = conn.from.portIndex || 0;
                    fromPort = fromEl.querySelector(`.port.output[data-value-index="${conn.from.valueIndex}"][data-port-index="${portIndex}"]`);
                    // Fallback for single port
                    if (!fromPort) {
                        fromPort = fromEl.querySelector(`.port.output[data-value-index="${conn.from.valueIndex}"]`);
                    }
                } else {
                    fromPort = fromEl.querySelector('.port.output');
                }
                
                if (conn.to.valueIndex !== undefined) {
                    // Check for specific port index (multi-port)
                    const portIndex = conn.to.portIndex || 0;
                    toPort = toEl.querySelector(`.port.input[data-value-index="${conn.to.valueIndex}"][data-port-index="${portIndex}"]`);
                    // Fallback for single port
                    if (!toPort) {
                        toPort = toEl.querySelector(`.port.input[data-value-index="${conn.to.valueIndex}"]`);
                    }
                } else {
                    toPort = toEl.querySelector('.port.input');
                }
                
                if (!fromPort || !toPort) return;
                
                // Get port positions relative to canvas
                const fromRect = fromPort.getBoundingClientRect();
                const toRect = toPort.getBoundingClientRect();
                const canvasRect = document.getElementById('canvas-inner').getBoundingClientRect();
                
                const fromX = (fromRect.left + fromRect.width/2 - canvasRect.left) / canvasZoom;
                const fromY = (fromRect.top + fromRect.height/2 - canvasRect.top) / canvasZoom;
                const toX = (toRect.left + toRect.width/2 - canvasRect.left) / canvasZoom;
                const toY = (toRect.top + toRect.height/2 - canvasRect.top) / canvasZoom;
                
                // Bezier between the two ports' facing edges (no arrowheads - removed 2026-09-20, they
                // never sat cleanly on the curve). The control offset has a floor so the curve leaves
                // and arrives horizontally even on steep (near-vertical) runs.
                const startX = fromX + PORT_EDGE_INSET;
                const endX = toX - PORT_EDGE_INSET;
                const ctrlOffset = connectionCtrlOffset(startX, endX);
                const d = `M ${startX} ${fromY} C ${startX + ctrlOffset} ${fromY}, ${endX - ctrlOffset} ${toY}, ${endX} ${toY}`;
                
                // Create invisible hit area path (wider, for easier selection)
                const hitArea = document.createElementNS('http://www.w3.org/2000/svg', 'path');
                hitArea.setAttribute('d', d);
                hitArea.setAttribute('class', 'connection-hit-area');
                hitArea.setAttribute('stroke', 'rgba(100,100,100,0.01)');
                hitArea.setAttribute('stroke-width', '24');
                hitArea.setAttribute('fill', 'none');
                hitArea.style.cursor = 'pointer';
                hitArea.dataset.connectionId = conn.id;
                
                // Click handler on hit area
                hitArea.addEventListener('click', (e) => {
                    e.stopPropagation();
                    selectedConnection = conn;
                    selectedNode = null;
                    renderAll();
                    openConnectionModal(conn);
                });
                
                // Hover handlers for visual feedback
                hitArea.addEventListener('mouseenter', () => {
                    const visiblePath = svg.querySelector(`.connection-line[data-connection-id="${conn.id}"]`);
                    if (visiblePath) visiblePath.classList.add('hovered');
                });
                hitArea.addEventListener('mouseleave', () => {
                    const visiblePath = svg.querySelector(`.connection-line[data-connection-id="${conn.id}"]`);
                    if (visiblePath) visiblePath.classList.remove('hovered');
                });
                
                svg.appendChild(hitArea);
                
                // Create visible path
                const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
                path.setAttribute('d', d);
                
                // Connection type styling
                const connType = conn.type || 'default';
                const isNodeLevel = conn.from.valueIndex === 'node' ? ' node-level' : '';
                path.setAttribute('class', 'connection-line ' + connType + isNodeLevel + (selectedConnection && selectedConnection.id === conn.id ? ' selected' : ''));
                path.dataset.connectionId = conn.id;
                
                svg.appendChild(path);

                // Flow-direction sparks (.connection-flow in the CSS): two dashed overlays
                // (glow, core) whose dash offsets animate from the output port toward the
                // input port. The delay = wall clock + a per-connection phase hashed from the
                // connection id: sparks on different lines start at different (but stable)
                // moments, and the SVG rebuild on every render (each drag frame!) never
                // restarts them because the phase is derived from time, not from creation.
                if (flowAnimationEnabled) {
                    const delay = '-' + ((performance.now() + flowPhase(conn.id)) % FLOW_PERIOD_MS) + 'ms';
                    for (const layer of ['glow', 'core']) {
                        const flow = document.createElementNS('http://www.w3.org/2000/svg', 'path');
                        flow.setAttribute('d', d);
                        flow.setAttribute('class', 'connection-flow ' + layer + ' ' + connType + isNodeLevel);
                        flow.style.animationDelay = delay;
                        svg.appendChild(flow);
                    }
                }
            });
        }
        
        // Connection geometry. Ports are 14px (.port / .node-level-port); the visible path runs
        // between the ports' facing edges. MIN keeps the tangents horizontal at both ends.
        const PORT_EDGE_INSET = 6;
        // Flow sparks: must equal the .connection-flow animation-duration in the CSS.
        const FLOW_PERIOD_MS = 8000;
        // Stable pseudo-random phase (0..period) per connection id, so sparks on different
        // connections are staggered but a given connection keeps its phase across renders.
        function flowPhase(id) {
            let h = 2166136261;
            const s = String(id);
            for (let i = 0; i < s.length; i++) { h ^= s.charCodeAt(i); h = Math.imul(h, 16777619); }
            return (h >>> 0) % FLOW_PERIOD_MS;
        }
        let flowAnimationEnabled = localStorage.getItem('ctr-flow-anim') !== 'off';

        function setFlowAnimation(enabled) {
            flowAnimationEnabled = enabled;
            localStorage.setItem('ctr-flow-anim', enabled ? 'on' : 'off');
            document.body.classList.toggle('flow-off', !enabled);
            const btn = document.getElementById('flow-toggle');
            if (btn) btn.classList.toggle('active', enabled);
            renderConnections();
        }

        // Adds the flow on/off button to the canvas controls at startup (JS-built so the
        // four markup copies of the canvas don't each need editing).
        function addFlowToggleButton() {
            const controls = document.querySelector('.canvas-controls');
            if (!controls || document.getElementById('flow-toggle')) return;
            const btn = document.createElement('button');
            btn.id = 'flow-toggle';
            btn.title = 'Flow animation on/off';
            btn.innerHTML = '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" aria-hidden="true">' +
                '<path d="M3 12 C 8 12, 8 6, 12 6 S 16 12, 21 12" opacity="0.45"/>' +
                '<circle cx="5" cy="11.6" r="1.8" fill="currentColor" stroke="none"/>' +
                '<circle cx="12" cy="6" r="1.8" fill="currentColor" stroke="none"/>' +
                '<circle cx="19" cy="11.6" r="1.8" fill="currentColor" stroke="none"/></svg>';
            btn.addEventListener('click', () => setFlowAnimation(!flowAnimationEnabled));
            btn.classList.toggle('active', flowAnimationEnabled);
            document.body.classList.toggle('flow-off', !flowAnimationEnabled);
            controls.appendChild(btn);
        }
        const MIN_CONNECTION_CTRL = 40;
        const MAX_CONNECTION_CTRL = 100;
        function connectionCtrlOffset(startX, endX) {
            return Math.max(MIN_CONNECTION_CTRL, Math.min(Math.abs(endX - startX) * 0.5, MAX_CONNECTION_CTRL));
        }

        function updatePreviewLine(e) {
            const canvasRect = document.getElementById('canvas-inner').getBoundingClientRect();
            
            const endX = (e.clientX - canvasRect.left) / canvasZoom;
            const endY = (e.clientY - canvasRect.top) / canvasZoom;
            
            const ctrlOffset = connectionCtrlOffset(previewLine.startX, endX);
            const d = `M ${previewLine.startX} ${previewLine.startY} C ${previewLine.startX + ctrlOffset} ${previewLine.startY}, ${endX - ctrlOffset} ${endY}, ${endX} ${endY}`;
            
            document.getElementById('preview-line').setAttribute('d', d);
        }
        
        // ============================================
        // DRAG & DROP
        // ============================================
        
        let _lastNodeClickTime = 0;
        let _lastNodeClickId = null;

        function onNodeMouseDown(e, node) {
            // Ignore clicks on ports, port control buttons, and Location spinner buttons
            if (e.target.classList.contains('port') || e.target.classList.contains('port-btn') || e.target.classList.contains('loc-btn')) return;

            // Detect double-click manually (preventDefault suppresses native dblclick)
            const now = Date.now();
            if (node.id === _lastNodeClickId && now - _lastNodeClickTime < 400) {
                _lastNodeClickTime = 0;
                _lastNodeClickId = null;
                openEditModal(node);
                return;
            }
            _lastNodeClickTime = now;
            _lastNodeClickId = node.id;

            // If clicking on an unselected node without Ctrl/Shift, clear selection and select only this node
            if (!selectedNodes.includes(node) && !(e.ctrlKey || e.metaKey || e.shiftKey)) {
                selectedNodes = [node];
                selectedNode = node;
            } else if (!selectedNodes.includes(node) && (e.ctrlKey || e.metaKey || e.shiftKey)) {
                // Ctrl/Shift+drag on unselected node - add to selection
                selectedNodes.push(node);
            }

            draggingNode = node;
            const canvas = document.getElementById('graph-canvas');
            const rect = canvas.getBoundingClientRect();
            dragOffset.x = (e.clientX - rect.left - canvasOffset.x) / canvasZoom - node.x;
            dragOffset.y = (e.clientY - rect.top - canvasOffset.y) / canvasZoom - node.y;
            e.preventDefault();
        }
        
        function onPortMouseDown(e, node, portData) {
            e.stopPropagation();
            e.preventDefault();

            if (portData.portType === 'output') {
                const vi = portData.valueIndex;
                draggingPort = {
                    nodeId: node.id,
                    type: node.type,
                    valueIndex: vi === 'node' ? 'node' : (vi !== undefined ? parseInt(vi) : undefined),
                    portIndex: portData.portIndex !== undefined ? parseInt(portData.portIndex) : 0
                };

                // Get port position for preview line
                const portEl = e.target;
                const canvasRect = document.getElementById('canvas-inner').getBoundingClientRect();
                const portRect = portEl.getBoundingClientRect();

                previewLine.active = true;
                previewLine.startX = (portRect.left + portRect.width/2 - canvasRect.left) / canvasZoom;
                previewLine.startY = (portRect.top + portRect.height/2 - canvasRect.top) / canvasZoom;
            }
        }
        
        function onPortMouseUp(e, node, portData) {
            e.stopPropagation();

            if (draggingPort && portData.portType === 'input' && draggingPort.nodeId !== node.id) {
                const vi = portData.valueIndex;
                const targetVI = vi === 'node' ? 'node' : (vi !== undefined ? parseInt(vi) : undefined);

                // Prevent node-level output → value-level input (only block this direction)
                // Allow value-level output → node-level input (used for dependent connections)
                if (draggingPort.valueIndex === 'node' && targetVI !== 'node') {
                    showToast('Cannot connect node-level output to value-level input', 'error');
                    previewLine.active = false;
                    document.getElementById('preview-line').setAttribute('d', '');
                    draggingPort = null;
                    return;
                }

                // Auto-set dependent type when connecting value output → node-level input
                const isValueToNode = draggingPort.valueIndex !== 'node' && targetVI === 'node';

                // Check for dependency cycle when creating dependent connection
                if (isValueToNode && wouldCreateDependencyCycle(draggingPort.nodeId, node.id)) {
                    showToast('Cannot create dependent connection: would create a cycle', 'error');
                    previewLine.active = false;
                    document.getElementById('preview-line').setAttribute('d', '');
                    draggingPort = null;
                    return;
                }

                // Create connection with port indices (user can change type via connection modal)
                const conn = {
                    id: 'conn-' + (connectionIdCounter++),
                    type: isValueToNode ? 'dependent' : 'default',
                    from: {
                        nodeId: draggingPort.nodeId,
                        valueIndex: draggingPort.valueIndex,
                        portIndex: draggingPort.portIndex || 0
                    },
                    to: {
                        nodeId: node.id,
                        valueIndex: targetVI,
                        portIndex: portData.portIndex !== undefined ? parseInt(portData.portIndex) : 0
                    }
                };

                // Check for existing connection to this specific input port
                const existingIdx = connections.findIndex(c =>
                    c.to.nodeId === node.id &&
                    c.to.valueIndex === conn.to.valueIndex &&
                    (c.to.portIndex || 0) === conn.to.portIndex
                );

                if (existingIdx >= 0) {
                    connections.splice(existingIdx, 1);
                }

                connections.push(conn);
                renderAll();
                saveToLocalStorage();
                showToast(isValueToNode ? 'Dependent connection created' : 'Connection created');
            }

            previewLine.active = false;
            document.getElementById('preview-line').setAttribute('d', '');
            draggingPort = null;
        }
        
        // ============================================
        // CONNECTION MODAL
        // ============================================
        
        function openConnectionModal(conn) {
            editingConnection = conn;
            const modal = document.getElementById('connection-modal');
            
            // Highlight current type
            document.querySelectorAll('.connection-type-option').forEach(opt => {
                opt.classList.remove('selected');
                if (opt.dataset.type === (conn.type || 'default')) {
                    opt.classList.add('selected');
                }
            });
            
            modal.classList.remove('hidden');
        }
        
        function closeConnectionModal() {
            document.getElementById('connection-modal').classList.add('hidden');
            editingConnection = null;
        }
        
        // Help Modal Functions
        function showHelpModal() {
            document.getElementById('help-modal').classList.remove('hidden');
        }
        
        function closeHelpModal() {
            document.getElementById('help-modal').classList.add('hidden');
        }
        
        function selectConnectionType(type) {
            document.querySelectorAll('.connection-type-option').forEach(opt => {
                opt.classList.remove('selected');
                if (opt.dataset.type === type) {
                    opt.classList.add('selected');
                }
            });
        }
        
        function saveConnectionModal() {
            if (!editingConnection) return;

            const selectedType = document.querySelector('.connection-type-option.selected');
            if (selectedType) {
                const newType = selectedType.dataset.type;

                // Check for cycles when changing to dependent type
                if (newType === 'dependent' && editingConnection.type !== 'dependent') {
                    if (wouldCreateDependencyCycle(
                        editingConnection.from.nodeId,
                        editingConnection.from.valueIndex,
                        editingConnection.to.nodeId,
                        editingConnection.to.valueIndex
                    )) {
                        showToast('Cannot set as Dependent: would create a circular dependency', 'error');
                        return;
                    }
                }

                editingConnection.type = newType;
            }

            closeConnectionModal();
            selectedConnection = null;
            renderAll();
            saveToLocalStorage();
            showToast('Connection updated');
        }
        
        function deleteCurrentConnection() {
            if (editingConnection) {
                deleteConnection(editingConnection.id);
                closeConnectionModal();
                selectedConnection = null;
                showToast('Connection deleted');
            }
        }
        
        // ============================================
        // EDIT MODAL
        // ============================================
        
        function getNodeAccentColor(node, connectionStatus) {
            if (node.required) return '#ef4444';
            if (connectionStatus.hasAnd || connectionStatus.hasOr) return 'var(--logic-orange)';
            if (connectionStatus.dependent) return '#6b7280';
            return node.type === 'suboption' ? 'var(--ctr-green)' : 'var(--ctr-blue)';
        }

        // ----------------------------------------------------------------
        // Category dropdown — built from CTRCache so users can edit
        // the catalogue via the "..." button next to the dropdown. Orphan
        // codes (used by an Option but not in the current catalogue) are
        // surfaced inline so the user can see and fix them.
        // ----------------------------------------------------------------
        function renderCategoryOptionsHtml(currentCode) {
            const cats = window.CTRCache.getCategories();
            let knownCodes = new Set(cats.map(c => c.Code));
            let html = '';
            for (const c of cats) {
                const sel = currentCode === c.Code ? 'selected' : '';
                const codeEsc = String(c.Code).replace(/"/g, '&quot;');
                const nameEsc = String(c.DisplayName || c.Code).replace(/</g, '&lt;');
                html += `<option value="${codeEsc}" ${sel}>${codeEsc} - ${nameEsc}</option>`;
            }
            if (currentCode && !knownCodes.has(currentCode)) {
                const codeEsc = String(currentCode).replace(/"/g, '&quot;');
                html += `<option value="${codeEsc}" selected>(unknown: ${codeEsc})</option>`;
            }
            return html;
        }

        // Refresh every open category dropdown in the document — used after
        // the Categories editor saves so all visible selects pick up the new
        // labels without reopening the edit dialog.
        function refreshAllCategoryDropdowns() {
            const selects = document.querySelectorAll('select#edit-category');
            for (const sel of selects) {
                const current = sel.value;
                sel.innerHTML = renderCategoryOptionsHtml(current);
            }
        }

        // ----------------------------------------------------------------
        // Categories editor modal
        //
        // Uses the editor's standard modal pattern (.modal-overlay / .modal /
        // .modal-actions / .cancel-btn / .save-btn) so it matches the look
        // of the existing Edit Node / Edit Group modals.
        //
        // Zone Dx/Dy are intentionally NOT exposed here: the live container
        // layout uses each Option's Location tag plus Model Orientation, not
        // the per-category zone position. The schema field is preserved in
        // the round-trip so any project that customised those values keeps
        // them — they're just not editable from this UI.
        //
        // "Other" row is locked (Code is readonly, no remove button) — it's
        // the catch-all when a category gets deleted but Options still
        // reference its code.
        // ----------------------------------------------------------------
        let _categoriesEditorWorking = [];

        function openCategoriesModal() {
            _categoriesEditorWorking = window.CTRCache.getCategories();
            let modal = document.getElementById('categories-editor-modal');
            if (!modal) {
                modal = document.createElement('div');
                modal.id = 'categories-editor-modal';
                modal.className = 'modal-overlay hidden';
                modal.onclick = (e) => { if (e.target === modal) closeCategoriesModal(); };
                modal.innerHTML = `
                    <div class="modal" style="min-width: 560px;">
                        <div class="modal-accent-bar" style="background: var(--text-tertiary);"></div>
                        <h2>Edit Categories</h2>
                        <div style="padding: 0 24px; overflow-y: auto; flex: 1; min-height: 0;">
                            <div class="modal-field full-width" style="margin-bottom: 12px;">
                                <p style="margin: 0; color: var(--text-secondary); font-size: 12px; line-height: 1.5;">
                                    Code is the trade prefix stored on Options (e.g. "STR" in "STR-ELEV-CONFIG").
                                    "Other" is the catch-all and can't be removed — Options that reference a
                                    deleted category fall back to it.
                                </p>
                            </div>
                            <div class="values-editor" style="padding: 6px;">
                                <div style="display: grid; grid-template-columns: 1fr 1.5fr 28px;
                                            gap: 6px; padding: 4px 4px 6px 4px;
                                            font-size: 11px; font-weight: 600;
                                            color: var(--text-secondary);">
                                    <div>Code</div>
                                    <div>Display Name</div>
                                    <div></div>
                                </div>
                                <div id="categories-editor-rows"></div>
                            </div>
                        </div>
                        <div class="modal-actions">
                            <div style="display: flex; gap: 8px;">
                                <button type="button" class="cancel-btn" onclick="addCategoryRow()">
                                    + Add Category
                                </button>
                                <button type="button" class="cancel-btn" onclick="resetCategoriesToDefault()">
                                    Reset to Defaults
                                </button>
                            </div>
                            <div class="modal-actions-right">
                                <button class="cancel-btn" onclick="closeCategoriesModal()">Cancel</button>
                                <button class="save-btn" onclick="saveCategoriesModal()">Save</button>
                            </div>
                        </div>
                    </div>
                `;
                document.body.appendChild(modal);
            }
            renderCategoriesEditorRows();
            modal.classList.remove('hidden');
        }

        function closeCategoriesModal() {
            const modal = document.getElementById('categories-editor-modal');
            if (modal) modal.classList.add('hidden');
        }

        function renderCategoriesEditorRows() {
            const container = document.getElementById('categories-editor-rows');
            if (!container) return;

            const cellInputStyle = `
                width: 100%;
                padding: 5px 8px;
                background: var(--bg-input);
                border: 1px solid var(--border-secondary);
                border-radius: var(--radius-sm);
                color: var(--text-primary);
                font-size: 13px;
                box-sizing: border-box;
            `.replace(/\s+/g, ' ');

            let html = '';
            for (let i = 0; i < _categoriesEditorWorking.length; i++) {
                const c = _categoriesEditorWorking[i];
                const isOther = (c.Code || '').toLowerCase() === 'other';
                const codeAttr = isOther ? 'readonly title="Other is locked"' : '';
                const codeEsc = (c.Code || '').replace(/"/g, '&quot;');
                const nameEsc = (c.DisplayName || '').replace(/"/g, '&quot;');
                const trailing = isOther
                    ? `<span style="color: var(--text-tertiary); font-size: 13px; line-height: 1;
                                   display: flex; align-items: center; justify-content: center;
                                   height: 100%;">🔒</span>`
                    : `<button type="button" onclick="removeCategoryRow(${i})" title="Remove"
                              style="background: transparent; border: none; cursor: pointer;
                                     color: var(--text-secondary); font-size: 18px;
                                     padding: 0 6px; line-height: 1;">×</button>`;
                html += `
                    <div data-idx="${i}"
                         style="display: grid; grid-template-columns: 1fr 1.5fr 28px;
                                gap: 6px; padding: 3px 4px; align-items: center;">
                        <input type="text" data-field="Code" value="${codeEsc}" ${codeAttr}
                               style="${cellInputStyle}" />
                        <input type="text" data-field="DisplayName" value="${nameEsc}"
                               style="${cellInputStyle}" />
                        <div style="text-align: center;">${trailing}</div>
                    </div>
                `;
            }
            container.innerHTML = html;

            // Wire input changes back into the working array on the fly so a
            // subsequent add/remove doesn't lose pending edits.
            for (const input of container.querySelectorAll('input')) {
                input.addEventListener('input', (e) => {
                    const row = e.target.closest('[data-idx]');
                    const idx = parseInt(row.dataset.idx, 10);
                    const field = e.target.dataset.field;
                    _categoriesEditorWorking[idx][field] = e.target.value;
                });
            }
        }

        function addCategoryRow() {
            _categoriesEditorWorking.push({
                Code: 'NEW',
                DisplayName: 'New Category',
                ZonePositionDx: 0,
                ZonePositionDy: 0
            });
            renderCategoriesEditorRows();
        }

        function removeCategoryRow(idx) {
            const cat = _categoriesEditorWorking[idx];
            if (!cat || (cat.Code || '').toLowerCase() === 'other') return;
            _categoriesEditorWorking.splice(idx, 1);
            renderCategoriesEditorRows();
        }

        function resetCategoriesToDefault() {
            if (!confirm('Reset categories to the built-in defaults? Any customisations will be lost.')) return;
            _categoriesEditorWorking = window.CTRCache.getDefaultCategories();
            renderCategoriesEditorRows();
        }

        function saveCategoriesModal() {
            const seen = new Set();
            const cleaned = [];
            for (const c of _categoriesEditorWorking) {
                const code = (c.Code || '').trim();
                if (!code) {
                    alert('Every category needs a non-empty Code.');
                    return;
                }
                if (seen.has(code.toLowerCase())) {
                    alert(`Duplicate category code: "${code}".`);
                    return;
                }
                seen.add(code.toLowerCase());
                cleaned.push({
                    Code: code,
                    DisplayName: (c.DisplayName || code).trim(),
                    // Zone position preserved silently — admins who really
                    // need to tweak fallback layout use the JSON tab.
                    ZonePositionDx: parseInt(c.ZonePositionDx, 10) || 0,
                    ZonePositionDy: parseInt(c.ZonePositionDy, 10) || 0
                });
            }

            window.CTRCache.setCategories(cleaned);
            refreshAllCategoryDropdowns();
            closeCategoriesModal();
        }

        // ============================================
        // NODE EDIT FLYOUT
        // ============================================
        // #edit-modal is docked to the left edge of the graph area (CSS:
        // #edit-modal.edit-flyout). Nothing outside the panel closes it —
        // only Save / Duplicate / Cancel / Delete — so a stray click on the
        // canvas can't discard edits. Switching to another node or pressing
        // Escape asks first when there are unsaved edits.
        let _editDirty = false;

        function _flyoutEsc(s) {
            return String(s == null ? '' : s)
                .replace(/&/g, '&amp;').replace(/"/g, '&quot;')
                .replace(/</g, '&lt;').replace(/>/g, '&gt;');
        }

        function radioPair(name, isTrue) {
            return `
                <div class="flyout-radios">
                    <label><input type="radio" name="${name}" value="1" ${isTrue ? 'checked' : ''}> True</label>
                    <label><input type="radio" name="${name}" value="0" ${isTrue ? '' : 'checked'}> False</label>
                </div>`;
        }

        function radioValue(name) {
            const el = document.querySelector(`input[name="${name}"]:checked`);
            return !!(el && el.value === '1');
        }

        function renderValueRowHtml(idx, name, ports) {
            return `
                <div class="value-row" data-index="${idx}">
                    <span class="value-num">${idx + 1}.</span>
                    <input type="text" value="${_flyoutEsc(name)}" data-value-index="${idx}" placeholder="Value name">
                    <input type="number" min="1" max="10" value="${ports}" data-ports-index="${idx}" title="Output ports">
                    <button type="button" onclick="removeValueRow(this)" title="Remove value">×</button>
                </div>`;
        }

        function renderFlyoutLocationSpinner(code, disabled) {
            return `
                <div class="flyout-spinner ${disabled ? 'disabled' : ''}" id="edit-location-spinner">
                    <input type="hidden" id="edit-location" value="${code}" ${disabled ? 'disabled' : ''}>
                    <span class="spin-letter" id="edit-location-letter">${_flyoutEsc(locationLetter(code))}</span>
                    <span class="spin-name" id="edit-location-name">${_flyoutEsc(locationName(code))}</span>
                    <span class="spin-arrows">
                        <button type="button" onclick="bumpFlyoutLocation(1)" title="Next">▲</button>
                        <button type="button" onclick="bumpFlyoutLocation(-1)" title="Previous">▼</button>
                    </span>
                </div>`;
        }

        function bumpFlyoutLocation(direction) {
            const hidden = document.getElementById('edit-location');
            if (!hidden || hidden.disabled) return;
            hidden.value = cycleLocation(hidden.value, direction);
            refreshFlyoutLocationDisplay();
            _editDirty = true;
        }

        function refreshFlyoutLocationDisplay() {
            const hidden = document.getElementById('edit-location');
            if (!hidden) return;
            const letterEl = document.getElementById('edit-location-letter');
            const nameEl = document.getElementById('edit-location-name');
            if (letterEl) letterEl.textContent = locationLetter(hidden.value);
            if (nameEl) nameEl.textContent = locationName(hidden.value);
        }

        function renderNodeEditForm(node, typeName, values, statusText) {
            const hasBase = values.some(v => v.isBase);
            const noContainer = node.noContainer === true;
            const locInfo = resolveEffectiveLocation(node.id);
            const curLoc = locInfo.inherited
                ? locInfo.location
                : (LOCATION_VALUES.indexOf(node.location) >= 0 ? node.location : 'F');
            const locNote = locInfo.inherited
                ? `<div class="flyout-hint">Inherited from ${_flyoutEsc(locInfo.sourceCode)}</div>`
                : (locInfo.conflict
                    ? `<div class="flyout-hint" style="color: #f97316;">⚠ Parents disagree — set explicitly</div>`
                    : '');

            return `
                <div class="modal-fields-grid flyout-form">
                    <div class="modal-field flyout-row">
                        <label class="row-label" for="edit-code">${typeName} ID</label>
                        <input type="text" id="edit-code" value="${_flyoutEsc(node.code)}" placeholder="e.g., STR-ELEV-CONFIG">
                    </div>
                    <div class="modal-field flyout-row">
                        <label class="row-label" for="edit-description">Description</label>
                        <textarea id="edit-description" placeholder="e.g., Elevation Configuration">${_flyoutEsc(node.description || '')}</textarea>
                    </div>
                    <div class="modal-field flyout-row">
                        <label class="row-label" for="edit-category">Category</label>
                        <div class="with-btn">
                            <select id="edit-category">${renderCategoryOptionsHtml(node.category)}</select>
                            <button type="button" class="icon-btn" onclick="openCategoriesModal()" title="Edit category catalogue">…</button>
                        </div>
                    </div>
                    <div class="modal-field flyout-row">
                        <label class="row-label">is Required</label>
                        ${radioPair('edit-required', !!node.required)}
                        <div class="flyout-hint">This ${typeName} is Required to complete Solve</div>
                    </div>
                    <div class="modal-field flyout-row">
                        <label class="row-label">is Base Option</label>
                        ${radioPair('edit-isbase', hasBase)}
                        <div class="flyout-hint">Include Below Selection in Base House</div>
                    </div>
                    <div class="modal-field flyout-row" id="row-basevalue">
                        <label class="row-label" for="edit-basevalue">Base Selection</label>
                        <select id="edit-basevalue" ${hasBase ? '' : 'disabled'}>
                            ${values.map((v, i) => `<option value="${i}" ${v.isBase ? 'selected' : ''}>${_flyoutEsc(v.name)}</option>`).join('')}
                        </select>
                    </div>
                    <div class="modal-field flyout-row">
                        <label class="row-label">no Container</label>
                        ${radioPair('edit-nocontainer', noContainer)}
                        <div class="flyout-hint">Container Not Required in Revit - No Content</div>
                    </div>
                    <div class="modal-field flyout-row" id="row-location" data-inherited="${locInfo.inherited ? '1' : '0'}">
                        <label class="row-label">Container Location</label>
                        <div class="with-btn">
                            ${renderFlyoutLocationSpinner(curLoc, locInfo.inherited || noContainer)}
                            <button type="button" class="icon-btn" onclick="openLocationsModal()" title="Rename the four location directions (applies to every node in this project)">…</button>
                        </div>
                        ${locNote}
                    </div>
                    <div class="modal-field">
                        <label style="color: var(--text-tertiary); font-size: 11px;">
                            Connection Status: <strong>${statusText}</strong> <em>(auto-calculated from connections)</em>
                        </label>
                    </div>
                    <div class="modal-field">
                        <label>Values (Outputs)</label>
                        <div class="values-editor" id="values-editor">
                            ${values.map((val, idx) => renderValueRowHtml(idx, val.name, val.outputPorts || 1)).join('')}
                            <button type="button" class="add-value-btn" onclick="addValueRow()">Add Option Value</button>
                        </div>
                    </div>
                </div>`;
        }

        // Base Selection follows "is Base Option"; Container Location is
        // locked while "no Container" is True (or the location is inherited).
        function syncFlyoutDependentRows() {
            const isBase = radioValue('edit-isbase');
            const baseSel = document.getElementById('edit-basevalue');
            const baseRow = document.getElementById('row-basevalue');
            if (baseSel) baseSel.disabled = !isBase;
            if (baseRow) baseRow.classList.toggle('is-disabled', !isBase);

            const noContainer = radioValue('edit-nocontainer');
            const locRow = document.getElementById('row-location');
            const spinner = document.getElementById('edit-location-spinner');
            const hidden = document.getElementById('edit-location');
            const inherited = !!(locRow && locRow.dataset.inherited === '1');
            const disabled = inherited || noContainer;
            if (spinner) spinner.classList.toggle('disabled', disabled);
            if (hidden) hidden.disabled = disabled;
            if (locRow) locRow.classList.toggle('is-disabled', disabled);
        }

        // Keep the Base Selection list in step with the value rows.
        function refreshBaseValueSelect() {
            const sel = document.getElementById('edit-basevalue');
            const editor = document.getElementById('values-editor');
            if (!sel || !editor) return;
            const prev = parseInt(sel.value, 10);
            const names = Array.from(editor.querySelectorAll('input[data-value-index]'))
                .map(i => i.value.trim() || '(unnamed)');
            sel.innerHTML = names.map((n, i) => `<option value="${i}">${_flyoutEsc(n)}</option>`).join('');
            if (names.length > 0) sel.value = String(!isNaN(prev) && prev < names.length ? prev : 0);
        }

        function wireNodeEditForm() {
            const content = document.getElementById('modal-content');
            if (content && !content._flyoutWired) {
                // Delegated — survives every innerHTML rebuild.
                content.addEventListener('input', (e) => {
                    _editDirty = true;
                    if (e.target && e.target.matches && e.target.matches('#values-editor input[data-value-index]')) {
                        refreshBaseValueSelect();
                    }
                });
                content.addEventListener('change', (e) => {
                    _editDirty = true;
                    const n = e.target && e.target.name;
                    if (n === 'edit-isbase' || n === 'edit-nocontainer') syncFlyoutDependentRows();
                });
                content._flyoutWired = true;
            }
            syncFlyoutDependentRows();
        }

        // Dock the panel to the graph area: same top/height as .main-content,
        // flush with its left edge (right of the sidebar).
        function positionEditFlyout() {
            const overlay = document.getElementById('edit-modal');
            if (!overlay) return;
            const scope = overlay.parentElement || document;
            const main = scope.querySelector('.main-content') || document.querySelector('.main-content');
            if (!main) return;
            const r = main.getBoundingClientRect();
            overlay.style.left = r.left + 'px';
            overlay.style.top = r.top + 'px';
            overlay.style.height = r.height + 'px';
        }

        window.addEventListener('resize', () => {
            const overlay = document.getElementById('edit-modal');
            if (overlay && !overlay.classList.contains('hidden')) positionEditFlyout();
        });

        function setEditFlyoutMode(mode) {
            const dup = document.getElementById('edit-duplicate-btn');
            const del = document.getElementById('edit-delete-btn');
            if (dup) dup.style.display = mode === 'node' ? '' : 'none';
            if (del) del.style.display = mode === 'node' ? '' : 'none';
        }

        function confirmDiscardEdits() {
            if (!_editDirty || !editingNode) return true;
            return confirm('Discard unsaved changes to "' + editingNode.code + '"?');
        }

        // Duplicate (flyout button): save the current edits, clone the node
        // directly below with a numbered ID, and open the clone for editing.
        // Connections are not copied (same as the context-menu Duplicate).
        function duplicateFromEditor() {
            if (!editingNode) return;
            if (!applyNodeEditForm()) return;
            const orig = editingNode;
            const clone = JSON.parse(JSON.stringify(orig));
            clone.id = orig.type + '-' + (nodeIdCounter++);
            clone.code = nextNumberedCode(orig.code);
            clone.x = orig.x;
            clone.y = orig.y + estimateNodeHeight(orig) + 30;
            // Slide further down while something already sits there.
            const overlaps = () => nodes.some(n => n !== orig
                && Math.abs(n.x - clone.x) < 280 && Math.abs(n.y - clone.y) < 40);
            let guard = 0;
            while (overlaps() && guard++ < 50) clone.y += 40;

            nodes.push(clone);
            selectedNode = clone;
            selectedNodes = [clone];
            editingNode = null;
            _editDirty = false;
            renderAll();
            saveToLocalStorage();
            showToast('Saved — duplicated as ' + clone.code);
            openEditModal(clone);
        }

        // "STR-ELEV" → "STR-ELEV2", "STR-ELEV2" → "STR-ELEV3" (next free).
        function nextNumberedCode(code) {
            const m = /^(.*?)(\d+)$/.exec(code || '');
            const base = m ? m[1] : (code || 'NODE');
            let n = m ? parseInt(m[2], 10) + 1 : 2;
            const taken = new Set(nodes.map(x => (x.code || '').toLowerCase()));
            while (taken.has((base + n).toLowerCase())) n++;
            return base + n;
        }

        function estimateNodeHeight(node) {
            // Live element when rendered; else the formula the grouping code
            // uses (80 base + 35 per value, more for multi-port values).
            const el = document.querySelector('.graph-node[data-node-id="' + node.id + '"]');
            if (el && el.offsetHeight) return el.offsetHeight;
            let h = 80;
            normalizeValues(node.values).forEach(v => {
                const ports = v.outputPorts || 1;
                h += ports > 1 ? (ports * 24 + 16) : 35;
            });
            return h;
        }

        // ============================================
        // LOCATION NAMES — "…" beside Container Location
        // ============================================
        let _locationsEditorWorking = [];

        function openLocationsModal() {
            _locationsEditorWorking = window.CTRCache.getLocations();
            let modal = document.getElementById('locations-editor-modal');
            if (!modal) {
                modal = document.createElement('div');
                modal.id = 'locations-editor-modal';
                modal.className = 'modal-overlay hidden';
                modal.onclick = (e) => { if (e.target === modal) closeLocationsModal(); };
                modal.innerHTML = `
                    <div class="modal" style="min-width: 440px;">
                        <div class="modal-accent-bar" style="background: var(--ctr-blue);"></div>
                        <h2>Container Location Names</h2>
                        <div style="padding: 0 24px;">
                            <p style="font-size: 12px; color: var(--text-tertiary); margin: 0 0 12px 0;">
                                Renames apply to every node in this project. Spinners show the
                                first letter of each name; the stored code (F / R / G / I) never changes.
                            </p>
                            <div id="locations-editor-rows"></div>
                        </div>
                        <div class="modal-actions">
                            <button type="button" class="cancel-btn" onclick="resetLocationsToDefault()">Reset to Defaults</button>
                            <div class="modal-actions-right">
                                <button class="cancel-btn" onclick="closeLocationsModal()">Cancel</button>
                                <button class="save-btn" onclick="saveLocationsModal()">Save</button>
                            </div>
                        </div>
                    </div>`;
                document.body.appendChild(modal);
            }
            renderLocationsEditorRows();
            modal.classList.remove('hidden');
        }

        function closeLocationsModal() {
            const modal = document.getElementById('locations-editor-modal');
            if (modal) modal.classList.add('hidden');
        }

        function renderLocationsEditorRows() {
            const host = document.getElementById('locations-editor-rows');
            if (!host) return;
            host.innerHTML = _locationsEditorWorking.map((l, idx) => `
                <div class="modal-field flyout-row" style="grid-template-columns: 36px 1fr;">
                    <label class="row-label" style="text-align: center; font-weight: 700;">${_flyoutEsc(l.Code)}</label>
                    <input type="text" value="${_flyoutEsc(l.DisplayName)}" data-loc-idx="${idx}" placeholder="Name">
                </div>`).join('');
            host.querySelectorAll('input[data-loc-idx]').forEach(inp => {
                inp.addEventListener('input', () => {
                    _locationsEditorWorking[parseInt(inp.dataset.locIdx, 10)].DisplayName = inp.value;
                });
            });
        }

        function resetLocationsToDefault() {
            _locationsEditorWorking = window.CTRCache.getDefaultLocations();
            renderLocationsEditorRows();
        }

        function saveLocationsModal() {
            const seenFirst = new Set();
            for (const l of _locationsEditorWorking) {
                const name = (l.DisplayName || '').trim();
                if (!name) { showToast('Every location needs a name'); return; }
                const first = name.charAt(0).toUpperCase();
                if (seenFirst.has(first)) {
                    showToast('Two names start with "' + first + '" — spinners show first letters, so they must differ');
                    return;
                }
                seenFirst.add(first);
                l.DisplayName = name;
            }
            window.CTRCache.setLocations(_locationsEditorWorking);
            closeLocationsModal();
            renderAll();                      // every node spinner → new letters
            refreshFlyoutLocationDisplay();   // and the open flyout
            if (window.CTRCache.markDirty) CTRCache.markDirty('graph');
            showToast('Location names updated');
        }

        function openEditModal(node) {
            if (editingNode && editingNode !== node && !confirmDiscardEdits()) return;
            editingNode = node;
            const modal = document.getElementById('edit-modal');
            const title = document.getElementById('modal-title');
            const content = document.getElementById('modal-content');

            // Get auto-calculated status from connections
            const connectionStatus = getNodeConnectionStatus(node.id);
            const statusInfo = [];
            if (connectionStatus.dependent) statusInfo.push('Dependent');
            if (connectionStatus.hasAnd) statusInfo.push('AND');
            if (connectionStatus.hasOr) statusInfo.push('OR');
            const statusText = statusInfo.length > 0 ? statusInfo.join(', ') : 'None';

            const typeName = node.type === 'option' ? 'Option' : 'SubOption';
            const values = normalizeValues(node.values);

            // Set accent bar color to match node type/status
            const accentColor = getNodeAccentColor(node, connectionStatus);
            let accentBar = modal.querySelector('.modal-accent-bar');
            if (!accentBar) {
                accentBar = document.createElement('div');
                accentBar.className = 'modal-accent-bar';
                const modalInner = modal.querySelector('.modal');
                modalInner.insertBefore(accentBar, modalInner.firstChild);
            }
            accentBar.style.background = accentColor;

            title.textContent = 'Edit ' + typeName;
            content.innerHTML = renderNodeEditForm(node, typeName, values, statusText);
            wireNodeEditForm();
            setEditFlyoutMode('node');
            positionEditFlyout();
            modal.classList.remove('hidden');
            _editDirty = false;
            const codeEl = document.getElementById('edit-code');
            if (codeEl) { codeEl.focus(); codeEl.select(); }
        }
        
        function closeModal(force) {
            const modal = document.getElementById('edit-modal');
            if (!modal || modal.classList.contains('hidden')) return;
            if (!force && !confirmDiscardEdits()) return;
            modal.classList.add('hidden');
            editingNode = null;
            editingGroup = null;
            _editDirty = false;
        }
        
        // v5: Group edit modal
        function openGroupEditModal(group) {
            if (editingNode && !confirmDiscardEdits()) return;
            editingGroup = group;
            const modal = document.getElementById('edit-modal');
            const title = document.getElementById('modal-title');
            const content = document.getElementById('modal-content');

            // Set accent bar for groups (use blue)
            let accentBar = modal.querySelector('.modal-accent-bar');
            if (!accentBar) {
                accentBar = document.createElement('div');
                accentBar.className = 'modal-accent-bar';
                const modalInner = modal.querySelector('.modal');
                modalInner.insertBefore(accentBar, modalInner.firstChild);
            }
            accentBar.style.background = 'var(--ctr-blue)';

            title.textContent = 'Edit Group';
            content.innerHTML = `
                <div class="modal-fields-grid">
                    <div class="modal-field">
                        <label>Group Code</label>
                        <input type="text" id="edit-code" value="${group.code}" placeholder="e.g., GRP-LOFT-BUNDLE">
                    </div>
                    <div class="modal-field">
                        <label>Category</label>
                        <div style="display: flex; gap: 6px; align-items: stretch;">
                            <select id="edit-category" style="flex: 1;">${renderCategoryOptionsHtml(group.category)}</select>
                            <button type="button"
                                    onclick="openCategoriesModal()"
                                    title="Edit category catalogue"
                                    style="padding: 0 12px;
                                           background: var(--bg-input);
                                           border: 1px solid var(--border-secondary);
                                           border-radius: var(--radius-sm);
                                           color: var(--text-primary);
                                           font-size: 13px;
                                           cursor: pointer;">…</button>
                        </div>
                    </div>
                    <div class="modal-field full-width">
                        <label>Description</label>
                        <input type="text" id="edit-description" value="${group.description || ''}" placeholder="e.g., Loft Options Bundle">
                    </div>
                    <div class="modal-field">
                        <label>Value / Label</label>
                        <input type="text" id="edit-value" value="${group.value || ''}" placeholder="e.g., Loft Package A">
                    </div>
                    <div class="modal-field">
                        <label style="color: var(--text-tertiary); font-size: 11px;">
                            Contains: <strong>${(group.nodeIds || []).length} nodes</strong>
                            ${(group.childGroupIds || []).length > 0 ? `, ${group.childGroupIds.length} nested groups` : ''}
                        </label>
                    </div>
                </div>
            `;
            
            setEditFlyoutMode('group');
            positionEditFlyout();
            modal.classList.remove('hidden');
        }

        function saveGroupModal() {
            if (!editingGroup) return;
            
            editingGroup.code = document.getElementById('edit-code').value.trim() || editingGroup.code;
            editingGroup.description = document.getElementById('edit-description').value.trim();
            editingGroup.category = document.getElementById('edit-category').value;
            editingGroup.value = document.getElementById('edit-value').value.trim();
            
            closeModal();
            renderAll();
            saveToLocalStorage();
            showToast('Group updated');
        }
        
        function applyNodeEditForm() {
            if (!editingNode) return false;
            
            editingNode.code = document.getElementById('edit-code').value.trim() || editingNode.code;
            editingNode.description = document.getElementById('edit-description').value.trim();
            editingNode.category = document.getElementById('edit-category').value;
            editingNode.required = radioValue('edit-required');
            editingNode.noContainer = radioValue('edit-nocontainer');
            // Location: only writable when not inherited (the select is disabled in that case)
            const locSelect = document.getElementById('edit-location');
            if (locSelect && !locSelect.disabled && LOCATION_VALUES.indexOf(locSelect.value) >= 0) {
                editingNode.location = locSelect.value;
            }
            // Dependent status is auto-calculated from connections, not stored on node
            
            // Gather values with port counts (v5 format)
            const valueInputs = document.querySelectorAll('#values-editor input[data-value-index]');
            const portInputs = document.querySelectorAll('#values-editor input[data-ports-index]');
            
            const newValues = Array.from(valueInputs).map((input, idx) => {
                const name = input.value.trim();
                const portInput = portInputs[idx];
                const outputPorts = portInput ? Math.max(1, Math.min(10, parseInt(portInput.value) || 1)) : 1;
                return { name, outputPorts };
            }).filter(v => v.name);
            
            // Update connections if values were removed
            const oldValueCount = normalizeValues(editingNode.values).length;
            const newValueCount = newValues.length;
            
            if (newValueCount < oldValueCount) {
                connections = connections.filter(c => {
                    if (c.from.nodeId === editingNode.id && c.from.valueIndex >= newValueCount) {
                        return false;
                    }
                    if (c.to.nodeId === editingNode.id && c.to.valueIndex >= newValueCount) {
                        return false;
                    }
                    return true;
                });
            }
            
            // Clean up connections for reduced port counts
            newValues.forEach((val, idx) => {
                connections = connections.filter(c => {
                    if (c.from.nodeId === editingNode.id && c.from.valueIndex === idx) {
                        if (c.from.portIndex >= val.outputPorts) {
                            return false;
                        }
                    }
                    return true;
                });
            });

            // Base House flag — at most one base value per option. The base
            // value select is index-based, so renames in the same session
            // stay attached; a removed base value falls back to the first.
            {
                const baseSel = document.getElementById('edit-basevalue');
                let baseIdx = -1;
                if (radioValue('edit-isbase') && newValues.length > 0) {
                    baseIdx = baseSel ? parseInt(baseSel.value, 10) : 0;
                    if (isNaN(baseIdx) || baseIdx < 0 || baseIdx >= newValues.length) baseIdx = 0;
                }
                newValues.forEach((v, i) => { v.isBase = (i === baseIdx); });
            }

            editingNode.values = newValues;
            return true;
        }

        function saveModal() {
            if (!applyNodeEditForm()) return;
            closeModal(true);
            renderAll();
            saveToLocalStorage();
            showToast('Node updated');
        }
        
        function deleteCurrentNode() {
            if (editingNode) {
                deleteNode(editingNode.id);
                closeModal(true);
                showToast('Node deleted');
            }
        }
        
        function addValueRow() {
            const editor = document.getElementById('values-editor');
            if (!editor) return;
            const addBtn = editor.querySelector('.add-value-btn');
            const newIndex = editor.querySelectorAll('.value-row').length;
            const tmp = document.createElement('div');
            tmp.innerHTML = renderValueRowHtml(newIndex, 'New Value', 1);
            const row = tmp.firstElementChild;
            editor.insertBefore(row, addBtn);
            refreshBaseValueSelect();
            _editDirty = true;
            row.querySelector('input[data-value-index]').select();
        }

        function renumberValueRows() {
            const editor = document.getElementById('values-editor');
            if (!editor) return;
            editor.querySelectorAll('.value-row').forEach((row, idx) => {
                row.dataset.index = idx;
                const nameIn = row.querySelector('input[data-value-index]');
                const portIn = row.querySelector('input[data-ports-index]');
                const num = row.querySelector('.value-num');
                if (nameIn) nameIn.dataset.valueIndex = idx;
                if (portIn) portIn.dataset.portsIndex = idx;
                if (num) num.textContent = (idx + 1) + '.';
            });
        }
        
        function removeValueRow(btn) {
            const row = btn.closest('.value-row');
            if (row) row.remove();
            renumberValueRows();
            refreshBaseValueSelect();
            _editDirty = true;
        }
        
        // ============================================
        // TOOLBAR
        // ============================================
        
        function updateToolbar() {
            const hasNodes = selectedNodes.length > 0 || selectedNode;
            const hasGroup = selectedGroup !== null;
            const hasMultipleNodes = selectedNodes.length > 1;
            const hasExactlyTwoNodes = selectedNodes.length === 2;
            const hasClipboard = clipboard.nodes.length > 0;
            
            // Update button states
            document.getElementById('btn-edit').disabled = !hasNodes && !hasGroup;
            document.getElementById('btn-copy').disabled = !hasNodes;
            document.getElementById('btn-paste').disabled = !hasClipboard;
            document.getElementById('btn-duplicate').disabled = !hasNodes;
            document.getElementById('btn-group').disabled = !hasNodes;
            document.getElementById('btn-ungroup').disabled = !hasGroup;
            document.getElementById('btn-required').disabled = !hasNodes || hasGroup;
            document.getElementById('btn-permutate').disabled = !hasExactlyTwoNodes;
            document.getElementById('btn-delete').disabled = !hasNodes && !hasGroup;
            
            // Update status text
            const status = document.getElementById('toolbar-status');
            if (hasGroup) {
                status.textContent = `Group: ${selectedGroup.code}`;
                status.style.display = 'inline';
            } else if (hasMultipleNodes) {
                status.textContent = `${selectedNodes.length} nodes selected`;
                status.style.display = 'inline';
            } else if (selectedNode) {
                status.textContent = `${selectedNode.type}: ${selectedNode.code}`;
                status.style.display = 'inline';
            } else {
                status.textContent = '';
                status.style.display = 'none';
            }
        }
        
        // v5: Check if a node should be added to or removed from groups based on position
        function updateNodeGroupMembership(node) {
            const values = normalizeValues(node.values);
            let nodeHeight = 80;
            values.forEach(v => {
                const ports = v.outputPorts || 1;
                nodeHeight += ports > 1 ? (ports * 24 + 16) : 35;
            });
            
            const nodeCenterX = node.x + 140;
            const nodeCenterY = node.y + nodeHeight / 2;
            
            groups.forEach(group => {
                // Skip groups that are manually sized (no nodes yet or being resized)
                const isInside = nodeCenterX >= group.x && 
                                 nodeCenterX <= group.x + group.width &&
                                 nodeCenterY >= group.y && 
                                 nodeCenterY <= group.y + group.height;
                
                const alreadyInGroup = (group.nodeIds || []).includes(node.id);
                
                if (isInside && !alreadyInGroup) {
                    // Add node to group
                    if (!group.nodeIds) group.nodeIds = [];
                    group.nodeIds.push(node.id);
                    showToast(`Added ${node.code} to ${group.code}`);
                } else if (!isInside && alreadyInGroup) {
                    // Remove node from group
                    group.nodeIds = group.nodeIds.filter(id => id !== node.id);
                    showToast(`Removed ${node.code} from ${group.code}`);
                }
            });
        }
        
        // Also check group membership for multiple selected nodes after multi-drag
        function updateAllSelectedNodeGroupMembership() {
            const nodesToCheck = selectedNodes.length > 0 ? selectedNodes : (selectedNode ? [selectedNode] : []);
            nodesToCheck.forEach(node => {
                updateNodeGroupMembership(node);
            });
        }
        
        // ============================================
        // CONTEXT MENU
        // ============================================
        
        function showContextMenu(x, y) {
            const menu = document.getElementById('context-menu');
            
            // Dynamically update menu items based on selection state
            const hasNodes = selectedNodes.length > 0 || selectedNode;
            const hasGroup = selectedGroup !== null;
            const hasMultipleNodes = selectedNodes.length > 1;
            const hasExactlyTwoNodes = selectedNodes.length === 2;
            
            // Update menu content based on context
            let menuHtml = '';
            
            if (hasGroup) {
                // Group-specific menu
                menuHtml = `
                    <div class="context-menu-item" onclick="openGroupEditModal(selectedGroup); hideContextMenu();">✏️ Edit Group</div>
                    <div class="context-menu-divider"></div>
                    <div class="context-menu-item" onclick="ungroupSelectedNode()">📤 Ungroup</div>
                    <div class="context-menu-divider"></div>
                    <div class="context-menu-item danger" onclick="deleteSelectedNode()">🗑️ Delete Group</div>
                `;
            } else if (hasNodes) {
                // Node-specific menu
                menuHtml = `
                    <div class="context-menu-item" onclick="editSelectedNode()">✏️ Edit</div>
                    <div class="context-menu-item" onclick="copySelectedNodes()">📋 Copy (Ctrl+C)</div>
                    <div class="context-menu-item" onclick="duplicateSelectedNode()">📄 Duplicate</div>
                    <div class="context-menu-item" onclick="toggleRequired()">⭐ Toggle Required</div>
                    <div class="context-menu-divider"></div>
                    <div class="context-menu-item" onclick="groupSelectedNodes()">📁 Group ${hasMultipleNodes ? '(' + selectedNodes.length + ' nodes)' : ''} (Ctrl+G)</div>
                    ${hasExactlyTwoNodes ? '<div class="context-menu-item" onclick="permutateConnections()">🔗 Permutate (Connect Across)</div>' : ''}
                    <div class="context-menu-divider"></div>
                    <div class="context-menu-item danger" onclick="deleteSelectedNode()">🗑️ Delete${hasMultipleNodes ? ' (' + selectedNodes.length + ')' : ''}</div>
                `;
            } else {
                // Empty canvas menu
                menuHtml = `
                    <div class="context-menu-item" onclick="addOptionNode(); hideContextMenu();">➕ Add Option Node</div>
                    <div class="context-menu-item" onclick="addSubOptionNode(); hideContextMenu();">➕ Add SubOption Node</div>
                    <div class="context-menu-item" onclick="addGroupNode(); hideContextMenu();">📁 Add Group Container</div>
                    <div class="context-menu-divider"></div>
                    <div class="context-menu-item" onclick="pasteNodes()">📋 Paste (Ctrl+V)</div>
                `;
            }
            
            menu.innerHTML = menuHtml;
            menu.style.left = x + 'px';
            menu.style.top = y + 'px';
            menu.classList.remove('hidden');
        }
        
        function hideContextMenu() {
            document.getElementById('context-menu').classList.add('hidden');
        }
        
        // Close context menu when clicking anywhere outside it
        document.addEventListener('click', (e) => {
            const menu = document.getElementById('context-menu');
            if (!menu.classList.contains('hidden') && !menu.contains(e.target)) {
                hideContextMenu();
            }
        });
        
        // Also close on escape key
        document.addEventListener('keydown', (e) => {
            if (e.key === 'Escape') {
                hideContextMenu();
                closeHelpModal();
            }
            if (e.key === 'F1') {
                e.preventDefault();
                showHelpModal();
            }
        });
        
        function editSelectedNode() {
            if (selectedGroup) {
                openGroupEditModal(selectedGroup);
            } else if (selectedNode) {
                openEditModal(selectedNode);
            }
            hideContextMenu();
        }
        
        function duplicateSelectedNode() {
            const nodesToDuplicate = selectedNodes.length > 0 ? selectedNodes : (selectedNode ? [selectedNode] : []);
            
            if (nodesToDuplicate.length > 0) {
                const newNodes = [];
                nodesToDuplicate.forEach(origNode => {
                    const newNode = JSON.parse(JSON.stringify(origNode));
                    newNode.id = origNode.type + '-' + (nodeIdCounter++);
                    newNode.x += 30;
                    newNode.y += 30;
                    newNode.code = newNode.code + '-COPY';
                    nodes.push(newNode);
                    newNodes.push(newNode);
                });
                
                // Select the duplicated nodes
                selectedNodes = newNodes;
                selectedNode = newNodes[0];
                renderAll();
                saveToLocalStorage();
                showToast(newNodes.length > 1 ? `${newNodes.length} nodes duplicated` : 'Node duplicated');
            }
            hideContextMenu();
        }
        
        function deleteSelectedNode() {
            // Handle group deletion
            if (selectedGroup) {
                deleteGroup(selectedGroup.id);
                showToast('Group deleted');
                hideContextMenu();
                return;
            }
            
            const nodesToDelete = selectedNodes.length > 0 ? selectedNodes : (selectedNode ? [selectedNode] : []);
            
            if (nodesToDelete.length > 0) {
                nodesToDelete.forEach(node => {
                    deleteNode(node.id);
                });
                selectedNodes = [];
                selectedNode = null;
                showToast(nodesToDelete.length > 1 ? `${nodesToDelete.length} nodes deleted` : 'Node deleted');
            }
            hideContextMenu();
        }
        
        // ============================================
        // ZOOM & LAYOUT
        // ============================================
        
        function zoomIn() {
            canvasZoom = Math.min(2, canvasZoom * 1.2);
            updateCanvasTransform();
            updateZoomIndicator();
        }
        
        function zoomOut() {
            canvasZoom = Math.max(0.01, canvasZoom / 1.2);
            updateCanvasTransform();
            updateZoomIndicator();
        }
        
        function resetView() {
            // Zoom extents — fit all nodes in view. When the canvas is empty,
            // fall back to the old "reset to origin" behavior so the button
            // still does something useful.
            if (nodes.length === 0) {
                canvasZoom = 1;
                canvasOffset = { x: 0, y: 0 };
                updateCanvasTransform();
                updateZoomIndicator();
                return;
            }
            fitToView();
        }

        function fitToView() {
            if (nodes.length === 0) return;

            const canvas = document.getElementById('graph-canvas');
            const cw = canvas.clientWidth;
            const ch = canvas.clientHeight;
            if (cw === 0 || ch === 0) return;

            const nodeW = 280;
            let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
            nodes.forEach(function(n) {
                var nh = 100 + (n.values ? n.values.length : 0) * 35;
                if (n.x < minX) minX = n.x;
                if (n.y < minY) minY = n.y;
                if (n.x + nodeW > maxX) maxX = n.x + nodeW;
                if (n.y + nh > maxY) maxY = n.y + nh;
            });

            const bw = maxX - minX;
            const bh = maxY - minY;
            if (bw === 0 && bh === 0) return;

            const pad = 60;
            const zoom = Math.min((cw - pad * 2) / bw, (ch - pad * 2) / bh, 1.5);
            const clampedZoom = Math.max(0.01, Math.min(zoom, 1.5));

            const cx = minX + bw / 2;
            const cy = minY + bh / 2;
            canvasZoom = clampedZoom;
            canvasOffset = {
                x: cw / 2 - cx * clampedZoom,
                y: ch / 2 - cy * clampedZoom
            };
            updateCanvasTransform();
            updateZoomIndicator();
        }
        
        function autoLayout() {
            if (nodes.length === 0) return;
            
            const startX = 50;
            const colWidth = 320;
            const rowGap = 40;
            
            // Helper functions
            const categoryOrder = ['STR', 'CAB', 'PLB', 'ELC', 'WIN', 'EXT', 'Other'];
            
            function getCategory(node) {
                const codePrefix = node.code ? node.code.split('-')[0].toUpperCase() : null;
                const validPrefixes = ['STR', 'CAB', 'PLB', 'ELC', 'WIN', 'EXT'];
                return validPrefixes.includes(codePrefix) ? codePrefix : (node.category || 'Other');
            }
            
            function getNodeHeight(node) {
                return 100 + (node.values?.length || 0) * 35;
            }
            
            function sortNodes(nodeList) {
                return nodeList.sort((a, b) => {
                    const catA = getCategory(a);
                    const catB = getCategory(b);
                    const catIdxA = categoryOrder.indexOf(catA);
                    const catIdxB = categoryOrder.indexOf(catB);
                    if (catIdxA !== catIdxB) return catIdxA - catIdxB;
                    return (a.code || '').localeCompare(b.code || '');
                });
            }
            
            // Categorize nodes based on their connections
            const standaloneNodes = []; // No connections - LEFT column (Column 1)
            const sourceNodes = [];     // Have outgoing connections - MIDDLE column (Column 2)
            const targetNodes = [];     // Have incoming connections - RIGHT column (Column 3)
            
            nodes.forEach(node => {
                const hasOutgoing = connections.some(c => c.from.nodeId === node.id);
                const hasIncoming = connections.some(c => c.to.nodeId === node.id);
                
                if (!hasOutgoing && !hasIncoming) {
                    // No connections at all - standalone
                    standaloneNodes.push(node);
                } else if (hasOutgoing && !hasIncoming) {
                    // Only outputs - pure source
                    sourceNodes.push(node);
                } else if (hasIncoming && !hasOutgoing) {
                    // Only inputs - pure target
                    targetNodes.push(node);
                } else {
                    // Has both - this node is in the middle of a chain
                    // Put it in sources so its targets align to it
                    sourceNodes.push(node);
                }
            });
            
            // Sort all groups by category then alphabetically
            sortNodes(standaloneNodes);
            sortNodes(sourceNodes);
            sortNodes(targetNodes);
            
            // Determine column X positions
            // Column 1: Standalone (LEFT)
            // Column 2: Sources (MIDDLE) - only if we have connected nodes
            // Column 3: Targets (RIGHT)
            
            let col1X = startX;
            let col2X, col3X;
            
            if (standaloneNodes.length > 0 && (sourceNodes.length > 0 || targetNodes.length > 0)) {
                // Have both standalone and connected nodes
                col2X = startX + colWidth;
                col3X = startX + colWidth * 2;
            } else if (standaloneNodes.length > 0) {
                // Only standalone nodes
                col2X = startX;
                col3X = startX;
            } else {
                // Only connected nodes - no standalone column needed
                col2X = startX;
                col3X = startX + colWidth;
            }
            
            // COLUMN 1 (LEFT): Standalone nodes - no connections
            let col1Y = 50;
            standaloneNodes.forEach(node => {
                node.x = col1X;
                node.y = col1Y;
                col1Y += getNodeHeight(node) + rowGap;
            });
            
            // COLUMN 2 (MIDDLE): Source nodes - have outgoing connections
            let col2Y = 50;
            const sourcePositions = {}; // Track Y positions of sources for alignment
            
            sourceNodes.forEach(node => {
                node.x = col2X;
                node.y = col2Y;
                sourcePositions[node.id] = { y: col2Y, height: getNodeHeight(node) };
                col2Y += getNodeHeight(node) + rowGap;
            });
            
            // COLUMN 3 (RIGHT): Target nodes - aligned with their source connections
            const positioned = new Set();
            const targetYPositions = []; // Track occupied Y ranges in target column
            
            // First pass: Position targets aligned with their connected sources
            sourceNodes.forEach(sourceNode => {
                // Get all nodes this source connects TO
                const connectedTargetIds = connections
                    .filter(c => c.from.nodeId === sourceNode.id)
                    .map(c => c.to.nodeId);
                
                // Find unique targets (may connect to same target multiple times)
                const uniqueTargetIds = [...new Set(connectedTargetIds)];
                
                let alignY = sourceNode.y;
                
                uniqueTargetIds.forEach(targetId => {
                    const targetNode = targetNodes.find(n => n.id === targetId);
                    if (targetNode && !positioned.has(targetId)) {
                        // Check if this Y position is already occupied
                        const nodeHeight = getNodeHeight(targetNode);
                        let finalY = alignY;
                        
                        // Find a non-overlapping position
                        let attempts = 0;
                        while (attempts < 100) {
                            const overlaps = targetYPositions.some(pos => {
                                const top1 = finalY;
                                const bottom1 = finalY + nodeHeight;
                                const top2 = pos.y;
                                const bottom2 = pos.y + pos.height;
                                return !(bottom1 + rowGap <= top2 || top1 >= bottom2 + rowGap);
                            });
                            
                            if (!overlaps) break;
                            finalY += 20; // Shift down to find space
                            attempts++;
                        }
                        
                        targetNode.x = col3X;
                        targetNode.y = finalY;
                        targetYPositions.push({ y: finalY, height: nodeHeight });
                        positioned.add(targetId);
                        
                        alignY = finalY + nodeHeight + rowGap;
                    }
                });
            });
            
            // Second pass: Position any remaining targets that weren't connected to sources in our list
            // (This handles targets connected to other targets, i.e., chain connections)
            let remainingY = 50;
            targetNodes.forEach(node => {
                if (!positioned.has(node.id)) {
                    const nodeHeight = getNodeHeight(node);
                    
                    // Find non-overlapping position
                    while (targetYPositions.some(pos => {
                        const top1 = remainingY;
                        const bottom1 = remainingY + nodeHeight;
                        const top2 = pos.y;
                        const bottom2 = pos.y + pos.height;
                        return !(bottom1 + rowGap <= top2 || top1 >= bottom2 + rowGap);
                    })) {
                        remainingY += 20;
                    }
                    
                    node.x = col3X;
                    node.y = remainingY;
                    targetYPositions.push({ y: remainingY, height: nodeHeight });
                    remainingY += nodeHeight + rowGap;
                    positioned.add(node.id);
                }
            });
            
            renderAll();
            saveToLocalStorage();
            showToast('Auto layout applied');
        }
        
        // ============================================
        // IMPORT / EXPORT
        // ============================================
        
        function loadFromRegistry(registry) {
            nodes = [];
            groups = [];  // v5: Reset groups
            connections = [];
            connectionIdCounter = 1;
            groupIdCounter = 1;  // v5

            // Stash OptionValues from loaded data so exportToRegistry can
            // preserve DB Manager fields (HostElementId, Width, Height)
            _loadedOptionValues = {};
            ['Options', 'SubOptions'].forEach(section => {
                const opts = registry[section] || {};
                Object.keys(opts).forEach(optCode => {
                    const vals = opts[optCode].OptionValues || {};
                    Object.keys(vals).forEach(valName => {
                        _loadedOptionValues[optCode + ':' + valName] = vals[valName];
                    });
                });
            });

            // Persist Containers and Actions from the registry into localStorage
            // so that subsequent saves (from any tab) don't wipe them out
            try {
                var raw = localStorage.getItem('ctr_graph_data_v5');
                var lsData = raw ? JSON.parse(raw) : {};
                var changed = false;
                if (registry.Containers) { lsData.Containers = registry.Containers; changed = true; }
                if (registry.Actions) { lsData.Actions = registry.Actions; changed = true; }
                // Project catalogues come from the model too; a model without
                // one means "defaults", so a stale local copy is cleared.
                ['Categories', 'Locations'].forEach(function (key) {
                    if (registry[key] && registry[key].length > 0) { lsData[key] = registry[key]; changed = true; }
                    else if (lsData[key]) { delete lsData[key]; changed = true; }
                });
                if (changed) {
                    localStorage.setItem('ctr_graph_data_v5', JSON.stringify(lsData));
                    console.log('[loadFromRegistry] Persisted Containers/Actions to localStorage');
                }
            } catch (e) {
                console.error('[loadFromRegistry] Failed to persist Containers/Actions:', e);
            }

            // Check if GraphLayout exists (file was previously saved from this editor)
            if (registry.GraphLayout && registry.GraphLayout.nodes && registry.GraphLayout.nodes.length > 0) {
                console.log('Loading from GraphLayout - restoring saved positions and connections');
                
                // Restore nodes from saved layout
                nodes = registry.GraphLayout.nodes.map(n => ({...n}));

                // "No Container" is also stored on the registry option (the
                // Schema Viewer edits it there) — the registry copy wins over
                // the layout node's copy so an outside edit isn't overwritten
                // on the next save.
                nodes.forEach(n => {
                    const src = n.type === 'option'    ? (registry.Options    || {})[n.code]
                              : n.type === 'suboption' ? (registry.SubOptions || {})[n.code]
                              : null;
                    if (src) n.noContainer = src.NoContainer === true;
                });
                
                // v5: Restore groups from saved layout
                groups = (registry.GraphLayout.groups || []).map(g => ({...g}));
                
                // Restore connections from saved layout
                connections = (registry.GraphLayout.connections || []).map(c => ({...c}));

                // Collapse expanded value→value dependent connections back to value→node form
                connections = collapseToNodeLevelConnections(connections);

                // Restore counters
                nodeIdCounter = registry.GraphLayout.nodeIdCounter || nodes.length + 1;
                groupIdCounter = registry.GraphLayout.groupIdCounter || groups.length + 1;  // v5
                connectionIdCounter = registry.GraphLayout.connectionIdCounter || connections.length + 1;

                renderAll();
                return;
            }
            
            // No GraphLayout - create default layout from registry data
            console.log('No GraphLayout found - creating default layout from registry');
            
            // Collect all options first (unsorted)
            const tempOptions = [];
            const tempSubOptions = [];
            
            // Process Options
            if (registry.Options) {
                Object.entries(registry.Options).forEach(([code, opt]) => {
                    // v5: Convert values to new format with outputPorts
                    const values = Object.entries(opt.OptionValues || {}).map(([name, data]) => ({
                        name: name,
                        outputPorts: data.OutputPorts || 1,
                        isBase: data.IsBase === true
                    }));
                    
                    tempOptions.push({
                        id: 'option-' + code,
                        type: 'option',
                        x: 0,
                        y: 0,
                        code: code,
                        description: opt.Description || '',
                        category: opt.Category || 'STR',
                        required: opt.Required || false,
                        dependent: opt.Dependent || false,
                        noContainer: opt.NoContainer === true,
                        values: values
                    });
                });
            }
            
            // Process SubOptions
            if (registry.SubOptions) {
                Object.entries(registry.SubOptions).forEach(([code, subOpt]) => {
                    let values = [];
                    if (subOpt.Universal && subOpt.OptionValues) {
                        // v5: Convert values to new format with outputPorts
                        values = Object.entries(subOpt.OptionValues).map(([name, data]) => ({
                            name: name,
                            outputPorts: data.OutputPorts || 1,
                            isBase: data.IsBase === true
                        }));
                    } else if (subOpt.ParentValues) {
                        const valueMap = new Map();
                        Object.values(subOpt.ParentValues).forEach(pv => {
                            if (pv.OptionValues) {
                                Object.entries(pv.OptionValues).forEach(([name, data]) => {
                                    valueMap.set(name, { name, outputPorts: data.OutputPorts || 1, isBase: data.IsBase === true });
                                });
                            }
                        });
                        values = Array.from(valueMap.values());
                    } else if (subOpt.OptionValues) {
                        values = Object.entries(subOpt.OptionValues).map(([name, data]) => ({
                            name: name,
                            outputPorts: data.OutputPorts || 1,
                            isBase: data.IsBase === true
                        }));
                    }
                    
                    tempSubOptions.push({
                        id: 'suboption-' + code,
                        type: 'suboption',
                        x: 0,
                        y: 0,
                        code: code,
                        description: subOpt.Description || '',
                        category: subOpt.Category || 'STR',
                        universal: subOpt.Universal || false,
                        required: subOpt.Required || false,
                        dependent: subOpt.Dependent || false,
                        noContainer: subOpt.NoContainer === true,
                        values: values
                    });
                });
            }
            
            // v5: Load groups from registry
            if (registry.Groups) {
                Object.entries(registry.Groups).forEach(([code, grp]) => {
                    groups.push({
                        id: 'group-' + (groupIdCounter++),
                        type: 'group',
                        x: grp.x || 100,
                        y: grp.y || 100,
                        width: grp.width || 400,
                        height: grp.height || 300,
                        code: code,
                        description: grp.Description || '',
                        category: grp.Category || 'STR',
                        value: grp.Value || '',
                        nodeIds: grp.ContainedOptions || [],
                        childGroupIds: grp.ContainedGroups || []
                    });
                });
            }
            
            // Sort by category then alphabetically
            const categoryOrder = ['STR', 'CAB', 'PLB', 'ELC', 'WIN', 'EXT', 'Other'];
            
            function getCategory(node) {
                const codePrefix = node.code ? node.code.split('-')[0].toUpperCase() : null;
                const validPrefixes = ['STR', 'CAB', 'PLB', 'ELC', 'WIN', 'EXT'];
                return validPrefixes.includes(codePrefix) ? codePrefix : (node.category || 'Other');
            }
            
            function sortByCategory(a, b) {
                const catA = getCategory(a);
                const catB = getCategory(b);
                const catIdxA = categoryOrder.indexOf(catA);
                const catIdxB = categoryOrder.indexOf(catB);
                if (catIdxA !== catIdxB) return catIdxA - catIdxB;
                return (a.code || '').localeCompare(b.code || '');
            }
            
            tempOptions.sort(sortByCategory);
            tempSubOptions.sort(sortByCategory);
            
            // Position options in first column (v5: calculate height with multi-port)
            let yOffset = 50;
            tempOptions.forEach(node => {
                node.x = 50;
                node.y = yOffset;
                let height = 80;
                normalizeValues(node.values).forEach(v => {
                    height += (v.outputPorts > 1) ? (v.outputPorts * 24 + 16) : 35;
                });
                yOffset += height + 20;
                nodes.push(node);
            });
            
            // Position suboptions in second column
            let subY = 50;
            tempSubOptions.forEach(node => {
                node.x = 370;
                node.y = subY;
                let height = 80;
                normalizeValues(node.values).forEach(v => {
                    height += (v.outputPorts > 1) ? (v.outputPorts * 24 + 16) : 35;
                });
                subY += height + 20;
                nodes.push(node);
            });
            
            nodeIdCounter = nodes.length + 1;

            // Reconstruct dependent connections from registry ParentValue data
            const nodeByCode = {};
            nodes.forEach(n => { nodeByCode[n.code] = n; });

            ['Options', 'SubOptions'].forEach(section => {
                const opts = registry[section] || {};
                Object.entries(opts).forEach(([code, opt]) => {
                    const childNode = nodeByCode[code];
                    if (!childNode) return;
                    const vals = opt.OptionValues || {};
                    // Collect unique parent "CODE:Value" entries across all values
                    const parentSet = new Set();
                    Object.values(vals).forEach(vData => {
                        if (vData.ParentValues) {
                            vData.ParentValues.forEach(pv => parentSet.add(pv));
                        } else if (vData.ParentValue) {
                            parentSet.add(vData.ParentValue);
                        }
                    });
                    parentSet.forEach(pv => {
                        const parts = pv.split(':');
                        const parentCode = parts[0];
                        const parentValueName = parts.slice(1).join(':');
                        const parentNode = nodeByCode[parentCode];
                        if (!parentNode) return;
                        const parentValues = normalizeValues(parentNode.values);
                        const parentValueIndex = parentValues.findIndex(v => v.name === parentValueName);
                        if (parentValueIndex < 0) return;
                        // Create value→node dependent connection
                        connections.push({
                            id: 'conn-' + (connectionIdCounter++),
                            type: 'dependent',
                            required: false,
                            from: { nodeId: parentNode.id, valueIndex: parentValueIndex, portIndex: 0 },
                            to: { nodeId: childNode.id, valueIndex: 'node', portIndex: 0 }
                        });
                    });
                });
            });

            renderAll();
        }

        /**
         * Collapse expanded value→value dependent connections into value→node form.
         * If a parent value has dependent connections to ALL values of a child node,
         * replace them with a single value→node connection.
         */
        function collapseToNodeLevelConnections(conns) {
            // Group dependent connections by from-value → to-node
            const connGroups = {};
            const nonDependent = [];

            conns.forEach(c => {
                if (c.type !== 'dependent' || c.from.valueIndex === 'node') {
                    nonDependent.push(c);
                    return;
                }
                // Already in value→node form — keep as-is
                if (c.to.valueIndex === 'node') {
                    nonDependent.push(c);
                    return;
                }
                const key = c.from.nodeId + ':' + c.from.valueIndex + '->' + c.to.nodeId;
                if (!connGroups[key]) connGroups[key] = [];
                connGroups[key].push(c);
            });

            const result = nonDependent.slice();

            Object.entries(connGroups).forEach(([key, groupConns]) => {
                const sample = groupConns[0];
                const toNode = nodes.find(n => n.id === sample.to.nodeId);
                const toValueCount = toNode ? normalizeValues(toNode.values).length : 0;

                if (toValueCount > 0 && groupConns.length >= toValueCount) {
                    // Collapse: replace with single value→node connection
                    result.push({
                        id: sample.id,
                        type: 'dependent',
                        required: sample.required || false,
                        requiredValue: sample.requiredValue,
                        from: { nodeId: sample.from.nodeId, valueIndex: sample.from.valueIndex, portIndex: sample.from.portIndex || 0 },
                        to: { nodeId: sample.to.nodeId, valueIndex: 'node', portIndex: 0 }
                    });
                } else {
                    // Partial connections — keep individual value→value connections
                    groupConns.forEach(c => result.push(c));
                }
            });

            return result;
        }

        // Expand node-level connections into individual value-to-value connections
        function expandNodeLevelConnections() {
            const expanded = [];
            const manualKeys = new Set();

            // Collect keys of fully manual value-level connections (both sides specific)
            connections.forEach(c => {
                if (c.from.valueIndex !== 'node' && c.to.valueIndex !== 'node') {
                    manualKeys.add(`${c.from.nodeId}:${c.from.valueIndex}:${c.from.portIndex || 0}->${c.to.nodeId}:${c.to.valueIndex}:${c.to.portIndex || 0}`);
                    expanded.push(c);
                }
            });

            // Expand connections that have 'node' on one or both sides
            connections.forEach(c => {
                const fromIsNode = c.from.valueIndex === 'node';
                const toIsNode = c.to.valueIndex === 'node';

                if (!fromIsNode && !toIsNode) return; // already handled above

                const fromNodeObj = nodes.find(n => n.id === c.from.nodeId);
                const toNodeObj = nodes.find(n => n.id === c.to.nodeId);
                if (!fromNodeObj || !toNodeObj) return;

                const toValues = normalizeValues(toNodeObj.values);

                if (fromIsNode && toIsNode) {
                    // Check if there are already specific value→value connections
                    // between these two nodes — if so, those take precedence
                    const hasManualBetween = connections.some(mc =>
                        mc.from.nodeId === c.from.nodeId &&
                        mc.to.nodeId === c.to.nodeId &&
                        mc.from.valueIndex !== 'node' &&
                        mc.to.valueIndex !== 'node' &&
                        mc.type === c.type
                    );
                    if (!hasManualBetween) {
                        // Both sides node-level with no manual overrides: pair values 1:1
                        const fromValues = normalizeValues(fromNodeObj.values);
                        const count = Math.min(fromValues.length, toValues.length);
                        for (let i = 0; i < count; i++) {
                            const key = `${c.from.nodeId}:${i}:0->${c.to.nodeId}:${i}:0`;
                            if (!manualKeys.has(key)) {
                                expanded.push({
                                    id: c.id + '-expanded-' + i,
                                    type: c.type,
                                    required: c.required,
                                    requiredValue: c.requiredValue,
                                    from: { nodeId: c.from.nodeId, valueIndex: i, portIndex: 0 },
                                    to: { nodeId: c.to.nodeId, valueIndex: i, portIndex: 0 }
                                });
                            }
                        }
                    }
                    // else: skip node→node expansion; value-level connections take precedence
                } else if (!fromIsNode && toIsNode) {
                    // Specific parent value → all child values (Logic Tree pattern)
                    // One parent value fans out to every value on the child node
                    for (let i = 0; i < toValues.length; i++) {
                        const key = `${c.from.nodeId}:${c.from.valueIndex}:${c.from.portIndex || 0}->${c.to.nodeId}:${i}:0`;
                        if (!manualKeys.has(key)) {
                            expanded.push({
                                id: c.id + '-expanded-' + i,
                                type: c.type,
                                required: c.required,
                                requiredValue: c.requiredValue,
                                from: { nodeId: c.from.nodeId, valueIndex: c.from.valueIndex, portIndex: c.from.portIndex || 0 },
                                to: { nodeId: c.to.nodeId, valueIndex: i, portIndex: 0 }
                            });
                        }
                    }
                } else if (fromIsNode && !toIsNode) {
                    // All parent values → specific child value
                    const fromValues = normalizeValues(fromNodeObj.values);
                    for (let i = 0; i < fromValues.length; i++) {
                        const key = `${c.from.nodeId}:${i}:0->${c.to.nodeId}:${c.to.valueIndex}:${c.to.portIndex || 0}`;
                        if (!manualKeys.has(key)) {
                            expanded.push({
                                id: c.id + '-expanded-' + i,
                                type: c.type,
                                required: c.required,
                                requiredValue: c.requiredValue,
                                from: { nodeId: c.from.nodeId, valueIndex: i, portIndex: 0 },
                                to: { nodeId: c.to.nodeId, valueIndex: c.to.valueIndex, portIndex: c.to.portIndex || 0 }
                            });
                        }
                    }
                }
            });

            return expanded;
        }

        // Check if adding/changing a dependent connection would create a cycle
        function wouldCreateDependencyCycle(fromNodeId, fromValueIndex, toNodeId, toValueIndex) {
            // Walk from the source (from) upward through existing dependent connections.
            // If we reach the target (to), adding this edge would create a cycle.
            const visited = new Set();
            let currentNodeId = fromNodeId;
            let currentValueIndex = fromValueIndex;

            while (true) {
                const key = currentNodeId + ':' + currentValueIndex;
                if (visited.has(key)) return true;
                visited.add(key);

                if (currentNodeId === toNodeId && currentValueIndex === toValueIndex) {
                    return true; // cycle detected
                }

                const depConn = connections.find(c =>
                    c.to.nodeId === currentNodeId &&
                    c.to.valueIndex === currentValueIndex &&
                    c.type === 'dependent'
                );

                if (!depConn) break;
                currentNodeId = depConn.from.nodeId;
                currentValueIndex = depConn.from.valueIndex;
                if (currentValueIndex === undefined) break;
            }

            return false;
        }

        function exportToRegistry() {
            const registry = {
                Options: {},
                SubOptions: {},
                Groups: {},  // v5: Add groups section
                GraphLayout: {
                    nodes: nodes.map(n => ({...n})),
                    groups: groups.map(g => ({...g})),  // v5: Include groups in layout
                    connections: connections.map(c => ({...c})),
                    nodeIdCounter: nodeIdCounter,
                    groupIdCounter: groupIdCounter,  // v5
                    connectionIdCounter: connectionIdCounter
                }
            };

            // Use expanded connections for export logic (node-level → individual value connections)
            const originalConnections = connections;
            connections = expandNodeLevelConnections();

            // Build parent value mapping for dependent options
            function findParentValueForInput(nodeId, valueIndex) {
                const incomingConns = connections.filter(c => {
                    if (c.to.nodeId !== nodeId) return false;
                    return c.to.valueIndex === valueIndex;
                });

                const depConn = incomingConns.find(c => c.type === 'dependent');
                if (!depConn) return null;

                const sourceNode = nodes.find(n => n.id === depConn.from.nodeId);

                if (sourceNode && (sourceNode.type === 'option' || sourceNode.type === 'suboption')) {
                    if (depConn.from.valueIndex !== undefined) {
                        const values = normalizeValues(sourceNode.values);
                        const parentValueName = values[depConn.from.valueIndex]?.name;
                        return sourceNode.code + ':' + parentValueName;
                    }
                }
                return null;
            }

            // Find ALL parent values for a given input (handles expanded node-level connections)
            function findAllParentValuesForInput(nodeId, valueIndex) {
                const incomingConns = connections.filter(c =>
                    c.to.nodeId === nodeId &&
                    c.to.valueIndex === valueIndex &&
                    c.type === 'dependent'
                );
                const parentValues = [];
                incomingConns.forEach(c => {
                    const sourceNode = nodes.find(n => n.id === c.from.nodeId);
                    if (sourceNode && (sourceNode.type === 'option' || sourceNode.type === 'suboption') && c.from.valueIndex !== undefined) {
                        const values = normalizeValues(sourceNode.values);
                        const name = values[c.from.valueIndex]?.name;
                        if (name) parentValues.push(sourceNode.code + ':' + name);
                    }
                });
                return parentValues;
            }

            // Build RequiredByParent array for a node from its incoming required connections
            // Returns: [{ parent: "ELEV:B", requiredValue: "Y" }, ...]
            function buildRequiredByParent(nodeId) {
                const result = [];
                const incomingRequired = connections.filter(c =>
                    c.to.nodeId === nodeId &&
                    c.type === 'dependent' &&
                    c.required
                );
                incomingRequired.forEach(c => {
                    const sourceNode = nodes.find(n => n.id === c.from.nodeId);
                    if (!sourceNode || c.from.valueIndex === undefined) return;
                    const fromValues = normalizeValues(sourceNode.values);
                    const parentValueName = fromValues[c.from.valueIndex]?.name;
                    if (!parentValueName) return;
                    result.push({
                        parent: sourceNode.code + ':' + parentValueName,
                        requiredValue: c.requiredValue || null
                    });
                });
                return result;
            }

            // Walk the dependent connection chain to build full ancestor path and depth
            function buildAncestorChain(nodeId, valueIndex) {
                const chain = [];
                const visited = new Set();
                let currentNodeId = nodeId;
                let currentValueIndex = valueIndex;

                while (true) {
                    const key = currentNodeId + ':' + currentValueIndex;
                    if (visited.has(key)) return { chain: [], depth: 0 }; // cycle — treat as root
                    visited.add(key);

                    if (chain.length >= 50) return { chain: [], depth: 0 }; // safety limit

                    const depConn = connections.find(c =>
                        c.to.nodeId === currentNodeId &&
                        c.to.valueIndex === currentValueIndex &&
                        c.type === 'dependent'
                    );

                    if (!depConn) break; // reached a root value

                    const sourceNode = nodes.find(n => n.id === depConn.from.nodeId);
                    if (!sourceNode || (sourceNode.type !== 'option' && sourceNode.type !== 'suboption')) break;
                    if (depConn.from.valueIndex === undefined) break;

                    const vals = normalizeValues(sourceNode.values);
                    const parentValueName = vals[depConn.from.valueIndex]?.name;
                    if (!parentValueName) break;

                    chain.push(sourceNode.code + ':' + parentValueName);

                    // Continue walking upward
                    currentNodeId = depConn.from.nodeId;
                    currentValueIndex = depConn.from.valueIndex;
                }

                return { chain: chain, depth: chain.length };
            }

            // Process option nodes
            nodes.filter(n => n.type === 'option').forEach(node => {
                const optionValues = {};
                const values = normalizeValues(node.values);

                values.forEach((val, idx) => {
                    const valueStatus = getValueConnectionStatus(node.id, idx);
                    const parentValue = valueStatus.dependent ? findParentValueForInput(node.id, idx) : null;
                    const allParentValues = valueStatus.dependent ? findAllParentValuesForInput(node.id, idx) : [];
                    const ancestorInfo = valueStatus.dependent ? buildAncestorChain(node.id, idx) : { chain: [], depth: 0 };

                    // Start with DB Manager fields preserved from last load
                    const existing = _loadedOptionValues[node.code + ':' + val.name] || {};
                    optionValues[val.name] = {
                        ...existing,
                        Dependent: valueStatus.dependent,
                        ParentValue: parentValue,
                        ParentValues: allParentValues.length > 0 ? allParentValues : undefined,
                        AncestorChain: ancestorInfo.chain,
                        Depth: ancestorInfo.depth,
                        HasAnd: valueStatus.hasAnd,
                        HasOr: valueStatus.hasOr,
                        OutputPorts: val.outputPorts || 1,  // v5: Include port count
                        // Base House flag — explicit so unchecking overrides a
                        // stale IsBase carried in from _loadedOptionValues
                        // (undefined is dropped by JSON.stringify).
                        IsBase: val.isBase === true ? true : undefined
                    };
                });

                const reqByParent = buildRequiredByParent(node.id);
                const locInfo = resolveEffectiveLocation(node.id);
                registry.Options[node.code] = {
                    Description: node.description || '',
                    Required: node.required || false,
                    // "No Container" — explicit true / dropped (undefined) so an
                    // unticked node never resurrects a stale flag.
                    NoContainer: node.noContainer === true ? true : undefined,
                    Category: node.category || '',
                    Location: locInfo.location,
                    LocationInherited: locInfo.inherited || undefined,
                    OptionValues: optionValues,
                    RequiredByParent: reqByParent.length > 0 ? reqByParent : undefined
                };
            });

            // Process suboption nodes
            nodes.filter(n => n.type === 'suboption').forEach(node => {
                const optionValues = {};
                const values = normalizeValues(node.values);

                values.forEach((val, idx) => {
                    const valueStatus = getValueConnectionStatus(node.id, idx);
                    const parentValue = valueStatus.dependent ? findParentValueForInput(node.id, idx) : null;
                    const allParentValues = valueStatus.dependent ? findAllParentValuesForInput(node.id, idx) : [];
                    const ancestorInfo = valueStatus.dependent ? buildAncestorChain(node.id, idx) : { chain: [], depth: 0 };

                    // Start with DB Manager fields preserved from last load
                    const existing = _loadedOptionValues[node.code + ':' + val.name] || {};
                    optionValues[val.name] = {
                        ...existing,
                        Dependent: valueStatus.dependent,
                        ParentValue: parentValue,
                        ParentValues: allParentValues.length > 0 ? allParentValues : undefined,
                        AncestorChain: ancestorInfo.chain,
                        Depth: ancestorInfo.depth,
                        HasAnd: valueStatus.hasAnd,
                        HasOr: valueStatus.hasOr,
                        OutputPorts: val.outputPorts || 1,  // v5: Include port count
                        // Base House flag — explicit so unchecking overrides a
                        // stale IsBase carried in from _loadedOptionValues
                        // (undefined is dropped by JSON.stringify).
                        IsBase: val.isBase === true ? true : undefined
                    };
                });
                
                // Find direct parent option
                const parentConn = connections.find(c => 
                    c.to.nodeId === node.id && 
                    nodes.find(n => n.id === c.from.nodeId)?.type === 'option'
                );
                const parentNode = parentConn ? nodes.find(n => n.id === parentConn.from.nodeId) : null;
                const parentOption = parentNode ? parentNode.code : null;
                
                const reqByParent = buildRequiredByParent(node.id);
                const locInfo = resolveEffectiveLocation(node.id);
                registry.SubOptions[node.code] = {
                    Description: node.description || '',
                    Category: node.category || '',
                    ParentOption: parentOption,
                    Universal: node.universal !== false,
                    Required: node.required || false,
                    NoContainer: node.noContainer === true ? true : undefined,
                    Location: locInfo.location,
                    LocationInherited: locInfo.inherited || undefined,
                    OptionValues: optionValues,
                    RequiredByParent: reqByParent.length > 0 ? reqByParent : undefined
                };
            });
            
            // v5: Process groups
            groups.forEach(group => {
                registry.Groups[group.code] = {
                    Description: group.description || '',
                    Category: group.category || '',
                    Value: group.value || '',
                    ContainedOptions: group.nodeIds || [],
                    ContainedGroups: group.childGroupIds || [],
                    x: group.x,
                    y: group.y,
                    width: group.width,
                    height: group.height
                };
            });
            
            // Restore original connections (with node-level ones intact)
            connections = originalConnections;

            // Preserve Containers and Actions from localStorage so they
            // survive graph saves (they're managed by other tabs)
            try {
                var raw = localStorage.getItem('ctr_graph_data_v5');
                if (raw) {
                    var existing = JSON.parse(raw);
                    if (existing.Actions) registry.Actions = existing.Actions;
                    if (existing.Containers) registry.Containers = existing.Containers;
                    if (existing.Categories && existing.Categories.length > 0) registry.Categories = existing.Categories;
                    if (existing.Locations  && existing.Locations.length  > 0) registry.Locations  = existing.Locations;
                }
            } catch (e) {
                console.warn('[exportToRegistry] Could not preserve Actions/Containers:', e);
            }

            return registry;
        }

        // v5: Check for duplicate codes
        function checkForDuplicates() {
            const codeCounts = {};
            
            nodes.forEach(node => {
                const code = node.code;
                codeCounts[code] = (codeCounts[code] || 0) + 1;
            });
            
            const duplicates = Object.entries(codeCounts)
                .filter(([code, count]) => count > 1)
                .map(([code, count]) => ({ code, count }));
            
            return duplicates;
        }
        
        function openDuplicateModal(duplicates) {
            const content = document.getElementById('duplicate-content');
            content.innerHTML = `
                <div class="duplicate-warning">
                    <h4>The following codes appear more than once:</h4>
                    <ul>
                        ${duplicates.map(d => `<li><strong>${d.code}</strong> (${d.count} occurrences)</li>`).join('')}
                    </ul>
                    <p style="margin-top: 10px; font-size: 11px; color: var(--text-muted);">
                        Duplicate codes may cause issues when importing into Revit. Consider renaming before export.
                    </p>
                </div>
            `;
            document.getElementById('duplicate-modal').classList.remove('hidden');
        }
        
        function closeDuplicateModal() {
            document.getElementById('duplicate-modal').classList.add('hidden');
            pendingExport = null;
        }
        
        function showImportIndicator(name) {
            var el = document.getElementById('import-indicator');
            var fn = document.getElementById('import-filename');
            if (el && fn) {
                fn.textContent = name;
                el.style.display = 'inline';
            }
            updateCloseButton();
        }

        function hideImportIndicator() {
            var el = document.getElementById('import-indicator');
            if (el) el.style.display = 'none';
            updateCloseButton();
        }

        function updateCloseButton() {
            var btn = document.getElementById('btn-close-graph');
            if (btn) btn.style.display = nodes.length > 0 ? 'inline-flex' : 'none';
        }

        function isWebView2() {
            return !!(window.chrome && window.chrome.webview);
        }

        function sendToModel(registry, label) {
            window.chrome.webview.postMessage(JSON.stringify({
                type: 'saveToModel',
                data: registry
            }));
            showToast('Saved to Revit model' + (label ? ' (' + label + ')' : ''), 'success');
            hideImportIndicator();
            saveToLocalStorage();
        }

        function exportAnyway() {
            if (pendingExport) {
                if (isWebView2()) {
                    sendToModel(pendingExport, 'with duplicates');
                } else {
                    const json = JSON.stringify(pendingExport, null, 2);
                    const blob = new Blob([json], { type: 'application/json' });
                    const url = URL.createObjectURL(blob);
                    const a = document.createElement('a');
                    a.href = url;
                    a.download = currentFileName;
                    a.click();
                    URL.revokeObjectURL(url);
                    showToast(`Saved: ${currentFileName} (with duplicates)`);
                    saveToLocalStorage();
                }
            }
            closeDuplicateModal();
        }

        function saveToFile() {
            // v5: Check for duplicates first
            const duplicates = checkForDuplicates();
            const registry = exportToRegistry();

            if (duplicates.length > 0) {
                pendingExport = registry;
                openDuplicateModal(duplicates);
                return;
            }

            if (isWebView2()) {
                sendToModel(registry);
                return;
            }

            const json = JSON.stringify(registry, null, 2);
            const blob = new Blob([json], { type: 'application/json' });
            const url = URL.createObjectURL(blob);
            const a = document.createElement('a');
            a.href = url;
            a.download = currentFileName;
            a.click();
            URL.revokeObjectURL(url);
            showToast(`Saved: ${currentFileName}`);
            saveToLocalStorage();
        }
        
        function importJSON() {
            if (isWebView2()) {
                showToast('Loading from Revit model...', 'info');
                window.chrome.webview.postMessage(JSON.stringify({
                    type: 'loadFromModel'
                }));
                return;
            }
            document.getElementById('file-input').click();
        }
        
        function handleFileImport(event) {
            const file = event.target.files[0];
            if (file) {
                // Store the filename for saving back
                currentFileName = file.name;
                
                const reader = new FileReader();
                reader.onload = (e) => {
                    try {
                        const registry = JSON.parse(e.target.result);
                        loadFromRegistry(registry);
                        saveToLocalStorage();
                        showToast(`Imported: ${currentFileName}`);
                        showImportIndicator(currentFileName);
                        requestAnimationFrame(function() { fitToView(); });
                    } catch (err) {
                        showToast('Failed to parse JSON file');
                        console.error('Import error:', err);
                    }
                };
                reader.readAsText(file);
            }
            event.target.value = '';
        }
        
        function saveToLocalStorage() {
            // Read existing data first to preserve Actions & Containers
            // (managed by other tabs, must not be overwritten)
            let existing = {};
            try {
                const raw = localStorage.getItem('ctr_graph_data_v5');
                if (raw) existing = JSON.parse(raw);
            } catch (e) { /* ignore */ }

            const data = {
                nodes: nodes,
                groups: groups,  // v5: Include groups
                connections: connections,
                nodeIdCounter: nodeIdCounter,
                groupIdCounter: groupIdCounter,  // v5
                connectionIdCounter: connectionIdCounter
            };

            // Preserve Actions and Containers from other tabs, and the
            // project catalogues (Categories / Location names) edited from
            // this tab's "…" dialogs — without this a node drag wiped them.
            if (existing.Actions) data.Actions = existing.Actions;
            if (existing.Containers) data.Containers = existing.Containers;
            if (existing.Categories && existing.Categories.length > 0) data.Categories = existing.Categories;
            if (existing.Locations  && existing.Locations.length  > 0) data.Locations  = existing.Locations;

            localStorage.setItem('ctr_graph_data_v5', JSON.stringify(data));

            // Mark graph section as dirty so the shell save-bar status and
            // tab dirty badge reflect that there are unsaved changes.
            if (typeof CTRCache !== 'undefined' && CTRCache.markDirty) {
                CTRCache.markDirty('graph');
            }
        }

        // ============================================
        // TOAST
        // ============================================
        
        function showToast(message, type) {
            // Standalone mode: original single-element pattern with .hidden class
            const toast = document.getElementById('toast');
            if (toast) {
                toast.textContent = message;
                toast.classList.remove('hidden');
                setTimeout(() => toast.classList.add('hidden'), 3000);
                return;
            }
            // SPA shell mode: fall through to the multi-toast container pattern
            const container = document.getElementById('toast-container');
            if (!container) return;
            const t = document.createElement('div');
            t.className = 'toast ' + (type || 'info');
            t.textContent = message;
            container.appendChild(t);
            setTimeout(() => {
                t.style.opacity = '0';
                t.style.transition = 'opacity 0.3s';
                setTimeout(() => { if (t.parentNode) t.parentNode.removeChild(t); }, 300);
            }, 3000);
        }
        
        // ============================================
        // RIGHT SIDEBAR - OPTION TREE VIEW
        // ============================================
        
        function toggleRightSidebar() {
            const sidebar = document.getElementById('right-sidebar');
            sidebar.classList.toggle('collapsed');
        }
        
        function refreshOptionTree() {
            const container = document.getElementById('option-tree-content');
            
            // Get all option and suboption nodes
            const allOptionNodes = nodes.filter(n => n.type === 'option' || n.type === 'suboption');
            
            if (allOptionNodes.length === 0) {
                container.innerHTML = `
                    <div class="tree-empty-state">
                        <span>📊</span>
                        <p>Add options to see the solving tree</p>
                    </div>
                `;
                return;
            }
            
            // Build dependency map for each node
            const dependencyMap = {};
            allOptionNodes.forEach(node => {
                const parentInfo = findNodeParentDependency(node);
                if (parentInfo) {
                    dependencyMap[node.id] = parentInfo;
                }
            });
            
            // Group ALL nodes by category (derived from code prefix)
            const categories = {};
            
            allOptionNodes.forEach(node => {
                // Derive category from code prefix (e.g., "PLB-BA1-VANITY" -> "PLB")
                const codePrefix = node.code ? node.code.split('-')[0].toUpperCase() : null;
                const validPrefixes = ['STR', 'CAB', 'PLB', 'ELC', 'WIN', 'EXT'];
                const cat = validPrefixes.includes(codePrefix) ? codePrefix : (node.category || 'Other');
                
                if (!categories[cat]) {
                    categories[cat] = [];
                }
                categories[cat].push(node);
            });
            
            // Category labels
            const categoryLabels = {
                'STR': 'Structural',
                'CAB': 'Cabinetry',
                'PLB': 'Plumbing',
                'ELC': 'Electrical',
                'WIN': 'Windows',
                'EXT': 'Exterior',
                'Other': 'Other'
            };
            
            let html = '';
            
            // Sort categories
            const sortedCats = Object.keys(categories).sort();
            
            sortedCats.forEach(cat => {
                const catNodes = categories[cat];
                const label = categoryLabels[cat] || cat;
                
                // Separate into independent and dependent nodes
                const independentNodes = catNodes.filter(n => !dependencyMap[n.id]);
                const dependentNodes = catNodes.filter(n => dependencyMap[n.id]);
                
                // Sort each group by code
                independentNodes.sort((a, b) => (a.code || '').localeCompare(b.code || ''));
                dependentNodes.sort((a, b) => (a.code || '').localeCompare(b.code || ''));
                
                html += `<div class="tree-category">`;
                html += `<div class="tree-category-header">${label}</div>`;
                
                // Render independent nodes first
                independentNodes.forEach(node => {
                    html += renderTreeOptionCategorized(node, node.type, false, null);
                });
                
                // Render dependent nodes (indented)
                dependentNodes.forEach(node => {
                    const parentInfo = dependencyMap[node.id];
                    html += renderTreeOptionCategorized(node, node.type, true, parentInfo);
                });
                
                html += `</div>`;
            });
            
            container.innerHTML = html;
            
            // Add click handlers to expand/collapse
            container.querySelectorAll('.tree-option-header').forEach(header => {
                header.addEventListener('click', (e) => {
                    e.stopPropagation();
                    header.parentElement.classList.toggle('expanded');
                });
            });
        }
        
        function findNodeParentDependency(node) {
            // Check for node-level dependent connections first
            const nodeLevelDep = connections.find(c =>
                c.to.nodeId === node.id &&
                c.to.valueIndex === 'node' &&
                c.type === 'dependent'
            );
            if (nodeLevelDep) {
                const sourceNode = nodes.find(n => n.id === nodeLevelDep.from.nodeId);
                if (sourceNode && (sourceNode.type === 'option' || sourceNode.type === 'suboption')) {
                    const srcValues = normalizeValues(sourceNode.values);
                    // Compute depth by walking ancestor chain from first value
                    const depth = getNodeMaxDepth(node);
                    return {
                        parentNodeId: sourceNode.id,
                        parentValueIndex: 0,
                        parentValueName: srcValues.length > 0 ? srcValues[0].name : '',
                        parentCode: sourceNode.code,
                        depth: depth
                    };
                }
            }

            // Check if ANY value in this node has a dependent connection
            const values = node.values || [];

            for (let idx = 0; idx < values.length; idx++) {
                const incomingConns = connections.filter(c => {
                    if (c.to.nodeId !== node.id) return false;
                    if (c.type !== 'dependent') return false;
                    return c.to.valueIndex === idx || c.to.valueIndex === undefined;
                });

                for (const conn of incomingConns) {
                    const sourceNode = nodes.find(n => n.id === conn.from.nodeId);
                    if (!sourceNode) continue;

                    if (sourceNode.type === 'option' || sourceNode.type === 'suboption') {
                        if (conn.from.valueIndex !== undefined) {
                            const srcValues = normalizeValues(sourceNode.values);
                            const depth = getNodeMaxDepth(node);
                            return {
                                parentNodeId: sourceNode.id,
                                parentValueIndex: conn.from.valueIndex,
                                parentValueName: srcValues[conn.from.valueIndex]?.name || sourceNode.values[conn.from.valueIndex],
                                parentCode: sourceNode.code,
                                depth: depth
                            };
                        }
                    }
                }
            }
            return null;
        }

        // Compute the max dependency depth across all values of a node
        function getNodeMaxDepth(node) {
            const values = normalizeValues(node.values || []);
            let maxDepth = 0;
            for (let idx = 0; idx < values.length; idx++) {
                // Walk dependent chain for this value
                const visited = new Set();
                let currentNodeId = node.id;
                let currentValueIndex = idx;
                let depth = 0;

                while (true) {
                    const key = currentNodeId + ':' + currentValueIndex;
                    if (visited.has(key)) break;
                    visited.add(key);

                    const depConn = connections.find(c =>
                        c.to.nodeId === currentNodeId &&
                        c.to.valueIndex === currentValueIndex &&
                        c.type === 'dependent'
                    );
                    if (!depConn) break;

                    const srcNode = nodes.find(n => n.id === depConn.from.nodeId);
                    if (!srcNode || depConn.from.valueIndex === undefined) break;

                    depth++;
                    currentNodeId = depConn.from.nodeId;
                    currentValueIndex = depConn.from.valueIndex;
                }

                if (depth > maxDepth) maxDepth = depth;
            }
            return maxDepth;
        }

        function renderTreeOptionCategorized(node, type, isDependent, parentInfo) {
            const values = normalizeValues(node.values);
            const isRequired = node.required;
            
            // Determine node status for styling
            let nodeStatusClass = '';
            if (isRequired) nodeStatusClass = 'tree-node-required';
            else if (isDependent) nodeStatusClass = 'tree-node-dependent';
            
            // Check if any value has AND/OR logic
            let hasAnyAnd = false;
            let hasAnyOr = false;
            values.forEach((val, idx) => {
                const vs = getValueConnectionStatus(node.id, idx);
                if (vs.hasAnd) hasAnyAnd = true;
                if (vs.hasOr) hasAnyOr = true;
            });
            
            // Add logic class to node
            let logicClass = '';
            if (hasAnyAnd) logicClass = ' tree-node-and';
            else if (hasAnyOr) logicClass = ' tree-node-or';
            
            const depthMargin = isDependent && parentInfo ? (parentInfo.depth * 20) : 0;
            let html = `<div class="tree-option ${nodeStatusClass}${logicClass}" style="${depthMargin ? 'margin-left:' + depthMargin + 'px;' : ''}">`;
            html += `<div class="tree-option-header${isRequired ? ' required' : ''}${isDependent ? ' dependent' : ''}${hasAnyAnd ? ' has-and' : ''}${hasAnyOr ? ' has-or' : ''}">`;
            html += `<span class="tree-expand-icon">${values.length > 0 ? '▶' : '•'}</span>`;
            html += `<span class="tree-option-code">${node.code}</span>`;
            
            // Badges
            if (isRequired) {
                html += `<span class="tree-option-badge req">REQ</span>`;
            }
            if (isDependent) {
                html += `<span class="tree-option-badge dep">DEP</span>`;
            }
            if (hasAnyAnd) {
                html += `<span class="tree-option-badge and">AND</span>`;
            }
            if (hasAnyOr) {
                html += `<span class="tree-option-badge or">OR</span>`;
            }
            html += `<span class="tree-option-badge ${type}">${type === 'option' ? 'OPT' : 'SUB'}</span>`;
            html += `</div>`;
            
            // Parent reference for dependent nodes
            if (isDependent && parentInfo) {
                html += `<div class="tree-parent-info">↳ Requires: ${parentInfo.parentCode}:${parentInfo.parentValueName}</div>`;
            }
            
            // Values
            html += `<div class="tree-values">`;
            values.forEach((val, idx) => {
                const valueStatus = getValueConnectionStatus(node.id, idx);
                
                let valueClasses = 'tree-value';
                if (valueStatus.dependent) valueClasses += ' dependent';
                if (valueStatus.hasAnd) valueClasses += ' has-and';
                if (valueStatus.hasOr) valueClasses += ' has-or';
                
                html += `<div class="${valueClasses}">`;
                html += `<div style="flex:1;">`;
                html += `<div style="display:flex; align-items:center; gap:4px;">`;
                html += `<span class="tree-value-name">${val.name}</span>`;
                
                // Badges
                html += `<span class="tree-value-badges">`;
                if (valueStatus.dependent) html += `<span class="tree-value-badge dep">DEP</span>`;
                if (valueStatus.hasAnd) html += `<span class="tree-value-badge and">AND</span>`;
                if (valueStatus.hasOr) html += `<span class="tree-value-badge or">OR</span>`;
                html += `</span>`;
                html += `</div>`;
                
                html += `</div>`;
                html += `</div>`;
            });
            html += `</div>`;
            
            html += `</div>`;
            return html;
        }
        
        function findParentValueForTree(nodeId, valueIndex) {
            const incomingConns = connections.filter(c => {
                if (c.to.nodeId !== nodeId) return false;
                return c.to.valueIndex === valueIndex;
            });
            
            const depConn = incomingConns.find(c => c.type === 'dependent');
            if (!depConn) return null;
            
            const sourceNode = nodes.find(n => n.id === depConn.from.nodeId);
            
            if (sourceNode && (sourceNode.type === 'option' || sourceNode.type === 'suboption')) {
                if (depConn.from.valueIndex !== undefined) {
                    const values = normalizeValues(sourceNode.values);
                    const parentValueName = values[depConn.from.valueIndex]?.name;
                    return sourceNode.code + ':' + parentValueName;
                }
            }
            return null;
        }

        // Auto-refresh tree when graph changes
        function scheduleTreeRefresh() {
            // Debounce to avoid excessive refreshes
            if (window.treeRefreshTimeout) {
                clearTimeout(window.treeRefreshTimeout);
            }
            window.treeRefreshTimeout = setTimeout(() => {
                refreshOptionTree();
            }, 500);
        }
        
        // Hook into renderAll to auto-update tree
        const originalRenderAll = renderAll;
        renderAll = function() {
            originalRenderAll();
            scheduleTreeRefresh();
        };
        
        // ============================================
        // INITIALIZE — dual-mode: SPA shell calls Tabs.Graph.init();
        // standalone option_graph_editor.html auto-inits on DOMContentLoaded.
        // ============================================

        // Refresh Graph's in-memory state from localStorage. Called on every
        // tab activation (not just first) so changes made via the Tree tab
        // are reflected when the user returns to the Graph.
        function refreshGraphFromStorage() {
            try {
                const saved = localStorage.getItem('ctr_graph_data_v5');
                if (!saved) return;
                const data = JSON.parse(saved);
                nodes = (data.nodes || []).filter(n => n.type !== 'value');
                groups = data.groups || [];
                const nodeIds = new Set(nodes.map(n => n.id));
                const rawConns = data.connections || [];
                connections = collapseToNodeLevelConnections(
                    rawConns.filter(c =>
                        nodeIds.has(c.from.nodeId) && nodeIds.has(c.to.nodeId)
                    )
                );
                nodeIdCounter = data.nodeIdCounter || nodes.length + 1;
                groupIdCounter = data.groupIdCounter || groups.length + 1;
                connectionIdCounter = data.connectionIdCounter || connections.length + 1;
                renderAll();
            } catch (e) {
                console.warn('[Graph] Failed to refresh from localStorage:', e);
            }
        }

        function initGraphTab() {
            init();
            // Register save handlers for the shell save-bar. Route through
            // CTRCache.saveToModel (the universal save) so the dirty
            // state is cleared on success — saveToFile alone doesn't do that.
            if (typeof App !== 'undefined' && App.registerSaveHandlers) {
                App.registerSaveHandlers('graph', {
                    save: function() {
                        if (typeof CTRCache !== 'undefined' && CTRCache.saveToModel) {
                            return CTRCache.saveToModel();
                        }
                        if (typeof saveToFile === 'function') return saveToFile();
                    },
                    reload: typeof loadFromModel === 'function' ? loadFromModel : null
                });
            }
        }

        if (typeof App !== 'undefined' && typeof App.activateTab === 'function') {
            window.Tabs = window.Tabs || {};
            window.Tabs.Graph = { init: initGraphTab, onActivate: refreshGraphFromStorage };
        } else {
            document.addEventListener('DOMContentLoaded', initGraphTab);
        }

        // ------------------------------------------------------------------
        // Select-all on focus — clicking into a text input inside any edit
        // modal selects its current value so the user can immediately type
        // to replace it (no more deleting "NEW" / "New Value" / etc. first).
        // Scoped to modal contexts so the page's search box, filter boxes,
        // etc. behave normally. Defers past the click's mouseup so the
        // browser doesn't immediately cancel the selection.
        // ------------------------------------------------------------------
        document.addEventListener('focusin', function(e) {
            const t = e.target;
            if (!t || t.tagName !== 'INPUT') return;
            if (t.type && t.type !== 'text' && t.type !== '') return;
            if (!t.closest('#edit-modal, #categories-editor-modal, #connection-modal')) return;
            setTimeout(() => {
                if (document.activeElement === t) t.select();
            }, 0);
        });

// =============================================================================
// Database integration auto-init (was inline immediately after database_integration.js)
// =============================================================================
        // Initialize database integration after page load
        window.addEventListener('load', async () => {
            if (window.DatabaseIntegration) {
                await window.DatabaseIntegration.initialize();
            }
        });
