// The intelligence Atlas (11-12-26): the people, organisations and places in a person's graph on a
// Leaflet map (loaded app-wide, see App.razor), one circle per entity at its country's centre,
// coloured by kind through CSS classes (IntelAtlas.razor.css), so both themes apply. Clicking a
// pin tells .NET which entity was picked.

export function render(container, dotNetRef, pinsJson, focusId) {
    if (!window.L) {
        container.textContent = 'The map library failed to load.';
        return;
    }
    const pins = JSON.parse(pinsJson);
    let map = container.__intelMap;
    if (!map) {
        map = window.L.map(container, { worldCopyJump: true, minZoom: 2 });
        window.L.tileLayer('https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png', {
            maxZoom: 12,
            attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors'
        }).addTo(map);
        map.setView([25, 0], 2);
        container.__intelMap = map;
        container.__intelLayer = window.L.layerGroup().addTo(map);
    } else {
        container.__intelLayer.clearLayers();
    }

    const points = [];
    for (const pin of pins) {
        const focused = pin.id === focusId;
        const marker = window.L.circleMarker([pin.lat, pin.lon], {
            radius: focused ? 10 : 7,
            className: `intel-pin intel-pin-${pin.css}${focused ? ' is-focused' : ''}`,
            weight: 2
        }).addTo(container.__intelLayer);
        // Names come from outside sources: text only, never HTML.
        const tip = document.createElement('span');
        tip.textContent = `${pin.name} · ${pin.kind} · ${pin.country}`;
        marker.bindTooltip(tip);
        marker.on('click', () => {
            dotNetRef.invokeMethodAsync('PickAsync', pin.id).catch(() => { /* the circuit may be gone */ });
        });
        points.push([pin.lat, pin.lon]);
        if (focused) map.setView([pin.lat, pin.lon], Math.max(map.getZoom(), 4));
    }
    if (!focusId && points.length > 0) map.fitBounds(points, { padding: [32, 32], maxZoom: 5 });
    // The container may have been hidden while the view switched; let Leaflet measure it again.
    setTimeout(() => map.invalidateSize(), 0);
}

export function dispose(container) {
    if (container && container.__intelMap) {
        container.__intelMap.remove();
        container.__intelMap = null;
        container.__intelLayer = null;
    }
}
