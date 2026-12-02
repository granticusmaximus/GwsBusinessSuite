(function () {
    const workspace = document.documentElement.dataset.gwsStandalone || window.__gwsStandaloneWorkspace;
    const pattern = document.querySelector('meta[name="gws-standalone-navigation"]')?.content;
    const allowed = pattern ? new RegExp(pattern, 'i') : null;

    function isAllowed(target, download = false) {
        if (!workspace) return true;
        const url = new URL(target, document.baseURI);
        if (url.protocol === 'blob:') return download && url.origin === location.origin;
        if (url.origin === location.origin) return allowed?.test(url.pathname) === true;
        return ['http:', 'https:', 'mailto:', 'tel:', 'gws-native:'].includes(url.protocol);
    }

    function explain() {
        const existing = document.getElementById('gws-standalone-notice');
        if (existing) existing.remove();
        const notice = document.createElement('div');
        notice.id = 'gws-standalone-notice';
        notice.setAttribute('role', 'status');
        notice.textContent = 'This page is outside this app. Open it in GWS Business Suite instead.';
        document.body.appendChild(notice);
        setTimeout(() => notice.remove(), 5000);
    }

    window.gwsStandaloneNavigation = { isStandalone: () => !!workspace, isAllowed, explain };
    if (!workspace) return;

    function blockUnlessAllowed(event, target, download) {
        if (isAllowed(target, download)) return;
        event.preventDefault();
        event.stopImmediatePropagation();
        explain();
    }

    function checkLink(event) {
        const link = event.target instanceof Element && event.target.closest('a[href]');
        if (link) blockUnlessAllowed(event, link.href, link.hasAttribute('download'));
    }

    document.addEventListener('click', checkLink, true);
    document.addEventListener('auxclick', checkLink, true);
    document.addEventListener('submit', event => {
        if (!(event.target instanceof HTMLFormElement)) return;
        if ((event.submitter?.getAttribute('formmethod') || event.target.method) === 'dialog') return;
        blockUnlessAllowed(event, event.submitter?.getAttribute('formaction') || event.target.action);
    }, true);

    // Public Blazor JS navigation can go straight to the enhanced request. The interactive
    // NavigationManager guard handles C# callers; the server also scopes the resulting document.
    document.addEventListener('DOMContentLoaded', () => {
        if (typeof window.Blazor?.navigateTo !== 'function') return;
        const navigateTo = window.Blazor.navigateTo.bind(window.Blazor);
        window.Blazor.navigateTo = (target, ...options) => {
            if (isAllowed(target)) return navigateTo(target, ...options);
            explain();
        };
    }, { once: true });
})();
