/*
 * CTR Database Manager
 * MySQL database management GUI
 *
 * IIFE-wrapped to isolate from other tabs in the SPA shell. Functions called
 * from inline onclick="..." handlers in index.html are exported at the bottom.
 */
(function() {
'use strict';

// =============================================================================
// STATE
// =============================================================================

const state = {
    tables: [],           // Array of table names
    currentTable: null,   // Currently selected table name
    schema: [],           // Current table's column definitions
    rows: [],             // Current table's row data
    selectedRows: new Set(), // Selected row IDs
    sortColumn: null,
    sortDir: 'asc',
    filterText: '',
    theme: 'light',
    // Dirty tracking for unsaved changes
    pendingChanges: [],   // [{type: 'update'|'insert'|'delete', ...}]
    // Node builder
    nodeBuilder: {
        title: '',
        connectors: []    // [{id, table, rowId, label, data: {col: val, ...}}]
    },
    nodeTemplates: []
};

// =============================================================================
// INITIALIZATION — dual-mode: SPA shell calls Tabs.Database.init();
// standalone database_manager.html auto-inits on DOMContentLoaded.
// =============================================================================

if (typeof App !== 'undefined' && typeof App.activateTab === 'function') {
    window.Tabs = window.Tabs || {};
    window.Tabs.Database = { init: function() { initialize(); } };
} else {
    document.addEventListener('DOMContentLoaded', () => {
        initialize();
    });
}

async function initialize() {
    try {
        // Theme init handled by common.js IIFE; mirror into local state for any
        // future reads of state.theme.
        state.theme = document.documentElement.getAttribute('data-theme') || 'light';

        // Load saved templates
        try { loadTemplates(); } catch (e) { console.warn('Template load error:', e); }

        // Auto-connect: Revit mode or saved MySQL config
        try {
            if (DB._revitMode) {
                // Revit bridge handles connection via WebView2
                setConnectionState('connecting');
                const result = await DB.connect();
                if (result.success) {
                    DB.connected = true;
                    DB._connLabel = result.database || 'Revit Model';
                    setConnectionState('connected');
                    await refreshTables();
                } else {
                    setConnectionState('disconnected');
                }
            } else {
                DB.loadConfig();
                if (DB.config.database && DB.config.username) {
                    await connectToDatabase(true);
                }
            }
        } catch (e) {
            console.warn('Auto-connect failed:', e);
        }

    } catch (e) {
        console.error('Initialization error:', e);
    } finally {
        // ALWAYS show app regardless of errors
        hideLoadingScreen('flex');

        // Setup row divider drag
        setupDividerDrag();

        // Keyboard shortcuts
        document.addEventListener('keydown', (e) => {
            if (e.key === 'Escape') closeAllDialogs();
            if (e.ctrlKey && e.key === 's') { e.preventDefault(); saveTable(); }
            if (e.key === 'Delete' && state.selectedRows.size > 0) deleteSelectedRows();
        });
    }
}

// =============================================================================
// THEME — toggleTheme lives in common.js
// =============================================================================

// =============================================================================
// CONNECTION
// =============================================================================

function showConnectionDialog() {
    // In Revit mode, show read-only info instead of MySQL form
    if (DB._revitMode) {
        showRevitConnectionInfo();
        return;
    }

    document.getElementById('db-host').value = DB.config.host || 'localhost';
    document.getElementById('db-port').value = DB.config.port || 3306;
    document.getElementById('db-name').value = DB.config.database || '';
    document.getElementById('db-user').value = DB.config.username || '';
    document.getElementById('db-pass').value = '';

    const statusEl = document.getElementById('dialog-status');
    statusEl.style.display = 'none';

    document.getElementById('connection-dialog').style.display = 'flex';
    document.getElementById('db-name').focus();
}

function showRevitConnectionInfo() {
    const tableCount = state.tables ? state.tables.length : 0;
    const dialog = document.getElementById('connection-dialog');
    const content = dialog.querySelector('.modal-content') || dialog.querySelector('.dialog-content');

    if (content) {
        const origHTML = content.dataset.origHtml;
        if (!origHTML) content.dataset.origHtml = content.innerHTML;

        content.innerHTML = `
            <h2>Revit Extensible Storage</h2>
            <div style="padding: 20px 0;">
                <div style="display:flex;align-items:center;gap:10px;margin-bottom:16px;">
                    <span class="connection-dot connected" style="position:static;"></span>
                    <span style="font-weight:600;color:var(--text-primary);">Connected to Revit Model</span>
                </div>
                <div style="color:var(--text-secondary);font-size:13px;line-height:1.6;">
                    <p>Data is stored in the active Revit document using Extensible Storage.</p>
                    <p>Tables loaded: <strong>${tableCount}</strong></p>
                </div>
            </div>
            <div style="display:flex;justify-content:flex-end;gap:8px;padding-top:12px;border-top:1px solid var(--border);">
                <button class="btn-sm" onclick="closeDialog('connection-dialog')">Close</button>
            </div>
        `;
    }

    dialog.style.display = 'flex';
}

function getDialogConfig() {
    return {
        host: document.getElementById('db-host').value.trim(),
        port: parseInt(document.getElementById('db-port').value) || 3306,
        database: document.getElementById('db-name').value.trim(),
        username: document.getElementById('db-user').value.trim(),
        password: document.getElementById('db-pass').value
    };
}

async function testConnection() {
    const config = getDialogConfig();
    if (!config.database || !config.username) {
        showDialogStatus('error', 'Database and username are required');
        return;
    }

    showDialogStatus('loading', 'Testing connection...');

    try {
        const result = await DB.testConnection(config);
        if (result.success) {
            showDialogStatus('success', 'Connection successful!');
        } else {
            showDialogStatus('error', 'Connection failed: ' + (result.error || 'Unknown error'));
        }
    } catch (e) {
        showDialogStatus('error', 'Connection failed: ' + e.message);
    }
}

async function connectToDatabase(silent = false) {
    const config = silent ? DB.config : getDialogConfig();

    if (!silent) {
        if (!config.database || !config.username) {
            showDialogStatus('error', 'Database and username are required');
            return;
        }
        showDialogStatus('loading', 'Connecting...');
    }

    setConnectionState('connecting');

    try {
        const result = await DB.connect(config);

        if (result.success) {
            DB.connected = true;
            Object.assign(DB.config, config);

            if (document.getElementById('db-save-creds') &&
                document.getElementById('db-save-creds').checked) {
                DB.saveConfig();
            }

            setConnectionState('connected');
            await refreshTables();

            if (!silent) {
                showDialogStatus('success', 'Connected!');
                setTimeout(() => closeDialog('connection-dialog'), 800);
            }
        } else {
            setConnectionState('disconnected');
            if (!silent) {
                showDialogStatus('error', 'Failed: ' + (result.error || 'Unknown error'));
            }
        }
    } catch (e) {
        setConnectionState('disconnected');
        if (!silent) {
            showDialogStatus('error', 'Failed: ' + e.message);
        }
    }
}

function setConnectionState(connState) {
    const dot = document.getElementById('connection-dot');
    const label = document.getElementById('connection-label');
    if (!dot || !label) return;

    dot.className = 'connection-dot ' + connState;

    switch (connState) {
        case 'connected':
            if (DB._revitMode) {
                label.textContent = DB._connLabel || 'Revit Model';
            } else {
                label.textContent = DB.config.database + '@' + DB.config.host;
            }
            break;
        case 'connecting':
            label.textContent = 'Connecting...';
            break;
        default:
            label.textContent = 'Not Connected';
    }
}

function showDialogStatus(type, message) {
    const el = document.getElementById('dialog-status');
    el.style.display = 'block';
    el.className = 'connection-status ' + type;
    el.textContent = message;
}

// =============================================================================
// TABLE LIST
// =============================================================================

async function refreshTables() {
    try {
        const result = await DB.getTables();
        if (result.success) {
            state.tables = result.tables;
            renderTableList();
            updateGeneratorTableSelect();
        }
    } catch (e) {
        console.error('Error loading tables:', e);
    }
}

function renderTableList() {
    const container = document.getElementById('table-list');
    const filter = (document.getElementById('table-search').value || '').toLowerCase();

    const filtered = state.tables.filter(t => t.toLowerCase().includes(filter));

    if (filtered.length === 0) {
        container.innerHTML = '<div class="empty-hint">No tables found</div>';
        return;
    }

    container.innerHTML = filtered.map(name => `
        <div class="table-item ${name === state.currentTable ? 'active' : ''}"
             onclick="selectTable('${name}')"
             oncontextmenu="showTableContextMenu(event, '${name}')">
            <svg class="table-item-icon" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.3">
                <rect x="2" y="2" width="12" height="12" rx="1.5"/>
                <line x1="2" y1="6" x2="14" y2="6"/>
                <line x1="6" y1="6" x2="6" y2="14"/>
            </svg>
            <span class="table-item-name">${name}</span>
        </div>
    `).join('');
}

function filterTables(value) {
    renderTableList();
}

// =============================================================================
// TABLE SELECTION & LOADING
// =============================================================================

async function selectTable(tableName) {
    state.currentTable = tableName;
    state.selectedRows.clear();
    state.sortColumn = null;
    state.filterText = '';
    state.pendingChanges = [];

    document.getElementById('editor-title').textContent = tableName;
    document.getElementById('editor-actions').style.display = 'flex';
    document.getElementById('editor-toolbar').style.display = 'flex';

    renderTableList();

    // Load schema and data
    try {
        const [schemaResult, dataResult] = await Promise.all([
            DB.getTableSchema(tableName),
            DB.getTableData(tableName)
        ]);

        if (schemaResult.success) state.schema = schemaResult.columns;
        if (dataResult.success) state.rows = dataResult.rows;

        renderSpreadsheet();
        updateToolbarInfo();
    } catch (e) {
        console.error('Error loading table:', e);
        document.getElementById('editor-content').innerHTML =
            '<div class="empty-state"><h2>Error Loading Table</h2><p>' + e.message + '</p></div>';
    }
}

// =============================================================================
// SPREADSHEET RENDERING
// =============================================================================

function renderSpreadsheet() {
    const container = document.getElementById('editor-content');

    if (!state.schema || state.schema.length === 0) {
        container.innerHTML = '<div class="empty-state"><h2>No columns</h2></div>';
        return;
    }

    let rows = getFilteredRows();

    // Sort
    if (state.sortColumn) {
        rows.sort((a, b) => {
            const va = a[state.sortColumn];
            const vb = b[state.sortColumn];
            if (va === null) return 1;
            if (vb === null) return -1;
            if (va < vb) return state.sortDir === 'asc' ? -1 : 1;
            if (va > vb) return state.sortDir === 'asc' ? 1 : -1;
            return 0;
        });
    }

    let html = '<div class="spreadsheet-wrapper"><table class="spreadsheet"><thead><tr>';

    // Checkbox column
    const allSelected = rows.length > 0 && rows.every(r => state.selectedRows.has(r.id));
    html += `<th class="col-checkbox"><input type="checkbox" class="cell-checkbox"
             ${allSelected ? 'checked' : ''} onchange="toggleAllRows(this.checked)"></th>`;

    // Column headers
    state.schema.forEach(col => {
        const sortIcon = state.sortColumn === col.name
            ? (state.sortDir === 'asc' ? ' &#9650;' : ' &#9660;')
            : '';

        // Add Pick button for HostElementId column when in Revit mode
        const pickBtn = (col.name === 'HostElementId' && DB._revitMode)
            ? `<button class="pick-element-btn" onclick="event.stopPropagation(); pickHostElement()" title="Pick element from Revit model">&#8982; Pick</button>`
            : '';

        html += `<th oncontextmenu="showColumnContextMenu(event, '${col.name}', ${col.key === 'PRI'})">
            <div class="col-header" onclick="sortBy('${col.name}')">
                <span class="col-name">${col.name}</span>
                ${pickBtn}
                <span class="col-type-badge">${col.type}</span>
                ${sortIcon ? `<span class="col-sort-icon">${sortIcon}</span>` : ''}
            </div>
            <div class="col-resize" onmousedown="startColResize(event, '${col.name}')"></div>
        </th>`;
    });

    html += '</tr></thead><tbody>';

    // Rows
    if (rows.length === 0) {
        html += `<tr><td colspan="${state.schema.length + 1}" style="text-align:center;padding:30px;color:var(--text-muted);">
            No records. Click "+ Row" to add data.</td></tr>`;
    } else {
        rows.forEach(row => {
            const isSelected = state.selectedRows.has(row.id);
            html += `<tr class="${isSelected ? 'selected' : ''}" data-id="${row.id}">`;

            // Checkbox
            html += `<td class="col-checkbox"><input type="checkbox" class="cell-checkbox"
                     ${isSelected ? 'checked' : ''}
                     onchange="toggleRow(${row.id}, this.checked)"></td>`;

            // Cells
            state.schema.forEach(col => {
                const val = row[col.name];
                const isPK = col.key === 'PRI';
                const type = col.type.toUpperCase();

                if (isPK) {
                    // Primary key - read only
                    html += `<td><span class="cell-null" style="font-style:normal;">${val}</span></td>`;
                } else if (type.includes('BOOL') || type.includes('BIT')) {
                    html += `<td class="col-checkbox"><input type="checkbox" class="cell-checkbox"
                             ${val ? 'checked' : ''}
                             onchange="updateCell(${row.id}, '${col.name}', this.checked)"></td>`;
                } else if (val === null) {
                    html += `<td><span class="cell-null" onclick="startEdit(this, ${row.id}, '${col.name}')">NULL</span></td>`;
                } else {
                    const escaped = String(val).replace(/"/g, '&quot;').replace(/</g, '&lt;');
                    html += `<td><input class="cell-input" type="text" value="${escaped}"
                             onchange="updateCell(${row.id}, '${col.name}', this.value)"
                             onkeydown="handleCellKeydown(event, ${row.id}, '${col.name}')"
                             onfocus="this.select()"></td>`;
                }
            });

            html += '</tr>';
        });
    }

    // "Click to add" placeholder row
    html += `<tr class="add-row-placeholder" onclick="addRow()">
        <td colspan="${state.schema.length + 1}">
            <span class="add-row-hint">+ Click to add a new row</span>
        </td>
    </tr>`;

    html += '</tbody></table></div>';
    container.innerHTML = html;
}

function getFilteredRows() {
    if (!state.filterText) return [...state.rows];
    const f = state.filterText.toLowerCase();
    return state.rows.filter(row =>
        Object.values(row).some(v => v !== null && String(v).toLowerCase().includes(f))
    );
}

function quickFilterRows(value) {
    state.filterText = value;
    renderSpreadsheet();
}

function sortBy(columnName) {
    if (state.sortColumn === columnName) {
        state.sortDir = state.sortDir === 'asc' ? 'desc' : 'asc';
    } else {
        state.sortColumn = columnName;
        state.sortDir = 'asc';
    }
    renderSpreadsheet();
}

function startEdit(el, rowId, colName) {
    const td = el.parentElement;
    const input = document.createElement('input');
    input.className = 'cell-input';
    input.type = 'text';
    input.value = '';
    input.onchange = () => updateCell(rowId, colName, input.value);
    input.onkeydown = (e) => handleCellKeydown(e, rowId, colName);
    input.onblur = () => {
        if (input.value === '') {
            td.innerHTML = `<span class="cell-null" onclick="startEdit(this, ${rowId}, '${colName}')">NULL</span>`;
        }
    };
    td.innerHTML = '';
    td.appendChild(input);
    input.focus();
}

async function handleCellKeydown(event, rowId, colName) {
    if (event.key === 'Enter') {
        event.preventDefault();
        // Commit current value
        if (event.target.tagName === 'INPUT') {
            event.target.dispatchEvent(new Event('change'));
        }
        const currentIndex = state.rows.findIndex(r => r.id === rowId);
        if (currentIndex === state.rows.length - 1) {
            // Last row - add a new row then focus same column
            await addRow();
            const newRow = state.rows[state.rows.length - 1];
            if (newRow) {
                setTimeout(() => focusCell(newRow.id, colName), 50);
            }
        } else {
            // Move to next row, same column
            focusCell(state.rows[currentIndex + 1].id, colName);
        }
    } else if (event.key === 'Tab') {
        // Let Tab navigate naturally between cells
    }
}

function focusCell(rowId, colName) {
    const tr = document.querySelector(`tr[data-id="${rowId}"]`);
    if (!tr) return;
    const colIndex = state.schema.findIndex(c => c.name === colName);
    if (colIndex === -1) return;
    // +1 for checkbox column
    const td = tr.children[colIndex + 1];
    if (!td) return;
    const input = td.querySelector('input.cell-input');
    if (input) {
        input.focus();
        input.select();
    }
}

function updateToolbarInfo() {
    document.getElementById('row-count').textContent = state.rows.length + ' rows';
    document.getElementById('col-count').textContent = state.schema.length + ' columns';
    document.getElementById('selected-count').textContent = state.selectedRows.size + ' selected';
}

// =============================================================================
// ROW SELECTION
// =============================================================================

function toggleRow(id, checked) {
    if (checked) {
        state.selectedRows.add(id);
    } else {
        state.selectedRows.delete(id);
    }
    updateSelectionUI();
}

function toggleAllRows(checked) {
    const rows = getFilteredRows();
    if (checked) {
        rows.forEach(r => state.selectedRows.add(r.id));
    } else {
        state.selectedRows.clear();
    }
    renderSpreadsheet();
    updateSelectionUI();
}

function updateSelectionUI() {
    document.getElementById('selected-count').textContent = state.selectedRows.size + ' selected';
    document.getElementById('btn-delete-rows').disabled = state.selectedRows.size === 0;

    // Update row visual selection
    document.querySelectorAll('.spreadsheet tbody tr').forEach(tr => {
        const id = parseInt(tr.dataset.id);
        if (state.selectedRows.has(id)) {
            tr.classList.add('selected');
        } else {
            tr.classList.remove('selected');
        }
    });
}

// =============================================================================
// CELL EDITING
// =============================================================================

async function updateCell(rowId, colName, value) {
    const row = state.rows.find(r => r.id === rowId);
    if (!row) return;

    // Type coercion
    const col = state.schema.find(c => c.name === colName);
    if (col) {
        const type = col.type.toUpperCase();
        if (type.includes('INT') || type.includes('DECIMAL') || type.includes('FLOAT') || type.includes('DOUBLE')) {
            value = value === '' ? null : parseFloat(value);
        } else if (type.includes('BOOL') || type.includes('BIT')) {
            value = !!value;
        } else if (value === '') {
            value = col.nullable ? null : '';
        }
    }

    row[colName] = value;

    // Send update to backend
    try {
        const data = {};
        data[colName] = value;
        await DB.updateRow(state.currentTable, rowId, data);
    } catch (e) {
        console.error('Error updating cell:', e);
    }
}

// =============================================================================
// PICK HOST ELEMENT (Revit WebView2 only)
// =============================================================================

/**
 * Request Revit to let the user pick an element, then populate HostElementId
 * for all rows in the current table.
 */
function pickHostElement() {
    if (!DB._revitMode) return;

    // Send pick request to C# host
    window.chrome.webview.postMessage(JSON.stringify({
        type: 'pickElement'
    }));
}

/**
 * Called when Revit returns a picked ElementId.
 * Updates all rows in the current table with the given ElementId.
 */
async function applyPickedElementId(elementId) {
    if (!state.currentTable || !elementId) return;

    const id = parseInt(elementId, 10);
    if (isNaN(id)) {
        console.warn('Invalid ElementId received:', elementId);
        return;
    }

    // Update all rows in-memory and persist each
    for (const row of state.rows) {
        row.HostElementId = id;
        try {
            await DB.updateRow(state.currentTable, row.id, { HostElementId: id });
        } catch (e) {
            console.error('Error updating HostElementId for row ' + row.id + ':', e);
        }
    }

    renderSpreadsheet();

    if (typeof showDialogStatus === 'function') {
        showDialogStatus('success', 'Set HostElementId to ' + id + ' for ' + state.rows.length + ' row(s)');
    }
}

// =============================================================================
// ROW OPERATIONS
// =============================================================================

async function addRow() {
    if (!state.currentTable) return;

    try {
        // Build default row data (skip id)
        const data = {};
        state.schema.forEach(col => {
            if (col.key === 'PRI') return;
            const type = col.type.toUpperCase();
            if (type.includes('BOOL') || type.includes('BIT')) {
                data[col.name] = false;
            } else if (type.includes('INT') || type.includes('DECIMAL') || type.includes('FLOAT')) {
                data[col.name] = 0;
            } else {
                data[col.name] = '';
            }
        });

        const result = await DB.insertRow(state.currentTable, data);
        if (result.success) {
            // Reload table data
            const dataResult = await DB.getTableData(state.currentTable);
            if (dataResult.success) {
                state.rows = dataResult.rows;
            }
            renderSpreadsheet();
            updateToolbarInfo();
        }
    } catch (e) {
        console.error('Error adding row:', e);
    }
}

async function deleteSelectedRows() {
    if (state.selectedRows.size === 0) return;

    showConfirm(
        'Delete Rows',
        `Delete ${state.selectedRows.size} selected row(s)? This cannot be undone.`,
        async () => {
            try {
                const ids = Array.from(state.selectedRows);
                const result = await DB.deleteRows(state.currentTable, ids);
                if (result.success) {
                    state.rows = state.rows.filter(r => !state.selectedRows.has(r.id));
                    state.selectedRows.clear();
                    renderSpreadsheet();
                    updateToolbarInfo();
                }
            } catch (e) {
                console.error('Error deleting rows:', e);
            }
        }
    );
}

async function saveTable() {
    if (!state.currentTable) return;
    // All edits are saved immediately via updateCell, this is a manual refresh
    await selectTable(state.currentTable);
}

// =============================================================================
// COLUMN OPERATIONS
// =============================================================================

function addColumn() {
    if (!state.currentTable) return;

    document.getElementById('column-dialog-title').textContent = 'Add Column';
    document.getElementById('col-name').value = '';
    document.getElementById('col-type').value = 'VARCHAR(255)';
    document.getElementById('col-nullable').checked = true;
    document.getElementById('col-default').value = '';

    document.getElementById('add-column-dialog').style.display = 'flex';
    document.getElementById('col-name').focus();
}

async function confirmAddColumn() {
    const name = document.getElementById('col-name').value.trim();
    const type = document.getElementById('col-type').value;
    const nullable = document.getElementById('col-nullable').checked;
    const defaultVal = document.getElementById('col-default').value.trim() || null;

    if (!name) {
        alert('Column name is required');
        return;
    }

    // Validate name (no spaces, SQL safe)
    if (/[^a-zA-Z0-9_]/.test(name)) {
        alert('Column name can only contain letters, numbers, and underscores');
        return;
    }

    try {
        const column = { name, type, nullable, key: '', extra: '', default: defaultVal };
        const result = await DB.addColumn(state.currentTable, column);

        if (result.success) {
            closeDialog('add-column-dialog');
            await selectTable(state.currentTable);
        } else {
            alert('Error: ' + (result.error || 'Unknown error'));
        }
    } catch (e) {
        alert('Error adding column: ' + e.message);
    }
}

// =============================================================================
// TABLE CREATION
// =============================================================================

function showCreateTableDialog() {
    document.getElementById('new-table-name').value = '';
    document.getElementById('column-rows').innerHTML = '';

    // Add one default column
    addColumnRow();

    document.getElementById('create-table-dialog').style.display = 'flex';
    document.getElementById('new-table-name').focus();
}

function addColumnRow() {
    const container = document.getElementById('column-rows');
    const row = document.createElement('div');
    row.className = 'column-builder-row';

    row.innerHTML = `
        <input type="text" placeholder="column_name">
        <select>
            <option value="VARCHAR(255)">VARCHAR(255)</option>
            <option value="TEXT">TEXT</option>
            <option value="INT">INT</option>
            <option value="BIGINT">BIGINT</option>
            <option value="DECIMAL(10,2)">DECIMAL(10,2)</option>
            <option value="FLOAT">FLOAT</option>
            <option value="DOUBLE">DOUBLE</option>
            <option value="BOOLEAN">BOOLEAN</option>
            <option value="DATE">DATE</option>
            <option value="DATETIME">DATETIME</option>
            <option value="TIMESTAMP">TIMESTAMP</option>
            <option value="JSON">JSON</option>
        </select>
        <input type="checkbox" checked title="Nullable">
        <select>
            <option value="">None</option>
            <option value="UNI">UNIQUE</option>
            <option value="MUL">INDEX</option>
        </select>
        <button class="remove-col-btn" onclick="this.parentElement.remove()" title="Remove">&times;</button>
    `;

    container.appendChild(row);
}

async function createTable() {
    const tableName = document.getElementById('new-table-name').value.trim();

    if (!tableName) {
        alert('Table name is required');
        return;
    }

    if (/[^a-zA-Z0-9_]/.test(tableName)) {
        alert('Table name can only contain letters, numbers, and underscores');
        return;
    }

    // Gather columns
    const columnRows = document.querySelectorAll('#column-rows .column-builder-row');
    const columns = [];

    for (const row of columnRows) {
        const inputs = row.querySelectorAll('input[type="text"]');
        const selects = row.querySelectorAll('select');
        const nullable = row.querySelector('input[type="checkbox"]');

        const colName = inputs[0].value.trim();
        if (!colName) continue;

        columns.push({
            name: colName,
            type: selects[0].value,
            nullable: nullable.checked,
            key: selects[1].value,
            extra: ''
        });
    }

    try {
        const result = await DB.createTable(tableName, columns);
        if (result.success) {
            closeDialog('create-table-dialog');
            await refreshTables();
            await selectTable(tableName);
        } else {
            alert('Error: ' + (result.error || 'Unknown error'));
        }
    } catch (e) {
        alert('Error creating table: ' + e.message);
    }
}

// =============================================================================
// TABLE CONTEXT MENU
// =============================================================================

function showTableContextMenu(event, tableName) {
    event.preventDefault();

    // Remove existing menu
    document.querySelectorAll('.context-menu').forEach(m => m.remove());

    const menu = document.createElement('div');
    menu.className = 'context-menu';
    menu.style.left = event.clientX + 'px';
    menu.style.top = event.clientY + 'px';

    menu.innerHTML = `
        <div class="context-menu-item" onclick="selectTable('${tableName}'); this.parentElement.remove();">
            Open Table
        </div>
        <div class="context-menu-sep"></div>
        <div class="context-menu-item danger" onclick="dropTable('${tableName}'); this.parentElement.remove();">
            Drop Table
        </div>
    `;

    document.body.appendChild(menu);

    // Close on click elsewhere
    const closeMenu = () => {
        menu.remove();
        document.removeEventListener('click', closeMenu);
    };
    setTimeout(() => document.addEventListener('click', closeMenu), 0);
}

async function dropTable(tableName) {
    showConfirm(
        'Drop Table',
        `Are you sure you want to drop table "${tableName}"? All data will be permanently deleted.`,
        async () => {
            try {
                const result = await DB.dropTable(tableName);
                if (result.success) {
                    if (state.currentTable === tableName) {
                        state.currentTable = null;
                        state.schema = [];
                        state.rows = [];
                        document.getElementById('editor-title').textContent = 'Table Editor';
                        document.getElementById('editor-actions').style.display = 'none';
                        document.getElementById('editor-toolbar').style.display = 'none';
                        document.getElementById('editor-content').innerHTML = `
                            <div class="empty-state">
                                <h2>No Table Selected</h2>
                                <p>Select a table from the sidebar</p>
                            </div>`;
                    }
                    await refreshTables();
                }
            } catch (e) {
                alert('Error dropping table: ' + e.message);
            }
        }
    );
}

// =============================================================================
// COLUMN CONTEXT MENU & DELETION
// =============================================================================

function showColumnContextMenu(event, colName, isPrimary) {
    event.preventDefault();

    // Remove existing menus
    document.querySelectorAll('.context-menu').forEach(m => m.remove());

    const menu = document.createElement('div');
    menu.className = 'context-menu';
    menu.style.left = event.clientX + 'px';
    menu.style.top = event.clientY + 'px';

    menu.innerHTML = `
        <div class="context-menu-item" onclick="sortBy('${colName}'); this.parentElement.remove();">
            Sort by ${colName}
        </div>
        <div class="context-menu-sep"></div>
        <div class="context-menu-item ${isPrimary ? 'disabled' : 'danger'}"
             onclick="${isPrimary ? '' : "deleteColumn('" + colName + "'); this.parentElement.remove();"}">
            Delete Column${isPrimary ? ' (Primary Key)' : ''}
        </div>
    `;

    document.body.appendChild(menu);

    const closeMenu = () => {
        menu.remove();
        document.removeEventListener('click', closeMenu);
    };
    setTimeout(() => document.addEventListener('click', closeMenu), 0);
}

/**
 * "Delete Column" button in the toolbar - shows a dropdown menu of deletable columns
 */
function showDeleteColumnMenu() {
    if (!state.currentTable || state.schema.length === 0) return;

    // Remove existing menus
    document.querySelectorAll('.context-menu').forEach(m => m.remove());

    const btn = document.getElementById('btn-delete-col');
    const rect = btn.getBoundingClientRect();

    const menu = document.createElement('div');
    menu.className = 'context-menu';
    menu.style.left = rect.left + 'px';
    menu.style.top = (rect.bottom + 4) + 'px';

    const deletableCols = state.schema.filter(c => c.key !== 'PRI');

    if (deletableCols.length === 0) {
        menu.innerHTML = '<div class="context-menu-item disabled">No deletable columns</div>';
    } else {
        menu.innerHTML = deletableCols.map(col => `
            <div class="context-menu-item danger" onclick="deleteColumn('${col.name}'); this.parentElement.remove();">
                ${col.name} <span class="col-type-badge" style="margin-left:auto;">${col.type}</span>
            </div>
        `).join('');
    }

    document.body.appendChild(menu);

    const closeMenu = () => {
        menu.remove();
        document.removeEventListener('click', closeMenu);
    };
    setTimeout(() => document.addEventListener('click', closeMenu), 0);
}

function deleteColumn(colName) {
    if (!state.currentTable) return;

    showConfirm(
        'Delete Column',
        `Are you sure you want to delete column "${colName}" from "${state.currentTable}"? This will remove all data in this column.`,
        async () => {
            try {
                const result = await DB.dropColumn(state.currentTable, colName);
                if (result.success) {
                    await selectTable(state.currentTable);
                } else {
                    alert('Error: ' + (result.error || 'Unknown error'));
                }
            } catch (e) {
                alert('Error deleting column: ' + e.message);
            }
        }
    );
}

// =============================================================================
// NODE GENERATOR
// =============================================================================

function updateGeneratorTableSelect() {
    const select = document.getElementById('gen-table-select');
    const current = select.value;
    select.innerHTML = '<option value="">Choose table...</option>';

    state.tables.forEach(name => {
        const opt = document.createElement('option');
        opt.value = name;
        opt.textContent = name;
        select.appendChild(opt);
    });

    select.value = current;
}

async function loadGeneratorFields() {
    const tableName = document.getElementById('gen-table-select').value;
    const recordSelect = document.getElementById('gen-record-select');
    const fieldList = document.getElementById('gen-field-list');

    if (!tableName) {
        recordSelect.disabled = true;
        recordSelect.innerHTML = '<option value="">Choose record...</option>';
        fieldList.innerHTML = '<div class="empty-hint">Select a table and record to preview data</div>';
        document.getElementById('btn-add-row').disabled = true;
        document.getElementById('btn-add-all').disabled = true;
        return;
    }

    try {
        const dataResult = await DB.getTableData(tableName);
        if (!dataResult.success) return;

        recordSelect.innerHTML = '<option value="">Choose record...</option>';
        dataResult.rows.forEach((row, i) => {
            const opt = document.createElement('option');
            opt.value = i;
            // Use first non-id text column as display
            const displayCol = Object.keys(row).find(k => k !== 'id') || 'id';
            opt.textContent = row[displayCol] || `Record ${row.id}`;
            opt.dataset.rowData = JSON.stringify(row);
            recordSelect.appendChild(opt);
        });

        recordSelect.disabled = false;
        document.getElementById('btn-add-all').disabled = false;
        fieldList.innerHTML = '<div class="empty-hint">Select a record to preview its data</div>';
    } catch (e) {
        console.error('Error loading generator fields:', e);
    }
}

async function loadRecordValues() {
    const recordSelect = document.getElementById('gen-record-select');
    const fieldList = document.getElementById('gen-field-list');
    const selectedOpt = recordSelect.options[recordSelect.selectedIndex];

    if (!selectedOpt || !selectedOpt.dataset.rowData) {
        fieldList.innerHTML = '<div class="empty-hint">Select a record to preview its data</div>';
        document.getElementById('btn-add-row').disabled = true;
        return;
    }

    const tableName = document.getElementById('gen-table-select').value;
    const rowData = JSON.parse(selectedOpt.dataset.rowData);

    // Get schema for type info
    let schema = state.schema;
    if (tableName !== state.currentTable) {
        try {
            const schemaResult = await DB.getTableSchema(tableName);
            if (schemaResult.success) schema = schemaResult.columns;
        } catch (e) {
            schema = [];
        }
    }

    // Show read-only preview of the row data (each row is one connector)
    fieldList.innerHTML = '';
    Object.entries(rowData).forEach(([key, value]) => {
        if (key === 'id') return;
        const col = schema.find(c => c.name === key);
        const type = col ? col.type : 'VARCHAR';
        const displayVal = value === null ? 'NULL' : String(value);

        const item = document.createElement('div');
        item.className = 'field-item';
        item.innerHTML = `
            <span class="field-item-name">${key}</span>
            <span class="field-item-value">${displayVal}</span>
            <span class="field-item-type">${type}</span>
        `;
        fieldList.appendChild(item);
    });

    document.getElementById('btn-add-row').disabled = false;
}

function addRowToNode() {
    const tableName = document.getElementById('gen-table-select').value;
    const recordSelect = document.getElementById('gen-record-select');
    const selectedOpt = recordSelect.options[recordSelect.selectedIndex];

    if (!selectedOpt || !selectedOpt.dataset.rowData) return;

    const rowData = JSON.parse(selectedOpt.dataset.rowData);
    const displayCol = Object.keys(rowData).find(k => k !== 'id') || 'id';
    const label = rowData[displayCol] || ('Record ' + rowData.id);

    // Don't add duplicate rows
    const exists = state.nodeBuilder.connectors.find(
        c => c.table === tableName && c.rowId === rowData.id
    );
    if (exists) return;

    // Build data object (exclude id)
    const data = {};
    Object.entries(rowData).forEach(([key, value]) => {
        if (key !== 'id') data[key] = value;
    });

    state.nodeBuilder.connectors.push({
        id: Date.now() + Math.random(),
        table: tableName,
        rowId: rowData.id,
        label: String(label),
        data: data
    });

    renderNodeBuilder();
    document.getElementById('btn-generate').disabled = state.nodeBuilder.connectors.length === 0;
}

/**
 * Open column picker dialog, then add all rows (each as a connector) to the node
 */
async function addAllTableRows() {
    const tableName = document.getElementById('gen-table-select').value;
    if (!tableName) return;

    try {
        const schemaResult = await DB.getTableSchema(tableName);
        if (!schemaResult.success) return;

        const dataResult = await DB.getTableData(tableName);
        if (!dataResult.success) return;

        // Store for use in confirmAddAllRows
        state._pendingAddAll = {
            table: tableName,
            columns: schemaResult.columns,
            rows: dataResult.rows
        };

        // Populate the column picker dialog
        const description = document.getElementById('picker-description');
        description.textContent = `Table "${tableName}" has ${dataResult.rows.length} row(s). Choose which columns to include for each row:`;

        const list = document.getElementById('column-picker-list');
        list.innerHTML = '';

        document.getElementById('picker-select-all').checked = true;

        schemaResult.columns.forEach(col => {
            if (col.key === 'PRI') return; // skip id

            const item = document.createElement('div');
            item.className = 'column-picker-item';

            const id = 'pick-col-' + col.name;
            item.innerHTML = `
                <input type="checkbox" id="${id}" value="${col.name}" checked>
                <label for="${id}">${col.name}</label>
                <span class="col-type-badge">${col.type}</span>
            `;

            // Click row to toggle checkbox
            item.addEventListener('click', (e) => {
                if (e.target.tagName !== 'INPUT') {
                    const cb = item.querySelector('input');
                    cb.checked = !cb.checked;
                }
            });

            list.appendChild(item);
        });

        document.getElementById('column-picker-dialog').style.display = 'flex';
    } catch (e) {
        console.error('Error loading table for add-all:', e);
    }
}

function toggleAllPickerColumns(checked) {
    document.querySelectorAll('#column-picker-list input[type="checkbox"]').forEach(cb => {
        cb.checked = checked;
    });
}

function confirmAddAllRows() {
    const pending = state._pendingAddAll;
    if (!pending) return;

    // Get selected column names
    const selectedCols = [];
    document.querySelectorAll('#column-picker-list input[type="checkbox"]:checked').forEach(cb => {
        selectedCols.push(cb.value);
    });

    if (selectedCols.length === 0) {
        alert('Please select at least one column');
        return;
    }

    // Add each row as a single connector
    pending.rows.forEach(row => {
        const displayCol = Object.keys(row).find(k => k !== 'id') || 'id';
        const label = row[displayCol] || ('Record ' + row.id);

        // Skip duplicate rows
        const exists = state.nodeBuilder.connectors.find(
            c => c.table === pending.table && c.rowId === row.id
        );
        if (exists) return;

        // Build data with only selected columns
        const data = {};
        selectedCols.forEach(colName => {
            data[colName] = row[colName] !== undefined ? row[colName] : null;
        });

        state.nodeBuilder.connectors.push({
            id: Date.now() + Math.random(),
            table: pending.table,
            rowId: row.id,
            label: String(label),
            data: data
        });
    });

    delete state._pendingAddAll;
    closeDialog('column-picker-dialog');

    renderNodeBuilder();
    document.getElementById('btn-generate').disabled = state.nodeBuilder.connectors.length === 0;
}

function renderNodeBuilder() {
    const container = document.getElementById('node-fields-list');

    if (state.nodeBuilder.connectors.length === 0) {
        container.innerHTML = '<div class="empty-hint">Add records from the left to build your node</div>';
        return;
    }

    container.innerHTML = state.nodeBuilder.connectors.map((c, i) => `
        <div class="node-field-item">
            <span class="field-source">${c.table}</span>
            <span class="field-value">${c.label}</span>
            <button class="remove-btn" onclick="removeConnector(${i})" title="Remove">&times;</button>
        </div>
    `).join('');
}

function removeConnector(index) {
    state.nodeBuilder.connectors.splice(index, 1);
    renderNodeBuilder();
    document.getElementById('btn-generate').disabled = state.nodeBuilder.connectors.length === 0;
}

function clearNodeBuilder() {
    state.nodeBuilder.connectors = [];
    state.nodeBuilder.title = '';
    document.getElementById('node-title-input').value = '';
    renderNodeBuilder();
    document.getElementById('btn-generate').disabled = true;
}

function updateNodePreview() {
    state.nodeBuilder.title = document.getElementById('node-title-input').value;
}

function generateNode() {
    if (state.nodeBuilder.connectors.length === 0) return;

    // Pre-fill dialog with the title from the builder input
    const titleInput = document.getElementById('node-title-input');
    document.getElementById('gen-node-name').value = titleInput.value || '';
    document.getElementById('gen-node-desc').value = '';

    document.getElementById('generate-node-dialog').style.display = 'flex';

    // Focus the name field
    setTimeout(() => document.getElementById('gen-node-name').focus(), 100);
}

function confirmGenerateNode() {
    const title = document.getElementById('gen-node-name').value.trim() || 'Custom Node';
    const description = document.getElementById('gen-node-desc').value.trim() || '';

    const template = {
        id: Date.now(),
        title: title,
        description: description,
        createdAt: new Date().toISOString(),
        connectors: state.nodeBuilder.connectors.map(c => ({
            table: c.table,
            rowId: c.rowId,
            label: c.label,
            data: { ...c.data }
        }))
    };

    state.nodeTemplates.push(template);
    saveTemplates();
    renderTemplates();

    closeDialog('generate-node-dialog');
    clearNodeBuilder();
}

// =============================================================================
// NODE TEMPLATES
// =============================================================================

function renderTemplates() {
    const container = document.getElementById('templates-content');
    const pushBtn = document.getElementById('btn-push-visualizer');

    if (state.nodeTemplates.length === 0) {
        container.innerHTML = '<div class="empty-hint">No templates yet. Use the Node Generator to create templates.</div>';
        if (pushBtn) pushBtn.disabled = true;
        return;
    }

    if (pushBtn) pushBtn.disabled = false;

    container.innerHTML = state.nodeTemplates.map((t, i) => {
        const connectors = t.connectors || [];
        const tables = [...new Set(connectors.map(c => c.table))];

        return `
            <div class="template-card">
                <div class="template-card-title">${t.title}</div>
                ${t.description ? `<div class="template-card-desc">${t.description}</div>` : ''}
                <div class="template-card-info">${connectors.length} connector${connectors.length !== 1 ? 's' : ''} from ${tables.join(', ') || 'unknown'}</div>
                <div class="template-card-connectors">
                    ${connectors.slice(0, 6).map(c => `<span class="connector-tag">${c.label}</span>`).join('')}
                    ${connectors.length > 6 ? `<span class="connector-more">+${connectors.length - 6} more</span>` : ''}
                </div>
                <div class="template-card-actions">
                    <button class="btn-sm btn-ghost" onclick="deleteTemplate(${i})">Delete</button>
                </div>
            </div>
        `;
    }).join('');
}

function deleteTemplate(index) {
    state.nodeTemplates.splice(index, 1);
    saveTemplates();
    renderTemplates();
}

function pushToVisualizer() {
    if (state.nodeTemplates.length === 0) return;

    // Package templates for the Logic Visualizer
    const payload = {
        type: 'node-templates',
        templates: state.nodeTemplates.map(t => ({
            id: t.id,
            title: t.title,
            description: t.description || '',
            connectors: t.connectors
        }))
    };

    // Send to backend if available
    const backend = DB._hasBackend();
    if (backend === 'webview2') {
        window.chrome.webview.postMessage(JSON.stringify({
            method: 'PushToVisualizer',
            params: payload
        }));
    } else if (backend === 'winforms') {
        window.external.notify(JSON.stringify({
            method: 'PushToVisualizer',
            params: payload
        }));
    } else {
        // No backend - show preview of what would be sent
        console.log('Push to Visualizer payload:', payload);
        alert('Templates ready to push (' + state.nodeTemplates.length + ' template(s)).\nBackend not connected - data logged to console.');
    }
}

function saveTemplates() {
    localStorage.setItem('ctr-node-templates', JSON.stringify(state.nodeTemplates));
}

function loadTemplates() {
    try {
        const saved = localStorage.getItem('ctr-node-templates');
        if (saved) {
            const parsed = JSON.parse(saved);
            // Filter out old-format templates that used 'fields' instead of 'connectors'
            state.nodeTemplates = parsed.filter(t => t.connectors);
        }
    } catch (e) {
        console.warn('Could not load templates:', e);
    }
    renderTemplates();
}

// =============================================================================
// DIVIDER DRAG
// =============================================================================

function setupDividerDrag() {
    const divider = document.getElementById('row-divider');
    const grid = document.querySelector('.main-grid');
    let isDragging = false;

    divider.addEventListener('mousedown', (e) => {
        isDragging = true;
        document.body.style.cursor = 'row-resize';
        document.body.style.userSelect = 'none';
        e.preventDefault();
    });

    document.addEventListener('mousemove', (e) => {
        if (!isDragging) return;
        const gridRect = grid.getBoundingClientRect();
        const y = e.clientY - gridRect.top;
        const total = gridRect.height - 8; // divider height
        const topPct = Math.max(20, Math.min(80, (y / total) * 100));

        document.querySelector('.top-row').style.flex = topPct;
        document.querySelector('.bottom-row').style.flex = 100 - topPct;
    });

    document.addEventListener('mouseup', () => {
        if (isDragging) {
            isDragging = false;
            document.body.style.cursor = '';
            document.body.style.userSelect = '';
        }
    });
}

// =============================================================================
// COLUMN RESIZE (placeholder)
// =============================================================================

function startColResize(e, colName) {
    // Future: implement column resize
    e.stopPropagation();
}

// =============================================================================
// DIALOGS & UTILITIES
// =============================================================================

function closeDialog(id) {
    document.getElementById(id).style.display = 'none';
}

function closeAllDialogs() {
    document.querySelectorAll('.modal-overlay').forEach(m => m.style.display = 'none');
    document.querySelectorAll('.context-menu').forEach(m => m.remove());
}

// Click outside to close modals
document.addEventListener('click', (e) => {
    if (e.target.classList.contains('modal-overlay')) {
        e.target.style.display = 'none';
    }
});

function showConfirm(title, message, onConfirm) {
    document.getElementById('confirm-title').textContent = title;
    document.getElementById('confirm-message').textContent = message;

    const btn = document.getElementById('confirm-action-btn');
    btn.onclick = () => {
        closeDialog('confirm-dialog');
        onConfirm();
    };

    document.getElementById('confirm-dialog').style.display = 'flex';
}

// ============================================================================
// PUBLIC API exports — function refs needed by inline onclick handlers
// in index.html's database section. Everything else stays inside this IIFE.
// ============================================================================
Object.assign(window, {
    showCreateTableDialog: showCreateTableDialog,
    refreshTables: refreshTables,
    filterTables: filterTables,
    addColumn: addColumn,
    deleteSelectedRows: deleteSelectedRows,
    showDeleteColumnMenu: showDeleteColumnMenu,
    saveTable: saveTable,
    quickFilterRows: quickFilterRows,
    loadGeneratorFields: loadGeneratorFields,
    loadRecordValues: loadRecordValues,
    addRowToNode: addRowToNode,
    updateNodePreview: updateNodePreview,
    clearNodeBuilder: clearNodeBuilder,
    addAllTableRows: addAllTableRows,
    generateNode: generateNode,
    pushToVisualizer: pushToVisualizer,
    closeDialog: closeDialog,
    testConnection: testConnection,
    connectToDatabase: connectToDatabase,
    addColumnRow: addColumnRow,
    createTable: createTable,
    confirmAddColumn: confirmAddColumn,
    toggleAllPickerColumns: toggleAllPickerColumns,
    confirmAddAllRows: confirmAddAllRows,
    confirmGenerateNode: confirmGenerateNode,
    showConnectionDialog: showConnectionDialog,
    pickHostElement: pickHostElement,
    // Inline handlers from dynamically-generated table/column/row markup
    selectTable: selectTable,
    showTableContextMenu: showTableContextMenu,
    showColumnContextMenu: showColumnContextMenu,
    sortBy: sortBy,
    toggleRow: toggleRow,
    toggleAllRows: toggleAllRows,
    updateCell: updateCell,
    startEdit: startEdit,
    handleCellKeydown: handleCellKeydown,
    addRow: addRow,
    dropTable: dropTable,
    deleteColumn: deleteColumn,
    removeConnector: removeConnector,
    deleteTemplate: deleteTemplate
});

})();
