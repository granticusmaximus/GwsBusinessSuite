// Drag to rearrange a profile's connection graph (people search unit E, 11-12-26). Browser only:
// a node moves under the pointer and its lines follow; nothing is sent to the server, and the
// layout resets on the next draw. A press that doesn't move still counts as a click.
window.gwsGraphDrag = (() => {
    const attached = new WeakMap();

    function point(svg, event) {
        const p = svg.createSVGPoint();
        p.x = event.clientX;
        p.y = event.clientY;
        return p.matrixTransform(svg.getScreenCTM().inverse());
    }

    function centre(node) {
        const shape = node.querySelector('circle, rect');
        if (!shape) return { x: 0, y: 0 };
        if (shape.tagName === 'circle') return { x: +shape.getAttribute('cx'), y: +shape.getAttribute('cy') };
        return { x: +shape.getAttribute('x') + +shape.getAttribute('width') / 2, y: +shape.getAttribute('y') + +shape.getAttribute('height') / 2 };
    }

    function attach(svg) {
        if (!svg || attached.has(svg)) return;
        let drag = null;
        const down = event => {
            const node = event.target.closest('[data-node]');
            if (!node || event.button > 0) return;
            const start = point(svg, event);
            const base = (node.dataset.dx ? { x: +node.dataset.dx, y: +node.dataset.dy } : { x: 0, y: 0 });
            drag = { node, start, base, moved: false, id: node.dataset.node, origin: centre(node) };
            // No text selection while dragging.
            event.preventDefault();
        };
        const move = event => {
            if (!drag) return;
            const now = point(svg, event);
            const dx = drag.base.x + now.x - drag.start.x;
            const dy = drag.base.y + now.y - drag.start.y;
            if (!drag.moved && Math.hypot(now.x - drag.start.x, now.y - drag.start.y) < 4) return;
            // The pointer is captured only once it's a drag: captured on press, a plain click
            // would land on the graph instead of the node and never open the person.
            if (!drag.moved) svg.setPointerCapture?.(event.pointerId);
            drag.moved = true;
            drag.node.dataset.dx = dx;
            drag.node.dataset.dy = dy;
            drag.node.setAttribute('transform', `translate(${dx} ${dy})`);
            const x = drag.origin.x + dx;
            const y = drag.origin.y + dy;
            svg.querySelectorAll(`line[data-from="${drag.id}"]`).forEach(l => { l.setAttribute('x1', x); l.setAttribute('y1', y); });
            svg.querySelectorAll(`line[data-to="${drag.id}"]`).forEach(l => { l.setAttribute('x2', x); l.setAttribute('y2', y); });
            event.preventDefault();
        };
        const up = event => {
            if (!drag) return;
            // A real drag isn't also a click (which would open the person).
            // The click that follows this pointerup may target the graph (pointer capture) or the
            // node, so it's caught on the graph; the guard always comes off, so it never eats a
            // later real click.
            if (drag.moved) {
                const swallow = e => { e.stopPropagation(); e.preventDefault(); };
                svg.addEventListener('click', swallow, { capture: true, once: true });
                setTimeout(() => svg.removeEventListener('click', swallow, { capture: true }), 0);
            }
            if (svg.hasPointerCapture?.(event.pointerId)) svg.releasePointerCapture(event.pointerId);
            drag = null;
        };
        svg.addEventListener('pointerdown', down);
        svg.addEventListener('pointermove', move);
        svg.addEventListener('pointerup', up);
        svg.addEventListener('pointercancel', up);
        attached.set(svg, { down, move, up });
    }

    function detach(svg) {
        const handlers = svg && attached.get(svg);
        if (!handlers) return;
        svg.removeEventListener('pointerdown', handlers.down);
        svg.removeEventListener('pointermove', handlers.move);
        svg.removeEventListener('pointerup', handlers.up);
        svg.removeEventListener('pointercancel', handlers.up);
        attached.delete(svg);
    }

    return { attach, detach };
})();
