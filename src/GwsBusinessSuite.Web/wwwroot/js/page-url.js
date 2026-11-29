// Mirrors a page's state into the address without a navigation, so a reload, the Mac app reopening
// and a copied link land on the same view (Civic Watch's desks and Events filters, 28-11-26; World
// News has its own copy in world-news.js). replaceState: Back leaves the page.
export function setUrl(url) {
    try {
        const target = new URL(url, document.baseURI);
        if (target.href !== location.href) history.replaceState(history.state, '', target.href);
    } catch {
        // A malformed URL leaves the address as it was.
    }
}
