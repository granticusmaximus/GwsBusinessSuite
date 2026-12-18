// Multi-file drag-and-drop & clipboard image paste bridge for GWS Media DAM (CSP-safe external module).
window.gwsMediaDrop = (() => {
    function wire(zoneSelector, inputSelector) {
        const zone = document.querySelector(zoneSelector);
        const input = document.querySelector(inputSelector);
        if (!zone || !input || zone.dataset.gwsWired === '1') return;
        zone.dataset.gwsWired = '1';

        const highlight = on => zone.classList.toggle('is-dragover', on);

        ['dragenter', 'dragover'].forEach(evt =>
            zone.addEventListener(evt, e => { e.preventDefault(); highlight(true); }));
        ['dragleave', 'drop'].forEach(evt =>
            zone.addEventListener(evt, e => { e.preventDefault(); highlight(false); }));

        zone.addEventListener('drop', e => {
            const files = e.dataTransfer && e.dataTransfer.files;
            if (!files || files.length === 0) return;
            assignFiles(input, files);
        });

        const onPaste = e => {
            if (!document.body.contains(input)) {
                window.removeEventListener('paste', onPaste);
                return;
            }
            const items = e.clipboardData && e.clipboardData.items;
            if (!items) return;
            const pasted = [];
            for (const item of items) {
                if (item.kind === 'file' && item.type.startsWith('image/')) {
                    const file = item.getAsFile();
                    if (file) pasted.push(file);
                }
            }
            if (pasted.length > 0) assignFiles(input, pasted);
        };
        window.addEventListener('paste', onPaste);
    }

    function assignFiles(input, files) {
        const dt = new DataTransfer();
        for (const f of files) {
            if (f.type.startsWith('image/')) dt.items.add(f);
        }
        if (dt.files.length === 0) return;
        input.files = dt.files;
        input.dispatchEvent(new Event('change', { bubbles: true }));
    }

    function getFocalPoint(element, clientX, clientY) {
        const rect = element.getBoundingClientRect();
        if (!rect.width || !rect.height) return [0.5, 0.5];
        const x = Math.min(1, Math.max(0, (clientX - rect.left) / rect.width));
        const y = Math.min(1, Math.max(0, (clientY - rect.top) / rect.height));
        return [Math.round(x * 1000) / 1000, Math.round(y * 1000) / 1000];
    }

    return { wire, getFocalPoint };
})();
