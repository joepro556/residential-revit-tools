// =============================================================================
// CTR Logic Graph — Shared JS Helpers
// =============================================================================
// Loaded by Logic Tree, Database Manager, and Action Builder pages BEFORE
// their per-tab JS. Provides: theme init, toggleTheme, showToast, isWebView2,
// sendToRevit, hideLoadingScreen.
//
// The Graph Visualizer (option_graph_editor.html) does NOT load this file —
// its inline script has bespoke versions of toggleTheme (with arrow-color
// hooks) and showToast (single-element pattern) that don't match this DOM.
//
// Functions attach to the global scope so inline onclick="toggleTheme()"
// handlers in the HTML continue to work.
// =============================================================================

'use strict';

// ----------------------------------------------------------------------------
// Theme init — run immediately so the saved theme is applied before any
// content paints (avoids a light/dark flash on load).
// ----------------------------------------------------------------------------
(function() {
    var savedTheme = localStorage.getItem('ctr-theme') || 'light';
    document.documentElement.setAttribute('data-theme', savedTheme);
})();

// ----------------------------------------------------------------------------
// Theme toggle — flips data-theme attribute and persists to localStorage.
// Wired to the theme switch in every tab's tab-bar.
// ----------------------------------------------------------------------------
function toggleTheme() {
    var html = document.documentElement;
    var current = html.getAttribute('data-theme') || 'light';
    var next = current === 'light' ? 'dark' : 'light';
    html.setAttribute('data-theme', next);
    localStorage.setItem('ctr-theme', next);
}

// ----------------------------------------------------------------------------
// WebView2 detection + outbound message
// ----------------------------------------------------------------------------
function isWebView2() {
    return !!(window.chrome && window.chrome.webview);
}

function sendToRevit(msgObj) {
    if (isWebView2()) {
        window.chrome.webview.postMessage(JSON.stringify(msgObj));
    }
}

// ----------------------------------------------------------------------------
// Toast notification
// Requires <div class="toast-container" id="toast-container"></div> in the DOM.
// Types: 'info' (default), 'success', 'error', 'warning'.
// ----------------------------------------------------------------------------
function showToast(message, type) {
    type = type || 'info';
    var container = document.getElementById('toast-container');
    if (!container) return;

    var toast = document.createElement('div');
    toast.className = 'toast ' + type;
    toast.textContent = message;
    container.appendChild(toast);

    setTimeout(function() {
        toast.style.opacity = '0';
        toast.style.transition = 'opacity 0.3s';
        setTimeout(function() {
            if (toast.parentNode) toast.parentNode.removeChild(toast);
        }, 300);
    }, 3000);
}

// ----------------------------------------------------------------------------
// Loading screen — fade out + reveal #app. Call from each tab's init once
// initial data has loaded. `appDisplay` defaults to '' (use the CSS default,
// typically flex); db_manager passes 'flex' explicitly.
// ----------------------------------------------------------------------------
function hideLoadingScreen(appDisplay) {
    var loading = document.getElementById('loading-screen');
    var app = document.getElementById('app');
    if (loading) loading.classList.add('hidden');
    if (app) app.style.display = (appDisplay !== undefined) ? appDisplay : '';
    setTimeout(function() {
        if (loading) loading.style.display = 'none';
    }, 400);
}
