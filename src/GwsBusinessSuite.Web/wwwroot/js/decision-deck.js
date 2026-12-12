// The morning decision deck (12-12-26): swipe a card right to approve it, left to reject it, on a phone,
// tablet or trackpad. A swipe that starts more up-and-down than sideways is left to scroll. Past the
// threshold it acts when the finger lifts; otherwise the card springs back. Buttons do the same for
// everyone else (and for keyboards and screen readers).

const handles = new Map();
let nextHandle = 1;
const reduceMotion = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;

function threshold(card) {
    return Math.min(140, card.offsetWidth * 0.3);
}

// The card's body moves; the coloured action underneath stays put.
const body = card => card.querySelector('.deck-card-body') ?? card;

function spring(card) {
    body(card).style.transition = reduceMotion() ? 'none' : 'transform 160ms ease-out';
    body(card).style.transform = '';
    delete card.dataset.swipe;
    card.classList.remove('deck-card--armed');
}

export function attach(deck, dotnet) {
    let gesture = null;
    const down = event => {
        const card = event.target.closest('[data-card-id]');
        if (!card || event.target.closest('button, textarea, input, a, select')) return;
        gesture = { card, x: event.clientX, y: event.clientY, dx: 0, decided: false, id: event.pointerId };
    };
    const move = event => {
        if (!gesture || event.pointerId !== gesture.id) return;
        const dx = event.clientX - gesture.x;
        const dy = event.clientY - gesture.y;
        if (!gesture.decided) {
            if (Math.abs(dx) < 8 && Math.abs(dy) < 8) return;
            gesture.decided = true;
            if (Math.abs(dy) > Math.abs(dx)) { gesture = null; return; }
            gesture.card.setPointerCapture?.(event.pointerId);
        }
        gesture.dx = dx;
        const card = gesture.card;
        body(card).style.transition = 'none';
        body(card).style.transform = `translateX(${dx}px)`;
        card.dataset.swipe = dx > 0 ? 'approve' : 'reject';
        card.classList.toggle('deck-card--armed', Math.abs(dx) >= threshold(card));
    };
    const up = async () => {
        if (!gesture) return;
        const { card, dx, decided } = gesture;
        gesture = null;
        if (!decided) return;
        if (Math.abs(dx) >= threshold(card)) {
            const side = dx > 0 ? 'approve' : 'reject';
            try {
                await dotnet.invokeMethodAsync('OnSwipe', card.dataset.cardId, side);
            } catch { /* the page went */ }
        }
        spring(card);
    };
    deck.addEventListener('pointerdown', down);
    deck.addEventListener('pointermove', move);
    deck.addEventListener('pointerup', up);
    deck.addEventListener('pointercancel', up);
    const handle = nextHandle++;
    handles.set(handle, () => {
        deck.removeEventListener('pointerdown', down);
        deck.removeEventListener('pointermove', move);
        deck.removeEventListener('pointerup', up);
        deck.removeEventListener('pointercancel', up);
    });
    return handle;
}

export function detach(handle) {
    handles.get(handle)?.();
    handles.delete(handle);
}
