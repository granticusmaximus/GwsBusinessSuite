// Mind map blocks (28-11-26, Grant: mind maps became Sentinel pages). Draws and edits a `mindmap`
// block's tree with jsMind 0.4.6 (loaded on every admin page by App.razor), used directly: the old
// jsMind.Blazor wrapper never wired its add/rename/remove callbacks, but jsMind itself edits fine.
// The tree is { id, topic, children: [...] } (SentinelMindMap.cs), jsMind's own node_tree shape.
//
// Keys, with a topic selected: Tab adds a topic under it, Enter one beside it, F2 (or a double-click)
// renames, Delete removes, the arrow keys move between topics, Space folds. Keys pressed inside the map
// stay inside it, so the page editor around it never sees an Enter or a Delete meant for the map.

let mapCount = 0;

function newId() {
    return `n${Date.now().toString(36)}${Math.random().toString(36).slice(2, 7)}`;
}

function parseDoc(json) {
    try {
        const doc = JSON.parse(json || '');
        if (doc && typeof doc === 'object' && typeof doc.topic === 'string') return doc;
    } catch { /* fall through to a fresh map */ }
    return { id: 'root', topic: 'Central idea', children: [] };
}

// jsMind adds its own fields (expanded on every node); keep the tree's own shape.
function cleanTree(node) {
    const clean = { id: String(node.id), topic: String(node.topic ?? '') };
    if (node.direction === 'left' || node.direction === 'right' || node.direction === -1 || node.direction === 1) {
        clean.direction = node.direction === -1 || node.direction === 'left' ? 'left' : 'right';
    }
    if (node.expanded === false) clean.expanded = false;
    clean.children = (node.children || []).map(cleanTree);
    return clean;
}

function topicsOf(node, out = []) {
    out.push(node.topic);
    (node.children || []).forEach(child => topicsOf(child, out));
    return out;
}

export function richTextOf(tree) {
    return topicsOf(tree).flatMap((topic, index) => index === 0 ? [{ text: topic }] : [{ text: '\n' }, { text: topic }]);
}

export function mountMindMap(host, options) {
    const jsMind = window.jsMind;
    if (!jsMind) throw new Error('jsMind is not loaded');
    const { doc, onChange } = options || {};
    host.replaceChildren();
    host.classList.add('wiki-mindmap-ready');

    const toolbar = document.createElement('div');
    toolbar.className = 'wiki-mindmap-toolbar';
    toolbar.setAttribute('role', 'toolbar');
    toolbar.setAttribute('aria-label', 'Mind map');
    const stage = document.createElement('div');
    stage.className = 'wiki-mindmap-stage';
    stage.id = `wiki-mindmap-${++mapCount}`;
    host.append(toolbar, stage);

    const styles = getComputedStyle(host);
    const lineColor = styles.getPropertyValue('--gws-text-soft').trim() || '#8a8580';
    let jm;
    // Open a topic for renaming with its words selected, so typing replaces "New topic".
    const edit = (id) => {
        jm.begin_edit(id);
        const editor = jm.view.e_editor;
        if (editor) { editor.focus(); editor.select(); }
    };
    const addChild = () => {
        const selected = jm.get_selected_node() || jm.get_root();
        const id = newId();
        if (jm.add_node(selected, id, 'New topic')) { jm.select_node(id); edit(id); }
    };
    const addSibling = () => {
        const selected = jm.get_selected_node();
        if (!selected || selected.isroot) { addChild(); return; }
        const id = newId();
        if (jm.insert_node_after(selected, id, 'New topic')) { jm.select_node(id); edit(id); }
    };
    const rename = () => {
        const selected = jm.get_selected_node() || jm.get_root();
        jm.select_node(selected.id);
        edit(selected.id);
    };
    const remove = () => {
        const selected = jm.get_selected_node();
        if (!selected || selected.isroot) return;
        const next = selected.parent;
        jm.remove_node(selected);
        if (next) jm.select_node(next.id);
    };

    jm = new jsMind({
        container: stage,
        editable: true,
        // Topics are plain text: jsMind's default renders them as HTML, so a topic could run script.
        support_html: false,
        theme: 'gws',
        view: { engine: 'canvas', hmargin: 80, vmargin: 50, line_width: 2, line_color: lineColor },
        layout: { hspace: 36, vspace: 14, pspace: 14 },
        shortcut: {
            enable: true,
            handles: { gwsaddchild: () => addChild(), gwsaddsibling: () => addSibling() },
            // jsMind's own add handlers name new topics "New Node": ours, on the same keys.
            mapping: { addchild: 0, addbrother: 0, gwsaddchild: 9, gwsaddsibling: 13, editnode: 113, delnode: 46, toggle: 32, left: 37, up: 38, right: 39, down: 40 }
        }
    });
    jm.show({ meta: { name: 'mindmap', author: '', version: '1' }, format: 'node_tree', data: parseDoc(doc) });

    const emit = () => {
        const tree = cleanTree(jm.get_data('node_tree').data);
        if (typeof onChange === 'function') onChange(JSON.stringify(tree), richTextOf(tree));
        syncButtons();
    };
    jm.add_event_listener((type) => {
        if (type === jsMind.event_type.edit) emit();
        if (type === jsMind.event_type.select || type === jsMind.event_type.unselect) syncButtons();
    });

    const buttons = [];
    const button = (label, icon, title, action, needsTopic) => {
        const el = document.createElement('button');
        el.type = 'button';
        el.className = 'btn btn-sm btn-outline-secondary wiki-mindmap-button';
        el.title = title;
        el.setAttribute('aria-label', title);
        el.innerHTML = `<i class="bi ${icon}" aria-hidden="true"></i><span>${label}</span>`;
        // Back to the map for its keys, unless the action opened a topic for renaming (focusing away
        // would close the rename box before anything could be typed).
        el.addEventListener('click', event => {
            event.preventDefault();
            action();
            if (!jm.view.is_editing()) jm.view.e_panel?.focus?.();
        });
        el.dataset.needsTopic = needsTopic ? 'true' : 'false';
        toolbar.appendChild(el);
        buttons.push(el);
        return el;
    };
    button('Topic', 'bi-diagram-2', 'Add a topic under the selected one (Tab)', addChild, false);
    button('Beside', 'bi-plus-lg', 'Add a topic beside the selected one (Enter)', addSibling, true);
    button('Rename', 'bi-pencil', 'Rename the selected topic (F2 or double-click)', rename, false);
    const deleteButton = button('Delete', 'bi-trash3', 'Delete the selected topic (Delete)', remove, true);
    const zoom = document.createElement('span');
    zoom.className = 'wiki-mindmap-zoom';
    toolbar.appendChild(zoom);
    const zoomButton = (icon, title, action) => {
        const el = document.createElement('button');
        el.type = 'button';
        el.className = 'btn btn-sm btn-outline-secondary wiki-mindmap-button';
        el.title = title;
        el.setAttribute('aria-label', title);
        el.innerHTML = `<i class="bi ${icon}" aria-hidden="true"></i>`;
        el.addEventListener('click', event => { event.preventDefault(); action(); });
        zoom.appendChild(el);
    };
    zoomButton('bi-zoom-out', 'Zoom out', () => jm.view.zoomOut());
    zoomButton('bi-zoom-in', 'Zoom in', () => jm.view.zoomIn());
    zoomButton('bi-fullscreen', 'Back to the centre', () => { jm.view.setZoom?.(1); recentre(); });

    function syncButtons() {
        const selected = jm.get_selected_node();
        buttons.forEach(el => {
            if (el.dataset.needsTopic === 'true') el.disabled = !selected || (el === deleteButton && selected.isroot);
        });
    }
    syncButtons();

    // The page editor listens for keys and edits on its container: what happens in the map is the map's.
    for (const type of ['keydown', 'keypress', 'keyup', 'input', 'beforeinput', 'paste', 'cut', 'copy']) {
        host.addEventListener(type, event => event.stopPropagation());
    }

    // jsMind centres the central idea when it first draws, but the page may still be settling its
    // layout then (a full-page map widens a moment later), leaving it off to one side: centre again
    // once the layout has settled, and whenever the box really changes size.
    function recentre() {
        jm.resize();
        jm.view.show(true);
    }
    // A full-page map (Wiki.razor's is-canvas-page) runs from where it starts to the bottom of the
    // window, measured: the page's title above it varies, and a fixed height left the lower half
    // (and the central idea) below the fold on a laptop screen (28-11-26 check).
    function fitToWindow() {
        if (!host.closest('.is-canvas-page')) { host.style.height = ''; return; }
        let scroller = host.parentElement;
        while (scroller && scroller !== document.body && !/(auto|scroll)/.test(getComputedStyle(scroller).overflowY)) scroller = scroller.parentElement;
        const scrolled = scroller && scroller !== document.body ? scroller.scrollTop : window.scrollY;
        const top = host.getBoundingClientRect().top + scrolled;
        host.style.height = `${Math.max(384, Math.round(window.innerHeight - top - 16))}px`;
    }
    requestAnimationFrame(() => requestAnimationFrame(() => { fitToWindow(); recentre(); }));
    const onWindowResize = () => fitToWindow();
    window.addEventListener('resize', onWindowResize);

    // Redraw when the block's box changes size (a window resize, full page): the host, whose size the
    // map doesn't change, and only on a real change, or a redraw that nudged the stage would loop.
    let lastSize = '';
    const resize = new ResizeObserver(([entry]) => {
        const size = `${Math.round(entry.contentRect.width)}x${Math.round(entry.contentRect.height)}`;
        if (size === lastSize) return;
        const first = lastSize === '';
        lastSize = size;
        if (!first) recentre();
    });
    resize.observe(host);

    return {
        jm,
        getTree: () => cleanTree(jm.get_data('node_tree').data),
        destroy() { resize.disconnect(); window.removeEventListener('resize', onWindowResize); host.replaceChildren(); }
    };
}
