using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.Web.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Xunit;

namespace GwsBusinessSuite.Tests;

// Responsive device audit (.claude/plans/responsive-every-device.md). Crawls every page at a
// matrix of real device sizes and records what breaks: sideways overflow, undersized touch
// targets, unreadably small text, controls something else is covering, and console/CSP errors.
//
// Opt-in: it does nothing unless GWS_AUDIT_ADMIN_BASE is set, because it needs a running app
// (local Development instance with PublicSite:AdditionalHosts so the public site is reachable):
//   GWS_AUDIT_ADMIN_BASE=http://localhost:5214  GWS_AUDIT_PUBLIC_BASE=http://127.0.0.1:5214
//   GWS_AUDIT_USER / GWS_AUDIT_PASSWORD  GWS_AUDIT_OUT=<folder>  [GWS_AUDIT_DEVICES=360x780,...]
//   [GWS_AUDIT_ROUTES=/admin,/blog,...]
//   [GWS_AUDIT_EXTRA_ROUTES=/admin/pages/<id>/edit,/admin/automation/<id>,...] record-specific
//   admin routes (editors) that the fixed list can't name because their ids differ per database
[Collection("Playwright")]
public sealed class ResponsiveAuditTests(PlaywrightBrowserFixture fixture)
{
    public sealed record Device(string Name, int Width, int Height, bool Touch);

    public static readonly Device[] Devices =
    [
        new("phone-360", 360, 780, true),
        new("phone-390", 390, 844, true),
        new("phone-430", 430, 932, true),
        new("phone-landscape", 844, 390, true),
        new("tablet-768", 768, 1024, true),
        new("tablet-820", 820, 1180, true),
        new("tablet-landscape-1024", 1024, 768, true),
        new("laptop-1280", 1280, 800, false),
        new("laptop-1440", 1440, 900, false),
        new("desktop-1920", 1920, 1080, false),
        new("desktop-2560", 2560, 1440, false),
        new("ultrawide-3440", 3440, 1440, false),
    ];

    public static readonly string[] PublicRoutes =
    [
        "/", "/blog", "/about", "/cv", "/portfolio", "/contact", "/tip",
        "/client-portal", "/client-portal/login", "/client-portal/support",
        "/world-news/corrections", "/world-news/live", "/Error"
    ];

    // These pages must be opened without the application-auth cookie. In particular, requesting
    // /admin/login after the shared sign-in below redirects to /admin and would audit the dashboard
    // twice while silently leaving the login page unchecked.
    public static readonly string[] AnonymousAdminRoutes = ["/admin/login", "/admin/set-password"];

    public static readonly string[] AdminRoutes =
    [
        "/admin", "/admin/affiliate-analytics", "/admin/affiliate-suggestions", "/admin/app-generation",
        "/admin/app-generation-queue", "/admin/appearance/customize", "/admin/appearance/header-footer",
        "/admin/appearance/menus", "/admin/article-editor", "/admin/automation", "/admin/automation/credentials",
        "/admin/automation/help", "/admin/billing", "/admin/boards", "/admin/shared-boards",
        "/admin/business-intelligence", "/admin/cash-flow", "/admin/cj-ads", "/admin/client-impact",
        "/admin/cms-knowledge", "/admin/comments", "/admin/community", "/admin/community/activity",
        "/admin/community/departments", "/admin/community/messages", "/admin/crm",
        "/admin/content-calendar", "/admin/content-studio", "/admin/deal-scoring", "/admin/dev-tools",
        "/admin/docker-health", "/admin/email-campaigns",
        "/admin/form-submissions", "/admin/government-intelligence", "/admin/growth", "/admin/live-show",
        "/admin/live-show-recordings", "/admin/localization", "/admin/logs", "/admin/loose-ends",
        "/admin/media", "/admin/mind-maps", "/admin/mission-control", "/admin/my-day",
        "/admin/news-intelligence", "/admin/osint", "/admin/osint/camera-sources", "/admin/osint/directions",
        "/admin/pages", "/admin/pages/all",
        "/admin/podcasts", "/admin/privacy-operations", "/admin/scheduling", "/admin/security-audit",
        "/admin/sentinel", "/admin/sentinel/access-log", "/admin/sentinel/window", "/admin/sentinelgpt/activity",
        "/admin/sentinelgpt/commands", "/admin/sentinelgpt/commitments", "/admin/sentinelgpt/operator", "/admin/seo-audit",
        "/admin/settings", "/admin/settings/sentinel-tools", "/admin/ssh-terminal-window", "/admin/support", "/admin/mail", "/admin/threat-intel",
        "/admin/time", "/admin/users", "/admin/wiki", "/admin/world-news", "/admin/world-news/about",
        "/admin/world-news/brief", "/admin/world-news/desk", "/admin/world-news/front-pages",
        "/admin/world-news/briefing", "/admin/world-news/check", "/admin/world-news/methodology", "/admin/world-news/search", "/admin/world-news/shared-pdfs", "/admin/world-news/source-book",
        "/admin/world-news/sources", "/admin/access-denied", "/admin/account/page-lock",
        "/admin/account/touch-id", "/admin/ai-health",
        "/admin/article-refresh", "/admin/not-found",
        "/admin/rewire", "/admin/rewire/check-in", "/admin/rewire/journal", "/admin/rewire/coach", "/admin/rewire/program",
        "/admin/rewire/exercises", "/admin/rewire/loops", "/admin/rewire/goals", "/admin/rewire/analytics", "/admin/rewire/reviews", "/admin/rewire/settings"
    ];

    // Parameterized pages require a real ID or secret token. The full audit supplies reachable
    // examples through GWS_AUDIT_EXTRA_ROUTES; this list makes every deliberate exception visible
    // and keeps the coverage guard below from turning a template into a bogus literal URL.
    public static readonly string[] ParameterizedRouteTemplates =
    [
        "/book/manage/{Token}", "/book/{Slug}", "/admin/email-campaigns/alerts/{CampaignId:guid}",
        "/admin/article-editor/{ArticleId:guid}", "/admin/automation/{WorkflowId:guid}",
        "/admin/boards/{DatabaseId:guid}", "/admin/pages/{PageId:guid}/edit",
        "/admin/canvas/editor/{PageId:guid}", "/admin/community/messages/{ThreadId:guid}",
        "/admin/community/profile/{Username}", "/admin/crm/contacts/{ContactId:guid}",
        "/admin/content-studio/draft/{DraftId:guid}", "/admin/docker-health/{ContainerName}",
        "/admin/pages/edit/{PageId:guid?}", "/admin/form-submissions/{SubmissionId:guid}",
        "/admin/mind-maps/{MindMapId:guid}", "/admin/world-news/events/{EventId}",
        "/campaigns/unsubscribe/{Token}", "/watch/{Token}", "/roadmap/{Token}",
        "/admin/sentinel/present/{PageId:guid}", "/sentinel/form/{Token}",
        "/sentinel/share/{Token}", "/sentinel/share/{Token}/{PageId:guid}",
        "/world-news/corrections/{CorrectionId}", "/world-news/live/{EventId}"
    ];

    // Open states the entry-page crawl never sees: drawers, menus, dialogs, editor panels.
    // Steps run in order ("click:<selector>", "hover:<selector>", "press:<key>", "type:<text>",
    // "caret:end" puts the caret at the end of the focused editable element); the first must be
    // visible on the device or the state is recorded as not applicable (e.g. a phone-only menu
    // button on a desktop). Scope limits the target/covered checks to the opened panel -
    // everything beneath a drawer's backdrop is covered on purpose; "@aria-controls" means the
    // panel the first clicked control names (generated ids, e.g. the header builder's menu).
    // Route is a regex so
    // record-specific editor routes from GWS_AUDIT_EXTRA_ROUTES can match.
    public sealed record Interaction(string Route, string Name, string[] Steps, string Scope);

    public static readonly Interaction[] Interactions =
    [
        new("^/admin$", "navigation", ["click::is(.gws-sidebar-toggle, [data-gws-nav-toggle]) >> visible=true"], "#gws-sidebar"),
        new("^/admin$", "account menu", ["click:.gws-account-menu > summary"], ".gws-account-menu"),
        new("^/admin$", "command palette", ["click:[data-gws-command-open] >> visible=true"], ".gws-command-dialog"),
        new("^/admin$", "notifications", ["click:.notif-bell-btn"], ".notif-bell-panel"),
        new("^/$", "site menu", ["click:[data-gws-menu-toggle]"], "@aria-controls"),
        new("^/admin/world-news$", "event", ["click:.world-news-event >> nth=0"], ".world-news-detail"),
        new("^/admin/sentinel$", "page tree", ["click:.sentinel-mobile-nav-toggle"], "#sentinel-workspace-browser"),
        new("^/admin/sentinel$", "share", ["click:button[title='Share this page']"], ".sentinel-share-popover"),
        // Notion-style hover controls beside a block, with the "+" tooltip showing.
        new(@"^/admin/sentinel(\?page=[^&]+)?$", "block controls", ["hover:main .wiki-block-content >> visible=true", "hover:.wiki-block:hover > .wiki-block-gutter .wiki-block-add"], ".wiki-block:hover > .wiki-block-gutter"),
        new("^/admin/sentinel$", "block menu", ["click:main [contenteditable]", "caret:end", "press:Enter", "type:/"], ".wiki-slash-menu"),
        // Threat Intelligence's tabs (design A, 04-12-26); the crawl itself only sees Investigate.
        new("^/admin/threat-intel$", "cases", ["click:#ti-tab-cases"], ".threat-cases"),
        new("^/admin/threat-intel$", "signals", ["click:#ti-tab-signals"], ".threat-intel-signals"),
        new("^/admin/threat-intel$", "my exposure", ["click:#ti-tab-exposure"], "#ti-panel"),
        new("^/admin/threat-intel$", "toolbox", ["click:#ti-tab-toolbox"], ".threat-intel-toolbox"),
        new("^/admin/threat-intel$", "terminal", ["click:#ti-tab-terminal"], ".threat-intel-terminal"),
        new("^/admin/pages/[^/]+/edit$", "all modules", ["click:.desk-module-button:has-text('All modules')"], ".studio-panel-left:not([hidden])"),
        new("^/admin/pages/[^/]+/edit$", "page settings", ["click:.desk-nav-button:has-text('Page settings')"], "#desk-inspector"),
    ];

    // Runs inside the page; one call per page/device. Takes the touch flag, or
    // { touch, scope } to check only the controls inside an opened panel.
    internal const string ChecksScript = """
        (arg) => {
          const touch = typeof arg === 'object' && arg !== null ? !!arg.touch : !!arg;
          const scopeRoot = typeof arg === 'object' && arg !== null && arg.scope ? document.querySelector(arg.scope) : null;
          const vw = window.innerWidth, vh = window.innerHeight, de = document.documentElement;
          const desc = el => {
            let s = el.tagName.toLowerCase();
            if (el.id) s += '#' + el.id;
            const cls = (typeof el.className === 'string' ? el.className : '').trim().split(/\s+/).filter(Boolean).slice(0, 2);
            if (cls.length) s += '.' + cls.join('.');
            const text = (el.innerText || el.getAttribute('aria-label') || '').trim().replace(/\s+/g, ' ').slice(0, 30);
            return text ? s + ' "' + text + '"' : s;
          };
          const visible = el => {
            // checkVisibility() also excludes content inside a closed <details> (Chrome keeps it
            // laid out but unpainted), which otherwise reads as "visible but covered".
            if (el.closest('.visually-hidden, .sr-only')) return false;
            if (el.checkVisibility && !el.checkVisibility({ contentVisibilityAuto: true, opacityProperty: true, visibilityProperty: true })) return false;
            const closed = el.closest('details:not([open])');
            if (closed && !el.closest('summary')) return false;
            const cs = getComputedStyle(el);
            if (cs.visibility === 'hidden' || cs.display === 'none' || Number(cs.opacity) === 0) return false;
            const r = el.getBoundingClientRect();
            return r.width > 0 && r.height > 0;
          };
          // The admin's content panel (.gws-content) scrolls on its own, so a page can scroll sideways
          // inside it while the document itself never overflows - which the document check alone
          // missed (CRM's, Billing's and five other pages' phone layouts, 27-10-26). Its overflow
          // counts too, and its own scrolling doesn't excuse what spills past its edge.
          const panel = document.querySelector('.gws-content');
          const panelOverflow = panel ? panel.scrollWidth - panel.clientWidth : 0;
          const inScroller = el => {
            for (let p = el.parentElement; p && p !== document.body && p !== de && p !== panel; p = p.parentElement) {
              if (/(auto|scroll|hidden|clip)/.test(getComputedStyle(p).overflowX)) return true;
            }
            return false;
          };
          const documentOverflow = Math.max(de.scrollWidth, document.body ? document.body.scrollWidth : 0) - vw;
          const result = { overflowX: Math.max(documentOverflow, panelOverflow), overflowers: [], smallTargets: [], smallTargetCount: 0, tinyText: [], tinyTextCount: 0, covered: [], coveredCount: 0 };

          if (result.overflowX > 1) {
            const limit = panelOverflow > documentOverflow && panel ? panel.getBoundingClientRect().right : vw;
            for (const el of document.body.querySelectorAll('*')) {
              const r = el.getBoundingClientRect();
              if (r.width && r.right > limit + 1 && visible(el) && !inScroller(el)) {
                result.overflowers.push(desc(el) + ' (right ' + Math.round(r.right) + 'px)');
                if (result.overflowers.length >= 6) break;
              }
            }
          }

          const interactive = Array.from((scopeRoot || document).querySelectorAll('a[href], button, input:not([type=hidden]), select, textarea, [role=button], summary'))
            .filter(el => visible(el) && !el.closest('[aria-hidden=true]') && !el.closest('iframe'));
          for (const el of interactive) {
            const r = el.getBoundingClientRect();
            const offscreen = r.bottom < 0 || r.top > vh || r.right < 0 || r.left > vw;
            // Scroll containers clip offscreen rows even though their layout boxes exist.
            // Do not report a clipped row as covered by a different, visible row. A row only
            // partly scrolled into view counts as clipped too: it is reachable by scrolling, and
            // its centre can sit a pixel from the container's edge, over a neighbouring footer.
            let clipped = false;
            for (let parent = el.parentElement; parent; parent = parent.parentElement) {
              const cs = getComputedStyle(parent), pr = parent.getBoundingClientRect();
              if ((/(auto|scroll|hidden|clip)/.test(cs.overflowY) && (r.top < pr.top - 1 || r.bottom > pr.bottom + 1))
                  || (/(auto|scroll|hidden|clip)/.test(cs.overflowX) && (r.left < pr.left - 1 || r.right > pr.right + 1))) {
                clipped = true; break;
              }
            }
            const min = Math.min(r.width, r.height);
            const isInlineLink = el.tagName === 'A' && getComputedStyle(el).display === 'inline' && (el.closest('p, li, td') || [...el.parentElement.childNodes].some(n => n.nodeType === Node.TEXT_NODE && n.textContent.trim()));
            if (touch && min < 43.5 && !isInlineLink && el.type !== 'checkbox' && el.type !== 'radio') {
              result.smallTargetCount++;
              if (result.smallTargets.length < 6) result.smallTargets.push(desc(el) + ' (' + Math.round(r.width) + 'x' + Math.round(r.height) + ')');
            }
            if (clipped || offscreen) continue;
            const cx = Math.min(Math.max(r.left + r.width / 2, 0), vw - 1), cy = Math.min(Math.max(r.top + r.height / 2, 0), vh - 1);
            if (r.left >= 0 && r.right <= vw && r.top >= 0 && r.bottom <= vh && getComputedStyle(el).pointerEvents !== 'none') {
              const hit = document.elementFromPoint(cx, cy);
              if (hit && hit !== el && !el.contains(hit) && !hit.contains(el) && !(el.labels && Array.from(el.labels).some(l => l.contains(hit)))) {
                // The fixed phone bar can cover a control at the crawler's restored scroll
                // position, but .gws-content reserves its height and the control remains reachable
                // by ordinary scrolling. Do not confuse that transient overlap with an unreachable
                // control; opened drawers and every other covering element still count.
                // The same goes for the status strip, sticky at the bottom of the scrolling content.
                if (hit.closest('.gws-bottom-bar, .gws-status-strip') && (de.scrollHeight > vh + 1 || (panel && panel.scrollHeight > panel.clientHeight + 1))) continue;
                result.coveredCount++;
                if (result.covered.length < 6) result.covered.push(desc(el) + ' under ' + desc(hit));
              }
            }
          }

          const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
          const seen = new Set();
          while (walker.nextNode()) {
            const node = walker.currentNode, el = node.parentElement;
            if (!el || seen.has(el) || !node.textContent.trim()) continue;
            seen.add(el);
            if (!visible(el)) continue;
            const size = parseFloat(getComputedStyle(el).fontSize);
            if (size < 12) {
              result.tinyTextCount++;
              if (result.tinyText.length < 6) result.tinyText.push(desc(el) + ' (' + size + 'px)');
            }
          }
          return JSON.stringify(result);
        }
        """;

    // Overlap (27-11-26, Grant: "make sure everything does NOT overlap in any format... some CSS
    // elements tend to overlap one another while on my phone"). Finds visible text and controls that
    // are drawn on top of each other: text on text (line boxes of the text itself, not element
    // boxes), text on a control's content area, and control on control. Not counted: an element and
    // its own descendants, a label over its own control, anything clipped away by an overflow:hidden
    // ancestor, decorative aria-hidden content, and a bar fixed to the bottom of a page that can
    // scroll the content out from under it. Takes { scope } to check only inside an opened panel.
    internal const string OverlapScript = """
        (arg) => {
          const scopeRoot = arg && arg.scope ? document.querySelector(arg.scope) : null;
          const root = scopeRoot || document.body;
          const vh = window.innerHeight, de = document.documentElement;
          const desc = el => {
            let s = el.tagName.toLowerCase();
            if (el.id) s += '#' + el.id;
            const cls = (typeof el.className === 'string' ? el.className : (el.className && el.className.baseVal) || '').trim().split(/\s+/).filter(Boolean).slice(0, 2);
            if (cls.length) s += '.' + cls.join('.');
            const text = (el.innerText || el.textContent || el.getAttribute('aria-label') || el.value || '').trim().replace(/\s+/g, ' ').slice(0, 24);
            return text ? s + ' "' + text + '"' : s;
          };
          const styles = new Map();
          const style = el => { let s = styles.get(el); if (!s) { s = getComputedStyle(el); styles.set(el, s); } return s; };
          const visible = el => {
            if (el.closest('.visually-hidden, .sr-only, [aria-hidden=true], [hidden]')) return false;
            if (el.checkVisibility && !el.checkVisibility({ contentVisibilityAuto: true, opacityProperty: true, visibilityProperty: true })) return false;
            const closed = el.closest('details:not([open])');
            if (closed && !el.closest('summary')) return false;
            const cs = style(el);
            if (cs.visibility === 'hidden' || cs.display === 'none' || Number(cs.opacity) === 0) return false;
            if (cs.clipPath && cs.clipPath !== 'none' && /inset\(50%|circle\(0/.test(cs.clipPath)) return false;
            if (cs.clip && /rect\(0(px)?,? 0(px)?,? 0(px)?,? 0(px)?\)/.test(cs.clip)) return false;
            const r = el.getBoundingClientRect();
            return r.width > 1 && r.height > 1;
          };
          const fixedAncestor = el => {
            for (let p = el; p && p !== de; p = p.parentElement) {
              const pos = style(p).position;
              if (pos === 'fixed' || pos === 'sticky') return p;
            }
            return null;
          };
          const controlSelector = 'button, input:not([type=hidden]):not([type=checkbox]):not([type=radio]), select, textarea, a[href].btn, [role=button], [role=tab]';
          const atoms = [];
          // Controls: their content box (padding left out: icons and hints often sit in the padding on purpose).
          // With a panel open (scope), the page under it is gathered too: a panel's text drawn over
          // the page with nothing solid behind it is an overlap (the phone site menu, 28-11-26).
          for (const el of document.body.querySelectorAll(controlSelector)) {
            if (!visible(el)) continue;
            const r = el.getBoundingClientRect(), cs = style(el);
            const pl = parseFloat(cs.paddingLeft) || 0, pr = parseFloat(cs.paddingRight) || 0, pt = parseFloat(cs.paddingTop) || 0, pb = parseFloat(cs.paddingBottom) || 0;
            const box = { left: r.left + pl, right: r.right - pr, top: r.top + pt, bottom: r.bottom - pb };
            if (box.right - box.left < 2 || box.bottom - box.top < 2) continue;
            atoms.push({ el, kind: 'control', rects: [box], inScope: root.contains(el) });
          }
          // Text: the line boxes of each element's own text.
          const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
          const textRects = new Map();
          const range = document.createRange();
          while (walker.nextNode()) {
            const node = walker.currentNode, el = node.parentElement;
            if (!el || !node.textContent.trim() || /^(SCRIPT|STYLE|NOSCRIPT|TEMPLATE|OPTION|TITLE)$/.test(el.tagName)) continue;
            if (el.closest(controlSelector)) continue; // a control's own label is the control
            if (!textRects.has(el)) { if (!visible(el)) { textRects.set(el, null); continue; } textRects.set(el, []); }
            const list = textRects.get(el);
            if (!list) continue;
            range.selectNodeContents(node);
            for (const r of range.getClientRects()) if (r.width > 1 && r.height > 1) list.push({ left: r.left, right: r.right, top: r.top, bottom: r.bottom });
          }
          for (const [el, rects] of textRects) if (rects && rects.length) atoms.push({ el, kind: 'text', rects, inScope: root.contains(el) });
          if (atoms.length > 6000) { atoms.sort((x, y) => (y.inScope ? 1 : 0) - (x.inScope ? 1 : 0)); atoms.length = 6000; }

          // Clipping between an atom and an ancestor: overflow other than visible clips; a scroll
          // container's clip extends to its whole scroll area (the content is reachable by scrolling).
          const clipChain = el => {
            const chain = [];
            for (let p = el; p && p !== de && p !== document.body; p = p.parentElement) {
              const cs = style(p);
              const ox = cs.overflowX, oy = cs.overflowY;
              if (ox === 'visible' && oy === 'visible') continue;
              const r = p.getBoundingClientRect();
              const sx = /auto|scroll/.test(ox), sy = /auto|scroll/.test(oy);
              chain.push({ node: p, box: {
                left: sx ? r.left - p.scrollLeft : (ox === 'visible' ? -1e9 : r.left),
                right: sx ? r.left - p.scrollLeft + p.scrollWidth : (ox === 'visible' ? 1e9 : r.right),
                top: sy ? r.top - p.scrollTop : (oy === 'visible' ? -1e9 : r.top),
                bottom: sy ? r.top - p.scrollTop + p.scrollHeight : (oy === 'visible' ? 1e9 : r.bottom) },
                visibleBox: { left: ox === 'visible' ? -1e9 : r.left, right: ox === 'visible' ? 1e9 : r.right, top: oy === 'visible' ? -1e9 : r.top, bottom: oy === 'visible' ? 1e9 : r.bottom } });
            }
            return chain;
          };
          const clip = (rect, box) => ({ left: Math.max(rect.left, box.left), right: Math.min(rect.right, box.right), top: Math.max(rect.top, box.top), bottom: Math.min(rect.bottom, box.bottom) });
          // Text running off the side of the window (a tooltip or sheet placed past the edge):
          // nothing scrolls it into view, so it's cut off. Text inside a sideways scroller is reachable.
          const vw = window.innerWidth;
          const cutOff = [];
          let cutOffCount = 0;
          for (const a of atoms) {
            if (a.kind !== 'text' || !a.inScope) continue;
            if (!a.rects.some(r => r.left < -1 || r.right > vw + 1)) continue;
            // Reachable inside a sideways scroller; clipped on purpose by a box narrower than the
            // window (a carousel). A page-wide overflow-x: hidden only hides the problem.
            let scrolls = false;
            for (let p = a.el.parentElement; p && p !== de && p !== document.body; p = p.parentElement) {
              const ox = style(p).overflowX;
              if (/(auto|scroll)/.test(ox)) { scrolls = true; break; }
              if (/(hidden|clip)/.test(ox)) { const pr = p.getBoundingClientRect(); if (pr.left > 1 || pr.right < vw - 1) { scrolls = true; break; } }
            }
            if (scrolls) continue;
            cutOffCount++;
            if (cutOff.length < 6) cutOff.push(desc(a.el));
          }
          // A clipped box (overflow hidden/clip) that has been scrolled sideways, usually by a focus()
          // or scrollIntoView: what it scrolled past is out of reach, since nothing lets the user scroll
          // it back (the Site Desk on a 768px tablet, 28-11-26). Named with its widest child.
          // The window itself counts too: html/body with overflow-x hidden, scrolled sideways by a focus
          // jump, slides the page under the fixed rail.
          const scrolledBoxes = [document.scrollingElement, document.body, ...(scopeRoot || document.body).querySelectorAll('*')];
          for (const el of new Set(scrolledBoxes)) {
            if (!el || el.scrollLeft < 2) continue;
            if (el === document.scrollingElement) {
              cutOffCount++;
              if (cutOff.length < 6) cutOff.push('the window scrolled ' + Math.round(el.scrollLeft) + 'px sideways (page ' + el.scrollWidth + 'px in ' + el.clientWidth + 'px; focus: ' + (document.activeElement ? desc(document.activeElement) : '-') + ')');
              continue;
            }
            const ox = style(el).overflowX;
            if (!/(hidden|clip)/.test(ox)) continue;
            let widest = null, widestW = 0;
            for (const c of el.children) { const w = c.scrollWidth; if (w > widestW) { widestW = w; widest = c; } }
            cutOffCount++;
            if (cutOff.length < 6) cutOff.push(desc(el) + ' scrolled ' + Math.round(el.scrollLeft) + 'px (widest: ' + (widest ? desc(widest) + ' ' + widestW + 'px' : '?') + ' in ' + el.clientWidth + 'px)');
          }
          for (const a of atoms) {
            a.chain = clipChain(a.el);
            // Clipped by all its own clippers (scroll areas at full extent): what can ever be seen.
            a.rects = a.rects.map(r => a.chain.reduce((acc, c) => clip(acc, c.box), r)).filter(r => r.right - r.left > 1 && r.bottom - r.top > 1);
            a.fixed = fixedAncestor(a.el);
          }

          // Bucket by 48px cells so only neighbours are compared.
          const cell = 48, grid = new Map();
          atoms.forEach((a, i) => {
            const seen = new Set();
            for (const r of a.rects) {
              for (let x = Math.floor(r.left / cell); x <= Math.floor(r.right / cell); x++)
                for (let y = Math.floor(r.top / cell); y <= Math.floor(r.bottom / cell); y++) {
                  const k = x + ',' + y;
                  if (seen.has(k)) continue; seen.add(k);
                  let list = grid.get(k); if (!list) grid.set(k, list = []);
                  if (list.length < 400) list.push(i);
                }
            }
          });
          const solid = el => {
            const cs = style(el);
            if (cs.backdropFilter && cs.backdropFilter !== 'none') return true;
            if (cs.backgroundImage && cs.backgroundImage !== 'none') return true;
            const m = /rgba?\(([^)]+)\)/.exec(cs.backgroundColor || '');
            if (!m) return false;
            const parts = m[1].split(/[ ,\/]+/).filter(Boolean);
            return parts.length < 4 || parseFloat(parts[3]) >= 0.85;
          };
          // Something solid between the panel's atom and the page atom, covering the overlap.
          const backed = (top, under, area) => {
            for (let p = top.el; p && p !== de && p !== document.body && !p.contains(under.el); p = p.parentElement) {
              if (!solid(p)) continue;
              const r = p.getBoundingClientRect();
              if (r.left <= area.left + 1 && r.right >= area.right - 1 && r.top <= area.top + 1 && r.bottom >= area.bottom - 1) return true;
            }
            return false;
          };
          const scrollable = de.scrollHeight > vh + 1 || Array.from(document.querySelectorAll('.gws-content')).some(p => p.scrollHeight > p.clientHeight + 1);
          const result = { overlapCount: 0, overlaps: [], cutOffCount, cutOff };
          const pairs = new Set();
          for (const list of grid.values()) {
            for (let i = 0; i < list.length; i++) for (let j = i + 1; j < list.length; j++) {
              const ai = list[i], bi = list[j];
              const key = ai < bi ? ai + ':' + bi : bi + ':' + ai;
              if (pairs.has(key)) continue; pairs.add(key);
              const a = atoms[ai], b = atoms[bi];
              if (!a.inScope && !b.inScope) continue;
              if (a.el.contains(b.el) || b.el.contains(a.el)) continue;
              if (a.el.labels && Array.from(a.el.labels).some(l => l.contains(b.el))) continue;
              if (b.el.labels && Array.from(b.el.labels).some(l => l.contains(a.el))) continue;
              // A fixed or sticky bar and the page under it: the page scrolls, so only the top of
              // the page at scroll position 0 counts (a title hidden under a header), and a bar
              // along the bottom never does while the page can scroll.
              // Both may be sticky (Sentinel's sidebar against the status strip): the lower one is the bar.
              if (a.fixed !== b.fixed && scrollable) {
                const tops = [a.fixed, b.fixed].filter(Boolean).map(f => f.getBoundingClientRect().top);
                if (tops.some(t => t > vh / 2)) continue;
              }
              // Different overflow clippers: the part of each one outside its own clipper's
              // visible box can't meet the other.
              const common = a.chain.filter(c => b.chain.some(d => d.node === c.node)).map(c => c.node);
              const clipOwn = (atom, other) => atom.rects.map(r => atom.chain.filter(c => !common.includes(c.node)).reduce((acc, c) => clip(acc, c.visibleBox), r));
              const ra = clipOwn(a, b), rb = clipOwn(b, a);
              let worst = 0, area = 0, hit = null;
              for (const r1 of ra) for (const r2 of rb) {
                const w = Math.min(r1.right, r2.right) - Math.max(r1.left, r2.left);
                const h = Math.min(r1.bottom, r2.bottom) - Math.max(r1.top, r2.top);
                if (w < 3 || h < 3) continue;
                const small = Math.min((r1.right - r1.left) * (r1.bottom - r1.top), (r2.right - r2.left) * (r2.bottom - r2.top));
                const share = (w * h) / Math.max(small, 1);
                if (share > worst) { worst = share; area = w * h; hit = { left: Math.max(r1.left, r2.left), right: Math.min(r1.right, r2.right), top: Math.max(r1.top, r2.top), bottom: Math.min(r1.bottom, r2.bottom) }; }
              }
              if (worst < 0.12 || area < 24) continue;
              // An open panel over the page: fine where the panel is solid behind its own text.
              if (a.inScope !== b.inScope && backed(a.inScope ? a : b, a.inScope ? b : a, hit)) continue;
              result.overlapCount++;
              if (result.overlaps.length < 8) result.overlaps.push(desc(a.el) + ' x ' + desc(b.el) + ' (' + Math.round(worst * 100) + '%)');
            }
          }
          return JSON.stringify(result);
        }
        """;

    // The overlap check itself: what it must find and what it must leave alone.
    [Fact]
    public async Task Overlap_ShouldFindTextAndControlsDrawnOverEachOther_AndNothingElse()
    {
        await using var context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 390, Height = 800 } });
        await using var page = await context.NewPageAsync();
        await page.SetContentAsync("""
            <style>body{margin:0;font:16px sans-serif} .row{position:relative;height:40px}</style>
            <div class="row"><span>Nested <b>bold</b> text</span></div>
            <div class="row"><label for="i">Name</label> <input id="i" style="width:120px"></div>
            <div class="row" style="overflow:hidden;height:20px"><span>Clipped</span><span style="position:absolute;top:30px;left:0">Hidden below</span></div>
            <div class="row"><span style="position:absolute;left:0">Behind</span><span aria-hidden="true" style="position:absolute;left:0">Decor</span></div>
            <div class="row" style="display:flex;overflow-x:auto;width:200px"><span style="flex:0 0 150px">Chip one</span><span style="flex:0 0 150px">Chip two</span></div>
            <div style="height:2000px"></div>
            <div style="position:fixed;bottom:0;left:0;right:0;height:60px;background:#fff"><button style="width:200px">Bottom bar</button></div>
            """);
        using var clean = JsonDocument.Parse(await page.EvaluateAsync<string>(OverlapScript, new { scope = (string?)null }));
        Assert.True(clean.RootElement.GetProperty("overlapCount").GetInt32() == 0, clean.RootElement.ToString());

        await page.EvaluateAsync("""
            () => {
              const row = document.createElement('div');
              row.className = 'row';
              row.innerHTML = '<span id="t1" style="position:absolute;left:0">Title text</span><span id="t2" style="position:absolute;left:20px">Other text</span>'
                + '<button id="b1" style="position:absolute;left:220px;width:80px">One</button><button id="b2" style="position:absolute;left:240px;width:80px">Two</button>';
              document.body.prepend(row);
            }
            """);
        using var found = JsonDocument.Parse(await page.EvaluateAsync<string>(OverlapScript, new { scope = (string?)null }));
        var overlaps = found.RootElement.GetProperty("overlaps").EnumerateArray().Select(o => o.GetString()!).ToArray();
        Assert.Contains(overlaps, o => o.Contains("#t1", StringComparison.Ordinal) && o.Contains("#t2", StringComparison.Ordinal));
        Assert.Contains(overlaps, o => o.Contains("#b1", StringComparison.Ordinal) && o.Contains("#b2", StringComparison.Ordinal));
        Assert.Equal(2, found.RootElement.GetProperty("overlapCount").GetInt32());
        Assert.Equal(0, found.RootElement.GetProperty("cutOffCount").GetInt32());

        await page.EvaluateAsync("() => { const tip = document.createElement('div'); tip.id = 'tip'; tip.textContent = 'Click to add below'; tip.style.cssText = 'position:fixed;top:300px;left:-40px;white-space:nowrap'; document.body.append(tip); }");
        using var cut = JsonDocument.Parse(await page.EvaluateAsync<string>(OverlapScript, new { scope = (string?)null }));
        Assert.Contains(cut.RootElement.GetProperty("cutOff").EnumerateArray(), o => o.GetString()!.StartsWith("div#tip", StringComparison.Ordinal));

        await page.SetContentAsync("""
            <style>body{margin:0;font:16px sans-serif;background:#111;color:#eee} nav{position:sticky;top:0;height:40px;background:#222}
              #menu{display:flex;flex-direction:column} #menu a{height:44px;display:flex;align-items:center}</style>
            <nav><div id="menu"><a href="/">Home</a><a href="/about">About</a><a href="/cv">My CV</a></div></nav>
            <h1 id="hero" style="margin:0;font-size:48px">Grant Watson Software Engineer</h1>
            """);
        using var seeThrough = JsonDocument.Parse(await page.EvaluateAsync<string>(OverlapScript, new { scope = "#menu" }));
        Assert.Contains(seeThrough.RootElement.GetProperty("overlaps").EnumerateArray(), o => o.GetString()!.Contains("#hero", StringComparison.Ordinal));
        await page.EvaluateAsync("() => document.querySelector('nav').style.height = 'auto'");
        await page.EvaluateAsync("() => { const m = document.getElementById('menu'); m.style.position = 'absolute'; m.style.background = '#222'; m.style.width = '100%'; }");
        using var solidMenu = JsonDocument.Parse(await page.EvaluateAsync<string>(OverlapScript, new { scope = "#menu" }));
        Assert.True(solidMenu.RootElement.GetProperty("overlapCount").GetInt32() == 0, solidMenu.RootElement.ToString());
    }

    // The admin's content panel scrolls on its own, so a page could scroll sideways inside it while
    // the document never overflowed - the audit missed CRM's, Billing's and five more pages' phone
    // layouts until it measured the panel too (27-10-26). Content in its own scroller stays excused.
    [Fact]
    public async Task Checks_ShouldCountOverflowInsideTheContentPanel_ButNotInsideItsOwnScroller()
    {
        await using var context = await fixture.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 390, Height = 800 } });
        await using var page = await context.NewPageAsync();
        await page.SetContentAsync("""
            <style>
              body { margin: 0; }
              .gws-content { width: 390px; height: 800px; overflow: auto; box-sizing: border-box; padding: 12px; }
              .wide { width: 640px; white-space: nowrap; }
              .table-responsive { overflow-x: auto; }
            </style>
            <main class="gws-content"><div id="spill" class="wide">An unbreakable line far wider than a phone</div></main>
            """);

        using var spilled = JsonDocument.Parse(await page.EvaluateAsync<string>(ChecksScript, true));
        Assert.True(spilled.RootElement.GetProperty("overflowX").GetInt32() > 200, spilled.RootElement.ToString());
        Assert.Contains(spilled.RootElement.GetProperty("overflowers").EnumerateArray(), item => item.GetString()!.StartsWith("div#spill", StringComparison.Ordinal));

        await page.EvaluateAsync("() => { const wrap = document.createElement('div'); wrap.className = 'table-responsive'; const spill = document.getElementById('spill'); spill.replaceWith(wrap); wrap.appendChild(spill); }");
        using var contained = JsonDocument.Parse(await page.EvaluateAsync<string>(ChecksScript, true));
        Assert.True(contained.RootElement.GetProperty("overflowX").GetInt32() <= 1, contained.RootElement.ToString());
    }

    // 30-11-26: a maximized Mac window is physically wide, but the workspace and Intelligence
    // navigation rails leave Civic Watch about 1120 CSS pixels. It previously kept its four- and
    // three-column desktop grids there, causing the Events label to draw through the State card.
    [Fact]
    public async Task CivicWatch_ShouldReflowForTheMacAppContentWidth()
    {
        await using var context = await fixture.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = 1300, Height = 900 }
        });
        await using var page = await context.NewPageAsync();
        await page.SetContentAsync("""
            <style>*,*::before,*::after{box-sizing:border-box}body{margin:0}.gws-content{container:gws-main / inline-size;width:1120px;padding:1.5rem}</style>
            <main class="gws-content">
              <div class="civic-watch">
                <section class="civic-briefing">
                  <div class="briefing-lead"><h2>Kathleen, Houston County, Georgia</h2><p>Official local, state and federal coverage.</p></div>
                </section>
                <nav class="scope-nav">
                  <button><i></i><span><strong>Community</strong><small>Local government &amp; schools</small></span><b>8</b></button>
                  <button><i></i><span><strong>Events</strong><small>What's on in Perry, Warner Robins, Kathleen &amp; Macon</small></span><b>51</b></button>
                  <button><i></i><span><strong>State</strong><small>Governor, laws &amp; floor votes</small></span><b>8</b></button>
                  <button><i></i><span><strong>Federal</strong><small>House, Senate &amp; delegation votes</small></span><b>8</b></button>
                </nav>
                <div class="community-grid">
                  <section class="civic-panel">Latest announcements</section>
                  <section class="civic-panel">Meetings</section>
                  <section class="civic-panel">Coming up</section>
                </div>
              </div>
            </main>
            """);
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web"));
        await page.AddStyleTagAsync(new()
        {
            Content = await File.ReadAllTextAsync(Path.Combine(root, "Components/Pages/BusinessSuite/GovernmentIntelligence.razor.css"))
        });

        var deskColumns = await page.Locator(".scope-nav").EvaluateAsync<string>("el => getComputedStyle(el).gridTemplateColumns");
        var communityColumns = await page.Locator(".community-grid").EvaluateAsync<string>("el => getComputedStyle(el).gridTemplateColumns");
        Assert.Equal(2, deskColumns.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(2, communityColumns.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

        var labelsFit = await page.Locator(".scope-nav button").EvaluateAllAsync<bool>("""
            buttons => buttons.every(button => {
              const label = button.querySelector('span');
              const badge = button.querySelector('b');
              return label.getBoundingClientRect().right <= badge.getBoundingClientRect().left + 0.5;
            })
            """);
        Assert.True(labelsFit);

        using var result = JsonDocument.Parse(await page.EvaluateAsync<string>(ChecksScript, false));
        Assert.True(result.RootElement.GetProperty("overflowX").GetInt32() <= 1, result.RootElement.ToString());

        foreach (var width in new[] { 768, 360, 320 })
        {
            await page.SetViewportSizeAsync(width, 900);
            await page.Locator(".gws-content").EvaluateAsync("el => el.style.width = '100%'");
            var geometry = await page.Locator(".scope-nav").EvaluateAsync<double[]>("""
                nav => {
                    const buttons = [...nav.querySelectorAll('button')];
                    return [document.documentElement.scrollWidth - innerWidth,
                            buttons[0].getBoundingClientRect().top - buttons[1].getBoundingClientRect().top,
                            buttons[0].getBoundingClientRect().top - buttons[2].getBoundingClientRect().top,
                            Math.max(...buttons.map(button => button.scrollWidth - button.clientWidth))];
                }
                """);
            Assert.True(geometry[0] <= 1, $"{width}px overflows by {geometry[0]}px");
            Assert.True(Math.Abs(geometry[1]) < 1 && geometry[2] < -1, $"{width}px should show two rows of desk buttons");
            Assert.True(geometry[3] <= 1, $"{width}px desk button contents overflow by {geometry[3]}px");
        }
    }

    [Fact]
    public async Task SharedEditorialShell_ShouldFitDesktopAndCompactContent()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        await page.SetContentAsync("""
            <style>*,*::before,*::after{box-sizing:border-box}body{margin:0}.content{container:gws-main / inline-size;padding:1rem}</style>
            <main class="content">
              <header class="page-header gws-page-header">
                <nav class="gws-breadcrumb"><ol><li>Workspace</li><li><a href="#">Parent</a></li></ol></nav>
                <div class="gws-page-header-main"><div class="gws-page-header-text"><h1>A long page title for a workspace</h1><p>A useful description.</p></div>
                  <div class="gws-page-header-actions"><button>Action</button></div></div>
              </header>
              <nav class="gws-app-tabs" aria-label="Sections">
                <a class="gws-app-tab active" href="#first">First section</a><a class="gws-app-tab" href="#second">Second section</a>
                <a class="gws-app-tab" href="#third">Third section</a><a class="gws-app-tab" href="#fourth">Fourth section</a>
              </nav>
              <section class="card"><div class="card-header">Reading surface</div><div class="card-body">Content remains readable.</div></section>
            </main>
            """);
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web"));
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "wwwroot/app.css")) });
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "Components/PageHeader.razor.css")) });
        await page.AddStyleTagAsync(new() { Content = (await File.ReadAllTextAsync(Path.Combine(root, "Components/AppTabs.razor.css"))).Replace("::deep ", "") });
        foreach (var width in new[] { 1440, 768, 320 })
        {
            await page.SetViewportSizeAsync(width, 900);
            var geometry = await page.EvaluateAsync<double[]>("""
                () => {
                    const nav = document.querySelector('.gws-app-tabs').getBoundingClientRect();
                    const card = document.querySelector('.card').getBoundingClientRect();
                    return [document.documentElement.scrollWidth - innerWidth, nav.left, nav.right, card.left, card.right];
                }
                """);
            Assert.True(geometry[0] <= 1, $"{width}px overflows by {geometry[0]}px");
            Assert.True(geometry[1] >= 0 && geometry[2] <= width + 1 && geometry[3] >= 0 && geometry[4] <= width + 1);
            Assert.True(await page.GetByRole(AriaRole.Link, new() { Name = "First section" }).IsVisibleAsync());
        }
    }

    [Fact]
    public async Task AdminPrimaryAction_ShouldRespectCustomAccentInBothThemes()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web"));
        var stylesheet = await File.ReadAllTextAsync(Path.Combine(root, "wwwroot/app.css"));
        var theme = AdminThemeCss.Build(new DesignTokenSet([new DesignToken("Accent", "#0c4a6e")], [], []));
        await page.SetContentAsync("<button class='btn btn-primary'>Action</button>");
        await page.AddStyleTagAsync(new() { Content = stylesheet });
        await page.AddStyleTagAsync(new() { Content = theme + ".btn { color: var(--bs-btn-color); background: var(--bs-btn-bg); }" });
        foreach (var mode in new[] { "dark", "light" })
        {
            await page.EvaluateAsync("mode => document.documentElement.dataset.theme = mode", mode);
            await page.Locator("button").EvaluateAsync("""
                async el => {
                    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
                    await Promise.all(el.getAnimations().map(animation => animation.finished));
                }
                """);
            var colors = await page.Locator("button").EvaluateAsync<string[]>("""
                el => {
                    const style = getComputedStyle(el);
                    const hex = color => '#' + color.match(/\d+/g).slice(0, 3).map(n => (+n).toString(16).padStart(2, '0')).join('');
                    return [hex(style.color), hex(style.backgroundColor)];
                }
                """);
            Assert.True(AdminThemeCss.Contrast(colors[0], colors[1]) >= 4.5, $"{mode}: {colors[0]} on {colors[1]}");
        }
    }

    [Fact]
    public async Task SharedSurfaces_ShouldMatchTheThemeAndKeepNewsStatusReadable()
    {
        await using var page = await fixture.Browser.NewPageAsync();
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web"));
        var theme = AdminThemeCss.Build(new DesignTokenSet([new DesignToken("Accent", "#0c4a6e")], [], []));
        await page.SetContentAsync("""
            <div class="gws-sidebar"></div>
            <div class="sentinel-workspace"><div class="sentinel-probe"></div></div>
            <p class="world-news-silence">Unusually quiet</p>
            <div class="threat-intel"></div>
            """);
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "wwwroot/app.css")) });
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "Components/Pages/BusinessSuite/WorldNews.razor.css")) });
        await page.AddStyleTagAsync(new() { Content = (await File.ReadAllTextAsync(Path.Combine(root, "Components/Pages/BusinessSuite/ThreatIntelligence.razor.css"))).Replace("::deep ", "") });
        await page.AddStyleTagAsync(new() { Content = theme + ".sentinel-probe { background: var(--sentinel-sidebar); }" });
        foreach (var mode in new[] { "dark", "light" })
        {
            await page.EvaluateAsync("mode => document.documentElement.dataset.theme = mode", mode);
            var colors = await page.EvaluateAsync<string[]>("""
                () => {
                    const rgb = color => {
                        const canvas = document.createElement('canvas');
                        canvas.width = canvas.height = 1;
                        const context = canvas.getContext('2d');
                        context.fillStyle = color;
                        context.fillRect(0, 0, 1, 1);
                        return '#' + Array.from(context.getImageData(0, 0, 1, 1).data).slice(0, 3)
                            .map(value => value.toString(16).padStart(2, '0')).join('');
                    };
                    const style = selector => getComputedStyle(document.querySelector(selector));
                    const root = getComputedStyle(document.documentElement);
                    return [rgb(style('.gws-sidebar').backgroundColor), rgb(style('.sentinel-probe').backgroundColor),
                        rgb(style('.world-news-silence').backgroundColor), rgb(style('.world-news-silence').color),
                        rgb(root.getPropertyValue('--gws-body-bg')), rgb(style('.threat-intel').getPropertyValue('--civic-accent'))];
                }
                """);
            if (mode == "dark") Assert.Equal(colors[0], colors[1]);
            Assert.True(AdminThemeCss.Contrast(colors[3], colors[2]) >= 4.5, $"{mode}: {colors[3]} on {colors[2]}");
            Assert.Equal("#0c4a6e", colors[5]);
            if (mode == "dark") Assert.True(AdminThemeCss.Contrast(colors[2], "#000000") > 1.2, "status surface should not be nearly black");
            else Assert.NotEqual(colors[4], colors[2]);
        }
        var customPrimary = AdminThemeCss.Build(new DesignTokenSet([new DesignToken("Primary", "#eeeeee")], [], []));
        await page.AddStyleTagAsync(new() { Content = customPrimary });
        await page.EvaluateAsync("() => document.documentElement.dataset.theme = 'dark'");
        var customColors = await page.EvaluateAsync<string[]>("""
            () => {
                const root = getComputedStyle(document.documentElement);
                const sentinel = getComputedStyle(document.querySelector('.sentinel-probe'));
                return [root.getPropertyValue('--gws-sidebar-bg').trim(), sentinel.backgroundColor];
            }
            """);
        Assert.Equal("#eeeeee", customColors[0]);
        Assert.Equal("rgb(32, 35, 38)", customColors[1]);
    }

    [Fact]
    public async Task NewsBriefing_ShouldResizeFromDesktopToPhoneWithoutOverflow()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(SentinelLiveBlockTests.Stub<INewsWatchService>.New().Instance);
        services.AddSingleton<ICurrentUserAccessor>(new FixedCurrentUserAccessor("reader"));
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var item = new NewsItemDto(Guid.NewGuid(), null, "World", "", "A story", "https://example.test/story",
            "Example", null, "", "", DateTimeOffset.UtcNow);
        var saveMarkup = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<NewsResearchSave>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(NewsResearchSave.Item)] = item }))).ToHtmlString());
        await using var page = await fixture.Browser.NewPageAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 } });
        await page.SetContentAsync($$"""
            <style>
              *, *::before, *::after { box-sizing: border-box; }
              body { margin: 0; }
              main { container: gws-main / inline-size; }
              button, input { font: inherit; max-width: 100%; }
            </style>
            <main><div class="brief-grid">
              <section class="brief-panel brief-world"><h2>World news</h2><ul class="brief-list"><li class="brief-lead">
                <a class="brief-title">A long headline that needs to wrap correctly on every screen</a>
                {{saveMarkup}}
              </li><li class="brief-list-label"><h3>Also making headlines</h3></li>
              <li><a class="brief-title">Another headline</a></li></ul></section>
              <section class="brief-panel"><h2>Watched topics</h2></section>
              <section class="brief-panel"><h2>Civic changes</h2></section>
              <section class="brief-panel"><h2>Your research</h2></section>
            </div></main>
            """);
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/Components"));
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "Pages/BusinessSuite/NewsBriefing.razor.css")) });
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "NewsResearchSave.razor.css")) });
        Assert.False(await page.Locator(".research-collections").EvaluateAsync<bool>("el => el.open"));
        Assert.True(await page.GetByRole(AriaRole.Button, new() { Name = "Save A story for later" }).IsVisibleAsync());
        await page.Locator(".research-collections summary").FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        Assert.True(await page.Locator(".research-collections").EvaluateAsync<bool>("el => el.open"));
        foreach (var width in new[] { 1440, 768, 320, 1440 })
        {
            await page.SetViewportSizeAsync(width, 900);
            var geometry = await page.EvaluateAsync<double[]>("""
                () => {
                    const panels = [...document.querySelectorAll('.brief-panel')].map(e => e.getBoundingClientRect());
                    const controls = [...document.querySelectorAll('.research-save button, .research-save input')].map(e => e.getBoundingClientRect());
                    return [document.documentElement.scrollWidth - innerWidth, panels[1].top - panels[2].top,
                            Math.min(...controls.map(r => r.left)), Math.max(...controls.map(r => r.right)),
                            panels[0].width, document.querySelector('.brief-grid').getBoundingClientRect().width];
                }
                """);
            Assert.True(geometry[0] <= 1, $"{width}px overflows by {geometry[0]}px");
            if (width > 900) Assert.True(Math.Abs(geometry[1]) < 1, $"{width}px should have two columns");
            else Assert.True(geometry[1] < -1, $"{width}px should stack panels");
            Assert.True(geometry[2] >= 0 && geometry[3] <= width + 1, $"{width}px: controls extend outside viewport");
            Assert.True(Math.Abs(geometry[4] - geometry[5]) < 1, $"{width}px: lead panel should span the grid");
        }
    }

    [Fact]
    public async Task LiveNewsBriefing_ShouldResizeWithoutHorizontalOverflow()
    {
        var adminBase = Environment.GetEnvironmentVariable("GWS_AUDIT_ADMIN_BASE");
        if (string.IsNullOrWhiteSpace(adminBase)) return;
        await using var context = await fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync($"{adminBase}/admin/login");
        await page.FillAsync("#gws-login-username", Environment.GetEnvironmentVariable("GWS_AUDIT_USER") ?? "");
        await page.FillAsync("#gws-login-password", Environment.GetEnvironmentVariable("GWS_AUDIT_PASSWORD") ?? "");
        await page.ClickAsync(".gws-login-submit");
        await page.WaitForURLAsync(url => !url.Contains("/admin/login", StringComparison.OrdinalIgnoreCase));
        await page.GotoAsync($"{adminBase}/admin/world-news/briefing");
        await page.Locator("#brief-world").WaitForAsync();
        foreach (var width in new[] { 1440, 768, 360, 1440 })
        {
            await page.SetViewportSizeAsync(width, 900);
            var geometry = await page.EvaluateAsync<double[]>("""
                () => {
                    const panels = [...document.querySelectorAll('.brief-panel')].map(e => e.getBoundingClientRect());
                    const grid = document.querySelector('.brief-grid').getBoundingClientRect();
                    return [document.documentElement.scrollWidth - innerWidth, panels[1].top - panels[2].top, grid.width, panels[0].width];
                }
                """);
            Assert.True(geometry[0] <= 1, $"{width}px overflows by {geometry[0]}px");
            if (geometry[2] > 900) Assert.True(Math.Abs(geometry[1]) < 1, $"{width}px should have two columns");
            else Assert.True(geometry[1] < -1, $"{width}px should stack panels");
            Assert.True(Math.Abs(geometry[3] - geometry[2]) < 1, $"{width}px: lead panel should span the grid");
        }
    }

    [Fact]
    public async Task TouchControls_ShouldRemainReachableWithoutCoveringEditorContent()
    {
        await using var context = await fixture.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = 390, Height = 844 }, HasTouch = true
        });
        await using var page = await context.NewPageAsync();
        await page.SetContentAsync("""
            <style>*, *::before, *::after { box-sizing: border-box; }</style>
            <header class="gws-admin-bar">
                <div class="gws-admin-bar-start"><button>☰</button><div class="gws-admin-bar-brand"><span>GWS Business Suite</span></div></div>
                <div class="gws-admin-bar-actions">
                    <button class="gws-command-trigger">⌕<span>Search</span><kbd>⌘K</kbd></button>
                    <button class="gws-theme-toggle">☾</button><button>♧</button>
                    <details class="gws-account-menu"><summary><span class="gws-account-avatar">A</span><span class="gws-account-name">Account</span></summary></details>
                </div>
            </header>
            <main class="gws-content sentinel-workspace">
                <button class="sentinel-global-search">Quick find <kbd>⌘K</kbd></button>
                <div class="sentinel-document-toolbar">
                    <nav class="sentinel-document-context">A long parent / A long child page title</nav>
                    <div class="d-flex"><button class="btn sentinel-tool-btn">Share</button><button class="btn sentinel-tool-btn">More</button></div>
                </div>
                <div class="wiki-block">
                    <div class="wiki-block-gutter"><button class="wiki-block-add" aria-label="Add block below">+</button><button class="wiki-block-handle" aria-label="Block actions">⋮⋮</button></div>
                    <div class="wiki-block-body"><input class="wiki-todo-checkbox" type="checkbox"><div class="wiki-block-content" contenteditable="true">Task</div></div>
                </div>
                <div class="wp-row-actions"><a href="#edit">Edit</a><button>Trash</button></div>
                <div class="gws-wysiwyg-toolbar"><div class="gws-wysiwyg-group"><button>Undo</button><button>Bold</button></div></div>
                <input type="file" class="visually-hidden" style="position:absolute;width:1px;height:1px">
                <details><summary>Properties</summary><button>Hidden action</button></details>
            </main>
            """);
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/wwwroot"));
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "app.css")) });
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "css/gws-responsive.css")) });
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "../Components/ProfessionalWysiwygEditor.razor.css")) });
        foreach (var width in new[] { 390, 768 })
        {
            await page.SetViewportSizeAsync(width, 1024);
            foreach (var scale in new[] { "100%", "200%" })
            {
                await page.EvaluateAsync("scale => document.documentElement.style.fontSize = scale", scale);
                using var result = JsonDocument.Parse(await page.EvaluateAsync<string>(ChecksScript, true));
                Assert.Equal(0, result.RootElement.GetProperty("coveredCount").GetInt32());
                Assert.Equal(0, result.RootElement.GetProperty("smallTargetCount").GetInt32());
                Assert.Equal(0, result.RootElement.GetProperty("tinyTextCount").GetInt32());
                Assert.True(result.RootElement.GetProperty("overflowX").GetInt32() <= 1, $"{width}px / {scale}: {result.RootElement}");
                await page.EvaluateAsync("""
                    () => {
                        const sheet = document.createElement('div');
                        sheet.className = 'sentinel-share-popover';
                        sheet.innerHTML = '<strong>Share a long child page title</strong><div class="input-group"><input><select><option>Can view</option></select><button>Invite</button></div>';
                        document.querySelector('.sentinel-document-toolbar').append(sheet);
                    }
                    """);
                var bounds = await page.Locator(".sentinel-share-popover").BoundingBoxAsync();
                Assert.NotNull(bounds);
                Assert.True(bounds.X >= 0 && bounds.X + bounds.Width <= width + 1);
                Assert.True(bounds.Y >= 0 && bounds.Y + bounds.Height <= 1025);
                await page.Locator(".sentinel-share-popover").EvaluateAsync("el => el.remove()");
            }
        }
        // A control below the first screen still needs a usable touch target.
        await page.EvaluateAsync("""
            () => {
                const button = document.createElement('button');
                button.textContent = 'x';
                button.style.cssText = 'position:absolute;top:2000px;left:0;width:20px;height:44px;padding:0';
                document.body.append(button);
            }
            """);
        using var offscreen = JsonDocument.Parse(await page.EvaluateAsync<string>(ChecksScript, true));
        Assert.Equal(1, offscreen.RootElement.GetProperty("smallTargetCount").GetInt32());
    }

    [Fact]
    public async Task CmsWorkbench_EnlargedText_ShouldKeepModuleDockOutsideCanvas()
    {
        await using var page = await fixture.Browser.NewPageAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 } });
        await page.SetContentAsync("""
            <style>*,*::before,*::after{box-sizing:border-box}html{font-size:200%}</style>
            <div class="studio-shell" style="width:1080px">
                <header class="studio-header" style="height:260px">Site Desk</header>
                <nav class="desk-navigation" style="height:90px;flex-shrink:0">Pages</nav>
                <div class="studio-workspace">
                    <aside class="studio-panel studio-panel-left">Pages</aside>
                    <section class="studio-stage-panel studio-panel">
                        <header class="studio-stage-header" style="height:100px">Live preview</header>
                        <div class="studio-stage-shell"><div class="studio-stage-frame is-desktop"><iframe class="studio-live-iframe"></iframe></div></div>
                    </section>
                </div>
                <div class="desk-module-dock">
                    <button class="desk-module-button" onclick="window.moduleClicked=true">Heading</button>
                    <button class="desk-module-button">Paragraph</button><button class="desk-module-button">Image</button>
                    <button class="desk-module-button">Form</button><button class="desk-module-button">Posts Grid</button>
                    <button class="desk-module-button">Reusable</button><button class="desk-module-button">All modules</button>
                </div>
            </div>
            """);
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web"));
        await page.AddStyleTagAsync(new() { Content = await File.ReadAllTextAsync(Path.Combine(root, "Components/Pages/BusinessSuite/CmsBuilderEditor.razor.css")) });
        var canvas = await page.Locator(".studio-stage-shell").BoundingBoxAsync();
        var dock = await page.Locator(".desk-module-dock").BoundingBoxAsync();
        Assert.NotNull(canvas);
        Assert.NotNull(dock);
        Assert.True(canvas.Y + canvas.Height <= dock.Y + 1);
        await page.Locator(".desk-module-button").First.ClickAsync();
        Assert.True(await page.EvaluateAsync<bool>("() => window.moduleClicked === true"));
    }

    [Fact]
    public void EveryRazorPageRoute_ShouldBeAuditedOrExplicitlyRequireSeededData()
    {
        var pagesRoot = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.Web/Components/Pages"));
        var routePattern = new Regex("^@page\\s+\"([^\"]+)\"", RegexOptions.Multiline);
        var declared = Directory.GetFiles(pagesRoot, "*.razor", SearchOption.AllDirectories)
            .SelectMany(file => routePattern.Matches(File.ReadAllText(file)).Select(match => match.Groups[1].Value))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(route => route, StringComparer.Ordinal)
            .ToArray();
        var covered = AdminRoutes
            .Concat(AnonymousAdminRoutes)
            .Concat(PublicRoutes)
            .Concat(ParameterizedRouteTemplates)
            .ToHashSet(StringComparer.Ordinal);

        var missing = declared.Where(route => !covered.Contains(route)).ToArray();
        Assert.True(missing.Length == 0,
            "Every @page route must be in the responsive audit or the explicit seeded-data list. Missing: "
            + string.Join(", ", missing));
    }

    [Fact]
    public async Task AuditEveryPageOnEveryDevice()
    {
        var adminBase = Environment.GetEnvironmentVariable("GWS_AUDIT_ADMIN_BASE");
        if (string.IsNullOrWhiteSpace(adminBase)) return; // opt-in
        var publicBase = Environment.GetEnvironmentVariable("GWS_AUDIT_PUBLIC_BASE") ?? adminBase;
        var outDir = Environment.GetEnvironmentVariable("GWS_AUDIT_OUT") ?? Path.Combine(Path.GetTempPath(), "gws-responsive-audit");
        Directory.CreateDirectory(outDir);
        var devices = Filter(Devices, Environment.GetEnvironmentVariable("GWS_AUDIT_DEVICES"), d => $"{d.Width}x{d.Height}", d => d.Name);
        Assert.NotEmpty(devices);
        var routeFilter = Environment.GetEnvironmentVariable("GWS_AUDIT_ROUTES");
        var textScale = Environment.GetEnvironmentVariable("GWS_AUDIT_TEXT_SCALE") == "2" ? 2 : 1;
        var extraRoutes = (Environment.GetEnvironmentVariable("GWS_AUDIT_EXTRA_ROUTES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var adminRoutes = Filter(AdminRoutes, routeFilter, r => r, r => r).Concat(extraRoutes).ToArray();
        var anonymousAdminRoutes = Filter(AnonymousAdminRoutes, routeFilter, r => r, r => r);
        var publicRoutes = Filter(PublicRoutes, routeFilter, r => r, r => r);
        Assert.True(adminRoutes.Length + anonymousAdminRoutes.Length + publicRoutes.Length > 0,
            "Audit route filter matched no routes.");

        // Sign in once and reuse the cookie for every device.
        var loginContext = await fixture.Browser.NewContextAsync();
        var login = await loginContext.NewPageAsync();
        await login.GotoAsync($"{adminBase}/admin/login");
        await login.FillAsync("#gws-login-username", Environment.GetEnvironmentVariable("GWS_AUDIT_USER") ?? "");
        await login.FillAsync("#gws-login-password", Environment.GetEnvironmentVariable("GWS_AUDIT_PASSWORD") ?? "");
        await login.ClickAsync(".gws-login-submit");
        await login.WaitForURLAsync(url => !url.Contains("/admin/login", StringComparison.OrdinalIgnoreCase));
        Assert.False(login.Url.Contains("/admin/login", StringComparison.OrdinalIgnoreCase), "Responsive audit login failed.");
        // A new account sees the one-time compact-layout toast (DensityOffer) for 15 seconds on
        // every page with a mouse or trackpad, which covered controls in the audit (04-12-26).
        // Answer it once, keeping the layout, as anyone who has used the app already has.
        var keepLayout = login.Locator(".gws-density-offer .btn-outline-secondary");
        try
        {
            await keepLayout.ClickAsync(new() { Timeout = 10_000 });
            await keepLayout.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 10_000 });
        }
        catch (TimeoutException)
        {
            // Already answered for this account.
        }
        var storage = await loginContext.StorageStateAsync();
        await loginContext.DisposeAsync();

        // GWS_AUDIT_PARALLEL: devices crawled at once (default 3); 6-8 on a fast Mac.
        var parallel = int.TryParse(Environment.GetEnvironmentVariable("GWS_AUDIT_PARALLEL"), out var p) && p > 0 ? p : 3;
        await Parallel.ForEachAsync(devices, new ParallelOptions { MaxDegreeOfParallelism = parallel }, async (device, cancellationToken) =>
        {
            var scenarioName = textScale == 2 ? device.Name + "-text-200" : device.Name;
            File.Delete(Path.Combine(outDir, $"rows-{scenarioName}.jsonl"));
            var authenticatedContext = await fixture.Browser.NewContextAsync(new()
            {
                ViewportSize = new() { Width = device.Width, Height = device.Height },
                IsMobile = device.Touch && device.Width < 1000,
                HasTouch = device.Touch,
                StorageState = storage
            });
            var anonymousContext = await fixture.Browser.NewContextAsync(new()
            {
                ViewportSize = new() { Width = device.Width, Height = device.Height },
                IsMobile = device.Touch && device.Width < 1000,
                HasTouch = device.Touch
            });
            await anonymousContext.AddInitScriptAsync("localStorage.setItem('gws_consent_v1', JSON.stringify({ analytics: false, affiliate: false, at: Date.now() }))");
            var targets = publicRoutes.Select(r => (Url: publicBase + r, Route: r, Area: "public", Authenticated: false))
                .Concat(anonymousAdminRoutes.Select(r => (Url: adminBase + r, Route: r, Area: "anonymous-admin", Authenticated: false)))
                .Concat(adminRoutes.Select(r => (Url: adminBase + r, Route: r, Area: "admin", Authenticated: true)));
            var states = targets.SelectMany(target => Interactions
                    .Where(interaction => Regex.IsMatch(target.Route, interaction.Route))
                    .Select(interaction => (target.Url, target.Route, target.Area, target.Authenticated, State: (Interaction?)interaction)))
                .ToList();
            foreach (var (url, route, area, authenticated, state) in targets
                         .Select(t => (t.Url, t.Route, t.Area, t.Authenticated, State: (Interaction?)null))
                         .Concat(states))
            {
                var context = authenticated ? authenticatedContext : anonymousContext;
                var page = await context.NewPageAsync();
                var errors = new List<string>();
                page.Console += (_, m) => { if (m.Type == "error" && errors.Count < 5) errors.Add(m.Text.Length > 140 ? m.Text[..140] : m.Text); };
                page.PageError += (_, e) => { if (errors.Count < 5) errors.Add("pageerror: " + (e.Length > 140 ? e[..140] : e)); };
                var row = new Dictionary<string, object?> { ["device"] = scenarioName, ["area"] = area, ["route"] = state is null ? route : $"{route} [{state.Name}]" };
                try
                {
                    var response = await page.GotoAsync(url, new() { Timeout = 30000, WaitUntil = WaitUntilState.Load });
                    row["status"] = response?.Status;
                    if (response is null || response.Status >= 400 || (area == "admin" && page.Url.Contains("/admin/login")))
                        throw new InvalidOperationException($"Page failed to load: HTTP {response?.Status}, authentication redirect: {page.Url.Contains("/admin/login")}");
                    await page.WaitForTimeoutAsync(area == "admin" ? 2500 : 1200);
                    // A boot screen is expected briefly; a persistent boot/error screen is a load failure.
                    // The hidden class starts a 0.6 s fade; measuring mid-fade reported the boot text
                    // over the coverage list (04-12-26), so also wait until the fade has finished.
                    if (route == "/admin/osint")
                    {
                        await page.Locator(".tg-boot:not(.tg-boot-hidden)").WaitForAsync(new() { State = WaitForSelectorState.Hidden, Timeout = 20000 });
                        await page.WaitForFunctionAsync(
                            "() => [...document.querySelectorAll('.tg-boot')].every(b => getComputedStyle(b).visibility === 'hidden')",
                            null, new() { Timeout = 20000 });
                    }
                    if (textScale == 2)
                        await page.EvaluateAsync("() => document.documentElement.style.fontSize = '200%'");
                    // Scroll the whole page first, as a visitor would: the public site's scroll
                    // reveal (reveal-init.js) keeps below-the-fold sections at opacity 0 until they
                    // enter the viewport, and invisible controls were silently skipped.
                    // page.evaluate has no timeout of its own; a stalled page must fail its row,
                    // not hang every device's batch.
                    await page.EvaluateAsync(ScrollThroughScript).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
                    // Every step is bounded: a WebKit run hung 20+ minutes opening the notifications panel on
                    // the desktop sizes (28-11-26); a stuck page now fails its row instead.
                    var scope = state is null ? null : await OpenStateAsync(page, state).WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);
                    if (state is not null && scope is null)
                    {
                        row["notApplicable"] = "trigger not shown on this device";
                        await page.CloseAsync();
                        continue;
                    }
                    var json = await page.EvaluateAsync<string>(ChecksScript, new { touch = device.Touch, scope }).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
                    using var doc = JsonDocument.Parse(json);
                    foreach (var property in doc.RootElement.EnumerateObject())
                        row[property.Name] = property.Value.ValueKind == JsonValueKind.Array
                            ? property.Value.EnumerateArray().Select(v => v.GetString()).ToList()
                            : property.Value.GetInt32();
                    var overlapJson = await page.EvaluateAsync<string>(OverlapScript, new { scope }).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
                    using (var overlap = JsonDocument.Parse(overlapJson))
                    {
                        row["overlapCount"] = overlap.RootElement.GetProperty("overlapCount").GetInt32();
                        row["overlaps"] = overlap.RootElement.GetProperty("overlaps").EnumerateArray().Select(v => v.GetString()).ToList();
                        row["cutOffCount"] = overlap.RootElement.GetProperty("cutOffCount").GetInt32();
                        row["cutOff"] = overlap.RootElement.GetProperty("cutOff").EnumerateArray().Select(v => v.GetString()).ToList();
                    }
                    var shot = Path.Combine(outDir, "screens", scenarioName, Slug(area, route) + (state is null ? "" : "--" + Regex.Replace(state.Name, "[^a-z0-9]+", "-")) + ".png");
                    Directory.CreateDirectory(Path.GetDirectoryName(shot)!);
                    await page.ScreenshotAsync(new() { Path = shot, Timeout = 30000 });
                    row["screenshot"] = Path.GetRelativePath(outDir, shot);
                }
                catch (Exception ex)
                {
                    row["failure"] = ex.Message.Split('\n')[0];
                }
                row["errors"] = errors;
                // Saved as it goes, one file per device, so a long run that's stopped keeps what it
                // measured and parallel runs (different GWS_AUDIT_DEVICES) can share one folder.
                await File.AppendAllTextAsync(Path.Combine(outDir, $"rows-{scenarioName}.jsonl"), JsonSerializer.Serialize(row) + "\n");
                await page.CloseAsync();
            }
            await authenticatedContext.DisposeAsync();
            await anonymousContext.DisposeAsync();
        });

        await WriteReportAsync(outDir);
        if (Environment.GetEnvironmentVariable("GWS_AUDIT_ENFORCE") == "1")
        {
            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(outDir, "audit.json")));
            var failures = report.RootElement.EnumerateArray().Where(row =>
                row.TryGetProperty("failure", out _)
                || row.GetProperty("overflowX").GetInt32() > 1
                || row.GetProperty("coveredCount").GetInt32() > 0
                || (row.TryGetProperty("overlapCount", out var overlaps) && overlaps.GetInt32() > 0)
                || (row.TryGetProperty("cutOffCount", out var cut) && cut.GetInt32() > 0)
                || row.GetProperty("smallTargetCount").GetInt32() > 0).Select(row => $"{row.GetProperty("device")} {row.GetProperty("route")}").ToArray();
            Assert.True(failures.Length == 0, "Responsive audit failed: " + string.Join(", ", failures));
        }
    }

    internal const string ScrollThroughScript = """
        async () => {
          const pause = ms => new Promise(resolve => setTimeout(resolve, ms));
          const step = Math.max(200, Math.floor(window.innerHeight * 0.8));
          // 'instant': the public site sets scroll-behavior: smooth, and each smooth scroll
          // would be cut short by the next step before reaching the lower sections.
          // Capped: an infinite-scroll page (Community activity) keeps growing as it scrolls, and
          // page.evaluate has no timeout, so an uncapped loop hung the whole audit.
          const started = Date.now();
          for (let y = 0, steps = 0; y < document.documentElement.scrollHeight && steps < 40 && Date.now() - started < 8000; y += step, steps++) {
            window.scrollTo({ top: y, behavior: 'instant' });
            await pause(80);
          }
          window.scrollTo({ top: 0, behavior: 'instant' });
          await pause(400);
        }
        """;

    // Performs an interaction's steps and returns the opened panel's selector; null when its
    // trigger isn't visible on this device.
    private static async Task<string?> OpenStateAsync(IPage page, Interaction state)
    {
        var scope = state.Scope;
        foreach (var (step, index) in state.Steps.Select((s, i) => (s, i)))
        {
            var (kind, value) = (step[..step.IndexOf(':')], step[(step.IndexOf(':') + 1)..]);
            switch (kind)
            {
                case "click":
                    var target = page.Locator(value).First;
                    if (index == 0 && !await target.IsVisibleAsync()) return null;
                    if (index == 0 && scope == "@aria-controls")
                        scope = "#" + (await target.GetAttributeAsync("aria-controls") ?? throw new InvalidOperationException($"'{state.Name}' trigger has no aria-controls."));
                    await target.ClickAsync(new() { Timeout = 10000 });
                    break;
                case "hover":
                    var hovered = page.Locator(value).First;
                    if (index == 0 && !await hovered.IsVisibleAsync()) return null;
                    await hovered.HoverAsync(new() { Timeout = 10000 });
                    break;
                case "press":
                    await page.Keyboard.PressAsync(value);
                    break;
                case "type":
                    await page.Keyboard.TypeAsync(value, new() { Delay = 50 });
                    break;
                // End only reaches the end of the wrapped line, so on a width where the paragraph
                // wrapped, Enter split it and "/" landed before the rest of the text: no slash menu
                // on some devices and not others (04-12-26).
                case "caret" when value == "end":
                    await page.EvaluateAsync("""
                        () => {
                          const el = document.activeElement, range = document.createRange();
                          range.selectNodeContents(el);
                          range.collapse(false);
                          const selection = getSelection();
                          selection.removeAllRanges();
                          selection.addRange(range);
                        }
                        """);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown audit step '{step}'.");
            }
        }
        // Wait for the panel rather than a fixed pause: a story that loads its reports first took
        // longer than 0.9 s with six audits running side by side (World News on phones, 28-11-26).
        try { await page.Locator(scope).First.WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 10000 }); }
        catch (TimeoutException) { throw new InvalidOperationException($"'{state.Name}' did not open {scope}."); }
        await page.WaitForTimeoutAsync(600);
        return scope;
    }

    // Rebuilds audit.json / audit.md from every rows-*.jsonl in the folder (all devices so far).
    internal static async Task WriteReportAsync(string outDir)
    {
        var all = new List<Dictionary<string, object?>>();
        foreach (var file in Directory.GetFiles(outDir, "rows-*.jsonl"))
        {
            foreach (var line in await File.ReadAllLinesAsync(file))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                all.Add(doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)(p.Value.ValueKind switch
                {
                    JsonValueKind.Number => p.Value.GetInt32(),
                    JsonValueKind.Array => p.Value.EnumerateArray().Select(v => v.ToString()).ToList(),
                    JsonValueKind.Null => null,
                    _ => p.Value.ToString()
                })));
            }
        }
        await File.WriteAllTextAsync(Path.Combine(outDir, "audit.json"), JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        await File.WriteAllTextAsync(Path.Combine(outDir, "audit.md"), Summarize(all));
    }

    private static int Num(Dictionary<string, object?> row, string key) => row.TryGetValue(key, out var v) && v is int i ? i : 0;

    public static int Score(Dictionary<string, object?> row) =>
        (row.ContainsKey("failure") ? 50 : 0)
        + (Num(row, "overflowX") > 1 ? 20 : 0)
        + Num(row, "coveredCount") * 3
        + Math.Min(Num(row, "overlapCount"), 10) * 3
        + Math.Min(Num(row, "cutOffCount"), 5) * 3
        + Math.Min(Num(row, "smallTargetCount"), 20)
        + Math.Min(Num(row, "tinyTextCount"), 10) / 2;

    private static string Summarize(List<Dictionary<string, object?>> rows)
    {
        var sb = new StringBuilder("# Responsive device audit\n\n");
        sb.AppendLine($"{rows.Count} page loads. Score: overflow 20, failed load 50, covered control 3 each, overlap 3 each (max 30), text cut off at the window edge 3 each (max 15), small touch target 1 each (max 20), tiny text 0.5 each (max 5).\n");
        sb.AppendLine("## Worst pages (summed across devices)\n");
        sb.AppendLine("| Route | Score | Sideways overflow on | Covered | Overlaps | Cut off | Small targets | Tiny text |");
        sb.AppendLine("| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: |");
        foreach (var g in rows.GroupBy(r => $"{r["area"]} {r["route"]}").Select(g => (Key: g.Key, Rows: g.ToList(), Score: g.Sum(Score))).OrderByDescending(g => g.Score).Take(60))
        {
            var overflow = string.Join(", ", g.Rows.Where(r => Num(r, "overflowX") > 1).Select(r => $"{r["device"]} (+{Num(r, "overflowX")}px)"));
            sb.AppendLine($"| {g.Key} | {g.Score} | {overflow} | {g.Rows.Sum(r => Num(r, "coveredCount"))} | {g.Rows.Sum(r => Num(r, "overlapCount"))} | {g.Rows.Sum(r => Num(r, "cutOffCount"))} | {g.Rows.Sum(r => Num(r, "smallTargetCount"))} | {g.Rows.Sum(r => Num(r, "tinyTextCount"))} |");
        }
        sb.AppendLine("\n## By device\n\n| Device | Pages with sideways overflow | Covered controls | Pages with overlaps | Small targets | Tiny text | Failed loads |\n| --- | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var g in rows.GroupBy(r => (string)r["device"]!))
            sb.AppendLine($"| {g.Key} | {g.Count(r => Num(r, "overflowX") > 1)} | {g.Sum(r => Num(r, "coveredCount"))} | {g.Count(r => Num(r, "overlapCount") > 0)} | {g.Sum(r => Num(r, "smallTargetCount"))} | {g.Sum(r => Num(r, "tinyTextCount"))} | {g.Count(r => r.ContainsKey("failure"))} |");
        return sb.ToString();
    }

    private static string Slug(string area, string route) =>
        area + (route == "/" ? "-home" : route.Replace('/', '-'));

    private static T[] Filter<T>(T[] items, string? filter, Func<T, string> a, Func<T, string> b)
    {
        if (string.IsNullOrWhiteSpace(filter)) return items;
        var wanted = filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Where(i => wanted.Contains(a(i)) || wanted.Contains(b(i))).ToArray();
    }
}
