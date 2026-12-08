/*
 * MySQL Database Bridge
 * Handles communication between HTML GUI and C# backend via WebView2
 * Falls back to mock data when no backend is available
 */

const DB = {
    // Connection state
    connected: false,
    config: {
        host: 'localhost',
        port: 3306,
        database: '',
        username: '',
        password: ''
    },

    // Pending request callbacks
    _pendingRequests: new Map(),
    _requestId: 0,

    // =========================================================================
    // BACKEND COMMUNICATION
    // =========================================================================

    /**
     * Send a request to the C# backend
     */
    /**
     * Detect if a real backend (WebView2 or WinForms) is available
     */
    _hasBackend() {
        try {
            // WebView2: window.chrome.webview.postMessage must be a function
            if (window.chrome && window.chrome.webview &&
                typeof window.chrome.webview.postMessage === 'function') {
                return 'webview2';
            }
        } catch (e) { /* ignore */ }

        try {
            // WinForms WebBrowser: window.external.notify must be callable
            if (window.external && typeof window.external.notify === 'function') {
                return 'winforms';
            }
        } catch (e) { /* ignore */ }

        return null;
    },

    async _sendRequest(method, params = {}) {
        const backend = this._hasBackend();

        // No backend - go straight to mock (no Promise wrapping needed)
        if (!backend) {
            return this._mockRequest(method, params);
        }

        const id = ++this._requestId;
        const message = JSON.stringify({ id, method, params });

        return new Promise((resolve, reject) => {
            this._pendingRequests.set(id, { resolve, reject });

            try {
                if (backend === 'webview2') {
                    window.chrome.webview.postMessage(message);
                } else {
                    window.external.notify(message);
                }
            } catch (e) {
                this._pendingRequests.delete(id);
                resolve(this._mockRequest(method, params));
                return;
            }

            // Timeout after 15 seconds
            setTimeout(() => {
                if (this._pendingRequests.has(id)) {
                    this._pendingRequests.delete(id);
                    reject(new Error('Request timed out'));
                }
            }, 15000);
        });
    },

    /**
     * Handle response from C# backend
     */
    _handleResponse(data) {
        try {
            const response = typeof data === 'string' ? JSON.parse(data) : data;
            const pending = this._pendingRequests.get(response.id);
            if (pending) {
                this._pendingRequests.delete(response.id);
                if (response.error) {
                    pending.reject(new Error(response.error));
                } else {
                    pending.resolve(response.result);
                }
            }
        } catch (e) {
            console.error('Error handling backend response:', e);
        }
    },

    // =========================================================================
    // PUBLIC API
    // =========================================================================

    async testConnection(config) {
        return this._sendRequest('TestConnection', config);
    },

    async connect(config) {
        const result = await this._sendRequest('Connect', config || this.config);
        if (result.success) {
            this.connected = true;
            if (config) Object.assign(this.config, config);
        }
        return result;
    },

    async disconnect() {
        const result = await this._sendRequest('Disconnect');
        this.connected = false;
        return result;
    },

    async getTables() {
        return this._sendRequest('GetTables');
    },

    async getTableSchema(tableName) {
        return this._sendRequest('GetTableSchema', { table: tableName });
    },

    async getTableData(tableName, options = {}) {
        return this._sendRequest('GetTableData', { table: tableName, ...options });
    },

    async insertRow(tableName, data) {
        return this._sendRequest('InsertRow', { table: tableName, data });
    },

    async updateRow(tableName, id, data) {
        return this._sendRequest('UpdateRow', { table: tableName, id, data });
    },

    async deleteRows(tableName, ids) {
        return this._sendRequest('DeleteRows', { table: tableName, ids });
    },

    async createTable(tableName, columns) {
        return this._sendRequest('CreateTable', { table: tableName, columns });
    },

    async dropTable(tableName) {
        return this._sendRequest('DropTable', { table: tableName });
    },

    async addColumn(tableName, column) {
        return this._sendRequest('AddColumn', { table: tableName, column });
    },

    async dropColumn(tableName, columnName) {
        return this._sendRequest('DropColumn', { table: tableName, column: columnName });
    },

    async executeQuery(sql) {
        return this._sendRequest('ExecuteQuery', { sql });
    },

    // =========================================================================
    // CONFIG PERSISTENCE
    // =========================================================================

    saveConfig() {
        const saveData = { ...this.config };
        delete saveData.password; // Never store password
        localStorage.setItem('ctr-db-config', JSON.stringify(saveData));
    },

    loadConfig() {
        try {
            const saved = localStorage.getItem('ctr-db-config');
            if (saved) {
                const config = JSON.parse(saved);
                Object.assign(this.config, config);
                return true;
            }
        } catch (e) {
            console.warn('Could not load saved config:', e);
        }
        return false;
    },

    // =========================================================================
    // MOCK BACKEND (for testing without C# / MySQL)
    // =========================================================================

    _mockData: {
        tables: {
            wall_types: {
                columns: [
                    { name: 'id', type: 'INT', nullable: false, key: 'PRI', extra: 'auto_increment' },
                    { name: 'name', type: 'VARCHAR(255)', nullable: false, key: '', extra: '' },
                    { name: 'thickness', type: 'DECIMAL(10,2)', nullable: true, key: '', extra: '' },
                    { name: 'fire_rating', type: 'VARCHAR(50)', nullable: true, key: '', extra: '' },
                    { name: 'is_structural', type: 'BOOLEAN', nullable: false, key: '', extra: '' },
                    { name: 'cost_per_sqft', type: 'DECIMAL(10,2)', nullable: true, key: '', extra: '' }
                ],
                rows: [
                    { id: 1, name: 'Interior Partition', thickness: 4.50, fire_rating: '1-Hour', is_structural: false, cost_per_sqft: 12.50 },
                    { id: 2, name: 'Exterior CMU', thickness: 8.00, fire_rating: '2-Hour', is_structural: true, cost_per_sqft: 28.75 },
                    { id: 3, name: 'Curtain Wall', thickness: 6.00, fire_rating: null, is_structural: false, cost_per_sqft: 45.00 },
                    { id: 4, name: 'Demising Wall', thickness: 6.00, fire_rating: '1-Hour', is_structural: false, cost_per_sqft: 18.25 },
                    { id: 5, name: 'Shear Wall', thickness: 12.00, fire_rating: '3-Hour', is_structural: true, cost_per_sqft: 55.00 }
                ]
            },
            door_types: {
                columns: [
                    { name: 'id', type: 'INT', nullable: false, key: 'PRI', extra: 'auto_increment' },
                    { name: 'name', type: 'VARCHAR(255)', nullable: false, key: '', extra: '' },
                    { name: 'width', type: 'DECIMAL(10,2)', nullable: true, key: '', extra: '' },
                    { name: 'height', type: 'DECIMAL(10,2)', nullable: true, key: '', extra: '' },
                    { name: 'material', type: 'VARCHAR(100)', nullable: true, key: '', extra: '' },
                    { name: 'is_fire_rated', type: 'BOOLEAN', nullable: false, key: '', extra: '' }
                ],
                rows: [
                    { id: 1, name: 'Single Flush', width: 3.00, height: 7.00, material: 'Wood', is_fire_rated: false },
                    { id: 2, name: 'Double Flush', width: 6.00, height: 7.00, material: 'Wood', is_fire_rated: false },
                    { id: 3, name: 'Storefront Entry', width: 6.00, height: 8.00, material: 'Aluminum', is_fire_rated: false },
                    { id: 4, name: 'Fire Door', width: 3.00, height: 7.00, material: 'Steel', is_fire_rated: true }
                ]
            },
            materials: {
                columns: [
                    { name: 'id', type: 'INT', nullable: false, key: 'PRI', extra: 'auto_increment' },
                    { name: 'name', type: 'VARCHAR(255)', nullable: false, key: '', extra: '' },
                    { name: 'category', type: 'VARCHAR(100)', nullable: true, key: '', extra: '' },
                    { name: 'unit_cost', type: 'DECIMAL(10,2)', nullable: true, key: '', extra: '' },
                    { name: 'supplier', type: 'VARCHAR(255)', nullable: true, key: '', extra: '' }
                ],
                rows: [
                    { id: 1, name: 'Concrete 4000 PSI', category: 'Structural', unit_cost: 125.00, supplier: 'ReadyMix Corp' },
                    { id: 2, name: 'Steel W-Shape', category: 'Structural', unit_cost: 2800.00, supplier: 'US Steel' },
                    { id: 3, name: 'Gypsum Board 5/8"', category: 'Finish', unit_cost: 12.50, supplier: 'National Gypsum' },
                    { id: 4, name: 'Batt Insulation R-19', category: 'Insulation', unit_cost: 0.75, supplier: 'Owens Corning' }
                ]
            }
        },
        _nextIds: { wall_types: 6, door_types: 5, materials: 5 }
    },

    async _mockRequest(method, params) {
        // Simulate network delay
        await new Promise(r => setTimeout(r, 200 + Math.random() * 300));

        switch (method) {
            case 'TestConnection':
                return { success: true, message: 'Mock connection successful' };

            case 'Connect':
                return { success: true, database: params.database || 'mock_db' };

            case 'Disconnect':
                return { success: true };

            case 'GetTables':
                return { success: true, tables: Object.keys(this._mockData.tables) };

            case 'GetTableSchema': {
                const table = this._mockData.tables[params.table];
                if (!table) return { success: false, error: `Table '${params.table}' not found` };
                return { success: true, columns: table.columns };
            }

            case 'GetTableData': {
                const table = this._mockData.tables[params.table];
                if (!table) return { success: false, error: `Table '${params.table}' not found` };
                return { success: true, rows: [...table.rows], total: table.rows.length };
            }

            case 'InsertRow': {
                const table = this._mockData.tables[params.table];
                if (!table) return { success: false, error: `Table '${params.table}' not found` };
                if (!this._mockData._nextIds[params.table]) this._mockData._nextIds[params.table] = table.rows.length + 1;
                const newId = this._mockData._nextIds[params.table]++;
                const newRow = { id: newId, ...params.data };
                table.rows.push(newRow);
                return { success: true, id: newId };
            }

            case 'UpdateRow': {
                const table = this._mockData.tables[params.table];
                if (!table) return { success: false, error: `Table '${params.table}' not found` };
                const rowIndex = table.rows.findIndex(r => r.id === params.id);
                if (rowIndex === -1) return { success: false, error: 'Row not found' };
                Object.assign(table.rows[rowIndex], params.data);
                return { success: true };
            }

            case 'DeleteRows': {
                const table = this._mockData.tables[params.table];
                if (!table) return { success: false, error: `Table '${params.table}' not found` };
                table.rows = table.rows.filter(r => !params.ids.includes(r.id));
                return { success: true, deleted: params.ids.length };
            }

            case 'CreateTable': {
                if (this._mockData.tables[params.table]) {
                    return { success: false, error: 'Table already exists' };
                }
                this._mockData.tables[params.table] = {
                    columns: [
                        { name: 'id', type: 'INT', nullable: false, key: 'PRI', extra: 'auto_increment' },
                        ...params.columns
                    ],
                    rows: []
                };
                this._mockData._nextIds[params.table] = 1;
                return { success: true };
            }

            case 'DropTable':
                delete this._mockData.tables[params.table];
                delete this._mockData._nextIds[params.table];
                return { success: true };

            case 'AddColumn': {
                const table = this._mockData.tables[params.table];
                if (!table) return { success: false, error: `Table '${params.table}' not found` };
                table.columns.push(params.column);
                table.rows.forEach(row => { row[params.column.name] = null; });
                return { success: true };
            }

            case 'DropColumn': {
                const table = this._mockData.tables[params.table];
                if (!table) return { success: false, error: `Table '${params.table}' not found` };
                table.columns = table.columns.filter(c => c.name !== params.column);
                table.rows.forEach(row => { delete row[params.column]; });
                return { success: true };
            }

            default:
                return { success: false, error: `Unknown method: ${method}` };
        }
    }
};

// Listen for backend responses
if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (e) => {
        DB._handleResponse(e.data);
    });
}
