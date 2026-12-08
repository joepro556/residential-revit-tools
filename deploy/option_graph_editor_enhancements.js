// =============================================================================
// CTR Option Graph Editor — Enhancement Pack
// =============================================================================
// Undo/Redo history, magnetic port snapping, ELK auto-layout.
// Extracted from the third inline <script> block in option_graph_editor.html.
// Loads AFTER option_graph_editor.js and database_integration.js.
// =============================================================================

    (function () {
        'use strict';

        // ================================================================
        //  1. UNDO / REDO HISTORY
        // ================================================================

        const MAX_HISTORY = 80;
        let undoStack = [];
        let redoStack = [];
        let _historyPaused = false;

        function captureSnapshot() {
            return JSON.stringify({
                nodes: nodes.map(n => ({ ...n, values: (n.values || []).map(v => typeof v === 'string' ? v : { ...v }) })),
                groups: groups.map(g => ({ ...g, nodeIds: [...(g.nodeIds || [])], childGroupIds: [...(g.childGroupIds || [])] })),
                connections: connections.map(c => ({ ...c, from: { ...c.from }, to: { ...c.to } })),
                nodeIdCounter,
                groupIdCounter,
                connectionIdCounter
            });
        }

        function restoreSnapshot(json) {
            const data = JSON.parse(json);
            nodes.length = 0;
            data.nodes.forEach(n => nodes.push(n));
            groups.length = 0;
            data.groups.forEach(g => groups.push(g));
            connections.length = 0;
            data.connections.forEach(c => connections.push(c));
            nodeIdCounter = data.nodeIdCounter;
            groupIdCounter = data.groupIdCounter;
            connectionIdCounter = data.connectionIdCounter;
            selectedNode = null;
            selectedNodes = [];
            selectedGroup = null;
            selectedConnection = null;
        }

        function pushUndo(label) {
            if (_historyPaused) return;
            const snap = captureSnapshot();
            undoStack.push({ snap, label });
            if (undoStack.length > MAX_HISTORY) undoStack.shift();
            redoStack.length = 0;
            updateUndoRedoButtons();
        }
        window.pushUndo = pushUndo;

        function undo() {
            if (undoStack.length === 0) { showToast('Nothing to undo'); return; }
            redoStack.push({ snap: captureSnapshot(), label: 'redo' });
            const entry = undoStack.pop();
            _historyPaused = true;
            restoreSnapshot(entry.snap);
            renderAll();
            saveToLocalStorage();
            _historyPaused = false;
            updateUndoRedoButtons();
            showToast('Undo' + (entry.label ? ': ' + entry.label : ''));
        }

        function redo() {
            if (redoStack.length === 0) { showToast('Nothing to redo'); return; }
            undoStack.push({ snap: captureSnapshot(), label: 'redo-reverse' });
            const entry = redoStack.pop();
            _historyPaused = true;
            restoreSnapshot(entry.snap);
            renderAll();
            saveToLocalStorage();
            _historyPaused = false;
            updateUndoRedoButtons();
            showToast('Redo');
        }

        window.undo = undo;
        window.redo = redo;

        function updateUndoRedoButtons() {
            const undoBtn = document.getElementById('btn-undo');
            const redoBtn = document.getElementById('btn-redo');
            if (undoBtn) undoBtn.disabled = undoStack.length === 0;
            if (redoBtn) redoBtn.disabled = redoStack.length === 0;
        }

        // Wrap mutation functions to auto-push undo snapshots
        function wrapWithUndo(fnName, label) {
            const original = window[fnName];
            if (!original) return;
            window[fnName] = function () {
                pushUndo(label || fnName);
                return original.apply(this, arguments);
            };
        }

        wrapWithUndo('addOptionNode', 'Add Option');
        wrapWithUndo('addSubOptionNode', 'Add SubOption');
        wrapWithUndo('addGroupNode', 'Add Group');
        wrapWithUndo('deleteSelectedNode', 'Delete');
        wrapWithUndo('pasteNodes', 'Paste');
        wrapWithUndo('duplicateSelectedNode', 'Duplicate');
        wrapWithUndo('groupSelectedNodes', 'Group');
        wrapWithUndo('ungroupSelectedNode', 'Ungroup');
        wrapWithUndo('toggleRequired', 'Toggle Required');
        wrapWithUndo('permutateConnections', 'Permutate');
        wrapWithUndo('clearCanvas', 'Clear Canvas');
        wrapWithUndo('addOutputPort', 'Add Output Port');
        wrapWithUndo('removeOutputPort', 'Remove Output Port');
        wrapWithUndo('addInputPort', 'Add Input Port');
        wrapWithUndo('removeInputPort', 'Remove Input Port');
        wrapWithUndo('saveModal', 'Edit Node');
        wrapWithUndo('saveGroupModal', 'Edit Group');
        wrapWithUndo('saveConnectionModal', 'Edit Connection');
        wrapWithUndo('deleteCurrentNode', 'Delete Node');
        wrapWithUndo('deleteCurrentConnection', 'Delete Connection');

        // Wrap connection creation in onPortMouseUp
        const _origPortMouseUp = window.onPortMouseUp;
        if (_origPortMouseUp) {
            window.onPortMouseUp = function (e, node, portData) {
                if (draggingPort && portData.portType === 'input' && draggingPort.nodeId !== node.id) {
                    pushUndo('Create Connection');
                }
                return _origPortMouseUp.call(this, e, node, portData);
            };
        }

        // Wrap node drag (capture once per drag, not every frame)
        let _dragUndoPushed = false;
        const _origNodeMouseDown = window.onNodeMouseDown;
        if (_origNodeMouseDown) {
            window.onNodeMouseDown = function (e, node) {
                if (!e.target.classList.contains('port') && !e.target.classList.contains('port-btn') && !e.target.classList.contains('loc-btn')) {
                    if (!_dragUndoPushed) {
                        pushUndo('Move Node');
                        _dragUndoPushed = true;
                    }
                }
                return _origNodeMouseDown.call(this, e, node);
            };
        }
        document.addEventListener('mouseup', () => { _dragUndoPushed = false; });

        // Undo/Redo keyboard shortcuts
        document.addEventListener('keydown', (e) => {
            if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA' || e.target.tagName === 'SELECT') return;
            if ((e.ctrlKey || e.metaKey) && e.key === 'z' && !e.shiftKey) {
                e.preventDefault();
                undo();
            }
            if ((e.ctrlKey || e.metaKey) && ((e.key === 'z' && e.shiftKey) || e.key === 'y')) {
                e.preventDefault();
                redo();
            }
        });

        // ================================================================
        //  2. MAGNETIC PORT SNAPPING
        // ================================================================

        const SNAP_RADIUS = 35;
        let _snappedPort = null;

        function findNearestPort(canvasX, canvasY) {
            if (!draggingPort) return null;
            const isDraggingNodeLevel = draggingPort.valueIndex === 'node';
            let best = null;
            let bestDist = SNAP_RADIUS;

            const allInputPorts = document.querySelectorAll('.port.input');
            const canvasInner = document.getElementById('canvas-inner');
            const canvasRect = canvasInner.getBoundingClientRect();

            allInputPorts.forEach(portEl => {
                const nodeEl = portEl.closest('.graph-node');
                if (!nodeEl) return;
                const portNodeId = nodeEl.dataset.nodeId;
                if (portNodeId === draggingPort.nodeId) return;

                const portValueIndex = portEl.dataset.valueIndex;
                const isNodePort = portValueIndex === 'node';
                if (isDraggingNodeLevel !== isNodePort) return;

                const portRect = portEl.getBoundingClientRect();
                const px = (portRect.left + portRect.width / 2 - canvasRect.left) / canvasZoom;
                const py = (portRect.top + portRect.height / 2 - canvasRect.top) / canvasZoom;

                const dx = px - canvasX;
                const dy = py - canvasY;
                const dist = Math.sqrt(dx * dx + dy * dy);

                if (dist < bestDist) {
                    bestDist = dist;
                    best = {
                        el: portEl, x: px, y: py,
                        nodeId: portNodeId,
                        valueIndex: portValueIndex === 'node' ? 'node' : parseInt(portValueIndex),
                        portIndex: portEl.dataset.portIndex !== undefined ? parseInt(portEl.dataset.portIndex) : 0,
                        dist: dist
                    };
                }
            });
            return best;
        }

        // Override updatePreviewLine to add snap
        const _origUpdatePreviewLine = window.updatePreviewLine;
        window.updatePreviewLine = function (e) {
            const canvasRect = document.getElementById('canvas-inner').getBoundingClientRect();
            let endX = (e.clientX - canvasRect.left) / canvasZoom;
            let endY = (e.clientY - canvasRect.top) / canvasZoom;

            if (_snappedPort && _snappedPort.el) {
                _snappedPort.el.classList.remove('snap-target');
            }

            const nearest = findNearestPort(endX, endY);
            if (nearest) {
                endX = nearest.x;
                endY = nearest.y;
                nearest.el.classList.add('snap-target');
                _snappedPort = nearest;
            } else {
                _snappedPort = null;
            }

            const ctrlOffset = Math.min(Math.abs(endX - previewLine.startX) * 0.5, 100);
            const d = `M ${previewLine.startX} ${previewLine.startY} C ${previewLine.startX + ctrlOffset} ${previewLine.startY}, ${endX - ctrlOffset} ${endY}, ${endX} ${endY}`;
            document.getElementById('preview-line').setAttribute('d', d);
        };

        // Auto-connect on mouseup when snapped to a port
        const graphCanvas = document.getElementById('graph-canvas');
        if (graphCanvas) {
            graphCanvas.addEventListener('mouseup', function (e) {
                const releasedOnPort = e.target.classList.contains('port');
                if (previewLine.active && _snappedPort && draggingPort && !releasedOnPort) {
                    const targetNodeId = _snappedPort.nodeId;
                    const targetVI = _snappedPort.valueIndex;
                    const targetPortIndex = _snappedPort.portIndex;

                    if (draggingPort.nodeId !== targetNodeId) {
                        pushUndo('Create Connection (snap)');
                        const conn = {
                            id: 'conn-' + (connectionIdCounter++),
                            type: 'default',
                            from: {
                                nodeId: draggingPort.nodeId,
                                valueIndex: draggingPort.valueIndex,
                                portIndex: draggingPort.portIndex || 0
                            },
                            to: {
                                nodeId: targetNodeId,
                                valueIndex: targetVI,
                                portIndex: targetPortIndex
                            }
                        };

                        const existingIdx = connections.findIndex(c =>
                            c.to.nodeId === targetNodeId &&
                            c.to.valueIndex === conn.to.valueIndex &&
                            (c.to.portIndex || 0) === conn.to.portIndex
                        );
                        if (existingIdx >= 0) connections.splice(existingIdx, 1);

                        connections.push(conn);
                        renderAll();
                        saveToLocalStorage();
                        showToast('Connection created');

                        previewLine.active = false;
                        document.getElementById('preview-line').setAttribute('d', '');
                        draggingPort = null;
                    }
                }
                if (_snappedPort && _snappedPort.el) {
                    _snappedPort.el.classList.remove('snap-target');
                }
                _snappedPort = null;
            }, true);
        }

        document.addEventListener('mouseup', () => {
            if (_snappedPort && _snappedPort.el) {
                _snappedPort.el.classList.remove('snap-target');
            }
            _snappedPort = null;
        });

        // ================================================================
        //  3. ELKJS AUTO-LAYOUT (replaces built-in autoLayout)
        // ================================================================

        const _origAutoLayout = window.autoLayout;

        window.autoLayout = async function () {
            if (nodes.length === 0) return;

            if (typeof ELK === 'undefined') {
                console.warn('elkjs not loaded — falling back to built-in layout');
                if (_origAutoLayout) _origAutoLayout();
                return;
            }

            pushUndo('Auto Layout');
            const elk = new ELK();

            const elkNodes = [];
            const elkEdges = [];

            nodes.forEach(node => {
                const values = normalizeValues(node.values);
                let nodeHeight = 80;
                values.forEach(v => {
                    const ports = Math.max(v.outputPorts || 1, v.inputPorts || 1);
                    nodeHeight += ports > 1 ? (ports * 24 + 16) : 35;
                });

                const elkPorts = [];
                elkPorts.push({ id: node.id + ':node:in', properties: { 'port.side': 'WEST', 'port.index': 0 } });
                elkPorts.push({ id: node.id + ':node:out', properties: { 'port.side': 'EAST', 'port.index': 0 } });

                values.forEach((val, idx) => {
                    const inP = val.inputPorts || 1;
                    const outP = val.outputPorts || 1;
                    for (let p = 0; p < inP; p++) {
                        elkPorts.push({ id: node.id + ':' + idx + ':in:' + p, properties: { 'port.side': 'WEST', 'port.index': (idx + 1) * 10 + p } });
                    }
                    for (let p = 0; p < outP; p++) {
                        elkPorts.push({ id: node.id + ':' + idx + ':out:' + p, properties: { 'port.side': 'EAST', 'port.index': (idx + 1) * 10 + p } });
                    }
                });

                elkNodes.push({ id: node.id, width: 280, height: nodeHeight, ports: elkPorts });
            });

            connections.forEach(conn => {
                const fromVI = conn.from.valueIndex;
                const toVI = conn.to.valueIndex;
                const fromPI = conn.from.portIndex || 0;
                const toPI = conn.to.portIndex || 0;

                const sourcePort = fromVI === 'node'
                    ? conn.from.nodeId + ':node:out'
                    : conn.from.nodeId + ':' + fromVI + ':out:' + fromPI;
                const targetPort = toVI === 'node'
                    ? conn.to.nodeId + ':node:in'
                    : conn.to.nodeId + ':' + toVI + ':in:' + toPI;

                elkEdges.push({ id: conn.id, sources: [sourcePort], targets: [targetPort] });
            });

            // Each chain (connected component) flows left-to-right because
            // node ports are WEST/EAST. We want SEPARATE chains stacked
            // vertically — one chain per row — rather than ELK's default
            // 2D packing that puts multiple chains side-by-side and runs off
            // the right edge of the canvas.
            //
            // The lever here is `elk.aspectRatio` for connected-component
            // packing. The default is 1.6 (landscape); we set it very small
            // so the packed layout is "tall and narrow" — forcing one
            // component per row.
            const graph = {
                id: 'root',
                layoutOptions: {
                    'elk.algorithm': 'layered',
                    'elk.direction': 'RIGHT',
                    'elk.aspectRatio': '0.1',
                    'elk.separateConnectedComponents': 'true',
                    'elk.spacing.componentComponent': '40',
                    'elk.layered.spacing.nodeNodeBetweenLayers': '80',
                    'elk.spacing.nodeNode': '50',
                    'elk.layered.nodePlacement.strategy': 'BRANDES_KOEPF',
                    'elk.layered.crossingMinimization.strategy': 'LAYER_SWEEP',
                    'elk.portConstraints': 'FIXED_SIDE',
                    'elk.spacing.portPort': '8',
                    'elk.layered.spacing.edgeNodeBetweenLayers': '30',
                    'elk.padding': '[top=50,left=50,bottom=50,right=50]'
                },
                children: elkNodes,
                edges: elkEdges
            };

            try {
                showToast('Computing layout...');
                const result = await elk.layout(graph);
                if (result.children) {
                    result.children.forEach(elkChild => {
                        const node = nodes.find(n => n.id === elkChild.id);
                        if (node) {
                            node.x = Math.round(elkChild.x / 10) * 10;
                            node.y = Math.round(elkChild.y / 10) * 10;
                        }
                    });
                }
                renderAll();
                saveToLocalStorage();
                fitToView();
                showToast('ELK layout applied (' + nodes.length + ' nodes)');
            } catch (err) {
                console.error('ELK layout error:', err);
                showToast('Layout failed — see console for details');
            }
        };

        console.log('[CTR Enhancements] Loaded: Undo/Redo, Port Snapping, ELK Auto-Layout');
    })();
