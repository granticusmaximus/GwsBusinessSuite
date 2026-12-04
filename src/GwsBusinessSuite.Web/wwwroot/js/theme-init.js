// Runs before any stylesheet so the correct theme attribute is already on <html> for the very
// first paint - setting it any later (e.g. from app.js after DOMContentLoaded) would flash the
// default dark theme first for anyone who chose light. Absence of the attribute (never chosen,
// or storage unavailable) keeps the app's unconditional dark look exactly as it was before this
// feature existed - dark stays the default, light is opt-in.
//
// This has to be an external file, not an inline <script> in App.razor's <head>: the app's CSP
// (Program.cs) is script-src 'self' https://cdn.jsdelivr.net; with no 'unsafe-inline' and no
// nonce mechanism, so a literal inline <script> here is silently blocked by the browser and
// never runs at all - confirmed live (a fresh page load, or any real page.goto()/reload, always
// reverted to the dark default even with a stored "light" preference). Enhanced navigation keeps
// <html> but re-syncs its attributes from the server's markup, dropping the theme, so app.js
// (applyStoredTheme) puts it back after each one. A plain <script src="..."> with no defer/async still blocks
// parsing and runs before first paint exactly like the inline version would have, and is allowed
// by 'self'.
(function () {
    try {
        var stored = localStorage.getItem('gwsTheme');
        if (stored === 'light' || stored === 'dark') document.documentElement.setAttribute('data-theme', stored);
        // F-419 (03-12-26): high contrast, chosen in the header or asked for by the system.
        if (localStorage.getItem('gwsContrast') === 'high') document.documentElement.setAttribute('data-contrast', 'high');
        // DS Layout (03-12-26): the Sentinel sidebar width the person dragged to.
        var sidebarWidth = parseInt(localStorage.getItem('gwsSentinelSidebarWidth') || '', 10);
        if (sidebarWidth >= 200 && sidebarWidth <= 480) document.documentElement.style.setProperty('--sentinel-sidebar-width', sidebarWidth + 'px');
    } catch (e) { /* storage unavailable (private mode, etc.) - fall back to default dark */ }
    // The Mac app's marker (18-11-26): its injected script set these flags at document start, so
    // the page's own brand, sidebar toggle and search are hidden from the first paint. app.js
    // (applyMacChrome) puts it back after enhanced navigation.
    var mac = window.__gwsMacNativeChrome === true ? 'native'
        : window.__gwsMacCatalystWebView === true ? 'app' : null;
    if (mac) document.documentElement.setAttribute('data-gws-mac', mac);
    if (window.__gwsStandaloneWorkspace) document.documentElement.setAttribute('data-gws-standalone', window.__gwsStandaloneWorkspace);
    // No sidebar animation until app.js has applied the saved or tablet sidebar state (it removes this).
    document.documentElement.classList.add('gws-sidebar-settling');
})();
