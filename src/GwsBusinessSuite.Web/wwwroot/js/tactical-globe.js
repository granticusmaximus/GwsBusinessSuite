// Overwatch (Phase 1+2) - a self-contained CesiumJS interop module. Cesium itself is
// loaded from jsdelivr (see OverwatchGrid.razor) rather than vendored into this repo (its
// prebuilt release is 100+ MB of binary/minified assets - not appropriate to commit). jsdelivr
// is already a trusted script-src/style-src/font-src origin in this app's CSP for other
// vendored libs (see Program.cs's own comment), so this crosses no new trust boundary.
//
// CESIUM_BASE_URL must be set before any Cesium API call (not before Cesium.js loads - Cesium.js
// itself only defines the API at parse time, it doesn't fetch anything until first use) so
// Cesium knows where to find its own Workers/Assets/ThirdParty at runtime. This has to happen
// here, in an external file - this app's CSP has no 'unsafe-inline' in script-src, so an inline
// <script> block in the .razor page (the usual place this line lives in Cesium's own getting-
// started docs) would simply never run.
window.CESIUM_BASE_URL = 'https://cdn.jsdelivr.net/npm/cesium@1.144.0/Build/Cesium/';
// In a block, once: this file can run twice (see the guard below), and a top-level const threw
// "already declared" on the second run, on every Overwatch visit (found 12-11-26).
if (window.Cesium && typeof window.Cesium.buildModuleUrl === 'function' && !window.Cesium.buildModuleUrl.__gwsVersioned) {
    const cesiumVersionCacheBuster = 'v=1.144.0';
    const originalBuildModuleUrl = window.Cesium.buildModuleUrl.bind(window.Cesium);
    window.Cesium.buildModuleUrl = function (url) {
        const resolved = originalBuildModuleUrl(url);
        return resolved.includes('?') ? resolved : resolved + '?' + cesiumVersionCacheBuster;
    };
    window.Cesium.buildModuleUrl.__gwsVersioned = true;
}


// A real, confirmed production incident: this <script> tag lives inline in OverwatchGrid.razor's
// own markup (not the shared root layout), and Blazor Web Apps that combine server-side
// prerendering with an InteractiveServer render mode can re-execute an inline <script> tag a
// second time when the interactive circuit takes over from the initial static-rendered page -
// the DOM ends up with only ever one <script> element (the old one is replaced, not duplicated,
// so a simple `document.querySelectorAll(...).length` check reads as 1), but the browser still
// runs this file's top-level code twice. Without this guard, the second run silently overwrites
// window.tacticalGlobe with a brand-new closure holding an empty `viewers` Map, while the FIRST
// run's Cesium Viewer keeps rendering on its own (its render loop and camera.moveEnd listener
// don't care what window.tacticalGlobe currently equals) - orphaned from every future call.
// Confirmed directly on a real affected session: the globe kept panning/zooming and correctly
// reporting camera counts (driven by the orphaned first instance's own listeners), while flyTo/
// setCameraPins/dispose/every toggle silently no-op'd (all of them look up the *current*
// window.tacticalGlobe's own `viewers` Map, which was the fresh, empty second instance) - even
// a bare `tacticalGlobe.dispose('tg-viewport')` had zero visible effect, which would be
// impossible if it were reaching the real, still-rendering Viewer. Guarding the assignment so a
// second execution keeps the first (already-initialized) instance fixes this at the source,
// regardless of why the tag re-executed.
if (!window.tacticalGlobe) {
window.tacticalGlobe = (function () {
    // Overwatch's accent (--ow-accent; slate blue since 04-12-26), read when drawing so the look's
    // own value applies. Status colours (ok/caution/bad) are separate and stay as they are.
    function owAccent() {
        const shell = document.querySelector('.tg-shell') || document.documentElement;
        return getComputedStyle(shell).getPropertyValue('--ow-accent').trim() || '#7fa3d9';
    }
    function owAccentRgba(alpha) {
        const c = Cesium.Color.fromCssColorString(owAccent());
        return 'rgba(' + Math.round(c.red * 255) + ', ' + Math.round(c.green * 255) + ', ' + Math.round(c.blue * 255) + ', ' + alpha + ')';
    }
    const viewers = new Map();
    let streamPanel = null;
    let watchWallPanel = null;
    let incidentPanel = null;
    let aircraftPanel = null;
    let aircraftRequestToken = 0;
    let weatherPanel = null;

    // Camera pins render as billboards (textured quad sprites), not Cesium's `point` graphics
    // (a raw GL_POINTS primitive) - a real, confirmed production incident: on at least one real
    // Mac (both Safari and Chrome, ruling out a single browser engine), `point` entities never
    // rendered at all - zero pixels, zero console errors, zero exceptions - while everything else
    // (imagery tiles, labels, the base globe) rendered correctly. Imagery tiles use the exact same
    // textured-quad rendering path billboards do, which is why they kept working; GL_POINTS is a
    // much less consistently supported primitive across GPU/driver combinations. Confirmed via
    // direct on-device testing: hardware-accelerated WebGL, no extensions (reproduced in
    // Incognito), correct canvas size, `Cesium`/`tacticalGlobe` both loaded - a hand-injected
    // point-graphics test entity still rendered nothing, ruling out data/pipeline causes entirely.
    // Billboards are also what most real Cesium marker examples use in the first place, so this
    // is the actually well-trodden path, not a workaround.
    // White fill + a baked-in outline color, so a runtime `billboard.color` tint (multiplied
    // against the image) recolors only the fill - a near-black outline stays visually near-black
    // under any tint (black * anything is still ~black), and a bright outline stays legible too.
    // Option B, Holo Wireframe (19-11-26, Grant: the web and Mac Overwatch identical). One look,
    // the numbers in OverwatchMapLook.cs and here (a test keeps them equal), drawn the same way
    // by the Mac's MapKit view: a black-green globe, faint land with glowing coastlines from
    // /data/overwatch-land.json, a 15-degree grid, and Esri's dark street map under a green wash
    // fading in as the camera comes down from HOLO.streetsBelowMetres to HOLO.streetsFullMetres.
    const HOLO = {
        green: '#7fa3d9',
        globe: '#040c16',
        landAlpha: 0.07,
        coastAlpha: 0.9,
        gridAlpha: 0.14,
        gridStep: 15,
        streetsBelowMetres: 400000,
        streetsFullMetres: 60000,
        streetAlpha: 0.95,
        washAlpha: 0.32
    };

    // How much of the street map shows at a camera height: 0 above streetsBelowMetres, 1 below
    // streetsFullMetres (OverwatchMapLook.StreetShare does the same on the Mac).
    function holoStreetShare(heightMetres) {
        return Math.max(0, Math.min(1, (HOLO.streetsBelowMetres - heightMetres) / (HOLO.streetsBelowMetres - HOLO.streetsFullMetres)));
    }

    // Night Ops zoom stages (20-11-26; OverwatchMapLook.Stage on the Mac).
    const STAGES = { orbitAboveMetres: 2000000, regionalAboveMetres: 50000, approachAboveMetres: 5000 };
    // The sun for the HUD (Night Ops phase 4, 20-11-26; OverwatchMapLook.SunPosition on the Mac).
    function sunPosition(date, lat, lon) {
        const rad = Math.PI / 180, d = date.getTime() / 86400000 - 10957.5;
        const g = (357.529 + 0.98560028 * d) * rad, q = 280.459 + 0.98564736 * d;
        const L = (q + 1.915 * Math.sin(g) + 0.020 * Math.sin(2 * g)) * rad, e = (23.439 - 0.00000036 * d) * rad;
        const ra = Math.atan2(Math.cos(e) * Math.sin(L), Math.cos(L)), dec = Math.asin(Math.sin(e) * Math.sin(L));
        const gmst = ((18.697374558 + 24.06570982441908 * d) % 24 + 24) % 24, ha = (gmst * 15 + lon) * rad - ra, la = lat * rad;
        const el = Math.asin(Math.sin(la) * Math.sin(dec) + Math.cos(la) * Math.cos(dec) * Math.cos(ha));
        const az = Math.atan2(-Math.sin(ha), Math.tan(dec) * Math.cos(la) - Math.sin(la) * Math.cos(ha));
        return { az: (az / rad + 360) % 360, el: el / rad };
    }

    // One HUD line from the camera: heading, tilt, altitude, ground height and place at the centre of
    // the view, and the sun there. At most every 150 ms; called from the holo look's camera handler.
    let lastReadout = 0;
    const GROUND_MIN = -500, GROUND_MAX = 9000;
    function updateReadout(viewer, height) {
        const now = Date.now();
        if (now - lastReadout < 150) return;
        lastReadout = now;
        const out = document.getElementById('tg-readout');
        if (!out) return;
        const camera = viewer.camera, canvas = viewer.scene.canvas;
        const heading = Math.round((Cesium.Math.toDegrees(camera.heading) + 360) % 360);
        const tilt = Math.round(90 + Cesium.Math.toDegrees(camera.pitch));
        let lat = Cesium.Math.toDegrees(camera.positionCartographic.latitude), lon = Cesium.Math.toDegrees(camera.positionCartographic.longitude), ground = null;
        const centre = camera.pickEllipsoid(new Cesium.Cartesian2(canvas.clientWidth / 2, canvas.clientHeight / 2), viewer.scene.globe.ellipsoid);
        if (centre) {
            const place = Cesium.Cartographic.fromCartesian(centre);
            lat = Cesium.Math.toDegrees(place.latitude);
            lon = Cesium.Math.toDegrees(place.longitude);
            const h = viewer.scene.globe.getHeight(place);
            // While terrain tiles load, getHeight can hit a tile's skirt and answer tens of km below
            // ground (the readout showed "GND -21443 m" over Atlanta, 21-11-26). No land is below the
            // Dead Sea (about -430 m) or above Everest, so anything outside that is left out.
            if (typeof h === 'number' && isFinite(h) && h >= GROUND_MIN && h <= GROUND_MAX) ground = Math.round(h);
        }
        writeReadout(out, heading, tilt, height, ground, lat, lon);
    }

    // The readout line and night mode, from either map: the globe above, or the Mac's Apple map's
    // camera reports (showNativeCamera). ground is null where the map can't give it.
    function writeReadout(out, heading, tilt, height, ground, lat, lon) {
        const alt = height >= 10000 ? (height / 1000).toFixed(height >= 100000 ? 0 : 1) + ' km' : Math.round(height) + ' m';
        const sun = sunPosition(new Date(), lat, lon);
        const parts = ['HDG ' + String(heading).padStart(3, '0') + '°'];
        if (tilt > 5) parts.push('TILT ' + tilt + '°');
        parts.push('ALT ' + alt);
        if (ground !== null) parts.push('GND ' + ground + ' m');
        parts.push(Math.abs(lat).toFixed(3) + (lat >= 0 ? ' N ' : ' S ') + Math.abs(lon).toFixed(3) + (lon >= 0 ? ' E' : ' W'));
        parts.push('SUN ' + Math.round(sun.az) + '°/' + Math.round(sun.el) + '°');
        out.textContent = parts.join(' · ');
        // Night mode (phase 5): below civil twilight at the centre of the view, the map dims and the
        // grain strengthens (CSS on data-ow-night). No lighting shader: WebKit can't compile it.
        const shell = out.closest('.tg-shell');
        if (shell) shell.dataset.owNight = sun.el < -6 ? 'night' : sun.el < 0 ? 'dusk' : 'day';
    }

    function zoomStage(heightMetres) {
        if (heightMetres > STAGES.orbitAboveMetres) return 'orbit';
        if (heightMetres > STAGES.regionalAboveMetres) return 'regional';
        if (heightMetres > STAGES.approachAboveMetres) return 'approach';
        return 'ground';
    }

    // Focus one layer (19-11-26; OverwatchFocus.cs): every other 'tg-' layer dims to a quarter,
    // the same as the Mac map. spec: { web: ['tg-world-news', ...], native: [...] }, or null to end it.
    // Each dimmed entity keeps its own colours (_tgUndim) so ending the focus puts them back, and
    // entities a layer adds while dimmed are dimmed as they arrive.
    const FOCUS_DIM = 0.25;
    const focusExempt = new Set(['tg-holo-land', 'tg-measure', 'tg-line-of-sight']);
    function dimColor(property, factor) {
        if (!property) return property;
        const value = typeof property.getValue === 'function' ? property.getValue(Cesium.JulianDate.now()) : property;
        return value instanceof Cesium.Color ? value.withAlpha(value.alpha * factor) : property;
    }
    function dimEntity(entity) {
        if (entity._tgUndim) return;
        const saved = {};
        if (entity.billboard) { saved.billboard = entity.billboard.color; entity.billboard.color = dimColor(entity.billboard.color || Cesium.Color.WHITE, FOCUS_DIM); }
        if (entity.point) { saved.point = entity.point.color; entity.point.color = dimColor(entity.point.color || Cesium.Color.WHITE, FOCUS_DIM); }
        if (entity.label) { saved.label = entity.label.fillColor; entity.label.fillColor = dimColor(entity.label.fillColor || Cesium.Color.WHITE, FOCUS_DIM); }
        if (entity.polyline && entity.polyline.material instanceof Cesium.ColorMaterialProperty) { saved.polyline = entity.polyline.material; entity.polyline.material = new Cesium.ColorMaterialProperty(dimColor(entity.polyline.material.color, FOCUS_DIM)); }
        if (entity.polygon && entity.polygon.material instanceof Cesium.ColorMaterialProperty) { saved.polygon = entity.polygon.material; entity.polygon.material = new Cesium.ColorMaterialProperty(dimColor(entity.polygon.material.color, FOCUS_DIM)); }
        entity._tgUndim = saved;
    }
    function undimEntity(entity) {
        const saved = entity._tgUndim;
        if (!saved) return;
        if ('billboard' in saved && entity.billboard) entity.billboard.color = saved.billboard;
        if ('point' in saved && entity.point) entity.point.color = saved.point;
        if ('label' in saved && entity.label) entity.label.fillColor = saved.label;
        if ('polyline' in saved && entity.polyline) entity.polyline.material = saved.polyline;
        if ('polygon' in saved && entity.polygon) entity.polygon.material = saved.polygon;
        delete entity._tgUndim;
    }
    function focusLayer(spec, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || entry.viewer.isDestroyed()) return;
        const keep = new Set(spec && spec.web ? spec.web : []);
        const sources = entry.viewer.dataSources;
        for (let i = 0; i < sources.length; i++) {
            const source = sources.get(i);
            const name = source.name || '';
            if (!name.startsWith('tg-') || focusExempt.has(name)) continue;
            const dim = spec !== null && spec !== undefined && !keep.has(name);
            if (source._tgFocusListener) { source._tgFocusListener(); source._tgFocusListener = null; }
            source.entities.values.forEach(dim ? dimEntity : undimEntity);
            if (dim) source._tgFocusListener = source.entities.collectionChanged.addEventListener(function (_, added) { added.forEach(dimEntity); });
        }
        entry.viewer.scene.requestRender();
    }

    const ORBIT_FOV = { nearMetres: 3000000, farMetres: 12000000, nearDegrees: 60, farDegrees: 42 };
    function orbitFov(height) {
        const t = Math.min(1, Math.max(0, (height - ORBIT_FOV.nearMetres) / (ORBIT_FOV.farMetres - ORBIT_FOV.nearMetres)));
        return Cesium.Math.toRadians(ORBIT_FOV.nearDegrees + (ORBIT_FOV.farDegrees - ORBIT_FOV.nearDegrees) * t);
    }

    // The night side (27-11-26, Grant: like the Mac's Apple globe). Cesium's globe lighting darkens
    // the side of the Earth away from the sun. (City lights over it, a Black Marble layer with
    // nightAlpha, didn't show in this Cesium build; not done.)
    // Only in Chrome, Edge and Firefox: WebKit (Safari, every iOS browser, the PWA on an iPhone and
    // the Mac app's web view) can't compile Cesium's lighting shaders. If a browser still can't,
    // onRenderError switches it off and keeps the globe.
    function canLightGlobe() {
        if (window.__gwsMacCatalystWebView === true) return false;
        const ua = navigator.userAgent || '';
        if (/CriOS|FxiOS|EdgiOS/.test(ua)) return false;
        return /Chrome\/|Chromium\/|Edg\/|Firefox\//.test(ua);
    }

    async function applyHoloLook(viewer, streets) {
        const scene = viewer.scene;
        const green = Cesium.Color.fromCssColorString(HOLO.green);
        try {
            scene.backgroundColor = Cesium.Color.fromCssColorString('#020604');
            scene.globe.baseColor = Cesium.Color.fromCssColorString(HOLO.globe);
            scene.globe.showGroundAtmosphere = false;
            // Lighting fades in from the regional stage out (cities stay the plain street map).
            const lightGlobe = canLightGlobe();
            scene.globe.enableLighting = lightGlobe;
            if (lightGlobe) {
                scene.globe.lightingFadeOutDistance = 600000;
                scene.globe.lightingFadeInDistance = 3000000;
            }
            if (scene.skyBox) scene.skyBox.show = false;
            if (scene.sun) scene.sun.show = false;
            if (scene.moon) scene.moon.show = false;
        } catch (err) {
            console.warn('Overwatch: the holo globe settings could not be applied', err);
        }
        let wash = null;
        try {
            const canvas = document.createElement('canvas');
            canvas.width = 1;
            canvas.height = 1;
            const ctx = canvas.getContext('2d');
            ctx.fillStyle = HOLO.green;
            ctx.fillRect(0, 0, 1, 1);
            wash = viewer.imageryLayers.addImageryProvider(await Cesium.SingleTileImageryProvider.fromUrl(canvas.toDataURL()));
            wash.alpha = 0;
        } catch (err) {
            console.warn('Overwatch: the street tint could not be added', err);
        }
        const land = new Cesium.CustomDataSource('tg-holo-land');
        const landPolygons = [];
        try {
            const response = await fetch('/data/overwatch-land.json', { cache: 'force-cache' });
            const data = await response.json();
            (data.rings || []).forEach(function (ring) {
                const flat = [];
                ring.forEach(function (point) { flat.push(point[0], point[1]); });
                const positions = Cesium.Cartesian3.fromDegreesArray(flat);
                landPolygons.push(land.entities.add({ polygon: { hierarchy: positions, material: green.withAlpha(HOLO.landAlpha), height: 0, outline: false } }));
                land.entities.add({ polyline: { positions: positions, width: 2, arcType: Cesium.ArcType.GEODESIC,
                    material: new Cesium.PolylineGlowMaterialProperty({ glowPower: 0.25, color: green.withAlpha(HOLO.coastAlpha) }) } });
            });
        } catch (err) {
            console.warn('Overwatch: the coastlines could not be loaded', err);
        }
        const gridLines = [];
        for (let lon = -180; lon < 180; lon += HOLO.gridStep) {
            gridLines.push(land.entities.add({ polyline: { positions: Cesium.Cartesian3.fromDegreesArray([lon, -85, lon, 0, lon, 85]), width: 1,
                arcType: Cesium.ArcType.GEODESIC, material: green.withAlpha(HOLO.gridAlpha) } }));
        }
        for (let lat = -75; lat <= 75; lat += HOLO.gridStep) {
            const line = [];
            for (let lon = -180; lon <= 180; lon += 5) line.push(lon, lat);
            gridLines.push(land.entities.add({ polyline: { positions: Cesium.Cartesian3.fromDegreesArray(line), width: 1,
                arcType: Cesium.ArcType.RHUMB, material: green.withAlpha(HOLO.gridAlpha) } }));
        }
        await viewer.dataSources.add(land);
        const shell = viewer.container && viewer.container.closest ? viewer.container.closest('.tg-shell') : null;
        const stageName = document.getElementById('tg-stage-name');
        const isMacCatalyst = window.__gwsMacCatalystWebView === true;
        const fade = function () {
            const height = viewer.camera.positionCartographic.height;
            const share = holoStreetShare(height);
            const stage = zoomStage(height);
            // The Mac look (27-11-26): seen from orbit, Apple's globe fills about 1.5 times as much of the
            // view as Cesium's at the same height (city views already match). The lens narrows from 60
            // degrees at 3,000 km to 42 at 12,000 km and above, so the whole Earth looks the same size.
            if (viewer.camera.frustum && viewer.camera.frustum.fov !== undefined) {
                viewer.camera.frustum.fov = orbitFov(height);
            }
            onStageChanged(stage);
            if (shell && shell.dataset.owStage !== stage) {
                shell.dataset.owStage = stage;
                if (stageName) stageName.textContent = stage.toUpperCase();
            }
            updateReadout(viewer, height);
            // The Mac look (26-11-26, Grant: the Mac app's globe is the reference). Standard and Night
            // Ops are Apple's globe as the Mac shows it: real imagery in natural colour with the sky's
            // atmosphere and stars, the glowing green coastlines and borders on top (no green land
            // fill, no grid), and from 400 km down the green-washed street map fading in, with the roads
            // overlay faint and fading as it does. Satellite is imagery at every height with roads and names, like
            // Apple's hybrid map. Holo Earth keeps its toned imagery, grid and wash.
            const satellite = holo.look === 'satellite';
            const holoEarth = holo.look === 'holo-earth';
            const showEarthAtmosphere = !isMacCatalyst;
            try {
                scene.globe.showGroundAtmosphere = showEarthAtmosphere;
                if (scene.skyAtmosphere) scene.skyAtmosphere.show = showEarthAtmosphere;
                if (scene.skyBox) scene.skyBox.show = showEarthAtmosphere;
                scene.fog.enabled = showEarthAtmosphere;
                scene.fog.renderable = showEarthAtmosphere;
            } catch (err) { /* best effort */ }
            landPolygons.forEach(function (poly) { poly.show = false; });
            gridLines.forEach(function (line) { line.show = holoEarth; });
            if (streets) streets.alpha = (satellite || holoEarth) ? 0 : share * HOLO.streetAlpha;
            // The street map is the base layer, under the imagery: the imagery fades out as it fades in.
            if (holo.imagery) holo.imagery.alpha = (satellite || holoEarth) ? 1 : 1 - share;
            if (scene.globe.enableLighting) viewer.clock.currentTime = Cesium.JulianDate.now(); // the sun where it is now
            if (wash) wash.alpha = satellite ? 0 : holoEarth ? 0.08 + share * 0.12 : share * HOLO.washAlpha;
            land.show = !satellite && (holoEarth || share < 0.98);
            // Names and roads as Apple's map shows them over its globe: place names until the street map
            // is fully in, roads faintly (full strength in Satellite and Holo Earth).
            if (holo.labels) {
                const overImagery = satellite || holoEarth || share < 0.98;
                holo.labels.places.show = overImagery;
                holo.labels.roads.show = overImagery;
                holo.labels.roads.alpha = satellite || holoEarth ? 1 : 0.45 * (1 - share);
            }
            scene.requestRender();
        };
        const holo = { look: 'night-ops', imagery: null, labels: null, fade: fade };
        viewer._tgHolo = holo;
        viewer.camera.percentageChanged = 0.05;
        viewer.camera.changed.addEventListener(fade);
        fade();
        return land;
    }

    // Camera pins by what the camera offers (19-11-26, camera availability phase 3), as the Mac
    // draws them (26-11-26): camera, video camera, or a dim warning when found not working; the red
    // alert disc inside a weather alert; the bright rim when selected for the watch wall.
    function cameraPinImage(pin, selected, alert) {
        const style = macMarker(alert ? 'setCameraAlertHighlights' : 'setCameraPins', pin || {});
        return macDisc(style.symbol, style.tone, style.prominent, selected);
    }

    // What's left of the Night Ops kit (20-11-26) after the Mac-look discs (26-11-26): the thermal
    // glows, and the dots and wedges of the tools (route stops, route conditions, measure points).
    // Each is drawn to a canvas once and cached; billboard.color tints the white shape. A faint
    // backing disc keeps the whole square clickable (Cesium drops fully transparent pixels when picking).
    const GLYPH_SIZE = 48;
    const GLYPH_EDGE = '#05080a';
    const markerGlyphs = new Map();

    function glyphSolid(ctx, edge, width) {
        ctx.fillStyle = '#ffffff';
        ctx.fill();
        ctx.lineJoin = 'round';
        ctx.lineWidth = width || 3;
        ctx.strokeStyle = edge || GLYPH_EDGE;
        ctx.stroke();
    }

    function glyphText(ctx, text, size, y) {
        ctx.fillStyle = GLYPH_EDGE;
        ctx.font = 'bold ' + size + 'px "IBM Plex Mono", ui-monospace, monospace';
        ctx.textAlign = 'center';
        ctx.textBaseline = 'middle';
        ctx.fillText(text, 0, y || 1);
    }

    function polygonPath(ctx, points) {
        ctx.beginPath();
        points.forEach(function (p, i) { if (i === 0) ctx.moveTo(p[0], p[1]); else ctx.lineTo(p[0], p[1]); });
        ctx.closePath();
    }

    function markerGlyph(name) {
        const key = name;
        const cached = markerGlyphs.get(key);
        if (cached) return cached;
        const canvas = document.createElement('canvas');
        canvas.width = canvas.height = GLYPH_SIZE;
        const ctx = canvas.getContext('2d');
        ctx.translate(GLYPH_SIZE / 2, GLYPH_SIZE / 2);
        ctx.beginPath();
        ctx.arc(0, 0, GLYPH_SIZE / 2 - 1, 0, Math.PI * 2);
        ctx.fillStyle = 'rgba(255, 255, 255, 0.02)';
        ctx.fill();
        drawGlyph(ctx, name);
        const image = canvas.toDataURL();
        markerGlyphs.set(key, image);
        return image;
    }

    // Tactical glyph nodes (approved by Grant 12-12-26), the same on the Mac's map and here: each thing
    // has its own glyph from one catalogue (OverwatchGlyphs.cs, generated into overwatch-glyphs.js), inside
    // a frame for its kind (circle moves, square is fixed, diamond is a threat, hexagon is your own work),
    // with corner brackets when prominent or selected and a leader line along a reported heading.
    // macMarker is NativeShapes.Marker line for line (same operation names, same item fields), and
    // MAC_TONES is NativeShapes.ToneHex; OverwatchNightOpsMarkerTests and the browser tests check both.
    // Read when a node is drawn, not when this script loads: the script must load (and report a missing
    // Cesium) even if overwatch-glyphs.js didn't arrive.
    const GLYPHS = new Proxy({}, { get: function (_, key) { return (window.gwsOverwatchGlyphs || {})[key]; } });
    const MAC_TONES = { Red: '#ff3b3b', Orange: '#ffb000', Yellow: '#ffb000', Gray: '#5f8f74' };
    const MAC_GREEN = '#7fa3d9';
    const MAC_BRIGHT = '#dbe6f5';
    function macToneHex(tone) { return MAC_TONES[tone] || MAC_GREEN; }

    function macText(item, key) {
        const value = item ? item[key] : null;
        return value === null || value === undefined ? null : String(value).trim().toLowerCase();
    }
    function macHasHeading(item) {
        const value = item ? item.heading : null;
        if (typeof value === 'number') return Number.isFinite(value);
        if (typeof value === 'string') return value.trim() !== '' && Number.isFinite(Number(value));
        return false;
    }
    function macStyle(symbol, tone, prominent, leader) { return { symbol: symbol, tone: tone, prominent: !!prominent, leader: !!leader }; }

    function macMarker(operation, item) {
        const kind = macText(item, 'kind');
        const category = macText(item, 'category');
        const type = macText(item, 'type');
        const major = macText(item, 'severity') === 'major';
        const moderate = macText(item, 'severity') === 'moderate';
        const severityTone = major ? 'Red' : moderate ? 'Orange' : 'Yellow';
        const filled = function (key) { const v = macText(item, key); return v !== null && v !== ''; };
        if (operation === 'setTimeMachine') {
            switch (category) {
                case 'aircraft': return macStyle('aircraft', 'Cyan');
                case 'ship': return macStyle('ship', 'Orange');
                case 'outage': return macStyle('power', 'Pink');
                case 'earthquake': return macStyle('quake', 'Red');
                case 'crash': return macStyle('crash', 'Red');
                case 'closure': return macStyle('closure', 'Red');
                default: return macStyle('history', 'Gray');
            }
        }
        switch (operation) {
            case 'setCameraPins':
                if (macText(item, 'state') === 'unavailable') return macStyle('cam-off', 'Gray');
                if (macText(item, 'mode') === 'livevideo') return macStyle('live', 'Teal');
                return macStyle('camera', 'Green');
            case 'setCameraAlertHighlights': return macStyle('cam-alert', 'Red', true);
            case 'setAircraft':
                if (filled('emergency')) return macStyle('aircraft', 'Red', true, macHasHeading(item));
                if (filled('sanctioned')) return macStyle('sanctioned', 'Red', true);
                return macStyle('aircraft', 'Cyan', false, macHasHeading(item));
            case 'setShips': {
                if (filled('sanctioned')) return macStyle('sanctioned', 'Red', true);
                if (filled('dark')) return macStyle('dark', 'Gray', true);
                const ship = function () {
                    switch (type) {
                        case 'sailing': case 'pleasure craft': return macStyle('sailboat', 'Orange');
                        case 'cargo': return macStyle('cargo', 'Orange');
                        case 'tanker': return macStyle('tanker', 'Orange');
                        case 'search and rescue': return macStyle('rescue', 'Red', true);
                        case 'medical': return macStyle('medical', 'Red', true);
                        case 'military': case 'law enforcement': return macStyle('patrol', 'Gray', true);
                        default: return macStyle('ship', 'Orange');
                    }
                }();
                ship.leader = macHasHeading(item);
                return ship;
            }
            case 'setWorldNews': return macStyle('news', 'Purple');
            case 'setTrafficIncidents':
                switch (category) {
                    case 'crash': return macStyle('crash', severityTone, major);
                    case 'closure': return macStyle('closure', 'Red', true);
                    case 'roadwork': return macStyle('roadwork', severityTone, major);
                    case 'event': return macStyle('crowd', severityTone, major);
                    default: return macStyle('caution', severityTone, major);
                }
            case 'setRoadWeather': return macStyle('road-wx', 'Blue');
            case 'setMessageSigns': return macStyle('sign', 'Orange');
            case 'setAirQuality': return macStyle('aqi', 'Green');
            case 'setPowerOutages': return macStyle('power', 'Pink', major);
            case 'setInternetOutages': return macStyle('internet', 'Red', major);
            case 'setAirportStatus': return macStyle('airport', severityTone, major);
            case 'setChokepoints': return macStyle('strait', severityTone, major);
            case 'setWeatherWarnings': return macStyle('storm', severityTone, major);
            case 'setTravelAdvice': return macStyle('travel', severityTone, major);
            case 'setFireHotspots': return macStyle('fire', 'Red', major);
            case 'setSurveillance': return macStyle('eye', severityTone, major);
            case 'setC2Servers': return macStyle('server', severityTone, major);
            case 'setInfrastructure': return macStyle('power', 'Blue', major);
            case 'setCaseCountries': return macStyle('cases', 'Purple');
            case 'setPeopleCountries': return macStyle('people', severityTone, major);
            case 'setConflict': return kind === 'conflict-confirmed' ? macStyle('target', 'Red', major) : macStyle('scope', 'Red', major);
            case 'setHumanitarian': return macStyle('aid', 'Red', major);
            case 'setSatellites': return macStyle('satellite', 'Cyan');
            case 'setConvergence': return macStyle('converge', 'Orange', true);
            case 'setCoverageMarkers': return macStyle('coverage', 'Teal');
            case 'setMapNotes': return macStyle('note', 'Yellow');
            case 'setStreetViewMarker': return macStyle('streetview', 'Blue', true);
            case 'setPhoto': return macStyle('photo', 'Green', true);
            case 'setWeatherAlerts': return macStyle('storm', 'Red', major);
            case 'setHazards':
                switch (kind) {
                    case 'earthquake': return macStyle('quake', severityTone, major);
                    case 'wildfire': case 'hotspot': return macStyle('wildfire', severityTone, major);
                    case 'river': case 'flood': return macStyle('flood', severityTone, major);
                    case 'cyclone': return macStyle('cyclone', severityTone, major);
                    case 'volcano': return macStyle('volcano', severityTone, major);
                    case 'drought': return macStyle('drought', severityTone, major);
                    case 'landslide': return macStyle('landslide', severityTone, major);
                    case 'dust': return macStyle('dust', severityTone, major);
                    case 'ice': return macStyle('ice', severityTone, major);
                    default: return macStyle('caution', severityTone, major);
                }
            default: return macStyle('pin', 'Yellow');
        }
    }

    // Drawn at twice the size so nodes stay sharp on Retina screens; Cesium shows them at width x height.
    const MAC_SCALE = 2;
    const macImages = new Map();
    const macPaths = new Map();
    function macCanvas(width, height) {
        const canvas = document.createElement('canvas');
        canvas.width = Math.ceil(width * MAC_SCALE);
        canvas.height = Math.ceil(height * MAC_SCALE);
        const ctx = canvas.getContext('2d');
        ctx.scale(MAC_SCALE, MAC_SCALE);
        return { canvas: canvas, ctx: ctx };
    }
    function macPath(d) {
        let path = macPaths.get(d);
        if (!path) { path = new Path2D(d); macPaths.set(d, path); }
        return path;
    }
    function macGlyph(symbol) { return GLYPHS.glyphs[symbol] || GLYPHS.glyphs[GLYPHS.fallback]; }
    // The node's drawn size in pixels; one with a leader sits on the bigger box so the line fits turned.
    function macDiscSize(prominent, leader) {
        const pixels = prominent ? GLYPHS.prominentPixels : GLYPHS.pixels;
        return leader ? pixels * GLYPHS.movingBox / GLYPHS.box : pixels;
    }
    // MapDelegate.Node on the Mac: dark core, hairline frame in the tone, brackets, leader, glyph.
    function drawMacDisc(ctx, x, y, symbol, tone, prominent, selected, leader) {
        const size = macDiscSize(prominent, leader);
        const unit = size / (leader ? GLYPHS.movingBox : GLYPHS.box);
        const colour = macToneHex(tone);
        const glyph = macGlyph(symbol);
        ctx.save();
        ctx.translate(x, y);
        ctx.scale(unit, unit);
        if (leader) ctx.translate((GLYPHS.movingBox - GLYPHS.box) / 2, (GLYPHS.movingBox - GLYPHS.box) / 2);
        const frame = macPath(GLYPHS.frames[glyph.frame]);
        ctx.fillStyle = GLYPHS.core;
        ctx.fill(frame);
        ctx.lineJoin = 'miter';
        ctx.lineCap = 'butt';
        ctx.lineWidth = selected ? GLYPHS.selectedRingWidth : GLYPHS.ringWidth;
        ctx.strokeStyle = selected ? GLYPHS.bright : colour;
        ctx.stroke(frame);
        if (prominent || selected) {
            ctx.lineWidth = GLYPHS.bracketWidth;
            ctx.stroke(macPath(GLYPHS.brackets));
        }
        if (leader) {
            ctx.lineWidth = GLYPHS.leaderWidth;
            ctx.strokeStyle = colour;
            ctx.stroke(macPath(GLYPHS.leader));
        }
        const place = GLYPHS.placement[glyph.frame];
        ctx.translate(place[0], place[1]);
        ctx.scale(place[2], place[2]);
        ctx.lineCap = 'round';
        ctx.lineJoin = 'round';
        glyph.parts.forEach(function (part) {
            if (part[1] > 0) {
                ctx.lineWidth = part[1];
                ctx.strokeStyle = colour;
                ctx.stroke(macPath(part[0]));
            } else {
                ctx.fillStyle = colour;
                ctx.fill(macPath(part[0]), 'evenodd');
            }
        });
        ctx.restore();
    }
    // The node for a style (selected adds the bright frame and brackets).
    function macDisc(symbol, tone, prominent, selected, leader) {
        const key = 'disc|' + symbol + '|' + tone + '|' + !!prominent + '|' + !!selected + '|' + !!leader;
        const cached = macImages.get(key);
        if (cached) return cached;
        const size = macDiscSize(prominent, leader);
        const drawing = macCanvas(size, size);
        drawMacDisc(drawing.ctx, 0, 0, symbol, tone, prominent, selected, leader);
        const image = drawing.canvas.toDataURL();
        macImages.set(key, image);
        return image;
    }
    // Close in (12-12-26): NativeShapes.Tag and ShowsSilhouette, line for line.
    function macTag(operation, item) {
        const number = function (key) { const n = Number(item && item[key]); return item && item[key] !== null && item[key] !== '' && Number.isFinite(n) && n >= 0 ? n : null; };
        const parts = [];
        if (operation === 'setAircraft') {
            const feet = number('altitudeFeet');
            if (feet !== null) parts.push(feet >= 18000 ? 'FL' + String(Math.round(feet / 100)).padStart(3, '0') : (Math.round(feet / 100) * 100).toLocaleString('en-US') + 'FT');
            const knots = number('speedKnots');
            if (knots !== null) parts.push(Math.round(knots) + 'KT');
        } else if (operation === 'setShips') {
            const knots = number('speedKnots');
            if (knots !== null) parts.push(Math.round(knots) + 'KN');
        }
        return parts.length ? parts.join(' ') : null;
    }
    function macShowsSilhouette(style) { return style.leader && !style.prominent; }
    function macIsClose(entry) {
        const camera = entry && entry.viewer && entry.viewer.camera;
        const height = camera && camera.positionCartographic ? camera.positionCartographic.height : Infinity;
        return height < GLYPHS.closeMetres;
    }
    // The bare glyph, edged in near-black so it reads on any map (MapDelegate.Silhouette).
    function macSilhouette(symbol, tone) {
        const key = 'silhouette|' + symbol + '|' + tone;
        const cached = macImages.get(key);
        if (cached) return cached;
        const size = GLYPHS.silhouettePixels;
        const drawing = macCanvas(size, size);
        const ctx = drawing.ctx;
        const unit = size / 24;
        ctx.scale(unit, unit);
        ctx.lineJoin = 'round';
        ctx.lineCap = 'round';
        macGlyph(symbol).parts.forEach(function (part) {
            const path = macPath(part[0]);
            ctx.strokeStyle = GLYPHS.silhouetteEdge;
            ctx.lineWidth = (part[1] > 0 ? part[1] : 0) + GLYPHS.silhouetteEdgeWidth * 2 / unit;
            ctx.stroke(path);
        });
        macGlyph(symbol).parts.forEach(function (part) {
            const path = macPath(part[0]);
            if (part[1] > 0) { ctx.lineWidth = part[1]; ctx.strokeStyle = macToneHex(tone); ctx.stroke(path); }
            else { ctx.fillStyle = macToneHex(tone); ctx.fill(path, 'evenodd'); }
        });
        const image = drawing.canvas.toDataURL();
        macImages.set(key, image);
        return image;
    }
    // A moving thing's tag as a label beside it, in its tone.
    function macTagLabel(text, tone, position) {
        return {
            position: position, text: text,
            font: '600 ' + GLYPHS.tagFontPixels + 'px Menlo, "SF Mono", ui-monospace, monospace',
            fillColor: Cesium.Color.fromCssColorString(macToneHex(tone)),
            showBackground: true, backgroundColor: Cesium.Color.fromCssColorString(GLYPHS.core).withAlpha(0.85),
            backgroundPadding: new Cesium.Cartesian2(4, 2),
            horizontalOrigin: Cesium.HorizontalOrigin.LEFT, verticalOrigin: Cesium.VerticalOrigin.CENTER,
            pixelOffset: new Cesium.Cartesian2(GLYPHS.silhouettePixels / 2 + 4, 0), disableDepthTestDistance: 0
        };
    }

    // A crowd as one box with "×N" in monospace (MapDelegate.CountBox, OverwatchGlyphs.Cluster*).
    function macCountFont() { return 'bold ' + GLYPHS.clusterFontPixels + 'px Menlo, "SF Mono", ui-monospace, monospace'; }
    function macCountText(count) { return '×' + count; }
    function macCountWidth(count) { return 14 + 7 * macCountText(count).length; }
    function macCountDisc(count) {
        const text = macCountText(count);
        const key = 'count|' + text;
        const cached = macImages.get(key);
        if (cached) return cached;
        const width = macCountWidth(count);
        const height = GLYPHS.clusterHeight;
        const drawing = macCanvas(width, height);
        const ctx = drawing.ctx;
        ctx.fillStyle = GLYPHS.core;
        ctx.fillRect(1, 1, width - 2, height - 2);
        ctx.lineWidth = GLYPHS.ringWidth;
        ctx.strokeStyle = MAC_GREEN;
        ctx.strokeRect(1, 1, width - 2, height - 2);
        ctx.fillStyle = MAC_GREEN;
        ctx.font = macCountFont();
        ctx.textAlign = 'center';
        ctx.textBaseline = 'middle';
        ctx.fillText(text, width / 2, height / 2 + 0.5);
        const image = drawing.canvas.toDataURL();
        macImages.set(key, image);
        return image;
    }
    // A callout (OverwatchCallouts): the disc with a dark box beside it in Menlo Bold, the box's rim in
    // the severity colour or the bright green (MapDelegate.CalloutImage). Returns the image, its size
    // and the disc's width, so the billboard can be offset to keep the disc on the place.
    const MAC_CALLOUT_FONT = 'bold 10px Menlo, "SF Mono", ui-monospace, monospace';
    function macCallout(symbol, tone, prominent, text) {
        const key = 'callout|' + symbol + '|' + tone + '|' + !!prominent + '|' + text;
        const cached = macImages.get(key);
        if (cached) return cached;
        const disc = macDiscSize(prominent, false);
        const measure = document.createElement('canvas').getContext('2d');
        measure.font = MAC_CALLOUT_FONT;
        const boxWidth = Math.ceil(measure.measureText(text).width) + 14;
        const boxHeight = 12 + 8;
        const gap = 8;
        const width = disc + gap + boxWidth;
        const height = Math.max(disc, boxHeight);
        const drawing = macCanvas(width, height);
        const ctx = drawing.ctx;
        drawMacDisc(ctx, 0, (height - disc) / 2, symbol, tone, prominent, false, false);
        const colour = tone === 'Red' || tone === 'Orange' || tone === 'Yellow' ? macToneHex(tone) : MAC_BRIGHT;
        const boxX = disc + gap, boxY = (height - boxHeight) / 2;
        ctx.globalAlpha = 0.88;
        ctx.fillStyle = '#020c07';
        ctx.fillRect(boxX, boxY, boxWidth, boxHeight);
        ctx.globalAlpha = 0.7;
        ctx.lineWidth = 0.8;
        ctx.strokeStyle = colour;
        ctx.strokeRect(boxX, boxY, boxWidth, boxHeight);
        ctx.globalAlpha = 1;
        ctx.fillStyle = colour;
        ctx.font = MAC_CALLOUT_FONT;
        ctx.textAlign = 'left';
        ctx.textBaseline = 'middle';
        ctx.fillText(text, boxX + 7, boxY + boxHeight / 2 + 0.5);
        const result = { image: drawing.canvas.toDataURL(), width: width, height: height, disc: disc };
        macImages.set(key, result);
        return result;
    }
    // The billboard for an item on a layer: { image, width, height, color, pixelOffset? }. options:
    // { selected, callout } (callout defaults to item.callout).
    function macPin(operation, item, options) {
        const style = macMarker(operation, item);
        const callout = options && 'callout' in options ? options.callout : item && item.callout;
        if (callout) {
            const drawn = macCallout(style.symbol, style.tone, style.prominent, String(callout));
            return {
                image: drawn.image, width: drawn.width, height: drawn.height, color: Cesium.Color.WHITE,
                pixelOffset: new Cesium.Cartesian2((drawn.width - drawn.disc) / 2, 0)
            };
        }
        const size = macDiscSize(style.prominent, style.leader);
        return { image: macDisc(style.symbol, style.tone, style.prominent, options && options.selected, style.leader), width: size, height: size, color: Cesium.Color.WHITE };
    }
    // The cluster billboard as the Mac's count disc.
    function styleMacCluster(clusteredEntities, cluster) {
        const count = clusteredEntities.length;
        cluster.billboard.show = true;
        cluster.billboard.image = macCountDisc(count);
        cluster.billboard.width = macCountWidth(count);
        cluster.billboard.height = GLYPHS.clusterHeight;
        cluster.billboard.color = Cesium.Color.WHITE;
        cluster.billboard.disableDepthTestDistance = 0;
        cluster.point.show = false;
        cluster.label.show = false;
    }
    function drawGlyph(ctx, name) {
        switch (name) {
            case 'engines': // the thermal tint behind an aircraft chevron: two warm engine spots
                [[-7, 8], [7, 8]].forEach(function (p) {
                    const glow = ctx.createRadialGradient(p[0], p[1], 0, p[0], p[1], 11);
                    glow.addColorStop(0, 'rgba(255, 240, 200, 1)');
                    glow.addColorStop(0.35, 'rgba(255, 176, 0, 0.85)');
                    glow.addColorStop(0.75, 'rgba(255, 69, 58, 0.35)');
                    glow.addColorStop(1, 'rgba(255, 69, 58, 0)');
                    ctx.fillStyle = glow;
                    ctx.fillRect(p[0] - 11, p[1] - 11, 22, 22);
                });
                return;
            case 'heat-halo': // the thermal tint around a fire hotspot
            {
                const glow = ctx.createRadialGradient(0, 0, 0, 0, 0, 23);
                glow.addColorStop(0, 'rgba(255, 214, 120, 0.95)');
                glow.addColorStop(0.3, 'rgba(255, 176, 0, 0.7)');
                glow.addColorStop(0.7, 'rgba(255, 69, 58, 0.3)');
                glow.addColorStop(1, 'rgba(255, 69, 58, 0)');
                ctx.fillStyle = glow;
                ctx.fillRect(-24, -24, 48, 48);
                return;
            }
            case 'dot': // satellites, route conditions, road weather stations
                ctx.beginPath();
                ctx.arc(0, 0, 11, 0, Math.PI * 2);
                glyphSolid(ctx);
                return;
            case 'wedge': // traffic incidents: a small warning wedge
                polygonPath(ctx, [[0, -19], [19, 16], [-19, 16]]);
                glyphSolid(ctx);
                glyphText(ctx, '!', 20, 5);
                return;
            default:
                ctx.beginPath();
                ctx.arc(0, 0, 12, 0, Math.PI * 2);
                glyphSolid(ctx);
        }
    }

    // Target brackets (Night Ops phase 4): four green corners around the selected item.
    let bracketImage = null;
    function targetBracketImage() {
        if (bracketImage) return bracketImage;
        const size = 64, arm = 16, inset = 3;
        const canvas = document.createElement('canvas');
        canvas.width = canvas.height = size;
        const ctx = canvas.getContext('2d');
        const corners = function () {
            ctx.beginPath();
            [[inset, inset, 1, 1], [size - inset, inset, -1, 1], [inset, size - inset, 1, -1], [size - inset, size - inset, -1, -1]].forEach(function (c) {
                ctx.moveTo(c[0] + c[2] * arm, c[1]);
                ctx.lineTo(c[0], c[1]);
                ctx.lineTo(c[0], c[1] + c[3] * arm);
            });
        };
        corners();
        ctx.lineCap = 'square';
        ctx.lineWidth = 6;
        ctx.strokeStyle = 'rgba(2, 12, 7, 0.85)';
        ctx.stroke();
        corners();
        ctx.lineWidth = 2.5;
        ctx.strokeStyle = HOLO.green;
        ctx.stroke();
        bracketImage = canvas.toDataURL();
        return bracketImage;
    }

    let nativeRendererFailureReported = false;
    let latestNativeFragmentShaderSource = '';

    function reportNativeRendererFailure(reason) {
        if (nativeRendererFailureReported) return;
        if (typeof window.__gwsNativeRendererDiagnostic !== 'function' && !(window.gwsClientLog && window.gwsClientLog.report)) return;
        nativeRendererFailureReported = true;
        const shader = latestNativeFragmentShaderSource;
        const shaderExcerpt = shader.length > 1_500
            ? shader.slice(0, 900) + '\n...\n' + shader.slice(-600)
            : shader;
        const diagnostic = shaderExcerpt
            ? String(reason || '') + '\nLast fragment shader:\n' + shaderExcerpt
            : String(reason || '');
        if (typeof window.__gwsNativeRendererDiagnostic === 'function') window.__gwsNativeRendererDiagnostic(diagnostic.slice(0, 2000));
        // Since the Mac app stopped providing a diagnostics channel (11-11-26), the failure goes to
        // /admin/logs, which is how a Mac that can't run the globe is noticed (20-11-26).
        else window.gwsClientLog.report({ origin: 'mac-app', kind: 'native', message: 'Overwatch globe failed in the Mac app; using the Apple map: ' + diagnostic.slice(0, 1800) });
    }

    // What Cesium prints in the Mac app, kept for the globe probe's report.
    const macConsole = [];
    function installNativeShaderDiagnostics() {
        if (window.__gwsMacCatalystWebView !== true || window.__gwsNativeShaderDiagnosticsInstalled) return;
        window.__gwsNativeShaderDiagnosticsInstalled = true;
        ['error', 'warn'].forEach(function (level) {
            const original = console[level];
            console[level] = function () {
                try {
                    if (macConsole.length < 25) macConsole.push(level + ': ' + Array.prototype.map.call(arguments, function (a) {
                        return a && a.stack ? String(a.stack).slice(0, 300) : String(a).slice(0, 300);
                    }).join(' '));
                } catch { /* never let logging break the page */ }
                return original.apply(console, arguments);
            };
        });

        [window.WebGLRenderingContext, window.WebGL2RenderingContext].forEach(function (contextType) {
            if (!contextType) return;
            const originalShaderSource = contextType.prototype.shaderSource;
            contextType.prototype.shaderSource = function (shader, source) {
                if (this.getShaderParameter(shader, this.SHADER_TYPE) === this.FRAGMENT_SHADER) {
                    latestNativeFragmentShaderSource = String(source || '');
                }
                return originalShaderSource.call(this, shader, source);
            };
        });
    }

    function installNativeWebGlCompatibility() {
        if (window.__gwsMacCatalystWebView !== true || window.__gwsNativeWebGlCompatibilityInstalled) return;
        window.__gwsNativeWebGlCompatibilityInstalled = true;

        const blockedExtensions = new Set(['OES_texture_float', 'OES_texture_float_linear']);
        const originalGetContext = HTMLCanvasElement.prototype.getContext;
        HTMLCanvasElement.prototype.getContext = function (contextType) {
            const context = originalGetContext.apply(this, arguments);
            if (!context || (contextType !== 'webgl' && contextType !== 'webgl2' && contextType !== 'experimental-webgl')) {
                return context;
            }

            try {
                const originalGetExtension = context.getExtension.bind(context);
                Object.defineProperty(context, 'getExtension', {
                    configurable: true,
                    value: function (name) {
                        // This WKWebView advertises float-texture extensions but rejects every Cesium
                        // fragment shader containing the corresponding OES_texture_float* defines,
                        // including a one-line texture copy. Cesium has supported non-float fallback
                        // paths, which are sufficient for the Overwatch globe.
                        return blockedExtensions.has(name) ? null : originalGetExtension(name);
                    }
                });
                const originalGetSupportedExtensions = context.getSupportedExtensions.bind(context);
                Object.defineProperty(context, 'getSupportedExtensions', {
                    configurable: true,
                    value: function () {
                        return originalGetSupportedExtensions().filter(function (name) {
                            return !blockedExtensions.has(name);
                        });
                    }
                });
                if (!window.__gwsNativeFloatExtensionBlocked) {
                    window.__gwsNativeFloatExtensionBlocked = true;
                    if (typeof window.__gwsNativeRendererDiagnostic === 'function') window.__gwsNativeRendererDiagnostic('Blocked float-texture extensions on the Cesium WebGL context.');
                }
            } catch (error) {
                if (typeof window.__gwsNativeRendererDiagnostic === 'function') window.__gwsNativeRendererDiagnostic('Could not block float-texture extensions: ' + String(error));
            }
            return context;
        };
    }

    installNativeShaderDiagnostics();
    installNativeWebGlCompatibility();

    // One Overwatch on web and Mac (20-11-26, Grant: "identical in everything"). The Mac app runs
    // this same Cesium globe. Only if WebKit can't run it (the shader failures of 10-11-26) does the
    // page remember that for a day and reload on the Apple map (the native branch at the end of
    // this file); a day later the globe is tried again, so an OS update that fixes WebKit is used.
    const NATIVE_MAP_KEY = 'gws-overwatch-native-map';
    const NATIVE_MAP_RETRY_MS = 24 * 60 * 60 * 1000;
    // Why the Mac app's globe was black (20-11-26, found with a Catalyst WKWebView rig): in a Mac
    // Catalyst web view, WebKit's GPU process can't compile any Metal shader ("Compiler failed to
    // build request"), so every WebGL program fails to link. Contexts and clears work, so Cesium
    // starts, then draws nothing. The same page in an AppKit web view draws the globe. So the Mac
    // tests the one thing that breaks, linking a trivial shader program, before creating Cesium:
    // when it links, the Mac runs the same globe as the web; when it doesn't, it takes the Apple map
    // straight away (no black screen, no reload). Once Apple fixes WebKit the globe returns by itself.
    let webglLinkResult = null;
    function webglCanLinkShaders() {
        if (webglLinkResult !== null) return webglLinkResult;
        webglLinkResult = false;
        let gl = null;
        try {
            const canvas = document.createElement('canvas');
            canvas.width = 4;
            canvas.height = 4;
            gl = canvas.getContext('webgl2') || canvas.getContext('webgl');
            if (!gl) return false;
            const shader = function (type, source) {
                const s = gl.createShader(type);
                gl.shaderSource(s, source);
                gl.compileShader(s);
                return s;
            };
            const program = gl.createProgram();
            gl.attachShader(program, shader(gl.VERTEX_SHADER, 'attribute vec4 p; void main() { gl_Position = p; }'));
            gl.attachShader(program, shader(gl.FRAGMENT_SHADER, 'precision mediump float; void main() { gl_FragColor = vec4(0.0, 1.0, 0.0, 1.0); }'));
            gl.linkProgram(program);
            webglLinkResult = gl.getProgramParameter(program, gl.LINK_STATUS) === true;
        } catch {
            webglLinkResult = false;
        } finally {
            try { const lose = gl && gl.getExtension('WEBGL_lose_context'); if (lose) lose.loseContext(); } catch { /* best effort */ }
        }
        if (!webglLinkResult && window.__gwsMacCatalystWebView === true && window.gwsClientLog && window.gwsClientLog.report) {
            window.gwsClientLog.report({ origin: 'mac-app', kind: 'native', message: 'Overwatch uses the Apple map in the Mac app: WebKit here cannot link a WebGL shader program (Metal compiler failure in the Catalyst web view), so the shared globe would draw black.' });
        }
        return webglLinkResult;
    }
    let globeProbeRunning = false;
    function macUsesNativeMap() {
        if (window.__gwsForceNativeMap === true) return true;
        if (!webglCanLinkShaders()) return true;
        try {
            // A later failure of the globe (renderError, blank frame) still falls back for a day.
            const at = Number(window.localStorage.getItem(NATIVE_MAP_KEY));
            if (at > 0 && Date.now() - at < NATIVE_MAP_RETRY_MS) return true;
        } catch {
            return true;
        }
        globeProbeRunning = true;
        return false;
    }
    function fallBackToNativeMap() {
        try {
            window.localStorage.setItem(NATIVE_MAP_KEY, String(Date.now()));
        } catch {
            return false;
        }
        window.location.reload();
        return true;
    }

    // WebKit in the Mac app can run Cesium without an error and still draw nothing (20-11-26: a black
    // screen, nothing logged). Once the globe has had time to draw, a grid of its pixels is read in
    // the frame just drawn; if none has any green or brightness (the holo globe always has its
    // coastlines and grid), the failure is reported and the Mac falls back to the Apple map.
    // If the globe still fails or draws blank on the Mac after the shader check passed, WebKit's WebGL
    // details and what Cesium printed go to /admin/logs (once per page).
    function reportGlobeProbe(viewer, lit) {
        if (!globeProbeRunning || !(window.gwsClientLog && window.gwsClientLog.report)) return;
        globeProbeRunning = false;
        if (lit) return;
        const lines = ['Overwatch globe probe in the Mac app: ' + (lit ? 'DREW (lit pixels found)' : 'BLANK (no lit pixel)')];
        try {
            const gl = viewer.scene.context._gl;
            const info = gl.getExtension('WEBGL_debug_renderer_info');
            lines.push('WebGL: ' + gl.getParameter(gl.VERSION) + ' | ' + gl.getParameter(gl.SHADING_LANGUAGE_VERSION));
            lines.push('Renderer: ' + (info ? gl.getParameter(info.UNMASKED_VENDOR_WEBGL) + ' / ' + gl.getParameter(info.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER)));
            lines.push('Buffer: ' + gl.drawingBufferWidth + 'x' + gl.drawingBufferHeight + ' | canvas ' + viewer.canvas.clientWidth + 'x' + viewer.canvas.clientHeight + ' | lost ' + gl.isContextLost() + ' | gl error ' + gl.getError());
            lines.push('Attributes: ' + JSON.stringify(gl.getContextAttributes()));
            lines.push('Tiles loaded: ' + viewer.scene.globe.tilesLoaded + ' | imagery layers ' + viewer.imageryLayers.length + ' | data sources ' + viewer.dataSources.length);
        } catch (err) {
            lines.push('WebGL details failed: ' + String(err));
        }
        lines.push('Console: ' + (macConsole.length ? macConsole.join(' || ') : 'nothing'));
        window.gwsClientLog.report({ origin: 'mac-app', kind: 'native', message: lines.join('\n').slice(0, 3800) });
    }

    function watchForBlankGlobe(viewer) {
        const scene = viewer.scene;
        const started = Date.now();
        let done = false;
        const check = function () {
            if (done || viewer.isDestroyed()) return;
            const waited = Date.now() - started;
            if ((!scene.globe.tilesLoaded || waited < 3000) && waited < 8000) { setTimeout(function () { if (!viewer.isDestroyed()) scene.requestRender(); }, 500); return; }
            done = true;
            scene.postRender.removeEventListener(check);
            let lit = false;
            try {
                const gl = scene.context._gl;
                const w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, pixel = new Uint8Array(4);
                for (let i = 1; i < 24 && !lit; i++) {
                    for (let j = 1; j < 24 && !lit; j++) {
                        gl.readPixels(Math.floor(w * i / 24), Math.floor(h * j / 24), 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixel);
                        if (pixel[1] > 40 || pixel[0] + pixel[1] + pixel[2] > 120) lit = true;
                    }
                }
            } catch (err) {
                lit = false;
            }
            reportGlobeProbe(viewer, lit);
            if (lit) return;
            reportNativeRendererFailure('The globe drew a blank (black) screen in the Mac app: no lit pixel after the tiles loaded.');
            const container = viewer.container;
            showGlobeFallback(container, 'WebGL drew a blank screen');
        };
        scene.postRender.addEventListener(check);
        setTimeout(function () { if (!done && !viewer.isDestroyed()) scene.requestRender(); }, 1500);
        setTimeout(function () { if (!done && !viewer.isDestroyed()) scene.requestRender(); }, 8500);
    }

    function showGlobeFallback(container, reason) {
        if (!container || container.dataset.globeFallback === 'true') return;
        if (window.__gwsMacCatalystWebView === true && globeProbeRunning && window.gwsClientLog && window.gwsClientLog.report) {
            globeProbeRunning = false;
            window.gwsClientLog.report({ origin: 'mac-app', kind: 'native', message: ('Overwatch globe probe in the Mac app: FAILED before drawing: ' + String(reason || '') +
                '\nConsole: ' + (macConsole.length ? macConsole.join(' || ') : 'nothing')).slice(0, 3800) });
        }
        // Only the globe path gets here, and the failure is saved before the reload, so the reloaded
        // page takes the Apple map: no loop.
        if (window.__gwsMacCatalystWebView === true && window.__gwsForceNativeMap !== true && fallBackToNativeMap()) return;
        container.dataset.globeFallback = 'true';
        container.replaceChildren();
        const fallback = document.createElement('div');
        Object.assign(fallback.style, {
            display: 'flex',
            alignItems: 'center',
            justifyContent: 'center',
            height: '100%',
            width: '100%',
            padding: '1.25rem',
            color: '#dfe7ff',
            background: 'radial-gradient(circle at top, rgba(51,71,108,0.9), rgba(10,13,18,1))',
            textAlign: 'center',
            fontSize: '0.95rem',
            letterSpacing: '0.08em',
            textTransform: 'uppercase',
            boxSizing: 'border-box'
        });
        fallback.textContent = reason && /WebGL|shader/i.test(reason)
            ? '3D globe unavailable on this GPU/browser'
            : '3D globe unavailable';
        container.appendChild(fallback);
    }

    function isShaderFailureReason(reason) {
        return !!reason && (/Fragment shader failed to compile/i.test(reason)
            || /shader.*compile/i.test(reason)
            || /WebGL/i.test(reason)
            || /WebGLRenderingContext/i.test(reason));
    }

    function handleShaderFailure(containerId, error) {
        const reason = error && error.message ? error.message : String(error || '');
        if (!isShaderFailureReason(reason)) return false;

        reportNativeRendererFailure(reason);
        const container = document.getElementById(containerId);
        if (viewers.has(containerId)) {
            // Scene.renderError fires inside Cesium's render pass. Defer destruction until that
            // stack unwinds; destroying the Viewer from its own event can cause another error.
            queueMicrotask(function () {
                try { dispose(containerId); } catch (disposeError) {}
                showGlobeFallback(container, reason);
            });
        } else {
            showGlobeFallback(container, reason);
        }
        return true;
    }

    // Any other render error stops Cesium's render loop for good: the globe froze or went black
    // until a reload, every layer with it, and nothing was logged (13-11-26: one pin with a size
    // that wasn't a number did it). Now the error is reported, items with a position or size that
    // isn't a number are removed, and drawing starts again (at most 3 times a minute).
    function healRender(containerId, error) {
        const entry = viewers.get(containerId);
        if (!entry || entry.viewer.isDestroyed()) return;
        const reason = error && error.message ? error.message : String(error || '');
        const now = Date.now();
        entry.renderHeals = (entry.renderHeals || []).filter(function (t) { return now - t < 60000; });
        if (entry.renderHeals.length >= 3) {
            reportGlobeProblem('Overwatch globe stopped drawing and could not recover: ' + reason, error);
            return;
        }
        entry.renderHeals.push(now);
        queueMicrotask(function () {
            const viewer = entry.viewer;
            if (viewer.isDestroyed()) return;
            const removed = removeUndrawable(viewer);
            reportGlobeProblem('Overwatch globe stopped drawing (' + reason + '); removed ' + removed + ' item(s) that could not be drawn and started again.', error);
            viewer.useDefaultRenderLoop = true;
            viewer.scene.requestRender();
        });
    }

    // To the console and to /admin/logs (client-errors.js), so a stopped globe leaves a trace.
    function reportGlobeProblem(message, error) {
        console.error(message);
        if (window.gwsClientLog && typeof window.gwsClientLog.report === 'function') {
            window.gwsClientLog.report({ origin: 'browser', kind: 'error', message: message, stack: error && error.stack });
        }
    }

    function isNumber(value) { return value === undefined || value === null || Number.isFinite(value); }

    function removeUndrawable(viewer) {
        const time = viewer.clock.currentTime;
        const read = function (property) {
            return property && typeof property.getValue === 'function' ? property.getValue(time) : property;
        };
        const undrawable = function (entity) {
            try {
                const position = read(entity.position);
                if (position && !(Number.isFinite(position.x) && Number.isFinite(position.y) && Number.isFinite(position.z))) return true;
                const graphic = entity.billboard || entity.point;
                if (graphic && ![graphic.width, graphic.height, graphic.scale, graphic.pixelSize].map(read).every(isNumber)) return true;
                return false;
            } catch (e) {
                return true;
            }
        };
        let removed = 0;
        removed += viewer.entities.values.filter(undrawable).map(function (entity) { return viewer.entities.remove(entity); }).length;
        // A layer's drawing state can be left broken by the bad item, so each data source is also
        // taken off the globe and put back, which rebuilds it from its (now good) entities.
        const sources = [];
        for (let i = 0; i < viewer.dataSources.length; i++) sources.push(viewer.dataSources.get(i));
        sources.forEach(function (source) {
            removed += source.entities.values.filter(undrawable).map(function (entity) { return source.entities.remove(entity); }).length;
            viewer.dataSources.remove(source, false);
            viewer.dataSources.add(source);
        });
        return removed;
    }

    // Prevention (13-11-26): every layer adds its items through EntityCollection.add, so an item
    // whose position or pin size isn't a number is turned away there (and reported once), before
    // it can stop the globe. The caller gets a detached Entity so its own bookkeeping still works.
    function guardEntityAdds() {
        if (!window.Cesium || Cesium.EntityCollection.prototype.__gwsGuarded) return;
        const add = Cesium.EntityCollection.prototype.add;
        let reported = false;
        const finite = function (value) { return value === undefined || value === null || typeof value === 'object' || Number.isFinite(value); };
        Cesium.EntityCollection.prototype.add = function (entity) {
            const options = entity || {};
            const position = options.position instanceof Cesium.Cartesian3 ? options.position : null;
            const graphic = options.billboard || options.point;
            const bad = (position && !(Number.isFinite(position.x) && Number.isFinite(position.y) && Number.isFinite(position.z)))
                || (graphic && !(finite(graphic.width) && finite(graphic.height) && finite(graphic.scale) && finite(graphic.pixelSize)));
            if (bad) {
                if (!reported) {
                    reported = true;
                    reportGlobeProblem('Overwatch: an item with no usable position or size was left off the map (' + (options.name || options.id || 'unnamed') + ').');
                }
                return options instanceof Cesium.Entity ? options : new Cesium.Entity();
            }
            return add.apply(this, arguments);
        };
        Cesium.EntityCollection.prototype.__gwsGuarded = true;
    }
    guardEntityAdds();

    function installShaderFallbackListener() {
        if (window.__tacticalGlobeShaderFallbackInstalled) return;
        window.__tacticalGlobeShaderFallbackInstalled = true;
        window.addEventListener('error', function (event) {
            const reason = event && (event.message || (event.error && event.error.message) || String(event));
            if (!isShaderFailureReason(reason)) return;
            const ids = viewers.size > 0 ? Array.from(viewers.keys()) : ['tg-viewport'];
            ids.forEach(function (id) { handleShaderFailure(id, event.error || reason); });
        });
    }

    installShaderFallbackListener();

    async function init(containerId, dotNetRef, options) {
        const container = document.getElementById(containerId);
        if (!container || viewers.has(containerId)) return;
        if (!window.Cesium) throw new Error('Cesium could not be loaded.');
        guardEntityAdds();

        // Real incident history for this one basemap: it first hit tile.openstreetmap.org
        // directly, which looked fine in every automated check (200 OK, valid PNG, CORS-open)
        // but is OSM's own website tile server, not a general-purpose public API - confirmed
        // live it now actively rejects this app's traffic (`x-blocked: Access denied`, and the
        // "tile" itself is a black placeholder), rendering an invisible globe. Switched to
        // Cesium's bundled Natural Earth II next - safe from third-party blocking, but it tops
        // out at zoom level 2 (confirmed against the loaded library), so zooming in past a
        // whole-continent view just showed a blurrier version of the same low-res texture
        // instead of the "zoom in and see the actual place" behavior of a real map/aerial view.
        // Esri's World_Imagery service (server.arcgisonline.com) is real satellite/aerial
        // imagery up to zoom level 23 - confirmed live: CORS-open, no API key/registration
        // required for this tile access, and (unlike Google Maps) not a Google product.
        // ArcGisMapServerImageryProvider has an async `fromUrl` factory in this Cesium version
        // (confirmed directly against the loaded library) since it has to fetch the service's
        // own metadata first.
        const isMacCatalyst = window.__gwsMacCatalystWebView === true;
        let viewer;
        let baseLayer;
        try {
            baseLayer = new Cesium.ImageryLayer(
                await Cesium.ArcGisMapServerImageryProvider.fromUrl(
                    'https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/World_Dark_Gray_Base/MapServer'));
            // Holo Wireframe (19-11-26, Grant's option B; OverwatchMapLook.cs): a dark globe with
            // glowing coastlines and a 15-degree grid (applyHoloLook). This dark street map fades in
            // from city zoom down under a green wash, the same as the Mac app's map.
            baseLayer.alpha = 0;
            baseLayer.saturation = 0;
            baseLayer.brightness = 1.6;

            // Every default Cesium widget is disabled - this page builds its own retro-terminal
            // chrome around the bare 3D viewport instead (see OverwatchGrid.razor.css). The globe
            // starts token-free: the explicit baseLayer above means Cesium never falls back to an
            // Ion-backed default imagery layer, and terrain stays the flat ellipsoid until
            // setThreeD switches on Cesium ion terrain + OSM buildings (only when the server has an
            // ion token - options.ionToken).
            viewer = new Cesium.Viewer(container, {
                baseLayer: baseLayer,
                baseLayerPicker: false,
                geocoder: false,
                homeButton: false,
                sceneModePicker: false,
                navigationHelpButton: false,
                animation: false,
                timeline: false,
                fullscreenButton: false,
                infoBox: false,
                selectionIndicator: false,
                creditContainer: makeCreditContainer(container),
                // Cesium's default response to Scene.renderError is its own blocking error
                // dialog (the exact "Rendering has stopped" panel seen in WKWebView). Our
                // renderError listener below replaces the failed Viewer with a contained,
                // non-blocking fallback, so the library must not show its competing dialog.
                showRenderLoopErrors: false,
                // Draw only when something changed (see renderOnChange), not 60 times a second.
                requestRenderMode: true,
                maximumRenderTimeChange: Infinity,
                // WKWebView reports multiple render targets while compiling Cesium's
                // order-independent-transparency compositor fails. The effect is optional and
                // has no bearing on the globe, imagery, or map interaction.
                orderIndependentTranslucency: false,
                // WKWebView's Metal-backed WebGL path has failed compiling Cesium's HDR,
                // logarithmic-depth and multisample fragment variants on real Macs. Keep the
                // conservative path for Mac Catalyst WKWebView while giving Web & PWA full AA.
                msaaSamples: isMacCatalyst ? 1 : 4,
                contextOptions: {
                    requestWebgl1: false,
                    webgl: {
                        alpha: false,
                        antialias: !isMacCatalyst,
                        stencil: false,
                        preserveDrawingBuffer: false
                    }
                }
            });
            await applyHoloLook(viewer, baseLayer);
        } catch (error) {
            const message = error && error.message ? error.message : String(error);
            if (isShaderFailureReason(message)) {
                reportNativeRendererFailure(message);
                console.warn('Overwatch 3D globe unavailable on this GPU/browser; falling back to a non-3D placeholder.', error);
                showGlobeFallback(container, message);
                return null;
            }
            throw error;
        }
        const renderTimer = renderOnChange(viewer);
        if (isMacCatalyst) watchForBlankGlobe(viewer);
        viewer.resolutionScale = isMacCatalyst ? 1 : Math.min(window.devicePixelRatio || 1, 2);
        viewer.scene.highDynamicRange = false;
        viewer.scene.logarithmicDepthBuffer = false;
        viewer.scene.fxaa = !isMacCatalyst;
        viewer.scene.useDepthPicking = false;
        let resizeObserver = null;
        if (typeof ResizeObserver === 'function') {
            resizeObserver = new ResizeObserver(function () {
                if (!viewer.isDestroyed()) {
                    viewer.resize();
                    viewer.scene.requestRender();
                }
            });
            resizeObserver.observe(container);
        }
        // Faster imagery (13-11-26, Grant: "laggy rendering images on the globe"): keep 1,000 tiles
        // in memory rather than Cesium's 100, so panning back doesn't fetch them again, and load the
        // tiles beside the view so its edges are ready as it moves.
        viewer.scene.globe.tileCacheSize = 1000;
        viewer.scene.globe.preloadSiblings = true;
        // The same scene on every platform (20-11-26, Grant: web and Mac identical in every
        // detail). WebKit's Metal backend rejects Cesium's sun, sky and post-process shaders, so
        // they're off for everyone: the holo globe doesn't use them, and the Mac and the web then
        // draw exactly the same thing.
        viewer.scene.sun.show = false;
        viewer.scene.moon.show = false;
        viewer.scene.skyAtmosphere.show = false;
        viewer.scene.fog.enabled = false;
        viewer.scene.fog.renderable = false;
        viewer.scene.postProcessStages.enabled = false;

        // Viewer construction can succeed while WebKit/Metal fails only when Cesium compiles a
        // later globe/material variant. Cesium reports that path through Scene.renderError; it
        // is not guaranteed to become an uncaught window error.
        const onRenderError = function (scene, error) {
            // The night side is optional too: a browser that can't draw it loses only that (27-11-26).
            if (scene.globe && scene.globe.enableLighting) {
                scene.globe.enableLighting = false;
                console.warn('Overwatch: the night side isn\'t supported in this browser; it was switched off.', error);
                scene.requestRender();
                return;
            }
            // Terrain shading (contours, slope) is the one optional globe shader: when a browser
            // can't draw it, only the shading goes, never the globe (Night Ops phase 3, 20-11-26).
            if (scene.globe && scene.globe.material) {
                scene.globe.material = undefined;
                const shaded = viewers.get(containerId);
                if (shaded) shaded.terrainShadingFailed = true;
                console.warn('Overwatch: terrain shading isn\'t supported in this browser; it was switched off.', error);
                scene.requestRender();
                return;
            }
            if (handleShaderFailure(containerId, error)) {
                console.warn('Overwatch 3D globe unavailable on this GPU/browser; falling back to a non-3D placeholder.', error);
                return;
            }
            healRender(containerId, error);
        };
        viewer.scene.renderError.addEventListener(onRenderError);

        viewer.camera.setView({
            destination: Cesium.Cartesian3.fromDegrees(-98.5, 39.8, 18000000)
        });

        // Cesium's Viewer wires up a default LEFT_DOUBLE_CLICK handler (double-clicking an
        // entity sets viewer.trackedEntity and flies/tracks it) on its own
        // viewer.screenSpaceEventHandler - a completely separate handler instance from this
        // file's own camera/incident click handler below (a dedicated
        // ScreenSpaceEventHandler(viewer.scene.canvas)). Never overridden until now, this
        // produced a real, reported bug: double-clicking a camera pin (an easy, common gesture,
        // not a deliberate "track this entity" request) started an unrequested camera zoom/track
        // animation, and separately raced with the stream-panel modal opened by the double-
        // click's first LEFT_CLICK (see openAsModal's own comment on the event.detail guard) -
        // together making it look like "double-click does nothing." Overriding with a no-op is
        // the standard, documented way to disable this specific Cesium default.
        viewer.screenSpaceEventHandler.setInputAction(function () {}, Cesium.ScreenSpaceEventType.LEFT_DOUBLE_CLICK);

        // A real, measured problem, not a feel-based guess: Cesium's default zoomFactor (5.0)
        // needs roughly 24 scroll-wheel ticks just to bring the camera from the initial
        // whole-continent view down to 5km - confirmed by directly logging camera height across
        // a real simulated scroll sequence. That is far more scrolling than anyone would
        // actually do to "zoom in on an area," which is exactly why hover-to-identify (gated on
        // being this close) read as completely non-functional, and part of why zooming felt
        // nothing like Google/Apple Maps. Raising this makes each tick zoom in noticeably
        // farther, matching a normal map's zoom pacing.
        viewer.scene.screenSpaceCameraController.zoomFactor = 8.0;

        // A real, reported gap: World_Imagery alone is pure aerial photography with zero labels
        // baked in - no street names, no city/state names anywhere, unlike Google/Apple Maps'
        // hybrid view (imagery + a labels layer on top). Esri's own free "Reference" services are
        // built for exactly this pairing - confirmed live: both are CORS-open, need no API key,
        // and render as transparent-background PNGs (place/boundary names at low-to-mid zoom,
        // road names at high zoom) meant to overlay any base imagery. Left at natural brightness
        // (no dark tint applied, unlike baseLayer above) so the text stays legible.
        const placesLabelsLayer = new Cesium.ImageryLayer(
            await Cesium.ArcGisMapServerImageryProvider.fromUrl(
                'https://server.arcgisonline.com/ArcGIS/rest/services/Reference/World_Boundaries_and_Places/MapServer'));
        viewer.imageryLayers.add(placesLabelsLayer);
        const roadsLabelsLayer = new Cesium.ImageryLayer(
            await Cesium.ArcGisMapServerImageryProvider.fromUrl(
                'https://server.arcgisonline.com/ArcGIS/rest/services/Reference/World_Transportation/MapServer'));
        viewer.imageryLayers.add(roadsLabelsLayer);
        if (viewer._tgHolo) {
            viewer._tgHolo.labels = { places: placesLabelsLayer, roads: roadsLabelsLayer };
            viewer._tgHolo.fade();
        }

        // Radar is a timeline of frames (past scans + HRRR future radar) rather than one live
        // layer - see setRadarTimeline. Frames are added lazily as Cesium imagery layers the
        // first time they're shown, so turning radar on costs one frame's tiles, not forty.
        const radar = { visible: false, frames: [], nowIndex: 0, modelRunUtc: null, layers: new Map(), index: -1, timer: null, bar: null, hours: [], key: '' };

        // GDOT (~3,829 cameras) and Datumfeed (~9,000 across several regions) mean a wide zoom
        // can render thousands of individual pins at once - plain viewer.entities has no
        // clustering support at all, so camera pins live on their own CustomDataSource instead,
        // which is the one kind of collection Cesium's EntityCluster can actually group.
        const cameraDataSource = new Cesium.CustomDataSource('tg-cameras');
        await viewer.dataSources.add(cameraDataSource);
        cameraDataSource.clustering.enabled = true;
        cameraDataSource.clustering.pixelRange = 60;
        cameraDataSource.clustering.minimumClusterSize = 3;
        cameraDataSource.clustering.clusterEvent.addEventListener(function (clusteredEntities, cluster) {
            // The Mac map's count disc (26-11-26).
            styleMacCluster(clusteredEntities, cluster);
        });

        // Incidents get the same treatment: statewide work-zone feeds (WZDx) mean thousands of
        // incident pins at a state or country zoom. Groups are the Mac's green count discs.
        const incidentDataSource = new Cesium.CustomDataSource('tg-incidents');
        await viewer.dataSources.add(incidentDataSource);
        incidentDataSource.clustering.enabled = true;
        incidentDataSource.clustering.pixelRange = 45;
        incidentDataSource.clustering.minimumClusterSize = 4;
        incidentDataSource.clustering.clusterEvent.addEventListener(function (clusteredEntities, cluster) {
            // The Mac map's count disc (26-11-26).
            styleMacCluster(clusteredEntities, cluster);
        });

        // World News is an intelligence overlay, not a confirmed incident layer; every marker is
        // deliberately country-level.
        const worldNewsDataSource = new Cesium.CustomDataSource('tg-world-news');
        await viewer.dataSources.add(worldNewsDataSource);
        worldNewsDataSource.clustering.enabled = true;
        worldNewsDataSource.clustering.pixelRange = 50;
        worldNewsDataSource.clustering.minimumClusterSize = 3;
        worldNewsDataSource.clustering.clusterEvent.addEventListener(function (clusteredEntities, cluster) {
            // The Mac map's count disc (26-11-26).
            styleMacCluster(clusteredEntities, cluster);
        });

        // Hazard layer (earthquakes, wildfires, flooding river gauges) - unclustered: there are
        // rarely more than a few hundred in view and each is worth seeing individually.
        const hazardDataSource = new Cesium.CustomDataSource('tg-hazards');
        await viewer.dataSources.add(hazardDataSource);
        // Internet outages by country (IODA) and convergence squares (05-11-26), each its own layer.
        const internetDataSource = new Cesium.CustomDataSource('tg-internet');
        await viewer.dataSources.add(internetDataSource);
        const convergenceDataSource = new Cesium.CustomDataSource('tg-convergence');
        await viewer.dataSources.add(convergenceDataSource);
        const airportDataSource = new Cesium.CustomDataSource('tg-airports');
        await viewer.dataSources.add(airportDataSource);
        const chokepointDataSource = new Cesium.CustomDataSource('tg-chokepoints');
        await viewer.dataSources.add(chokepointDataSource);
        const weatherWarningDataSource = new Cesium.CustomDataSource('tg-weather-warnings');
        await viewer.dataSources.add(weatherWarningDataSource);
        const satelliteDataSource = new Cesium.CustomDataSource('tg-satellites');
        await viewer.dataSources.add(satelliteDataSource);
        // Key-less world layers (07-11-26): travel advice, fire hotspots, conflict, humanitarian.
        const travelDataSource = new Cesium.CustomDataSource('tg-travel');
        await viewer.dataSources.add(travelDataSource);
        const fireDataSource = new Cesium.CustomDataSource('tg-fires');
        await viewer.dataSources.add(fireDataSource);
        const surveillanceDataSource = new Cesium.CustomDataSource('tg-surveillance');
        await viewer.dataSources.add(surveillanceDataSource);
        const cableDataSource = new Cesium.CustomDataSource('tg-cables');
        await viewer.dataSources.add(cableDataSource);
        const c2DataSource = new Cesium.CustomDataSource('tg-c2');
        await viewer.dataSources.add(c2DataSource);
        const infraDataSource = new Cesium.CustomDataSource('tg-infra');
        await viewer.dataSources.add(infraDataSource);
        const caseCountryDataSource = new Cesium.CustomDataSource('tg-case-countries');
        await viewer.dataSources.add(caseCountryDataSource);
        const peopleCountryDataSource = new Cesium.CustomDataSource('tg-people-countries');
        await viewer.dataSources.add(peopleCountryDataSource);
        const conflictDataSource = new Cesium.CustomDataSource('tg-conflict');
        await viewer.dataSources.add(conflictDataSource);
        // Conflict reports crowd (hundreds in one region); the Mac groups them (NativeShapes.Groupable),
        // and so does the web since the Mac look (26-11-26), as the same green count discs.
        conflictDataSource.clustering.enabled = true;
        conflictDataSource.clustering.pixelRange = 45;
        conflictDataSource.clustering.minimumClusterSize = 3;
        conflictDataSource.clustering.clusterEvent.addEventListener(function (clusteredEntities, cluster) {
            styleMacCluster(clusteredEntities, cluster);
        });
        const humanitarianDataSource = new Cesium.CustomDataSource('tg-humanitarian');
        await viewer.dataSources.add(humanitarianDataSource);
        const signDataSource = new Cesium.CustomDataSource('tg-signs');
        await viewer.dataSources.add(signDataSource);
        const roadWeatherDataSource = new Cesium.CustomDataSource('tg-road-weather');
        await viewer.dataSources.add(roadWeatherDataSource);

        const cameraEntities = new Map();
        const alertEntities = new Map();
        let debounceHandle = null;
        viewer.camera.moveEnd.addEventListener(function () {
            if (debounceHandle) clearTimeout(debounceHandle);
            debounceHandle = setTimeout(function () {
                // Tracked for shareable view links (see buildShareLink) - the camera's own
                // lat/lon/height, not the bbox rectangle used for the camera query below.
                const entry = viewers.get(containerId);
                if (entry) {
                    const carto = viewer.camera.positionCartographic;
                    entry.currentView = {
                        lat: Cesium.Math.toDegrees(carto.latitude),
                        lon: Cesium.Math.toDegrees(carto.longitude),
                        height: carto.height
                    };
                }

                const rectangle = viewer.camera.computeViewRectangle();
                if (!rectangle) return;
                dotNetRef.invokeMethodAsync('OnGlobeViewChanged',
                    Cesium.Math.toDegrees(rectangle.north),
                    Cesium.Math.toDegrees(rectangle.south),
                    Cesium.Math.toDegrees(rectangle.east),
                    Cesium.Math.toDegrees(rectangle.west))
                    .catch(function () { /* the Overwatch page has closed (navigated away): nothing to tell */ });
            }, 500);
        });

        const incidentEntities = new Map();
        const clickHandler = new Cesium.ScreenSpaceEventHandler(viewer.scene.canvas);
        clickHandler.setInputAction(function (movement) {
            // Route watch "PICK ON MAP": the next click anywhere on the globe is a trip stop,
            // not a camera/incident click.
            const pickEntry = viewers.get(containerId);
            if (pickEntry && pickEntry.pickPointMode) {
                const cartesian = viewer.camera.pickEllipsoid(movement.position, viewer.scene.globe.ellipsoid);
                if (cartesian) {
                    const carto = Cesium.Cartographic.fromCartesian(cartesian);
                    pickEntry.pickPointMode = false;
                    viewer.container.classList.remove('tg-picking-point');
                    pickEntry.dotNetRef.invokeMethodAsync('OnMapPointPicked',
                        Cesium.Math.toDegrees(carto.latitude), Cesium.Math.toDegrees(carto.longitude));
                }
                return;
            }
            const picked = viewer.scene.pick(movement.position);
            const pickIdentifier = function (candidate) {
                return candidate && (candidate.id || (candidate.primitive && candidate.primitive.id));
            };
            const isActionable = function (candidate) {
                return Array.isArray(candidate) || !!(candidate && (
                    candidate._tacticalGlobeCamera || candidate._tacticalGlobeIncident ||
                    candidate._tacticalGlobeWorldNews || candidate._tacticalGlobeNewsCountry ||
                    candidate._tacticalGlobeHazard || candidate._tacticalGlobeConvergence ||
                    candidate._tacticalGlobeSatellite || candidate._tacticalGlobePhoto ||
                    candidate._tacticalGlobeSign || candidate._tacticalGlobeRoadWeather ||
                    candidate._tacticalGlobeAircraft || candidate._tacticalGlobeSpeed ||
                    candidate._tacticalGlobeRoad || candidate._tacticalGlobeNote || candidate._tacticalGlobeCable));
            };
            let entity = pickIdentifier(picked);
            if (entity && entity._tgBracket) entity = null;
            if (!isActionable(entity)) {
                // Labels, route geometry, and dense layers can sit over an actionable billboard.
                // Examine every object at the pixel instead of letting the top decorative
                // primitive turn a valid click into a no-op.
                const drill = viewer.scene.drillPick(movement.position, 32) || [];
                entity = drill.map(pickIdentifier).find(isActionable) || entity;
            }
            // A clustered pin's pick.id is an array of the entities it groups (Cesium's own
            // clustering behavior), not a single Entity - zoom into the cluster instead of
            // treating it as a camera/incident click. Also fall back to drillPick when a dense
            // cluster or label is sitting on top of the billboard and a plain scene.pick misses it.
            // Pins stacked on one spot (news placed at a country's centre, conflict reports at one
            // town) never split by zooming, so that group opens its first item instead (the Mac lists them).
            if (Array.isArray(entity)) {
                const positions = entity
                    .map(function (e) { return e.position && e.position.getValue(viewer.clock.currentTime); })
                    .filter(function (p) { return !!p; });
                const sphere = positions.length > 0 ? Cesium.BoundingSphere.fromPoints(positions) : null;
                if (sphere && sphere.radius < 100 && isActionable(entity[0])) {
                    entity = entity[0];
                } else {
                    if (sphere) viewer.camera.flyToBoundingSphere(sphere, { duration: 0.75 });
                    entity = null;
                }
            }
            if (!entity) {
                // nothing to open
            } else if (entity._tacticalGlobeCamera) {
                const entry = viewers.get(containerId);
                if (entry && entry.selectMode) {
                    toggleCameraSelection(entry, entity._tacticalGlobeCamera);
                } else {
                    openStreamPanel(entity._tacticalGlobeCamera, entry && entry.dotNetRef);
                }
            } else if (entity && entity._tacticalGlobeIncident) {
                openIncidentPanel(entity._tacticalGlobeIncident);
            } else if (entity && entity._tacticalGlobeWorldNews) {
                openWorldNewsPanel(entity._tacticalGlobeWorldNews);
            } else if (entity && entity._tacticalGlobeNewsCountry) {
                openNewsCountryPanel(entity._tacticalGlobeNewsCountry);
            } else if (entity && entity._tacticalGlobeHazard) {
                openHazardPanel(entity._tacticalGlobeHazard);
            } else if (entity && entity._tacticalGlobeCable) {
                openCablePanel(entity._tacticalGlobeCable);
            } else if (entity && entity._tacticalGlobeConvergence) {
                openConvergencePanel(entity._tacticalGlobeConvergence);
            } else if (entity && entity._tacticalGlobeSatellite) {
                openSatellitePanel(entity._tacticalGlobeSatellite);
            } else if (entity && entity._tacticalGlobePhoto) {
                openPhotoPanel(entity._tacticalGlobePhoto);
            } else if (entity && entity._tacticalGlobeSign) {
                openSignPanel(entity._tacticalGlobeSign);
            } else if (entity && entity._tacticalGlobeRoadWeather) {
                openRoadWeatherPanel(entity._tacticalGlobeRoadWeather);
            } else if (entity && entity._tacticalGlobeAircraft) {
                openAircraftPanel(containerId, entity._tacticalGlobeAircraft);
            } else if (entity && entity._tacticalGlobeSpeed) {
                openSpeedPanel(entity._tacticalGlobeSpeed);
            } else if (entity && entity._tacticalGlobeRoad) {
                const clicked = viewer.camera.pickEllipsoid(movement.position, viewer.scene.globe.ellipsoid);
                const carto = clicked && Cesium.Cartographic.fromCartesian(clicked);
                openRoadPanel(viewers.get(containerId), entity._tacticalGlobeRoad,
                    carto ? [Cesium.Math.toDegrees(carto.latitude), Cesium.Math.toDegrees(carto.longitude)] : null);
            } else if (entity && entity._tacticalGlobeNote) {
                const noteEntry = viewers.get(containerId);
                if (noteEntry) noteEntry.dotNetRef.invokeMethodAsync('OnMapNoteClicked', entity._tacticalGlobeNote);
            }
            // Target brackets on whatever was picked (after its window opened, which clears the last).
            const target = !Array.isArray(entity) && isActionable(entity) ? bracketTargetFor(viewer, entity) : null;
            const selecting = viewers.get(containerId);
            if (target && !(selecting && selecting.selectMode && entity._tacticalGlobeCamera)) {
                setTargetBrackets(containerId, target.position, target.size, target.extra, target.aircraftId);
            } else if (!entity) {
                clearTargetBrackets(containerId);
            }
        }, Cesium.ScreenSpaceEventType.LEFT_CLICK);

        viewers.set(containerId, {
            containerId, viewer, dotNetRef, cameraDataSource, cameraEntities, alertEntities, incidentDataSource, incidentEntities, worldNewsDataSource,
            hazardDataSource, internetDataSource, convergenceDataSource, airportDataSource, chokepointDataSource, weatherWarningDataSource, auroraLayers: [], satelliteDataSource, signDataSource, roadWeatherDataSource, radar, clickHandler, selectMode: false, selectedCameras: new Map(), currentView: null,
            travelDataSource, fireDataSource, surveillanceDataSource, cableDataSource, c2DataSource, infraDataSource, caseCountryDataSource, peopleCountryDataSource, conflictDataSource, humanitarianDataSource, satelliteImagery: null,
            ionToken: options && typeof options.ionToken === 'string' && options.ionToken.length > 0 ? options.ionToken : null, threeD: null,
            renderTimer, pulseTimer: null, onRenderError, resizeObserver
        });

        // Night Ops quality: the remembered level now, the battery's default once it answers.
        const qualityShell = container.closest('.tg-shell');
        if (qualityShell) qualityShell.dataset.owQuality = currentQuality();
        getQuality().catch(function () { /* keep the level in force */ });

        // Fire once for the initial view so cameras appear without requiring a drag/zoom first.
        setTimeout(function () {
            const rectangle = viewer.camera.computeViewRectangle();
            if (rectangle) {
                dotNetRef.invokeMethodAsync('OnGlobeViewChanged',
                    Cesium.Math.toDegrees(rectangle.north),
                    Cesium.Math.toDegrees(rectangle.south),
                    Cesium.Math.toDegrees(rectangle.east),
                    Cesium.Math.toDegrees(rectangle.west))
                    .catch(function () { /* the Overwatch page has closed (navigated away): nothing to tell */ });
            }
        }, 400);

        ensureKeyboardShortcutsRegistered();
        setUpLocationSearch(function (lat, lon) {
            viewer.camera.flyTo({ destination: Cesium.Cartesian3.fromDegrees(lon, lat, 150000) });
        }, dotNetRef);
        setUpPhotoPlacement(containerId);
        setUpShareLink(containerId);
        const hoverIdentify = setUpHoverIdentify(viewer, dotNetRef);
        viewers.get(containerId).hoverIdentify = hoverIdentify;
    }

    // Feature: hover-to-identify. Only active once zoomed in close enough for a hover to mean
    // something (MIN_HOVER_HEIGHT_METERS) - both because "what building is this" is meaningless
    // from a whole-continent view, and to avoid firing a reverse-geocode call on every idle
    // mouse wobble while zoomed out. Debounced (waits for the cursor to actually stop, not fired
    // continuously during movement) and skipped entirely while left-dragging, since Cesium's own
    // MOUSE_MOVE event fires throughout a drag/orbit gesture too, not just genuine hovers.
    // pickEllipsoid (not pickPosition/scene.pick) is the right tool here - this globe has no real
    // terrain or 3D building geometry (EllipsoidTerrainProvider default, see init's own comment),
    // just a flat WGS84 ellipsoid with imagery draped on it, so a ray-ellipsoid intersection is
    // both sufficient and doesn't require depth-buffer picking to be enabled.
    const MIN_HOVER_HEIGHT_METERS = 5000;
    const HOVER_DEBOUNCE_MS = 400;

    // The hover card itself (address, or a named business with its website and photos), shared by
    // the Cesium globe and the Mac's Apple map (20-11-26); each supplies where the pointer is.
    function createHoverCard(shell, dotNetRef) {
        let tooltip = null;
        let requestToken = 0;
        let photoIndex = 0;

        function hideTooltip() {
            if (tooltip) tooltip.style.display = 'none';
        }

        function positionTooltip(x, y) {
            tooltip.style.left = (x + 16) + 'px';
            tooltip.style.top = (y + 16) + 'px';
            tooltip.style.display = 'block';
        }

        function ensureTooltip() {
            if (!tooltip) {
                tooltip = document.createElement('div');
                tooltip.className = 'tg-hover-tooltip';
                shell.appendChild(tooltip);
            }
            return tooltip;
        }

        function showTooltip(x, y, place) {
            ensureTooltip();
            tooltip.innerHTML =
                '<div class="tg-hover-tooltip-name">' + escapeHtml(place.displayName) + '</div>' +
                (place.address ? '<div class="tg-hover-tooltip-meta">' + escapeHtml(place.address) + '</div>' : '') +
                (place.category ? '<div class="tg-hover-tooltip-meta">' + escapeHtml(place.category) + '</div>' : '');
            positionTooltip(x, y);
        }

        // Richer variant shown when GetBusinessCardAsync finds a real, named POI nearby -
        // a clickable website link (opens in a new tab, matching how every other outbound
        // attribution link on this page already behaves) and a simple click-through photo
        // strip when Wikimedia Commons had geotagged photos nearby. This div stays interactive
        // while the cursor is over it: Cesium's own MOUSE_MOVE handler below is bound to
        // viewer.scene.canvas specifically, so it stops firing (and therefore never calls
        // hideTooltip) once the cursor leaves the canvas and enters this overlaid DOM element -
        // no special-casing needed for a click inside the tooltip to not immediately dismiss it.
        function showBusinessCard(x, y, business) {
            ensureTooltip();
            photoIndex = 0;
            const hasPhotos = business.photoUrls && business.photoUrls.length > 0;
            tooltip.innerHTML =
                '<div class="tg-hover-tooltip-name">' + escapeHtml(business.name) + '</div>' +
                (business.category ? '<div class="tg-hover-tooltip-meta">' + escapeHtml(business.category) + '</div>' : '') +
                (business.website
                    ? '<a class="tg-hover-tooltip-website" href="' + escapeHtml(business.website) + '" target="_blank" rel="noopener noreferrer">Visit website &#8599;</a>'
                    : '') +
                (hasPhotos ? renderPhotoStrip(business.photoUrls) : '');
            if (hasPhotos) wirePhotoStrip(tooltip, business.photoUrls);
            positionTooltip(x, y);
        }

        function renderPhotoStrip(photoUrls) {
            return '<div class="tg-hover-tooltip-photos">' +
                '<button type="button" class="tg-hover-photo-prev" aria-label="Previous photo">&#8249;</button>' +
                '<img class="tg-hover-photo-current" src="' + escapeHtml(photoUrls[0]) + '" alt="" />' +
                '<button type="button" class="tg-hover-photo-next" aria-label="Next photo">&#8250;</button>' +
                '<span class="tg-hover-photo-count">1 / ' + photoUrls.length + '</span>' +
                '</div>';
        }

        function wirePhotoStrip(container, photoUrls) {
            const img = container.querySelector('.tg-hover-photo-current');
            const count = container.querySelector('.tg-hover-photo-count');
            function render() {
                img.src = photoUrls[photoIndex];
                count.textContent = (photoIndex + 1) + ' / ' + photoUrls.length;
            }
            container.querySelector('.tg-hover-photo-prev').addEventListener('click', function () {
                photoIndex = (photoIndex - 1 + photoUrls.length) % photoUrls.length;
                render();
            });
            container.querySelector('.tg-hover-photo-next').addEventListener('click', function () {
                photoIndex = (photoIndex + 1) % photoUrls.length;
                render();
            });
        }

        // x, y: where the pointer is in the shell; lat, lon: the place under it.
        async function identify(x, y, lat, lon) {
            const token = ++requestToken;
            // Try a real named business/POI first - only fall back to the plain
            // reverse-geocoded address when nothing is nearby, keeping this to exactly one
            // interop round-trip per hover in both cases.
            const business = await dotNetRef.invokeMethodAsync('GetBusinessCardAsync', lat, lon);
            if (token !== requestToken) return; // a newer hover already superseded this one
            if (business) {
                showBusinessCard(x, y, business);
                return;
            }
            const place = await dotNetRef.invokeMethodAsync('ReverseGeocodeAsync', lat, lon);
            if (token !== requestToken) return;
            if (place) showTooltip(x, y, place);
        }

        return {
            hide: function () { requestToken++; hideTooltip(); },
            identify: identify,
            dispose: function () { if (tooltip && tooltip.parentNode) tooltip.parentNode.removeChild(tooltip); }
        };
    }

    function setUpHoverIdentify(viewer, dotNetRef) {
        const card = createHoverCard(viewer.container.closest('.tg-shell'), dotNetRef);
        const hideTooltip = card.hide;
        let debounceHandle = null;
        let isDragging = false;
        const handler = new Cesium.ScreenSpaceEventHandler(viewer.scene.canvas);
        handler.setInputAction(function () {
            isDragging = true;
            hideTooltip();
        }, Cesium.ScreenSpaceEventType.LEFT_DOWN);
        handler.setInputAction(function () {
            isDragging = false;
        }, Cesium.ScreenSpaceEventType.LEFT_UP);
        handler.setInputAction(function (movement) {
            hideTooltip();
            if (debounceHandle) clearTimeout(debounceHandle);
            if (isDragging) return;
            if (viewer.camera.positionCartographic.height > MIN_HOVER_HEIGHT_METERS) return;

            const screenPosition = movement.endPosition;
            debounceHandle = setTimeout(async function () {
                const cartesian = viewer.camera.pickEllipsoid(screenPosition, viewer.scene.globe.ellipsoid);
                if (!cartesian) return;
                const cartographic = Cesium.Cartographic.fromCartesian(cartesian);
                await card.identify(screenPosition.x, screenPosition.y,
                    Cesium.Math.toDegrees(cartographic.latitude), Cesium.Math.toDegrees(cartographic.longitude));
            }, HOVER_DEBOUNCE_MS);
        }, Cesium.ScreenSpaceEventType.MOUSE_MOVE);

        return {
            dispose: function () {
                if (debounceHandle) clearTimeout(debounceHandle);
                handler.destroy();
                card.dispose();
            }
        };
    }

    // Feature: location search / jump-to. Geocoded server-side via the dotNetRef already used
    // for OnGlobeViewChanged, not a client-side fetch() - see GeocodingService's own comment for
    // why (Photon needs a real identifying User-Agent a browser can't set; its Census Bureau
    // fallback for exact US addresses isn't CORS-open at all). Both providers are free, need no
    // API key, and this feature briefly called Nominatim, then Photon, directly from the browser
    // before landing here - Nominatim started returning "Access denied" for this app (the same
    // OSM Foundation policy enforcement that separately blocked this page's old tile-based
    // basemap), and Photon alone still missed real, current US residential addresses often
    // enough to matter.
    // fly(lat, lon) moves whichever map is showing (the Cesium globe, or the Mac's Apple map).
    function setUpLocationSearch(fly, dotNetRef) {
        const input = document.getElementById('tg-search-input');
        const button = document.getElementById('tg-search-button');
        const status = document.getElementById('tg-search-status');
        if (!input || !button || !status) return;

        async function performSearch() {
            const query = input.value.trim();
            if (!query) return;

            status.textContent = 'SEARCHING...';
            try {
                const hit = await dotNetRef.invokeMethodAsync('GeocodeAsync', query);
                if (!hit) {
                    status.textContent = 'NOT FOUND';
                    return;
                }

                status.textContent = '';
                fly(Number(hit.latitude), Number(hit.longitude));
            } catch (e) {
                status.textContent = 'SEARCH FAILED';
            }
        }

        button.addEventListener('click', performSearch);
        input.addEventListener('keydown', function (event) {
            if (event.key === 'Enter') {
                event.preventDefault();
                performSearch();
            }
        });
    }

    // Photo placement (06-11-26): a photo's own EXIF says where and when it was taken, and often
    // which way the camera faced. It's read here in the browser and never uploaded. The camera
    // button opens a file picker; a photo dropped on the globe works too.
    function setUpPhotoPlacement(containerId) {
        const button = document.getElementById('tg-photo-button');
        const input = document.getElementById('tg-photo-input');
        const status = document.getElementById('tg-search-status');
        const entry = entryFor(containerId);
        if (!entry) return;
        async function place(file) {
            if (!file) return;
            if (status) status.textContent = 'READING PHOTO...';
            try {
                const info = readPhotoExif(new Uint8Array(await file.arrayBuffer()));
                const message = placePhoto(containerId, info, file.name);
                if (status) status.textContent = message;
            } catch (e) {
                if (status) status.textContent = 'COULDN\'T READ THAT PHOTO';
            }
        }
        if (button && input) {
            button.addEventListener('click', function () { input.value = ''; input.click(); });
            input.addEventListener('change', function () { place(input.files && input.files[0]); });
        }
        const container = entry.viewer ? entry.viewer.container : document.getElementById(containerId);
        if (!container) return;
        container.addEventListener('dragover', function (event) {
            if (event.dataTransfer && Array.from(event.dataTransfer.types || []).indexOf('Files') >= 0) event.preventDefault();
        });
        container.addEventListener('drop', function (event) {
            const file = event.dataTransfer && event.dataTransfer.files && event.dataTransfer.files[0];
            if (!file) return;
            event.preventDefault();
            place(file);
        });
    }

    // info: { latitude, longitude, altitude, heading, takenAt, make, model } or null. Draws a pin
    // (and a line the way the camera faced), flies there, and returns the status line.
    function photoMessage(info) {
        return 'PHOTO PLACED' + (info.takenAt ? ' · TAKEN ' + info.takenAt : '') +
            (typeof info.heading === 'number' ? ' · FACING ' + Math.round(info.heading) + '°' : '');
    }

    // The point 300 m the way the camera faced, [lat, lon].
    function photoFacing(info) {
        const meters = 300, earth = 6371000, bearing = info.heading * Math.PI / 180, lat = info.latitude * Math.PI / 180;
        return [info.latitude + (meters * Math.cos(bearing) / earth) * 180 / Math.PI,
            info.longitude + (meters * Math.sin(bearing) / (earth * Math.cos(lat))) * 180 / Math.PI];
    }

    function placePhoto(containerId, info, name) {
        const entry = entryFor(containerId);
        if (!entry) return '';
        if (!info || typeof info.latitude !== 'number' || typeof info.longitude !== 'number') {
            return 'NO LOCATION IN THIS PHOTO (APPS OFTEN REMOVE IT WHEN SHARING)';
        }
        // The Mac's Apple map (20-11-26): the same pin (clicks open the same panel) and facing line.
        if (!entry.viewer && entry.post) {
            const photo = Object.assign({ name: name || 'Photo' }, info);
            const items = [Object.assign({ id: 'photo', lat: info.latitude, lon: info.longitude, title: 'PHOTO' }, photo)];
            if (typeof info.heading === 'number') {
                const to = photoFacing(info);
                items.push({ id: 'photo-facing', path: [[info.longitude, info.latitude], [to[1], to[0]]] }); // [lon, lat] pairs (NativeShapes)
            }
            entry.post('setPhoto', [entry.containerId, items]);
            entry.post('flyTo', [entry.containerId, info.latitude, info.longitude, 2500]);
            return photoMessage(info);
        }
        const entities = entry.viewer.entities;
        (entry.photoEntities || []).forEach(function (e) { entities.remove(e); });
        entry.photoEntities = [];
        const photo = Object.assign({ name: name || 'Photo' }, info);
        const pin = entities.add({
            position: Cesium.Cartesian3.fromDegrees(info.longitude, info.latitude),
            billboard: Object.assign(macPin('setPhoto', photo), { disableDepthTestDistance: 0 })
        });
        pin._tacticalGlobePhoto = photo;
        entry.photoEntities.push(pin);
        if (typeof info.heading === 'number') {
            // 300 m the way the camera faced.
            const to = photoFacing(info), toLat = to[0], toLon = to[1];
            entry.photoEntities.push(entities.add({
                polyline: {
                    positions: Cesium.Cartesian3.fromDegreesArray([info.longitude, info.latitude, toLon, toLat]),
                    width: 3, material: Cesium.Color.fromCssColorString(owAccent()), clampToGround: true
                }
            }));
        }
        flyTo(containerId, info.latitude, info.longitude, 2500);
        entry.viewer.scene.requestRender();
        return photoMessage(info);
    }

    function openPhotoPanel(photo) {
        closeIncidentPanel();
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        const facts = [['WHERE', photo.latitude.toFixed(5) + ', ' + photo.longitude.toFixed(5)]];
        if (photo.takenAt) facts.push(['TAKEN', photo.takenAt + ' (the camera\'s clock)']);
        if (typeof photo.heading === 'number') facts.push(['FACING', Math.round(photo.heading) + '°']);
        if (typeof photo.altitude === 'number') facts.push(['ALTITUDE', Math.round(photo.altitude) + ' M']);
        if (photo.make || photo.model) facts.push(['CAMERA', [photo.make, photo.model].filter(Boolean).join(' ')]);
        panel.innerHTML =
            '<div class="tg-stream-panel-header"><span>' + escapeHtml(photo.name) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button></div>' +
            '<div class="tg-stream-panel-body">' +
            '<dl class="tg-incident-facts">' + facts.map(function (f) {
                return '<dt>' + f[0] + '</dt><dd>' + escapeHtml(String(f[1]).toUpperCase()) + '</dd>';
            }).join('') + '</dl>' +
            '<div>Read from the photo itself, here in your browser. Nothing was uploaded.</div>' +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
    }

    // The EXIF block's TIFF header: in a JPEG it follows "Exif\0\0" in the APP1 segment; in an
    // iPhone HEIC the Exif item holds the same; a TIFF file starts with it.
    function readPhotoExif(bytes) {
        let start = -1;
        for (let i = 0; i + 10 < bytes.length; i++) {
            if (bytes[i] === 0x45 && bytes[i + 1] === 0x78 && bytes[i + 2] === 0x69 && bytes[i + 3] === 0x66 && bytes[i + 4] === 0 && bytes[i + 5] === 0
                && ((bytes[i + 6] === 0x49 && bytes[i + 7] === 0x49) || (bytes[i + 6] === 0x4d && bytes[i + 7] === 0x4d))) {
                start = i + 6;
                break;
            }
        }
        if (start < 0 && bytes.length > 8 && ((bytes[0] === 0x49 && bytes[1] === 0x49) || (bytes[0] === 0x4d && bytes[1] === 0x4d))) start = 0;
        if (start < 0) return null;
        try {
            return readTiff(new DataView(bytes.buffer, bytes.byteOffset + start, bytes.length - start));
        } catch (e) {
            return null;
        }
    }

    function readTiff(view) {
        const little = view.getUint16(0) === 0x4949;
        const u16 = function (o) { return view.getUint16(o, little); };
        const u32 = function (o) { return view.getUint32(o, little); };
        if (u16(2) !== 42) return null;
        const sizes = { 1: 1, 2: 1, 3: 2, 4: 4, 5: 8, 7: 1, 9: 4, 10: 8 };
        function directory(offset) {
            const tags = {};
            const count = u16(offset);
            for (let i = 0; i < count && i < 500; i++) {
                const at = offset + 2 + i * 12;
                const type = u16(at + 2), n = u32(at + 4);
                const size = (sizes[type] || 1) * n;
                tags[u16(at)] = { type: type, count: n, offset: size <= 4 ? at + 8 : u32(at + 8) };
            }
            return tags;
        }
        function text(tag) {
            if (!tag || tag.type !== 2) return null;
            let s = '';
            for (let i = 0; i < tag.count && i < 200; i++) {
                const c = view.getUint8(tag.offset + i);
                if (c === 0) break;
                s += String.fromCharCode(c);
            }
            return s.trim() || null;
        }
        function rationals(tag) {
            if (!tag || (tag.type !== 5 && tag.type !== 10)) return null;
            const values = [];
            for (let i = 0; i < tag.count && i < 8; i++) {
                const n = tag.type === 10 ? view.getInt32(tag.offset + i * 8, little) : u32(tag.offset + i * 8);
                const d = tag.type === 10 ? view.getInt32(tag.offset + i * 8 + 4, little) : u32(tag.offset + i * 8 + 4);
                values.push(d === 0 ? 0 : n / d);
            }
            return values;
        }
        function degrees(tag, ref) {
            const parts = rationals(tag);
            if (!parts || parts.length < 3) return null;
            const value = parts[0] + parts[1] / 60 + parts[2] / 3600;
            return ref === 'S' || ref === 'W' ? -value : value;
        }
        const ifd0 = directory(u32(4));
        const exif = ifd0[0x8769] ? directory(u32(ifd0[0x8769].offset)) : {};
        const gps = ifd0[0x8825] ? directory(u32(ifd0[0x8825].offset)) : {};
        const latitude = degrees(gps[2], text(gps[1]));
        const longitude = degrees(gps[4], text(gps[3]));
        const altitude = rationals(gps[6]);
        const heading = rationals(gps[17]);
        const taken = text(exif[0x9003]) || text(ifd0[0x0132]);
        const match = taken && /^(\d{4}):(\d{2}):(\d{2}) (\d{2}):(\d{2})/.exec(taken);
        const valid = typeof latitude === 'number' && typeof longitude === 'number' && Math.abs(latitude) <= 90 && Math.abs(longitude) <= 180
            && !(latitude === 0 && longitude === 0);
        return {
            latitude: valid ? latitude : null,
            longitude: valid ? longitude : null,
            altitude: altitude ? (gps[5] && view.getUint8(gps[5].offset) === 1 ? -altitude[0] : altitude[0]) : null,
            heading: heading ? heading[0] % 360 : null,
            takenAt: match ? match[3] + '-' + match[2] + '-' + match[1].slice(2) + ' ' + match[4] + ':' + match[5] : null,
            make: text(ifd0[0x010f]),
            model: text(ifd0[0x0110])
        };
    }

    // Shareable view links: encodes the current camera position + whatever camera(s) are open
    // (a single stream panel's _tgCamera, or a watch wall's _tgCameras - both stamped when
    // opened, see openStreamPanel/openWatchWallWithCameras) via BuildShareLinkAsync, which
    // returns a stateless, self-contained absolute URL (see SharedGridViewCodec) rather than a
    // DB-backed token. Returns the built URL (or null if there's no active viewer) regardless of
    // whether the clipboard write itself succeeds, so a caller can still show/log the link.
    async function buildShareLink(containerId) {
        const entry = entryFor(containerId);
        if (!entry) return null;

        // The Mac's Apple map keeps currentView from its region (20-11-26); the globe has a camera.
        const carto = entry.viewer ? entry.viewer.camera.positionCartographic : null;
        const view = entry.currentView || (carto && {
            lat: Cesium.Math.toDegrees(carto.latitude),
            lon: Cesium.Math.toDegrees(carto.longitude),
            height: carto.height
        });
        if (!view) return null;

        let openCameras = [];
        if (streamPanel && streamPanel._tgCamera) {
            openCameras = [streamPanel._tgCamera];
        } else if (watchWallPanel && watchWallPanel._tgCameras) {
            openCameras = watchWallPanel._tgCameras;
        }
        const dtoCameras = openCameras.map(function (c) {
            return {
                id: c.id, name: c.name, lat: c.lat, lon: c.lon, streamUrl: c.streamUrl,
                streamKind: c.streamKind, sourceName: c.sourceName, sourceAttributionUrl: c.sourceAttributionUrl
            };
        });

        const url = await entry.dotNetRef.invokeMethodAsync('BuildShareLinkAsync', view.lat, view.lon, view.height, dtoCameras);
        try {
            await navigator.clipboard.writeText(url);
        } catch (e) {
            // Clipboard access can be denied (permissions, a non-secure context, a headless test
            // environment) - the link is still returned so a caller can fall back to showing it.
        }
        return url;
    }

    function setUpShareLink(containerId) {
        const button = document.getElementById('tg-share-button');
        if (!button) return;
        button.addEventListener('click', async function () {
            const originalText = button.textContent;
            try {
                const url = await buildShareLink(containerId);
                button.textContent = url ? 'COPIED!' : 'COPY FAILED';
            } catch (e) {
                button.textContent = 'COPY FAILED';
            }
            setTimeout(function () { button.textContent = originalText; }, 1500);
        });
    }

    // Module-level, registered at most once regardless of how many times init()/dispose() runs
    // across page visits within the same document - an addEventListener per init() call would
    // otherwise accumulate duplicate listeners (each toggling the same button an extra time) if
    // this page is ever navigated away from and back to without a full page reload.
    let keyboardShortcutsRegistered = false;

    // R/A synthesize a click on the actual toggle buttons (reusing their existing Blazor
    // @onclick wiring rather than duplicating the toggle logic here); Escape closes the stream
    // panel directly since that's a purely client-side UI state with no server round-trip.
    function ensureKeyboardShortcutsRegistered() {
        if (keyboardShortcutsRegistered) return;
        keyboardShortcutsRegistered = true;

        document.addEventListener('keydown', function (event) {
            if (viewers.size === 0 && !nativeEntry) return;
            const tag = (event.target && event.target.tagName || '').toLowerCase();
            if (tag === 'input' || tag === 'textarea') return;

            if (event.key === 'r' || event.key === 'R') {
                const button = document.querySelector('[data-tg-toggle="radar"]');
                if (button) button.click();
            } else if (event.key === 'a' || event.key === 'A') {
                const button = document.querySelector('[data-tg-toggle="alerts"]');
                if (button) button.click();
            } else if (event.key === 'i' || event.key === 'I') {
                const button = document.querySelector('[data-tg-toggle="incidents"]');
                if (button) button.click();
            } else if (event.key === 'c' || event.key === 'C') {
                const button = document.querySelector('[data-tg-toggle="coverage"]');
                if (button) button.click();
            } else if (event.key === 's' || event.key === 'S') {
                const button = document.querySelector('[data-tg-toggle="select"]');
                if (button) button.click();
            } else if (event.key === 'f' || event.key === 'F') {
                const button = document.querySelector('[data-tg-toggle="favorites"]');
                if (button) button.click();
            } else if (event.key === 'Escape') {
                closeStreamPanel();
                closeIncidentPanel();
                closeWatchWall();
            }
        });
    }

    // Cesium's default credit container floats over the canvas with its own light-on-dark
    // styling that clashes with the terminal theme - redirect it into the attribution bar this
    // page already renders (see OverwatchGrid.razor's .tg-attribution) instead of hiding it
    // outright, since OSM's attribution requirement still needs to be satisfied somewhere visible.
    function makeCreditContainer(container) {
        const el = document.createElement('div');
        el.style.display = 'none';
        container.appendChild(el);
        return el;
    }

    // Camera pins by difference (13-11-26): the server sends only the pins added or changed and the
    // ids removed since its last send; this keeps the full set and draws it through setCameraPins
    // (looked up at call time, so the Mac app's adapter gets the whole list locally). A pan used to
    // resend every pin in view (measured ~480 KB a pan).
    const cameraPinSets = new Map();

    function updateCameraPins(added, removedIds) {
        let pins = cameraPinSets.get('tg-viewport');
        if (!pins) { pins = new Map(); cameraPinSets.set('tg-viewport', pins); }
        (removedIds || []).forEach(function (id) { pins.delete(id); });
        (added || []).forEach(function (pin) { pins.set(pin.id, pin); });
        return window.tacticalGlobe.setCameraPins(Array.from(pins.values()));
    }

    function resetCameraPins() { cameraPinSets.delete('tg-viewport'); }

    function setCameraPins(containerIdOrPins, maybePins) {
        // Supports being called as setCameraPins(pins) for the single-globe case this page
        // actually uses today, or setCameraPins(containerId, pins) if a future page ever hosts
        // more than one globe at once.
        let containerId = 'tg-viewport';
        let pins = containerIdOrPins;
        if (typeof containerIdOrPins === 'string') {
            containerId = containerIdOrPins;
            pins = maybePins;
        }

        const entry = viewers.get(containerId);
        if (!entry) return;

        // Diffs against the previous frame instead of removing every entity and re-adding every
        // pin from scratch on every settle. With this app's now much larger per-state camera
        // counts (some sources run into the hundreds/thousands nationwide), a small pan used to
        // rebuild the ENTIRE visible set - a real, visible stutter - even though most pins hadn't
        // actually moved or changed. Now only the pins that left or entered the view are
        // touched; everything still in view keeps its existing Cesium entity untouched.
        const nextPins = pins || [];
        const nextIds = new Set(nextPins.map(function (p) { return p.id; }));

        entry.cameraEntities.forEach(function (entity, id) {
            if (!nextIds.has(id)) {
                entry.cameraDataSource.entities.remove(entity);
                entry.cameraEntities.delete(id);
            }
        });

        nextPins.forEach(function (pin) {
            const existing = entry.cameraEntities.get(pin.id);
            if (existing) {
                // Same camera, same position - just keep its payload (e.g. isFavorite) current
                // for anything that reads it straight off the entity, without touching Cesium's
                // scene graph at all.
                existing._tacticalGlobeCamera = pin;
                // Its health or stream can change the pin's shape (cached images; Cesium only
                // reloads when the image differs).
                const image = cameraPinImage(pin, entry.selectedCameras.has(pin.id), existing._tacticalGlobeAlertSeverity);
                if (existing.billboard && existing.billboard.image && existing.billboard.image.getValue() !== image) {
                    existing.billboard.image = image;
                }
                return;
            }
            const entity = entry.cameraDataSource.entities.add({
                position: Cesium.Cartesian3.fromDegrees(pin.lon, pin.lat),
                billboard: {
                    // scene.pick hit-tests against the billboard's actual rendered size, so a
                    // bigger billboard is a genuinely bigger, easier click target, not just a
                    // cosmetic change - 14px was hard to land precisely, especially in areas with
                    // hundreds of nearby cameras (e.g. Austin, Georgia).
                    image: cameraPinImage(pin, entry.selectedCameras.has(pin.id)),
                    width: macDiscSize(false, false),
                    height: macDiscSize(false, false),
                    color: Cesium.Color.WHITE,
                    disableDepthTestDistance: 0
                }
            });
            entity._tacticalGlobeCamera = pin;
            entry.cameraEntities.set(pin.id, entity);
        });
    }

    // Used by the coverage index (jump straight to a known-covered region) - reuses the exact
    // Cartesian3.fromDegrees(lon, lat, height) + camera.flyTo shape already established for
    // location search, just parameterized instead of driven by a geocode result.
    // durationSeconds is optional: omitted keeps Cesium's own distance-based animation (every
    // existing caller); 0 places the camera immediately.
    function flyToBounds(containerId, west, south, east, north) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.viewer.camera.flyTo({ destination: Cesium.Rectangle.fromDegrees(Number(west), Number(south), Number(east), Number(north)) });
    }

    function flyTo(containerId, lat, lon, heightMeters, durationSeconds) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        const options = {
            destination: Cesium.Cartesian3.fromDegrees(Number(lon), Number(lat), Number(heightMeters))
        };
        if (typeof durationSeconds === 'number') options.duration = durationSeconds;
        entry.viewer.camera.flyTo(options);
    }

    // Map control buttons: zoom in/out by half/double the camera height, and back to the
    // whole-globe view the page opens on.
    function zoom(containerId, zoomIn) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        const camera = entry.viewer.camera;
        const height = camera.positionCartographic.height;
        if (zoomIn) camera.zoomIn(height * 0.5);
        else camera.zoomOut(Math.min(height, 20000000));
    }

    // Street view ("drop the person"): a marker where the person was dropped, and drag-and-drop
    // of the person button ([data-tg-streetview]) onto the globe. A plain click on the button
    // uses the same click-to-pick mode as route stops instead (handled by the page).
    const STREET_VIEW_DRAG_TYPE = 'text/x-gws-streetview';

    function setStreetViewMarker(containerId, lat, lon) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        clearStreetViewMarker(containerId);
        entry.streetViewEntity = entry.viewer.entities.add({
            position: Cesium.Cartesian3.fromDegrees(Number(lon), Number(lat)),
            billboard: Object.assign(macPin('setStreetViewMarker', {}), { disableDepthTestDistance: 0 })
        });
    }

    function clearStreetViewMarker(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || !entry.streetViewEntity) return;
        entry.viewer.entities.remove(entry.streetViewEntity);
        entry.streetViewEntity = null;
    }

    function enableStreetViewDrop(containerId) {
        const entry = entryFor(containerId);
        if (!entry || entry.streetViewDropEnabled) return;
        if (!entry.viewer) { enableNativeStreetViewDrop(entry); return; }
        entry.streetViewDropEnabled = true;
        document.addEventListener('dragstart', function (event) {
            const button = event.target.closest && event.target.closest('[data-tg-streetview]');
            if (!button) return;
            event.dataTransfer.setData(STREET_VIEW_DRAG_TYPE, '1');
            event.dataTransfer.effectAllowed = 'copy';
        });
        const target = entry.viewer.container;
        target.addEventListener('dragover', function (event) {
            if (!event.dataTransfer || !Array.from(event.dataTransfer.types).includes(STREET_VIEW_DRAG_TYPE)) return;
            event.preventDefault();
            event.dataTransfer.dropEffect = 'copy';
        });
        target.addEventListener('drop', function (event) {
            if (!event.dataTransfer || !Array.from(event.dataTransfer.types).includes(STREET_VIEW_DRAG_TYPE)) return;
            event.preventDefault();
            const rect = entry.viewer.scene.canvas.getBoundingClientRect();
            const position = new Cesium.Cartesian2(event.clientX - rect.left, event.clientY - rect.top);
            const cartesian = entry.viewer.camera.pickEllipsoid(position, entry.viewer.scene.globe.ellipsoid);
            if (!cartesian) return;
            const carto = Cesium.Cartographic.fromCartesian(cartesian);
            entry.dotNetRef.invokeMethodAsync('OnStreetViewDropped',
                Cesium.Math.toDegrees(carto.latitude), Cesium.Math.toDegrees(carto.longitude));
        });
    }

    // Time machine: the past view drawn on its own layers - an archived radar mosaic, plus the
    // incidents and earthquakes that were active then - so the live layers (which the page
    // switches off meanwhile) never mix with history.

    function setTimeMachine(containerId, snapshot) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || !snapshot) return;
        clearTimeMachine(containerId);
        const tm = entry.timeMachine = { layer: null, entities: [] };
        if (snapshot.radarTileUrl) {
            tm.layer = entry.viewer.imageryLayers.addImageryProvider(new Cesium.UrlTemplateImageryProvider({
                url: snapshot.radarTileUrl,
                maximumLevel: 10,
                credit: 'Radar: NOAA NEXRAD via Iowa Environmental Mesonet'
            }));
            tm.layer.alpha = 0.7;
        }
        // The Mac look (26-11-26): each recorded item is the Mac's time machine disc, without a label.
        const add = (item) => tm.entities.push(entry.viewer.entities.add({
            position: Cesium.Cartesian3.fromDegrees(Number(item.lon), Number(item.lat)),
            name: item.title,
            billboard: Object.assign(macPin('setTimeMachine', item, { callout: null }), { disableDepthTestDistance: 0 })
        }));
        (snapshot.incidents || []).forEach(item => add(item));
        (snapshot.earthquakes || []).forEach(item => add(item));
        // #6: aircraft, ships and outage areas recorded near that moment (live-layer history).
        (snapshot.tracks || []).forEach(item => add(item));
    }

    function clearTimeMachine(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || !entry.timeMachine) return;
        if (entry.timeMachine.layer) entry.viewer.imageryLayers.remove(entry.timeMachine.layer, true);
        entry.timeMachine.entities.forEach(entity => entry.viewer.entities.remove(entity));
        entry.timeMachine = null;
    }

    // Live aircraft (OpenSky): a small plane arrow turned to its heading, with callsign and
    // altitude shown when zoomed in. aircraft: [{ id, callsign, lat, lon, altitudeFeet, speedKnots, heading }].
    // The Mac look (26-11-26): an aircraft is the Mac's disc, turned to its heading (a web extra).

    // Drawn as a BillboardCollection + LabelCollection rather than entities. Labels are the real
    // cost (400 of them measured +50 ms/frame in software rendering, even when hidden by
    // distance), so they're only built when the camera is close enough to read them; the page
    // redraws aircraft on every view change, so they appear as you zoom in.
    function setAircraft(containerId, aircraft) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        if (!entry.aircraftPrimitives) {
            entry.aircraftPrimitives = {
                // Thermal tint (engine glow) under the chevrons; shown from the regional stage down.
                thermal: entry.viewer.scene.primitives.add(new Cesium.BillboardCollection()),
                billboards: entry.viewer.scene.primitives.add(new Cesium.BillboardCollection()),
                labels: entry.viewer.scene.primitives.add(new Cesium.LabelCollection())
            };
        }
        const billboards = entry.aircraftPrimitives.billboards;
        const labels = entry.aircraftPrimitives.labels;
        const thermal = entry.aircraftPrimitives.thermal;
        billboards.removeAll();
        labels.removeAll();
        thermal.removeAll();
        thermal.show = thermalOn();
        const thermalColour = Cesium.Color.WHITE.withAlpha(entry.thermalShown === false ? 0 : 1);
        const selectedId = entry.aircraftPath && entry.aircraftPath.id;
        const close = macIsClose(entry);
        (aircraft || []).forEach(function (plane) {
            const position = Cesium.Cartesian3.fromDegrees(Number(plane.lon), Number(plane.lat));
            const selected = plane.id === selectedId;
            // A plane squawking 7500/7600/7700 is the Mac's red emergency disc (flight anomalies, 13-11-26).
            // The id is what scene.pick hands the click handler, so clicking a plane opens its panel.
            const pickId = { _tacticalGlobeAircraft: plane };
            const style = macMarker('setAircraft', plane);
            const bare = close && !selected && macShowsSilhouette(style);
            const pin = bare
                ? { image: macSilhouette(style.symbol, style.tone), width: GLYPHS.silhouettePixels, height: GLYPHS.silhouettePixels, color: Cesium.Color.WHITE }
                : macPin('setAircraft', plane, { selected: selected, callout: null });
            const tag = close && !plane.sanctioned ? macTag('setAircraft', plane) : null;
            if (tag) labels.add(macTagLabel(tag, style.tone, position));
            billboards.add({
                id: pickId, position: position, image: pin.image, width: pin.width, height: pin.height, color: pin.color,
                rotation: -Cesium.Math.toRadians(Number(plane.heading) || 0), alignedAxis: Cesium.Cartesian3.ZERO,
                disableDepthTestDistance: 0
            });
            thermal.add({
                position: position, image: markerGlyph('engines'), width: pin.width, height: pin.height, color: thermalColour,
                rotation: -Cesium.Math.toRadians(Number(plane.heading) || 0), alignedAxis: Cesium.Cartesian3.ZERO,
                disableDepthTestDistance: 0
            });
            if (entry.bracketAircraftId !== null && entry.bracketAircraftId === plane.id) entry.bracketPosition = position;
            if (selected) updateSelectedAircraft(entry, plane);
            if (entry.targetLock && entry.targetLock.kind === 'aircraft' && String(entry.targetLock.id) === String(plane.id)) {
                applyAircraftLockCamera(entry, plane, entry.targetLock.mode);
            }
            // No callsign labels on the map, as on the Mac: the hover card and window carry them.
            // A sanctioned airframe (Mode S match, 11-12-26) is the exception, like a sanctioned ship.
            if (plane.sanctioned) {
                labels.add({
                    position: position, text: (String(plane.callsign || '').trim() || String(plane.id).toUpperCase()) + ' \u00b7 ' + plane.sanctioned,
                    font: '600 12px system-ui, sans-serif', fillColor: Cesium.Color.WHITE,
                    showBackground: true, backgroundColor: Cesium.Color.fromCssColorString('#b42318').withAlpha(0.9),
                    pixelOffset: new Cesium.Cartesian2(0, -24), disableDepthTestDistance: Number.POSITIVE_INFINITY
                });
            }
        });
    }

    const AIRCRAFT_PATH_COLOUR = '#dbe6f5';

    // A plane's reported altitude in metres (feet in the feed), or 0 when it has none.
    function aircraftAltitudeMetres(plane) {
        const feet = Number(plane && plane.altitudeFeet);
        return Number.isFinite(feet) && feet > 0 ? feet * 0.3048 : 0;
    }

    // Recolours the clicked plane straight away rather than waiting for the next minute's refresh.
    function highlightAircraft(entry, id, on) {
        const billboards = entry.aircraftPrimitives && entry.aircraftPrimitives.billboards;
        if (!billboards) return;
        for (let i = 0; i < billboards.length; i++) {
            const b = billboards.get(i);
            if (!b.id || b.id._tacticalGlobeAircraft.id !== id) continue;
            const pin = macPin('setAircraft', b.id._tacticalGlobeAircraft, { selected: on, callout: null });
            b.image = pin.image;
            b.width = pin.width;
            b.height = pin.height;
        }
    }

    function formatAircraftReadings(plane) {
        return {
            alt: Number.isFinite(plane.altitudeFeet) ? (Math.round(plane.altitudeFeet / 100) * 100).toLocaleString('en-US') + ' FT' : '\u2014',
            speed: Number.isFinite(plane.speedKnots) ? Math.round(plane.speedKnots) + ' KN' : '\u2014',
            heading: Number.isFinite(plane.heading) ? Math.round(plane.heading) + '\u00b0' : '\u2014'
        };
    }

    function airportText(airport) {
        return airport.code + (airport.city ? ' (' + airport.city + ')' : '');
    }

    // Clicked aircraft: opens straight away with what the globe already knows (callsign, altitude,
    // speed), then fills in GetAircraftDetailAsync's lookup and draws the path. Unlike the other
    // info panels this one floats without the darkening backdrop, so the path stays visible and
    // the globe can still be panned and zoomed while it's open.
    // On the Mac app the map is native MapKit, so there is no Cesium viewer entry. The adapter
    // below sets this stand-in so panels and camera selection work the same there.
    // { containerId, viewer: null, dotNetRef, selectMode, selectedCameras, cameraEntities, aircraftPath, post }
    let nativeEntry = null;
    // The Mac's Apple map: the place under a point of the map container, as { lat, lon,
    // metresPerPoint }, or null (set by the native branch, 20-11-26).
    let nativeLocatePoint = null;

    // Street view drop on the Mac's Apple map (20-11-26): the same drag of the person button.
    function enableNativeStreetViewDrop(entry) {
        const target = document.getElementById(entry.containerId);
        if (!target || !nativeLocatePoint) return;
        entry.streetViewDropEnabled = true;
        document.addEventListener('dragstart', function (event) {
            const button = event.target.closest && event.target.closest('[data-tg-streetview]');
            if (!button) return;
            event.dataTransfer.setData(STREET_VIEW_DRAG_TYPE, '1');
            event.dataTransfer.effectAllowed = 'copy';
        });
        target.addEventListener('dragover', function (event) {
            if (!event.dataTransfer || !Array.from(event.dataTransfer.types).includes(STREET_VIEW_DRAG_TYPE)) return;
            event.preventDefault();
            event.dataTransfer.dropEffect = 'copy';
        });
        target.addEventListener('drop', function (event) {
            if (!event.dataTransfer || !Array.from(event.dataTransfer.types).includes(STREET_VIEW_DRAG_TYPE)) return;
            event.preventDefault();
            const rect = target.getBoundingClientRect();
            if (rect.width <= 0 || rect.height <= 0) return;
            nativeLocatePoint((event.clientX - rect.left) / rect.width, (event.clientY - rect.top) / rect.height).then(function (place) {
                if (place && entry.dotNetRef) entry.dotNetRef.invokeMethodAsync('OnStreetViewDropped', place.lat, place.lon);
            });
        });
    }

    // City traffic on the Mac's Apple map (20-11-26): the road or live-speed line nearest a click
    // that hit no pin, within about 12 points, as the globe's click on a line. Paths are [lon, lat].
    function nearestTrafficLine(data, lat, lon, metresPerPoint) {
        if (!data) return null;
        const reach = Math.max(15, 12 * (Number(metresPerPoint) || 0));
        const kx = Math.cos(lat * Math.PI / 180) * 111320, ky = 110540;
        const pairs = function (path) {
            if (!Array.isArray(path)) return [];
            if (typeof path[0] === 'number') {
                const out = [];
                for (let i = 0; i + 1 < path.length; i += 2) out.push([path[i], path[i + 1]]);
                return out;
            }
            return path;
        };
        const distance = function (path) {
            const points = pairs(path);
            let best = Infinity;
            for (let i = 1; i < points.length; i++) {
                const ax = (points[i - 1][0] - lon) * kx, ay = (points[i - 1][1] - lat) * ky;
                const bx = (points[i][0] - lon) * kx, by = (points[i][1] - lat) * ky;
                const dx = bx - ax, dy = by - ay, length = dx * dx + dy * dy;
                const t = length > 0 ? Math.max(0, Math.min(1, -(ax * dx + ay * dy) / length)) : 0;
                best = Math.min(best, Math.hypot(ax + t * dx, ay + t * dy));
            }
            return best;
        };
        // Live speeds are drawn over the counts, so they win a near-tie, as on the globe.
        let found = null, foundDistance = reach;
        (data.speeds || []).forEach(function (link) {
            const d = distance(link.path);
            if (d <= foundDistance) { found = { speed: link }; foundDistance = d; }
        });
        if (found) return found;
        (data.roads || []).forEach(function (road) {
            (road.paths || []).forEach(function (path) {
                const d = distance(path);
                if (d < foundDistance) { found = { road: road }; foundDistance = d; }
            });
        });
        return found;
    }

    function entryFor(containerId) {
        const id = containerId || 'tg-viewport';
        return viewers.get(id) || (nativeEntry && nativeEntry.containerId === id ? nativeEntry : null);
    }

    function shellFor(entry) {
        const container = entry.viewer ? entry.viewer.container : document.getElementById(entry.containerId);
        return container ? container.closest('.tg-shell') : null;
    }

    function openAircraftPanel(containerId, plane) {
        const entry = entryFor(containerId);
        if (!entry) return;
        closeAircraftPanel();
        const shell = shellFor(entry);
        if (!shell) return;
        const readings = formatAircraftReadings(plane);
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel tg-aircraft-panel';
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>' + escapeHtml(plane.callsign || String(plane.id).toUpperCase()) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body">' +
            '<div class="tg-incident-type" data-aircraft-use>LOOKING UP\u2026</div>' +
            '<dl class="tg-incident-facts" data-aircraft-facts></dl>' +
            '<dl class="tg-incident-facts">' +
            '<dt>ALTITUDE</dt><dd data-live="alt">' + readings.alt + '</dd>' +
            '<dt>SPEED</dt><dd data-live="speed">' + readings.speed + '</dd>' +
            '<dt>HEADING</dt><dd data-live="heading">' + readings.heading + '</dd>' +
            '</dl>' +
            '<div class="tg-aircraft-route-note" data-aircraft-note></div>' +
            '<div class="tg-lock-actions">' +
            '<button type="button" class="tg-aircraft-fit" data-aircraft-lock="chase">LOCK CHASE</button>' +
            '<button type="button" class="tg-aircraft-fit" data-aircraft-lock="cockpit">COCKPIT VIEW</button>' +
            '<button type="button" class="tg-aircraft-fit" data-aircraft-fit hidden>SHOW WHOLE PATH</button>' +
            '</div>' +
            '<div class="tg-stream-panel-meta">SOURCES: <a href="https://www.adsbdb.com" target="_blank" rel="noopener noreferrer">ADSBDB</a> \u00b7 ' +
            '<a href="https://opensky-network.org" target="_blank" rel="noopener noreferrer">OPENSKY NETWORK</a></div>' +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeAircraftPanel);
        panel.querySelector('[data-aircraft-fit]').addEventListener('click', function () { fitAircraftPath(entry); });
        panel.querySelector('[data-aircraft-lock="chase"]').addEventListener('click', function () { lockAircraft(containerId, plane.id, 'chase'); });
        panel.querySelector('[data-aircraft-lock="cockpit"]').addEventListener('click', function () { lockAircraft(containerId, plane.id, 'cockpit'); });
        shell.appendChild(panel);
        makeDraggableAndResizable(panel, panel.querySelector('.tg-stream-panel-header'));
        aircraftPanel = panel;
        entry.aircraftPath = { id: plane.id, current: [Number(plane.lon), Number(plane.lat)], altitudeMetres: aircraftAltitudeMetres(plane), track: [], origin: null, destination: null, entities: [] };
        highlightAircraft(entry, plane.id, true);

        const token = ++aircraftRequestToken;
        Promise.resolve(entry.dotNetRef.invokeMethodAsync('GetAircraftDetailAsync', String(plane.id), String(plane.callsign || ''), Number(plane.lat), Number(plane.lon)))
            .then(function (detail) {
                if (token !== aircraftRequestToken || aircraftPanel !== panel) return;
                fillAircraftPanel(entry, panel, detail);
            })
            .catch(function () {
                if (token !== aircraftRequestToken || aircraftPanel !== panel) return;
                panel.querySelector('[data-aircraft-use]').textContent = "DETAILS COULDN'T BE LOOKED UP JUST NOW";
            });
    }

    function fillAircraftPanel(entry, panel, detail) {
        if (!detail) return;
        panel.querySelector('[data-aircraft-use]').textContent = detail.use;
        const route = detail.route || {};
        const routeEnd = function (airport, source) { return airport ? airportText(airport) + (source ? ' - ' + source : '') : null; };
        const facts = [
            ['FLIGHT', detail.flightNumber],
            ['AIRLINE', detail.airline],
            ['TAIL NUMBER', detail.registration],
            ['AIRCRAFT', [detail.aircraftType, detail.typeCode ? '(' + detail.typeCode + ')' : null].filter(Boolean).join(' ')],
            ['OPERATOR', detail.operator && detail.operator !== detail.airline ? detail.operator : null],
            ['SEATS', detail.typicalSeats ? detail.typicalSeats + ' (TYPICAL FOR THIS TYPE)' : null],
            ['ON BOARD', detail.use.indexOf('PASSENGER') >= 0 ? 'NOT PUBLISHED' : detail.use.indexOf('CARGO') >= 0 ? 'CARGO - NO PASSENGERS' : null],
            ['FROM', routeEnd(route.origin, route.originSource)],
            ['TO', routeEnd(route.destination, route.destinationSource)]
        ].filter(function (f) { return f[1]; });
        panel.querySelector('[data-aircraft-facts]').innerHTML = facts.map(function (f) {
            return '<dt>' + f[0] + '</dt><dd>' + escapeHtml(String(f[1]).toUpperCase()) + '</dd>';
        }).join('');

        const notes = [];
        if (detail.use.indexOf('PASSENGER') >= 0) {
            notes.push("Airlines don't broadcast or publish how many people are on a flight, so the seat count for this type is the closest figure.");
        }
        if (route.note) notes.push(route.note);
        if (!detail.track || detail.track.length === 0) notes.push('No track available yet for this flight.');
        panel.querySelector('[data-aircraft-note]').textContent = notes.join(' ');

        const path = entry.aircraftPath;
        path.track = (detail.track || []).map(function (p) { return [Number(p.longitude), Number(p.latitude)]; });
        path.origin = route.origin || null;
        path.destination = route.destination || null;
        drawAircraftPath(entry);
        panel.querySelector('[data-aircraft-fit]').hidden = path.track.length === 0 && !path.origin && !path.destination;
    }

    // Track flown so far (solid), then the rest of the way to the destination (dashed). Without a
    // track, a dashed line runs from the origin to the plane. Only the ends the server vouched for
    // are drawn (see AircraftDetailService.PlanRoute).
    function drawAircraftPath(entry) {
        const path = entry.aircraftPath;
        if (!path) return;
        if (!entry.viewer) {
            drawNativeAircraftPath(entry, path);
            return;
        }
        path.entities.forEach(function (e) { entry.viewer.entities.remove(e); });
        path.entities = [];
        const add = function (spec) { path.entities.push(entry.viewer.entities.add(spec)); };
        const colour = Cesium.Color.fromCssColorString(AIRCRAFT_PATH_COLOUR);
        const line = function (points, dashed) {
            if (points.length < 2) return;
            const flat = [];
            points.forEach(function (p) { flat.push(p[0], p[1]); });
            add({ polyline: {
                positions: Cesium.Cartesian3.fromDegreesArray(flat), width: dashed ? 2 : 3,
                material: dashed ? new Cesium.PolylineDashMaterialProperty({ color: colour, dashLength: 12 }) : colour.withAlpha(0.9)
            } });
        };
        // Night Ops drop line (phase 4, 20-11-26): in 3D the selected plane's real height, a dashed line
        // from the ground up to a point at its altitude, labelled with it.
        if (entry.threeDOn && path.altitudeMetres > 0) {
            add({ polyline: {
                positions: Cesium.Cartesian3.fromDegreesArrayHeights([path.current[0], path.current[1], 0, path.current[0], path.current[1], path.altitudeMetres]),
                width: 1.5, arcType: Cesium.ArcType.NONE,
                material: new Cesium.PolylineDashMaterialProperty({ color: Cesium.Color.fromCssColorString('#66e0c8'), dashLength: 10 })
            } });
            add({
                position: Cesium.Cartesian3.fromDegrees(path.current[0], path.current[1], path.altitudeMetres),
                point: { pixelSize: 7, color: Cesium.Color.fromCssColorString('#66e0c8'), outlineColor: Cesium.Color.BLACK, outlineWidth: 1 },
                label: { text: Math.round(path.altitudeMetres * 3.28084 / 100) * 100 + ' FT', font: '11px monospace', fillColor: Cesium.Color.fromCssColorString('#66e0c8'),
                    outlineColor: Cesium.Color.BLACK, outlineWidth: 3, style: Cesium.LabelStyle.FILL_AND_OUTLINE, pixelOffset: new Cesium.Cartesian2(12, 0),
                    horizontalOrigin: Cesium.HorizontalOrigin.LEFT }
            });
        }
        if (path.track.length > 0) line(path.track.concat([path.current]), false);
        else if (path.origin) line([[path.origin.longitude, path.origin.latitude], path.current], true);
        if (path.destination) line([path.current, [path.destination.longitude, path.destination.latitude]], true);
        [path.origin, path.destination].filter(Boolean).forEach(function (airport) {
                add({
                    position: Cesium.Cartesian3.fromDegrees(airport.longitude, airport.latitude),
                    point: { pixelSize: 9, color: colour, outlineColor: Cesium.Color.BLACK, outlineWidth: 2, disableDepthTestDistance: 0 },
                    label: { text: airport.code, font: 'bold 12px monospace', fillColor: colour, outlineColor: Cesium.Color.BLACK, outlineWidth: 3,
                        style: Cesium.LabelStyle.FILL_AND_OUTLINE, pixelOffset: new Cesium.Cartesian2(0, -16), disableDepthTestDistance: 0 }
                });
        });
    }

    // The same path on the Mac's native map: lines and airport points through its generic layer.
    function drawNativeAircraftPath(entry, path) {
        if (!entry.post) return;
        const items = [];
        if (path.track.length > 0) items.push({ path: path.track.concat([path.current]) });
        else if (path.origin) items.push({ path: [[path.origin.longitude, path.origin.latitude], path.current] });
        if (path.destination) items.push({ path: [path.current, [path.destination.longitude, path.destination.latitude]] });
        [path.origin, path.destination].filter(Boolean).forEach(function (airport) {
            items.push({ lat: airport.latitude, lon: airport.longitude, title: airport.code });
        });
        entry.post('setAircraftPath', [items]);
    }

    // Each minute's aircraft refresh moves the selected plane: extend its path and update the readings.
    function updateSelectedAircraft(entry, plane) {
        const path = entry.aircraftPath;
        path.current = [Number(plane.lon), Number(plane.lat)];
        path.altitudeMetres = aircraftAltitudeMetres(plane);
        drawAircraftPath(entry);
        if (!aircraftPanel) return;
        const readings = formatAircraftReadings(plane);
        Object.keys(readings).forEach(function (key) {
            const cell = aircraftPanel.querySelector('[data-live="' + key + '"]');
            if (cell) cell.textContent = readings[key];
        });
    }

    function fitAircraftPath(entry) {
        const path = entry.aircraftPath;
        if (!path) return;
        const points = path.track.concat([path.current]);
        [path.origin, path.destination].filter(Boolean).forEach(function (airport) { points.push([airport.longitude, airport.latitude]); });
        let west = 180, east = -180, south = 90, north = -90;
        points.forEach(function (p) {
            west = Math.min(west, p[0]); east = Math.max(east, p[0]);
            south = Math.min(south, p[1]); north = Math.max(north, p[1]);
        });
        const padLon = Math.max(0.2, (east - west) * 0.15);
        const padLat = Math.max(0.2, (north - south) * 0.15);
        if (!entry.viewer) {
            if (entry.post) entry.post('flyToBounds', [west - padLon, south - padLat, east + padLon, north + padLat]);
            return;
        }
        entry.viewer.camera.flyTo({ destination: Cesium.Rectangle.fromDegrees(west - padLon, south - padLat, east + padLon, north + padLat) });
    }

    function closeAircraftPanel() {
        aircraftRequestToken++;
        clearTargetBrackets();
        if (aircraftPanel && aircraftPanel.parentNode) aircraftPanel.parentNode.removeChild(aircraftPanel);
        aircraftPanel = null;
        if (nativeEntry && nativeEntry.aircraftPath) {
            if (nativeEntry.post) nativeEntry.post('clearAircraftPath', []);
            nativeEntry.aircraftPath = null;
        }
        viewers.forEach(function (entry) {
            if (!entry.aircraftPath) return;
            entry.aircraftPath.entities.forEach(function (e) { entry.viewer.entities.remove(e); });
            highlightAircraft(entry, entry.aircraftPath.id, false);
            entry.aircraftPath = null;
        });
    }

    // Live ships (aisstream.io AIS): a hull marker turned to its heading (or course), with name,
    // speed and type shown when zoomed in. ships: [{ id, name, lat, lon, speedKnots, heading, type, destination }].
    // Same primitive-collection approach as aircraft, for the same per-frame cost reason.
    // The Mac look (26-11-26): a ship is the Mac's disc by its type, turned to its heading (a web extra).

    function setShips(containerId, ships) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        if (!entry.shipPrimitives) {
            entry.shipPrimitives = {
                billboards: entry.viewer.scene.primitives.add(new Cesium.BillboardCollection()),
                labels: entry.viewer.scene.primitives.add(new Cesium.LabelCollection())
            };
        }
        const billboards = entry.shipPrimitives.billboards;
        const labels = entry.shipPrimitives.labels;
        billboards.removeAll();
        labels.removeAll();
        const close = macIsClose(entry);
        (ships || []).forEach(function (ship) {
            const position = Cesium.Cartesian3.fromDegrees(Number(ship.lon), Number(ship.lat));
            const hasHeading = Number.isFinite(ship.heading);
            const style = macMarker('setShips', ship);
            const pin = close && macShowsSilhouette(style)
                ? { image: macSilhouette(style.symbol, style.tone), width: GLYPHS.silhouettePixels, height: GLYPHS.silhouettePixels, color: Cesium.Color.WHITE }
                : macPin('setShips', ship, { callout: null });
            const tag = close && !ship.sanctioned && !ship.dark ? macTag('setShips', ship) : null;
            if (tag) labels.add(macTagLabel(tag, style.tone, position));
            billboards.add({
                position: position, image: pin.image, width: pin.width, height: pin.height, color: pin.color,
                rotation: hasHeading && !ship.sanctioned && !ship.dark ? -Cesium.Math.toRadians(Number(ship.heading)) : 0, alignedAxis: Cesium.Cartesian3.ZERO,
                disableDepthTestDistance: 0
            });
            // A name matching a sanctioned vessel (04-12-26) is labelled with the list it's on.
            if (ship.sanctioned) {
                labels.add({
                    position: position, text: (ship.name || 'VESSEL') + ' \u00b7 ' + ship.sanctioned,
                    font: '600 12px system-ui, sans-serif', fillColor: Cesium.Color.WHITE,
                    showBackground: true, backgroundColor: Cesium.Color.fromCssColorString('#b42318').withAlpha(0.9),
                    pixelOffset: new Cesium.Cartesian2(0, -24), disableDepthTestDistance: Number.POSITIVE_INFINITY
                });
            } else if (ship.dark) {
                // Heard under way, then silent while we kept listening (11-12-26): its last known spot.
                labels.add({
                    position: position, text: (ship.name || 'VESSEL') + ' \u00b7 ' + ship.dark,
                    font: '600 12px system-ui, sans-serif', fillColor: Cesium.Color.WHITE,
                    showBackground: true, backgroundColor: Cesium.Color.fromCssColorString('#44403c').withAlpha(0.9),
                    pixelOffset: new Cesium.Cartesian2(0, -24), disableDepthTestDistance: Number.POSITIVE_INFINITY
                });
            }
        });
    }

    // Air quality (Open-Meteo): the Mac's air disc per sample point; the value is in its window.
    // readings: [{ lat, lon, aqi, category }].
    function setAirQuality(containerId, readings) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        (entry.airQualityEntities || []).forEach(function (entity) { entry.viewer.entities.remove(entity); });
        entry.airQualityEntities = (readings || []).map(function (reading) {
            return entry.viewer.entities.add({
                position: Cesium.Cartesian3.fromDegrees(Number(reading.lon), Number(reading.lat)),
                billboard: Object.assign(macPin('setAirQuality', reading), { disableDepthTestDistance: 0 })
            });
        });
    }

    // Power outages (ODIN): each county (or state) with customers out, shaded by how many, with
    // the count at its centre. areas: [{ name, customersOut, lat, lon, rings: [[lon, lat, lon, lat, ...], ...] }].
    function outageColour(count) {
        return count >= 10000 ? '#b00020' : count >= 1000 ? '#ff4d4d' : count >= 100 ? '#ff9f1c' : '#ffd166';
    }

    function setPowerOutages(containerId, areas) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        (entry.outageEntities || []).forEach(function (entity) { entry.viewer.entities.remove(entity); });
        const added = entry.outageEntities = [];
        (areas || []).forEach(function (area) {
            const colour = Cesium.Color.fromCssColorString(outageColour(Number(area.customersOut)));
            (area.rings || []).forEach(function (ring) {
                if (!ring || ring.length < 6) return;
                const positions = Cesium.Cartesian3.fromDegreesArray(ring.map(Number));
                added.push(entry.viewer.entities.add({
                    // height: 0 keeps this a plain polygon; without it Cesium drapes it on the
                    // ground as a classification primitive, which measured ~4x slower per frame.
                    polygon: { hierarchy: positions, height: 0, material: colour.withAlpha(0.22) },
                    polyline: { positions: positions.concat([positions[0]]), width: 1.5, material: colour.withAlpha(0.85) }
                }));
            });
            added.push(entry.viewer.entities.add({
                position: Cesium.Cartesian3.fromDegrees(Number(area.lon), Number(area.lat)),
                billboard: Object.assign(macPin('setPowerOutages', area), { disableDepthTestDistance: 0 })
            }));
        });
    }

    // City traffic: FHWA HPMS road sections coloured by vehicles a day (a cool ramp - volume isn't
    // congestion) with live speeds on top where a city publishes them (green/amber/red). One ground
    // primitive per kind keeps thousands of sections cheap and drapes them on 3D terrain.
    // roads: [{ id, label, name, cls, aadt, trucks, future, peak, dir, lanes, limit, signals, stops, toll,
    // ramp, oneWay, release, paths: [[[lon, lat], ...]] }];
    // speeds: [{ id, name, area, mph, travel, asOf, source, sourceUrl, path: [[lon, lat], ...] }].
    const volumeBands = [[200000, '#ff4fd8'], [100000, '#d04cff'], [40000, '#8b6bff'], [15000, '#4fa3ff'], [5000, '#20c1c1'], [0, '#2b8a8a']];
    function volumeColour(aadt) {
        const band = volumeBands.find(function (b) { return aadt >= b[0]; });
        return band ? band[1] : volumeBands[volumeBands.length - 1][1];
    }
    // Under 15 mph matches the summary's "slow" count.
    function speedColour(mph) {
        return mph < 15 ? '#ff3b3b' : mph < 30 ? '#ff8c2a' : mph < 45 ? '#ffd23f' : '#3ddc84';
    }

    // A link that says how fast it usually flows (Finland's stations) is coloured by that share:
    // 60 mph is a jam on a 75 mph motorway and fine on a city road.
    function linkColour(link) {
        const percent = Number(link.percent);
        if (link.percent == null || !(percent > 0)) return speedColour(Number(link.mph));
        return percent < 25 ? '#ff3b3b' : percent < 50 ? '#ff8c2a' : percent < 75 ? '#ffd23f' : '#3ddc84';
    }

    function clearRoadTraffic(entry) {
        (entry.roadTrafficPrimitives || []).forEach(function (primitive) { entry.viewer.scene.primitives.remove(primitive); });
        entry.roadTrafficPrimitives = [];
    }

    function addLinePrimitive(entry, lines) {
        if (lines.length === 0) return;
        const scene = entry.viewer.scene;
        if (Cesium.GroundPolylinePrimitive.isSupported(scene)) {
            entry.roadTrafficPrimitives.push(scene.primitives.add(new Cesium.GroundPolylinePrimitive({
                geometryInstances: lines.map(function (line) {
                    return new Cesium.GeometryInstance({
                        geometry: new Cesium.GroundPolylineGeometry({ positions: line.positions, width: line.width }),
                        id: line.id,
                        attributes: { color: Cesium.ColorGeometryInstanceAttribute.fromColor(line.colour) }
                    });
                }),
                appearance: new Cesium.PolylineColorAppearance()
            })));
            return;
        }
        const collection = scene.primitives.add(new Cesium.PolylineCollection());
        lines.forEach(function (line) {
            collection.add({ positions: line.positions, width: line.width, id: line.id, material: Cesium.Material.fromType('Color', { color: line.colour }) });
        });
        entry.roadTrafficPrimitives.push(collection);
    }

    // options: { liveLookup } - whether a clicked road can be asked for its live speed (TomTom).
    function setRoadTraffic(containerId, roads, speeds, options) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.roadTrafficData = { roads: roads || [], speeds: speeds || [] };
        entry.liveLookup = !!(options && options.liveLookup);
        renderRoadTraffic(entry);
    }

    function renderRoadTraffic(entry) {
        clearRoadTraffic(entry);
        const data = entry.roadTrafficData;
        if (!data) return;
        // Under the live flow, the counts step back (fainter, thinner) so its colours read through.
        const dim = !!entry.trafficFlowLayer;
        const toPositions = function (path) { return Cesium.Cartesian3.fromDegreesArray(path.flat().map(Number)); };
        const roadLines = [];
        data.roads.forEach(function (road) {
            const colour = Cesium.Color.fromCssColorString(volumeColour(Number(road.aadt))).withAlpha(dim ? 0.35 : 0.9);
            const width = Math.min(8, 2 + Math.min(Number(road.lanes) || 2, 12) * 0.45) * (dim ? 0.6 : 1);
            (road.paths || []).forEach(function (path) {
                if (path && path.length >= 2) roadLines.push({ positions: toPositions(path), width: width, colour: colour, id: { _tacticalGlobeRoad: road } });
            });
        });
        const speedLines = data.speeds
            .filter(function (link) { return link && link.path && link.path.length >= 2; })
            .map(function (link) {
                return { positions: toPositions(link.path), width: 7, colour: Cesium.Color.fromCssColorString(linkColour(link)), id: { _tacticalGlobeSpeed: link } };
            });
        addLinePrimitive(entry, roadLines);
        addLinePrimitive(entry, speedLines);
    }

    // Live flow (TomTom) as an imagery layer, tiles served by this app (/admin/api/overwatch/
    // traffic-flow) so the key stays on the server. Flow changes by the minute, so while it's on
    // a fresh layer replaces the old one every 2 minutes (the old one goes once the new has loaded).
    function addFlowLayer(entry) {
        const provider = new Cesium.UrlTemplateImageryProvider({
            url: '/admin/api/overwatch/traffic-flow/{z}/{x}/{y}?t=' + Math.floor(Date.now() / 120000),
            maximumLevel: 18,
            credit: 'Live traffic \u00a9 TomTom'
        });
        return entry.viewer.imageryLayers.addImageryProvider(provider);
    }

    function setTrafficFlow(containerId, on) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        clearInterval(entry.trafficFlowTimer);
        entry.trafficFlowTimer = null;
        if (entry.trafficFlowLayer) entry.viewer.imageryLayers.remove(entry.trafficFlowLayer, true);
        entry.trafficFlowLayer = null;
        if (on) {
            entry.trafficFlowLayer = addFlowLayer(entry);
            entry.trafficFlowTimer = setInterval(function () {
                const old = entry.trafficFlowLayer;
                entry.trafficFlowLayer = addFlowLayer(entry);
                setTimeout(function () { entry.viewer.imageryLayers.remove(old, true); }, 4000);
            }, 120000);
        }
        renderRoadTraffic(entry);
    }

    // facts: [label, value, key?]; a key marks the value for filling in later (data-fact).
    function trafficFactsPanel(title, facts, sourceHtml) {
        closeIncidentPanel();
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>' + escapeHtml(title) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body">' +
            '<dl class="tg-incident-facts">' + facts.filter(function (f) { return f[1]; }).map(function (f) {
                return '<dt>' + f[0] + '</dt><dd' + (f[2] ? ' data-fact="' + f[2] + '"' : '') + '>' + escapeHtml(String(f[1]).toUpperCase()) + '</dd>';
            }).join('') + '</dl>' +
            '<div class="tg-stream-panel-meta">' + sourceHtml + '</div>' +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        if (!openAsModal(panel, closeIncidentPanel)) return null;
        incidentPanel = panel;
        return panel;
    }

    // point: [lat, lon] where the road was clicked, for its live speed (TomTom) when available.
    function openRoadPanel(entry, road, point) {
        const aadt = Number(road.aadt);
        const live = !!(entry && entry.liveLookup && point);
        const count = function (value) { return Number(value).toLocaleString('en-US'); };
        const share = function (part) { return Math.round(100 * part / aadt) + '%'; };
        const change = road.future ? Number(road.future) - aadt : 0;
        const panel = trafficFactsPanel(road.label, [
            ['NAME', road.name],
            ['LIVE SPEED', live ? 'checking\u2026' : null, 'live'],
            ['ROAD', road.cls + (road.ramp ? ' (ramp)' : '')],
            ['VEHICLES A DAY', count(aadt) + ' on an average day'],
            ['TRUCKS A DAY', road.trucks !== null && road.trucks !== undefined ? count(road.trucks) + ' (' + share(road.trucks) + ')' : null],
            ['BUSIEST HOUR', road.peak ? 'about ' + count(Math.round(aadt * road.peak / 100)) + ' (' + Math.round(road.peak * 10) / 10 + '% of the day)' : null],
            ['PEAK DIRECTION', road.dir ? Math.round(road.dir) + '% of the busiest hour one way' : null],
            ['LANES', road.lanes ? road.lanes + (road.oneWay ? ' (one-way)' : '') : null],
            ['SPEED LIMIT', road.limit ? road.limit + ' mph' : null],
            ['SIGNALS', road.signals > 0 ? String(road.signals) : null],
            ['STOP SIGNS', road.stops > 0 ? String(road.stops) : null],
            ['TOLL', road.toll ? 'Yes' : null],
            ['FORECAST', road.future ? count(road.future) + ' a day (' + (change >= 0 ? '+' : '') + share(change) + ')' : null]
        ], 'SOURCE: <a href="https://www.fhwa.dot.gov/policyinformation/hpms.cfm" target="_blank" rel="noopener noreferrer">FHWA HPMS</a> (' +
            escapeHtml(road.release || '') + ' release, as the state DOT reported it)' + (live ? '; live speed \u00a9 TomTom' : ''));
        if (!panel || !live) return;
        const cell = panel.querySelector('[data-fact="live"]');
        entry.dotNetRef.invokeMethodAsync('GetLiveRoadFlowAsync', point[0], point[1]).then(function (flow) {
            if (!cell) return;
            cell.textContent = !flow ? 'NO LIVE READING HERE'
                : flow.closed ? 'CLOSED'
                : Math.round(flow.currentMph) + ' MPH NOW, USUALLY ' + Math.round(flow.freeFlowMph) + ' (' + flow.percent + '%)';
        }).catch(function () {
            if (cell) cell.textContent = 'UNAVAILABLE JUST NOW';
        });
    }

    function openSpeedPanel(link) {
        const travel = Number(link.travel);
        const perHour = Number(link.perHour);
        const percent = Number(link.percent);
        trafficFactsPanel(link.name || 'Live speed', [
            ['SPEED', Math.round(Number(link.mph)) + ' mph · ' + Math.round(Number(link.mph) / 0.621371) + ' km/h'],
            ['VS FREE FLOW', link.percent != null && percent > 0 ? percent + '%' : null],
            ['VEHICLES', link.perHour != null && perHour >= 0 ? perHour.toLocaleString('en-US') + ' an hour' : null],
            ['TRAVEL TIME', travel > 0 ? Math.floor(travel / 60) + ' min ' + (travel % 60) + ' s' : null],
            ['AREA', link.area],
            ['AS OF', link.asOf]
        ], 'SOURCE: <a href="' + escapeHtml(link.sourceUrl) + '" target="_blank" rel="noopener noreferrer">' + escapeHtml(link.source) + '</a>');
    }

    // Shadow geolocation (04-12-26, after Bellingcat's ShadowFinder): the band of places a photo's
    // shadow could have been cast, as latitude rows of [lat, west, east] cells `step` degrees tall
    // (worked out by ShadowGeolocation in C#). Drawn as translucent strips in the warning tone; replaces any earlier band.
    function setShadowBand(containerId, rows, step, fly) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        clearShadowBand(containerId);
        const half = (step || 0.5) / 2;
        // The theme's warning colour (--ow-warn), so the band follows Night Ops and its light theme.
        const warn = getComputedStyle(entry.viewer.container).getPropertyValue('--ow-warn').trim() || '#e8ff4d';
        const colour = Cesium.Color.fromCssColorString(warn);
        const added = entry.shadowEntities = [];
        (rows || []).forEach(function (row) {
            const lat = Number(row.lat), west = Number(row.west), east = Number(row.east);
            if (!isFinite(lat) || !isFinite(west) || !isFinite(east)) return;
            added.push(entry.viewer.entities.add({
                rectangle: {
                    coordinates: Cesium.Rectangle.fromDegrees(west, Math.max(-90, lat - half), east, Math.min(90, lat + half)),
                    material: colour.withAlpha(0.32), height: 0
                }
            }));
        });
        if (fly && rows && rows.length) {
            const lats = rows.map(function (r) { return Number(r.lat); });
            const middle = rows[Math.floor(rows.length / 2)];
            entry.viewer.camera.flyTo({ destination: Cesium.Cartesian3.fromDegrees((Number(middle.west) + Number(middle.east)) / 2,
                (Math.min.apply(null, lats) + Math.max.apply(null, lats)) / 2, 12000000), duration: 1.2 });
        }
        if (entry.viewer.scene) entry.viewer.scene.requestRender();
    }

    function clearShadowBand(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        (entry.shadowEntities || []).forEach(function (entity) { entry.viewer.entities.remove(entity); });
        entry.shadowEntities = [];
        if (entry.viewer.scene) entry.viewer.scene.requestRender();
    }

    // Map notes: pins and drawn areas, each clickable (OnMapNoteClicked). draft is the area being
    // drawn ({ points: [[lat, lon], ...], color }), shown as a dashed outline with its corners.
    function setMapNotes(containerId, notes, draft) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        (entry.noteEntities || []).forEach(function (entity) { entry.viewer.entities.remove(entity); });
        const added = entry.noteEntities = [];
        const label = function (text, colour) {
            return { text: text, font: 'bold 11px monospace', fillColor: colour, outlineColor: Cesium.Color.BLACK, outlineWidth: 3,
                style: Cesium.LabelStyle.FILL_AND_OUTLINE, pixelOffset: new Cesium.Cartesian2(0, -16),
                distanceDisplayCondition: new Cesium.DistanceDisplayCondition(0, 400000), disableDepthTestDistance: 0 };
        };
        (notes || []).forEach(function (note) {
            const points = (note.points || []).filter(function (p) { return p && p.length === 2; });
            if (points.length === 0) return;
            const colour = Cesium.Color.fromCssColorString(note.color || owAccent());
            if (note.kind === 'area' && points.length >= 3) {
                const ring = Cesium.Cartesian3.fromDegreesArray(points.flatMap(function (p) { return [Number(p[1]), Number(p[0])]; }));
                const area = entry.viewer.entities.add({
                    polygon: { hierarchy: ring, height: 0, material: colour.withAlpha(0.18) },
                    polyline: { positions: ring.concat([ring[0]]), width: 2, material: colour, clampToGround: false }
                });
                area._tacticalGlobeNote = note.id;
                added.push(area);
                const centre = Cesium.BoundingSphere.fromPoints(ring).center;
                const tag = entry.viewer.entities.add({ position: centre, label: label(note.title, colour) });
                tag._tacticalGlobeNote = note.id;
                added.push(tag);
                return;
            }
            const pin = entry.viewer.entities.add({
                position: Cesium.Cartesian3.fromDegrees(Number(points[0][1]), Number(points[0][0])),
                billboard: Object.assign(macPin('setMapNotes', note, { callout: null }), { disableDepthTestDistance: 0 }),
                label: label(note.title, colour)
            });
            pin._tacticalGlobeNote = note.id;
            added.push(pin);
        });
        if (draft && draft.points && draft.points.length > 0) {
            const colour = Cesium.Color.fromCssColorString(draft.color || '#dbe6f5');
            const positions = Cesium.Cartesian3.fromDegreesArray(draft.points.flatMap(function (p) { return [Number(p[1]), Number(p[0])]; }));
            positions.forEach(function (position) {
                added.push(entry.viewer.entities.add({ position: position,
                    point: { pixelSize: 9, color: colour, outlineColor: Cesium.Color.BLACK, outlineWidth: 1, disableDepthTestDistance: 0 } }));
            });
            if (positions.length >= 2) {
                added.push(entry.viewer.entities.add({ polyline: {
                    positions: positions.length >= 3 ? positions.concat([positions[0]]) : positions,
                    width: 2, material: new Cesium.PolylineDashMaterialProperty({ color: colour }) } }));
            }
        }
    }

    // 3D cities: Cesium World Terrain (ion asset 1) and Cesium OSM Buildings (ion asset 96188),
    // streamed with the server's scoped ion token. Loaded on first use and kept, so switching
    // off and on again doesn't re-download. Returns 'on', 'off' or 'failed: ...'. Without an ion token
    // (13-11-26) it's terrain only, from the open Terrain Tiles on AWS through the server's proxy.
    const ION_TERRAIN_ASSET = 1;
    const ION_OSM_BUILDINGS_ASSET = 96188;

    // Terrarium tiles: height in metres = R * 256 + G + B / 256 - 32768. Each Cesium tile (Web
    // Mercator, the same grid) samples its own tile, or the zoom-14 tile it lies inside, on a 65 x 65
    // grid whose edges fall on the tile edges, so neighbouring tiles meet without seams.
    const TERRAIN_SIZE = 65;
    const TERRAIN_MAX_ZOOM = 14;
    const terrainImages = new Map();

    function terrainPixels(z, x, y) {
        const key = z + '/' + x + '/' + y;
        if (!terrainImages.has(key)) {
            if (terrainImages.size > 256) terrainImages.delete(terrainImages.keys().next().value);
            terrainImages.set(key, fetch('admin/api/overwatch/terrain/' + key, { credentials: 'same-origin' })
                .then(function (response) { if (!response.ok) throw new Error('terrain ' + response.status); return response.blob(); })
                .then(function (blob) { return createImageBitmap(blob); })
                .then(function (bitmap) {
                    const canvas = new OffscreenCanvas(bitmap.width, bitmap.height);
                    const context = canvas.getContext('2d', { willReadFrequently: true });
                    context.drawImage(bitmap, 0, 0);
                    return { width: bitmap.width, height: bitmap.height, data: context.getImageData(0, 0, bitmap.width, bitmap.height).data };
                })
                .catch(function (error) { terrainImages.delete(key); throw error; }));
        }
        return terrainImages.get(key);
    }

    function keylessTerrain() {
        return new Cesium.CustomHeightmapTerrainProvider({
            width: TERRAIN_SIZE,
            height: TERRAIN_SIZE,
            tilingScheme: new Cesium.WebMercatorTilingScheme(),
            callback: function (x, y, level) {
                const z = Math.min(level, TERRAIN_MAX_ZOOM);
                const scale = Math.pow(2, level - z);
                const sourceX = Math.floor(x / scale);
                const sourceY = Math.floor(y / scale);
                return terrainPixels(z, sourceX, sourceY).then(function (image) {
                    const heights = new Float32Array(TERRAIN_SIZE * TERRAIN_SIZE);
                    const span = 1 / scale;
                    const offsetX = (x - sourceX * scale) * span;
                    const offsetY = (y - sourceY * scale) * span;
                    for (let row = 0; row < TERRAIN_SIZE; row++) {
                        const v = offsetY + span * row / (TERRAIN_SIZE - 1);
                        const py = Math.min(image.height - 1, Math.round(v * (image.height - 1)));
                        for (let column = 0; column < TERRAIN_SIZE; column++) {
                            const u = offsetX + span * column / (TERRAIN_SIZE - 1);
                            const px = Math.min(image.width - 1, Math.round(u * (image.width - 1)));
                            const i = (py * image.width + px) * 4;
                            heights[row * TERRAIN_SIZE + column] = image.data[i] * 256 + image.data[i + 1] + image.data[i + 2] / 256 - 32768;
                        }
                    }
                    return heights;
                }).catch(function () { return undefined; });
            }
        });
    }

    // ---- Night Ops quality, thermal tint, target brackets and line of sight (phases 4-5, 20-11-26) ----

    // Quality Off / Standard / High, remembered per browser. Off: no grain, no terrain shading, no
    // buildings. Standard: grain and terrain shading. High: everything, with buildings and line of
    // sight. High by default, Standard on a discharging battery (High is never the battery default).
    const QUALITY_KEY = 'gws-overwatch-quality';
    const QUALITY_LEVELS = ['off', 'standard', 'high'];
    let quality = null;
    let qualityChosen = false;

    function readStoredQuality() {
        try {
            const stored = window.localStorage.getItem(QUALITY_KEY);
            return QUALITY_LEVELS.indexOf(stored) >= 0 ? stored : null;
        } catch (err) {
            return null;
        }
    }

    function currentQuality() {
        if (quality) return quality;
        const stored = readStoredQuality();
        qualityChosen = !!stored;
        quality = stored || 'high';
        return quality;
    }

    // Resolves to the level in force once the battery has answered (when nothing was chosen yet).
    async function getQuality() {
        const level = currentQuality();
        if (qualityChosen || !navigator.getBattery) return level;
        try {
            const battery = await navigator.getBattery();
            if (!qualityChosen && battery && battery.charging === false) applyQuality('standard', false);
        } catch (err) {
            /* no battery reading: keep the default */
        }
        return quality;
    }

    // Looks (Night Ops x Apple, 21-11-26; the Mac look, 26-11-26): every look lays Esri's World_Imagery
    // (real aerial photography, CORS-open, no key) over the dark base, just above the base map and
    // under the streets, wash, labels and every overlay added later, so the globe is real Earth as
    // on the Mac's Apple map. 'holo-earth' tones it down and keeps the grid and wash; what each look
    // shows on top is in applyHoloLook's fade. Resolves to the look in force.
    const LOOKS = ['standard', 'night-ops', 'holo-earth', 'satellite'];
    async function setLook(containerId, look) {
        const entry = viewers.get(containerId || 'tg-viewport');
        const holo = entry && entry.viewer && !entry.viewer.isDestroyed() ? entry.viewer._tgHolo : null;
        if (!holo) return 'failed: no globe';
        if (LOOKS.indexOf(look) < 0) return holo.look;
        holo.look = look;
        const layers = entry.viewer.imageryLayers;
        const needsImagery = true;
        if (needsImagery && !holo.imagery) {
            try {
                const layer = new Cesium.ImageryLayer(await Cesium.ArcGisMapServerImageryProvider.fromUrl(
                    'https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer'));
                if (entry.viewer.isDestroyed()) return 'failed: no globe';
                layers.add(layer, 1);
                holo.imagery = layer;
            } catch (err) {
                console.warn('Overwatch: the satellite imagery could not be loaded', err);
                holo.look = 'night-ops';
                holo.fade();
                return 'failed: no imagery';
            }
        }
        if (holo.imagery) {
            holo.imagery.show = true;
            if (holo.look === 'holo-earth') {
                holo.imagery.saturation = 0.65;
                holo.imagery.brightness = 0.78;
                holo.imagery.contrast = 1.12;
            } else {
                holo.imagery.saturation = 1.0;
                holo.imagery.brightness = 1.0;
                holo.imagery.contrast = 1.0;
            }
        }
        holo.fade();
        return holo.look;
    }

    function setQuality(containerId, level) {
        if (QUALITY_LEVELS.indexOf(level) < 0) return currentQuality();
        return applyQuality(level, true, containerId);
    }

    function applyQuality(level, chosen, containerId) {
        quality = level;
        if (chosen) {
            qualityChosen = true;
            try { window.localStorage.setItem(QUALITY_KEY, level); } catch (err) { /* private window: this visit only */ }
        }
        viewers.forEach(function (entry, id) {
            if (containerId && id !== containerId) return;
            const shell = shellFor(entry);
            if (shell) shell.dataset.owQuality = level;
            if (level === 'off' && entry.viewer.scene.globe.material) {
                entry.viewer.scene.globe.material = undefined;
                entry.terrainShading = 'off';
            }
            if (entry.threeD && entry.threeD.buildings) entry.threeD.buildings.show = entry.threeDOn && level === 'high';
            if (level !== 'high') clearLineOfSight(id);
            refreshThermal(entry);
            entry.viewer.scene.requestRender();
        });
        return level;
    }

    // Thermal tint: fire hotspots and aircraft engines glow warm from the regional stage down (not
    // from orbit), unless quality is Off. It fades in once when it comes on; under
    // prefers-reduced-motion it simply appears. No idle animation.
    let currentStage = 'orbit';
    function thermalOn() {
        return currentQuality() !== 'off' && currentStage !== 'orbit';
    }

    function reducedMotion() {
        return !!(window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches);
    }

    function addThermalHalo(dataSource, position, size) {
        const halo = dataSource.entities.add({
            position: position,
            show: thermalOn(),
            billboard: { image: markerGlyph('heat-halo'), width: size * 2.6, height: size * 2.6, color: Cesium.Color.WHITE, disableDepthTestDistance: 0 }
        });
        halo._tgThermal = true;
        return halo;
    }

    function setThermalAlpha(entry, alpha) {
        const colour = Cesium.Color.WHITE.withAlpha(alpha);
        if (entry.fireDataSource) {
            entry.fireDataSource.entities.values.forEach(function (e) {
                if (e._tgThermal && !e._tgUndim) e.billboard.color = colour;
            });
        }
        const thermal = entry.aircraftPrimitives && entry.aircraftPrimitives.thermal;
        if (thermal) for (let i = 0; i < thermal.length; i++) thermal.get(i).color = colour;
    }

    function refreshThermal(entry) {
        if (!entry || entry.viewer.isDestroyed()) return;
        const on = thermalOn();
        const was = !!entry.thermalShown;
        entry.thermalShown = on;
        if (entry.fireDataSource) {
            entry.fireDataSource.entities.values.forEach(function (e) { if (e._tgThermal) e.show = on; });
        }
        const thermal = entry.aircraftPrimitives && entry.aircraftPrimitives.thermal;
        if (thermal) thermal.show = on;
        if (on && !was && !reducedMotion()) {
            const started = performance.now();
            const step = function () {
                if (entry.viewer.isDestroyed() || !entry.thermalShown) return;
                const t = Math.min(1, (performance.now() - started) / 600);
                setThermalAlpha(entry, t);
                entry.viewer.scene.requestRender();
                if (t < 1) requestAnimationFrame(step);
            };
            setThermalAlpha(entry, 0);
            requestAnimationFrame(step);
        } else if (on) {
            setThermalAlpha(entry, 1);
        }
    }

    function onStageChanged(stage) {
        if (stage === currentStage) return;
        currentStage = stage;
        viewers.forEach(refreshThermal);
    }

    // Target brackets: four green corners around the selected item, with its range from the camera
    // (and an aircraft's altitude). Gone when its window closes or the click finds nothing.
    function formatRange(metres) {
        return metres >= 10000 ? (metres / 1000).toFixed(0) + ' KM' : metres >= 1000 ? (metres / 1000).toFixed(1) + ' KM' : Math.round(metres) + ' M';
    }

    function setTargetBrackets(containerId, position, sizePx, extra, aircraftId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || !position) return;
        clearTargetBrackets(containerId);
        const size = Math.max(30, (Number(sizePx) || 16) + 20);
        entry.bracketPosition = position;
        entry.bracketAircraftId = aircraftId || null;
        const viewer = entry.viewer;
        entry.bracketEntity = viewer.entities.add({
            position: new Cesium.CallbackProperty(function () { return entry.bracketPosition; }, false),
            billboard: { image: targetBracketImage(), width: size, height: size, disableDepthTestDistance: Number.POSITIVE_INFINITY },
            label: {
                text: new Cesium.CallbackProperty(function () {
                    const range = Cesium.Cartesian3.distance(viewer.camera.positionWC, entry.bracketPosition);
                    return 'RNG ' + formatRange(range) + (extra ? ' · ' + extra : '');
                }, false),
                font: '600 10px "IBM Plex Mono", ui-monospace, monospace',
                fillColor: Cesium.Color.fromCssColorString(HOLO.green),
                showBackground: true,
                backgroundColor: Cesium.Color.fromCssColorString('#020c07').withAlpha(0.85),
                backgroundPadding: new Cesium.Cartesian2(5, 3),
                verticalOrigin: Cesium.VerticalOrigin.TOP,
                pixelOffset: new Cesium.Cartesian2(0, size / 2 + 4),
                disableDepthTestDistance: Number.POSITIVE_INFINITY
            }
        });
        entry.bracketEntity._tgBracket = true;
        viewer.scene.requestRender();
    }

    function clearTargetBrackets(containerId) {
        viewers.forEach(function (entry, id) {
            if (containerId && id !== containerId) return;
            if (entry.bracketEntity && !entry.viewer.isDestroyed()) {
                entry.viewer.entities.remove(entry.bracketEntity);
                entry.viewer.scene.requestRender();
            }
            entry.bracketEntity = null;
            entry.bracketAircraftId = null;
        });
    }

    // Where a clicked item is and how big its marker is, for the brackets.
    function bracketTargetFor(viewer, picked) {
        if (!picked) return null;
        if (picked._tacticalGlobeAircraft) {
            const plane = picked._tacticalGlobeAircraft;
            const altitude = Number.isFinite(plane.altitudeFeet) ? 'ALT ' + (Math.round(plane.altitudeFeet / 100) * 100).toLocaleString('en-US') + ' FT' : null;
            return { position: Cesium.Cartesian3.fromDegrees(Number(plane.lon), Number(plane.lat)), size: 26, extra: altitude, aircraftId: plane.id };
        }
        if (!(picked instanceof Cesium.Entity) || !picked.position) return null;
        const position = picked.position.getValue(viewer.clock.currentTime);
        if (!position) return null;
        const width = picked.billboard && picked.billboard.width ? picked.billboard.width.getValue(viewer.clock.currentTime) : 16;
        return { position: position, size: width };
    }

    // Line of sight from a camera (web only, 3D terrain on, quality High): terrain heights on a
    // 40 x 40 grid within 3 km, and every cell the camera can't see darkened on the ground.
    const LINE_OF_SIGHT = { cells: 40, radiusMetres: 3000, mastMetres: 8, targetMetres: 2, shadeAlpha: 0.55 };

    function lineOfSightAvailable(entry) {
        return !!(entry && entry.threeDOn && currentQuality() === 'high');
    }

    async function sampleHeights(provider, cartographics) {
        try {
            return await Cesium.sampleTerrainMostDetailed(provider, cartographics);
        } catch (err) {
            // Terrain without tile availability (the key-less tiles) samples at a fixed level.
            return await Cesium.sampleTerrain(provider, 13, cartographics);
        }
    }

    // heights: n x n (row = latitude index). Is cell (i, j) hidden from a viewer at grid point
    // (ci, cj), standing eye metres up? Walks the straight line between them over the grid.
    function cellHidden(heights, n, ci, cj, eye, i, j, targetUp) {
        const target = heights[i * n + j] + targetUp;
        const span = Math.max(Math.abs(i - ci), Math.abs(j - cj));
        const steps = Math.max(2, Math.ceil(span * 2));
        for (let k = 1; k < steps; k++) {
            const t = k / steps;
            const y = Math.round(ci + (i - ci) * t), x = Math.round(cj + (j - cj) * t);
            if (y < 0 || x < 0 || y >= n || x >= n || (y === i && x === j)) continue;
            if (heights[y * n + x] > eye + (target - eye) * t) return true;
        }
        return false;
    }

    // Per cell of an n x n height grid with the viewer at its centre, eye metres above sea level:
    // 0 seen, 1 hidden, 2 outside the circle.
    function lineOfSightMask(heights, n, eye, targetUp) {
        const centre = n / 2 - 0.5;
        const mask = new Uint8Array(n * n);
        for (let i = 0; i < n; i++) {
            for (let j = 0; j < n; j++) {
                const dy = (i - centre) / (n / 2), dx = (j - centre) / (n / 2);
                mask[i * n + j] = dx * dx + dy * dy > 1 ? 2 : cellHidden(heights, n, centre, centre, eye, i, j, targetUp) ? 1 : 0;
            }
        }
        return mask;
    }

    async function runLineOfSight(containerId, lat, lon) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return 'failed: no globe';
        if (!lineOfSightAvailable(entry)) return 'failed: needs 3D terrain and quality High';
        lat = Number(lat); lon = Number(lon);
        if (!Number.isFinite(lat) || !Number.isFinite(lon)) return 'failed: the camera has no position';
        const n = LINE_OF_SIGHT.cells;
        const dLat = LINE_OF_SIGHT.radiusMetres / 111320;
        const dLon = LINE_OF_SIGHT.radiusMetres / (111320 * Math.max(0.05, Math.cos(lat * Math.PI / 180)));
        const south = lat - dLat, west = lon - dLon, cellLat = 2 * dLat / n, cellLon = 2 * dLon / n;
        const cartographics = [];
        for (let i = 0; i < n; i++) {
            for (let j = 0; j < n; j++) cartographics.push(Cesium.Cartographic.fromDegrees(west + (j + 0.5) * cellLon, south + (i + 0.5) * cellLat));
        }
        cartographics.push(Cesium.Cartographic.fromDegrees(lon, lat));
        let sampled;
        try {
            sampled = await sampleHeights(entry.viewer.terrainProvider, cartographics);
        } catch (error) {
            return 'failed: terrain heights unavailable';
        }
        if (entry.viewer.isDestroyed()) return 'failed: no globe';
        const heights = new Float64Array(n * n);
        for (let k = 0; k < n * n; k++) heights[k] = Number.isFinite(sampled[k].height) ? sampled[k].height : 0;
        const cameraGround = Number.isFinite(sampled[n * n].height) ? sampled[n * n].height : 0;
        const mask = lineOfSightMask(heights, n, cameraGround + LINE_OF_SIGHT.mastMetres, LINE_OF_SIGHT.targetMetres);
        clearLineOfSight(containerId);
        if (!entry.losSource) {
            entry.losSource = new Cesium.CustomDataSource('tg-line-of-sight');
            await entry.viewer.dataSources.add(entry.losSource);
        }
        const entities = entry.losSource.entities;
        const shade = Cesium.Color.fromCssColorString('#020604').withAlpha(LINE_OF_SIGHT.shadeAlpha);
        let hidden = 0, cells = 0;
        entities.suspendEvents();
        for (let i = 0; i < n; i++) {
            let runStart = -1;
            for (let j = 0; j <= n; j++) {
                const cell = j < n ? mask[i * n + j] : 2;
                if (cell !== 2) cells++;
                if (cell === 1) { hidden++; if (runStart < 0) runStart = j; continue; }
                if (runStart >= 0) {
                    entities.add({ rectangle: {
                        coordinates: Cesium.Rectangle.fromDegrees(west + runStart * cellLon, south + i * cellLat, west + j * cellLon, south + (i + 1) * cellLat),
                        material: shade
                    } });
                    runStart = -1;
                }
            }
        }
        const ring = [];
        for (let a = 0; a <= 64; a++) {
            const angle = a / 64 * Math.PI * 2;
            ring.push(lon + Math.cos(angle) * dLon, lat + Math.sin(angle) * dLat);
        }
        entities.add({ polyline: { positions: Cesium.Cartesian3.fromDegreesArray(ring), width: 2, clampToGround: true,
            material: Cesium.Color.fromCssColorString(HOLO.green).withAlpha(0.8) } });
        entities.resumeEvents();
        entry.lineOfSight = { lat: lat, lon: lon, hidden: hidden };
        showLineOfSightClear(entry);
        entry.viewer.scene.requestRender();
        return 'done: ' + Math.round(100 * hidden / Math.max(1, cells)) + '% hidden';
    }

    function showLineOfSightClear(entry) {
        const shell = shellFor(entry);
        if (!shell || shell.querySelector('.tg-los-clear')) return;
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'tg-los-clear';
        button.setAttribute('aria-label', 'Clear the line of sight');
        button.innerHTML = '<span class="tg-los-clear-label">LINE OF SIGHT</span> <span aria-hidden="true">CLEAR &times;</span>';
        button.addEventListener('click', function () { clearLineOfSight(entry.containerId); });
        shell.appendChild(button);
    }

    function clearLineOfSight(containerId) {
        viewers.forEach(function (entry, id) {
            if (containerId && id !== containerId) return;
            if (entry.losSource) entry.losSource.entities.removeAll();
            entry.lineOfSight = null;
            const shell = shellFor(entry);
            const button = shell && shell.querySelector('.tg-los-clear');
            if (button) button.remove();
            if (!entry.viewer.isDestroyed()) entry.viewer.scene.requestRender();
        });
    }

    // Read-only Night Ops state (Cesium draws in WebGL, not the DOM), for tests and devtools.
    function holoState(entry) {
        const holo = entry && entry.viewer && !entry.viewer.isDestroyed() ? entry.viewer._tgHolo : null;
        if (!holo) return null;
        const land = entry.viewer.dataSources.getByName('tg-holo-land')[0];
        return { name: holo.look, imagery: !!(holo.imagery && holo.imagery.show), land: !!(land && land.show), roads: !!(holo.labels && holo.labels.roads.show && holo.labels.roads.alpha >= 0.99) };
    }

    function nightOpsState(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        return {
            quality: currentQuality(),
            stage: currentStage,
            thermal: !!(entry && entry.thermalShown),
            brackets: !!(entry && entry.bracketEntity),
            bracketLabel: entry && entry.bracketEntity ? entry.bracketEntity.label.text.getValue(Cesium.JulianDate.now()) : null,
            lineOfSight: entry && entry.lineOfSight ? { hidden: entry.lineOfSight.hidden, shapes: entry.losSource.entities.values.length } : null,
            buildings: !!(entry && entry.threeD && entry.threeD.buildings && entry.threeD.buildings.show),
            look: holoState(entry)
        };
    }

    // The LINE OF SIGHT action in a camera's window, when it's available.
    function addLineOfSightAction(panel, camera) {
        const entry = viewers.get('tg-viewport');
        if (!lineOfSightAvailable(entry) || !Number.isFinite(Number(camera.lat)) || !Number.isFinite(Number(camera.lon))) return;
        const row = document.createElement('div');
        row.className = 'tg-los-row';
        row.innerHTML = '<button type="button" class="tg-los-button">LINE OF SIGHT</button><span class="tg-los-status" role="status"></span>';
        const status = row.querySelector('.tg-los-status');
        const button = row.querySelector('.tg-los-button');
        button.addEventListener('click', function () {
            button.disabled = true;
            status.textContent = 'SAMPLING TERRAIN...';
            runLineOfSight('tg-viewport', camera.lat, camera.lon).then(function (result) {
                button.disabled = false;
                status.textContent = result.indexOf('done: ') === 0 ? result.slice(6).toUpperCase() + ' WITHIN 3 KM' : result.replace('failed: ', '').toUpperCase();
            });
        });
        const body = panel.querySelector('.tg-stream-panel-body');
        panel.insertBefore(row, body);
    }

    // Night Ops terrain shading (20-11-26): contour lines every 20 m (bold every 100 m) or slope
    // shading, on the 3D terrain only. Cesium's own ElevationContour and SlopeRamp globe materials;
    // onRenderError removes them if a browser can't compile them. Returns 'off', 'contours',
    // 'slope', or 'failed: ...'.
    const TERRAIN_SHADING = { contourSpacingMetres: 20, contourWidth: 1.2, contourAlpha: 0.55, slopeAlpha: 0.55 };

    function slopeRampImage() {
        const canvas = document.createElement('canvas');
        canvas.width = 128;
        canvas.height = 1;
        const ctx = canvas.getContext('2d');
        const ramp = ctx.createLinearGradient(0, 0, 128, 0);
        ramp.addColorStop(0, owAccentRgba(0));
        ramp.addColorStop(0.35, owAccentRgba(TERRAIN_SHADING.slopeAlpha * 0.4));
        ramp.addColorStop(0.6, 'rgba(232, 255, 77, ' + TERRAIN_SHADING.slopeAlpha + ')');
        ramp.addColorStop(1, 'rgba(255, 90, 60, ' + TERRAIN_SHADING.slopeAlpha + ')');
        ctx.fillStyle = ramp;
        ctx.fillRect(0, 0, 128, 1);
        return canvas;
    }

    function setTerrainShading(containerId, mode) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return 'failed: no globe';
        const globe = entry.viewer.scene.globe;
        try {
            if (mode !== 'contours' && mode !== 'slope') {
                globe.material = undefined;
                entry.terrainShading = 'off';
            } else if (!entry.threeDOn) {
                return 'failed: turn on 3D terrain first';
            } else if (currentQuality() === 'off') {
                return 'failed: quality is Off';
            } else if (entry.terrainShadingFailed) {
                return 'failed: this browser can\'t draw terrain shading';
            } else if (mode === 'contours') {
                globe.material = Cesium.Material.fromType('ElevationContour', {
                    color: Cesium.Color.fromCssColorString(HOLO.green).withAlpha(TERRAIN_SHADING.contourAlpha),
                    spacing: TERRAIN_SHADING.contourSpacingMetres,
                    width: TERRAIN_SHADING.contourWidth
                });
                entry.terrainShading = 'contours';
            } else {
                globe.material = Cesium.Material.fromType('SlopeRamp', { image: slopeRampImage() });
                entry.terrainShading = 'slope';
            }
            entry.viewer.scene.requestRender();
            return entry.terrainShading;
        } catch (error) {
            globe.material = undefined;
            entry.terrainShading = 'off';
            return 'failed: ' + (error && error.message ? error.message : String(error));
        }
    }

    async function setThreeD(containerId, on) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return 'failed: no globe';
        const viewer = entry.viewer;
        entry.threeDOn = false;
        try {
            if (!on) {
                viewer.scene.globe.material = undefined;
                entry.terrainShading = 'off';
                viewer.terrainProvider = new Cesium.EllipsoidTerrainProvider();
                if (entry.threeD && entry.threeD.buildings) entry.threeD.buildings.show = false;
                clearLineOfSight(containerId || 'tg-viewport');
                return 'off';
            }
            if (!entry.threeD && !entry.ionToken) {
                entry.threeD = { terrain: keylessTerrain(), buildings: null };
            }
            if (!entry.threeD) {
                Cesium.Ion.defaultAccessToken = entry.ionToken;
                // Vertex normals so slope shading has something to measure.
                const terrain = await Cesium.CesiumTerrainProvider.fromIonAssetId(ION_TERRAIN_ASSET, { requestVertexNormals: true });
                const buildings = await Cesium.Cesium3DTileset.fromIonAssetId(ION_OSM_BUILDINGS_ASSET);
                // Pale green-grey blocks fit the tactical look and keep camera pins readable.
                // Night Ops (phase 5, 20-11-26): green-tinted, a little see-through, so pins and
                // routes behind stay readable.
                buildings.style = new Cesium.Cesium3DTileStyle({ color: "color('#7fe39a', 0.78)" });
                viewer.scene.primitives.add(buildings);
                entry.threeD = { terrain: terrain, buildings: buildings };
            }
            viewer.terrainProvider = entry.threeD.terrain;
            // Buildings only at quality High (Night Ops quality setting).
            if (entry.threeD.buildings) entry.threeD.buildings.show = currentQuality() === 'high';
            entry.threeDOn = true;
            return 'on';
        } catch (error) {
            viewer.terrainProvider = new Cesium.EllipsoidTerrainProvider();
            return 'failed: ' + (error && error.message ? error.message : String(error));
        }
    }

    // Street view's way in: flies the globe down to just above the street, facing the way the
    // panorama will open, while the panorama loads. Resolves when the flight ends (or at once
    // for people who prefer reduced motion).
    function flyToStreetLevel(containerId, lat, lon, headingDegrees) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return Promise.resolve();
        const viewer = entry.viewer;
        const heading = Cesium.Math.toRadians(Number(headingDegrees) || 0);
        const ground = viewer.scene.globe.getHeight(Cesium.Cartographic.fromDegrees(Number(lon), Number(lat))) || 0;
        // Stand ~180 m back from the spot, ~120 m up, looking toward it.
        const back = 180 / 111320;
        const fromLat = Number(lat) - Math.cos(heading) * back;
        const fromLon = Number(lon) - Math.sin(heading) * back / Math.max(0.2, Math.cos(Cesium.Math.toRadians(Number(lat))));
        const reduced = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
        return new Promise(function (resolve) {
            viewer.camera.flyTo({
                destination: Cesium.Cartesian3.fromDegrees(fromLon, fromLat, ground + 120),
                orientation: { heading: heading, pitch: Cesium.Math.toRadians(-28), roll: 0 },
                duration: reduced ? 0 : 1.8,
                complete: resolve,
                cancel: resolve
            });
        });
    }

    // Drive mode: watches the device's GPS and reports each fix (at most every 2 s) to
    // OnDrivePosition; the page does the route maths. The globe follows the driver from above
    // unless they pan it, and a marker shows where they are. Spoken prompts use the browser's own
    // speech synthesis.
    function startDrive(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return 'unavailable';
        stopDrive(containerId);
        if (!navigator.geolocation) return 'unsupported';
        const drive = entry.drive = { watchId: null, last: 0, follow: true, marker: null, pending: null };
        drive.marker = entry.viewer.entities.add({
            position: Cesium.Cartesian3.fromDegrees(0, 0),
            show: false,
            point: { pixelSize: 16, color: Cesium.Color.fromCssColorString('#4dabff'), outlineColor: Cesium.Color.WHITE, outlineWidth: 3,
                disableDepthTestDistance: 0 }
        });
        const report = function (position) {
            const c = position.coords;
            drive.marker.position = Cesium.Cartesian3.fromDegrees(c.longitude, c.latitude);
            drive.marker.show = true;
            if (drive.follow) {
                entry.viewer.camera.flyTo({ destination: Cesium.Cartesian3.fromDegrees(c.longitude, c.latitude, 2500), duration: 1.2 });
            }
            const now = Date.now();
            if (now - drive.last < 2000) return;
            drive.last = now;
            entry.dotNetRef.invokeMethodAsync('OnDrivePosition', c.latitude, c.longitude,
                Number.isFinite(c.accuracy) ? c.accuracy : null, Number.isFinite(c.speed) ? c.speed : null);
        };
        const failed = function (error) {
            const message = error && error.code === 1
                ? 'Location access was blocked. Allow location for this site in the browser, then press DRIVE again.'
                : 'Location is unavailable on this device right now.';
            entry.dotNetRef.invokeMethodAsync('OnDriveError', message);
        };
        drive.watchId = navigator.geolocation.watchPosition(report, failed, { enableHighAccuracy: true, maximumAge: 2000, timeout: 20000 });
        // A drag on the globe stops following until RE-CENTRE.
        drive.stopFollow = function () { drive.follow = false; };
        entry.viewer.canvas.addEventListener('pointerdown', drive.stopFollow);
        return 'started';
    }

    function setDriveFollow(containerId, follow) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry && entry.drive) entry.drive.follow = !!follow;
    }

    function stopDrive(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || !entry.drive) return;
        if (entry.drive.watchId !== null && navigator.geolocation) navigator.geolocation.clearWatch(entry.drive.watchId);
        if (entry.drive.marker) entry.viewer.entities.remove(entry.drive.marker);
        entry.viewer.canvas.removeEventListener('pointerdown', entry.drive.stopFollow);
        entry.drive = null;
        if (window.speechSynthesis) window.speechSynthesis.cancel();
    }

    function speak(text) {
        if (!window.speechSynthesis || !text) return false;
        const utterance = new SpeechSynthesisUtterance(String(text));
        utterance.rate = 1.0;
        window.speechSynthesis.speak(utterance);
        return true;
    }

    // Directions sharing: the system share sheet when there is one, otherwise the clipboard.
    // Returns "shared", "copied", "cancelled" or "failed". title null = just copy.
    async function shareText(title, text, url) {
        if (title && navigator.share) {
            try {
                await navigator.share({ title: title, text: text, url: url || undefined });
                return 'shared';
            } catch (error) {
                if (error && error.name === 'AbortError') return 'cancelled';
            }
        }
        try {
            await navigator.clipboard.writeText(url ? text + '\n\n' + url : text);
            return 'copied';
        } catch (error) {
            return 'failed';
        }
    }

    function home(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.viewer.camera.flyTo({ destination: Cesium.Cartesian3.fromDegrees(-98.5, 39.8, 18000000), duration: 1.5 });
    }

    function setRadarVisible(visibleOrContainerId, maybeVisible) {
        let containerId = 'tg-viewport';
        let visible = visibleOrContainerId;
        if (typeof visibleOrContainerId === 'string') {
            containerId = visibleOrContainerId;
            visible = maybeVisible;
        }
        const entry = viewers.get(containerId);
        if (!entry) return;
        const radar = entry.radar;
        radar.visible = !!visible;
        if (!radar.visible) {
            stopRadarPlayback(radar);
            radar.layers.forEach(function (layer) { layer.show = false; });
        } else if (radar.frames.length > 0) {
            showRadarFrame(entry, radar.index >= 0 ? radar.index : radar.nowIndex);
        }
        renderRadarBar(entry);
    }

    // timeline: { frames: [{ validUtc, kind: 'Observed'|'Forecast', tileUrlTemplate }], nowIndex,
    // modelRunUtc } from RadarTimelineService. Re-sent every few minutes while radar is on; an
    // unchanged timeline is ignored so playback isn't interrupted, and a changed one keeps the
    // scrubber on the nearest valid time to where it was.
    function setRadarTimeline(containerIdOrTimeline, maybeTimeline) {
        let containerId = 'tg-viewport';
        let timeline = containerIdOrTimeline;
        if (typeof containerIdOrTimeline === 'string') {
            containerId = containerIdOrTimeline;
            timeline = maybeTimeline;
        }
        const entry = viewers.get(containerId);
        if (!entry || !timeline || !Array.isArray(timeline.frames)) return;
        const radar = entry.radar;
        const key = timeline.frames.map(function (f) { return f.tileUrlTemplate + '@' + f.validUtc; }).join('|');
        if (key === radar.key) return;

        const shownTime = radar.index >= 0 && radar.frames[radar.index] ? Date.parse(radar.frames[radar.index].validUtc) : null;
        radar.layers.forEach(function (layer) { layer.remove(); });
        radar.layers = new Map();
        radar.key = key;
        radar.frames = timeline.frames;
        radar.nowIndex = Math.min(Math.max(timeline.nowIndex || 0, 0), Math.max(timeline.frames.length - 1, 0));
        radar.modelRunUtc = timeline.modelRunUtc || null;
        radar.index = -1;
        if (radar.frames.length === 0) {
            renderRadarBar(entry);
            return;
        }

        let index = radar.nowIndex;
        if (shownTime !== null) {
            let best = Infinity;
            radar.frames.forEach(function (frame, i) {
                const distance = Math.abs(Date.parse(frame.validUtc) - shownTime);
                if (distance < best) { best = distance; index = i; }
            });
        }
        if (radar.visible) showRadarFrame(entry, index); else radar.index = index;
        renderRadarBar(entry);
    }

    // hours: [{ startUtc, endUtc, temperatureFahrenheit, chanceOfPrecipitationPercent,
    // shortForecast }] - NWS hourly forecast for the view's center, shown beside the scrubber
    // for whatever future time is selected.
    function setHourlyForecast(containerIdOrHours, maybeHours) {
        let containerId = 'tg-viewport';
        let hours = containerIdOrHours;
        if (typeof containerIdOrHours === 'string') {
            containerId = containerIdOrHours;
            hours = maybeHours;
        }
        const entry = viewers.get(containerId);
        if (!entry) return;
        entry.radar.hours = Array.isArray(hours) ? hours : [];
        updateRadarForecastLine(entry);
    }

    // One frame of radar: the whole planet (RainViewer, 12-11-26; its tiles stop at zoom 7 and
    // Cesium stretches them) with the sharper US layer (NEXRAD / HRRR) on top. The pair shows,
    // fades and is removed as one, so the rest of the timeline code treats it as a single layer.
    function ensureRadarLayer(entry, index) {
        const radar = entry.radar;
        let layer = radar.layers.get(index);
        if (!layer) {
            const frame = radar.frames[index];
            const layers = entry.viewer.imageryLayers;
            const parts = [];
            if (frame.globalTileUrlTemplate) {
                parts.push(layers.addImageryProvider(new Cesium.UrlTemplateImageryProvider({
                    url: frame.globalTileUrlTemplate,
                    maximumLevel: 7,
                    credit: 'Radar: RainViewer'
                })));
            }
            parts.push(layers.addImageryProvider(new Cesium.UrlTemplateImageryProvider({
                url: frame.tileUrlTemplate,
                // Radar is ~1 km resolution; beyond this Cesium upsamples instead of requesting
                // street-level tiles the source doesn't really have.
                maximumLevel: 10,
                credit: 'Radar: NOAA NEXRAD / HRRR via Iowa Environmental Mesonet'
            })));
            let shown = false;
            let opacity = 1;
            layer = {
                get show() { return shown; },
                set show(value) { shown = !!value; parts.forEach(function (part) { part.show = shown; }); },
                get alpha() { return opacity; },
                set alpha(value) { opacity = value; parts.forEach(function (part) { part.alpha = value; }); },
                remove: function () { parts.forEach(function (part) { layers.remove(part, true); }); }
            };
            layer.show = false;
            radar.layers.set(index, layer);
        }
        return layer;
    }

    // Render-on-demand (30-10-26): the globe used to redraw 60 times a second while nothing moved,
    // keeping the Mac app's WebView and the browser's GPU busy on an idle map. Cesium redraws by
    // itself for camera moves, tiles and finished requests, but not when an entity, a billboard
    // collection or a layer's opacity changes, so those ask for a frame here (and every exported
    // call does, see the end of this file); a frame a second catches anything else.
    function renderOnChange(viewer) {
        const scene = viewer.scene;
        const request = function () { if (!viewer.isDestroyed()) scene.requestRender(); };
        viewer.entities.collectionChanged.addEventListener(request);
        viewer.dataSources.dataSourceAdded.addEventListener(function (collection, dataSource) {
            dataSource.entities.collectionChanged.addEventListener(request);
            request();
        });
        viewer.dataSources.dataSourceRemoved.addEventListener(request);
        scene.primitives.primitiveAdded.addEventListener(request);
        scene.primitives.primitiveRemoved.addEventListener(request);
        viewer.imageryLayers.layerShownOrHidden.addEventListener(request);
        return setInterval(request, 1000);
    }

    function renderAll() {
        viewers.forEach(function (entry) {
            if (!entry.viewer.isDestroyed()) entry.viewer.scene.requestRender();
        });
    }

    // The SURGING pulse is a callback, which render-on-demand can't see change: about 20 frames a
    // second while one is on the globe, none otherwise.
    function setPulsing(entry, on) {
        if (on && !entry.pulseTimer) entry.pulseTimer = setInterval(function () { entry.viewer.scene.requestRender(); }, 50);
        if (!on && entry.pulseTimer) {
            clearInterval(entry.pulseTimer);
            entry.pulseTimer = null;
        }
    }

    function showRadarFrame(entry, index) {
        const radar = entry.radar;
        if (radar.frames.length === 0) return;
        index = Math.min(Math.max(index, 0), radar.frames.length - 1);
        const current = ensureRadarLayer(entry, index);
        radar.layers.forEach(function (layer, i) {
            if (i !== index) layer.show = false;
        });
        current.alpha = 0.75;
        current.show = true;
        // Start the next frame's tiles loading invisibly so playback doesn't flash empty frames;
        // only while playing (13-11-26): a hidden layer still costs a full draw of its tiles,
        // and a paused radar was paying for two layers on every frame.
        const nextIndex = radar.timer && index + 1 < radar.frames.length ? index + 1 : null;
        if (nextIndex !== null) {
            const next = ensureRadarLayer(entry, nextIndex);
            next.alpha = 0;
            next.show = true;
        }
        radar.index = index;
        entry.viewer.scene.requestRender();
        updateRadarBarState(entry);
        updateRadarForecastLine(entry);
    }

    function stopRadarPlayback(radar) {
        if (radar.timer) clearInterval(radar.timer);
        radar.timer = null;
    }

    function toggleRadarPlayback(entry) {
        const radar = entry.radar;
        if (radar.timer) {
            stopRadarPlayback(radar);
            // Paused: drop the hidden next-frame layer.
            if (radar.frames.length > 0) showRadarFrame(entry, radar.index);
        } else {
            let holdAtEnd = 0;
            radar.timer = setInterval(function () {
                if (radar.index >= radar.frames.length - 1) {
                    // Linger on the last frame for a moment before looping, like weather apps do.
                    if (++holdAtEnd < 3) return;
                    holdAtEnd = 0;
                    showRadarFrame(entry, 0);
                } else {
                    showRadarFrame(entry, radar.index + 1);
                }
            }, 700);
            // Now playing: show the start frame and begin loading the next one.
            showRadarFrame(entry, radar.index >= radar.frames.length - 1 ? 0 : radar.index);
        }
        updateRadarBarState(entry);
    }

    // GWS shows every date as dd-MM-yy and every time on a 24-hour clock (GwsDateFormat).
    function formatRadarTime(iso) {
        const date = new Date(iso);
        if (isNaN(date.getTime())) return '';
        const two = value => String(value).padStart(2, '0');
        return `${two(date.getDate())}-${two(date.getMonth() + 1)}-${two(date.getFullYear() % 100)} ${two(date.getHours())}:${two(date.getMinutes())}`;
    }

    function renderRadarBar(entry) {
        const radar = entry.radar;
        const shell = document.getElementById(entry.containerId);
        const shellEl = shell && shell.closest('.tg-shell');
        if (!shellEl) return;
        const show = radar.visible && radar.frames.length > 0;
        shellEl.classList.toggle('tg-radar-active', show);
        if (!show) {
            if (radar.bar) radar.bar.style.display = 'none';
            updateRadarForecastLine(entry);
            return;
        }

        if (!radar.bar) {
            const bar = document.createElement('div');
            bar.className = 'tg-radar-bar';
            bar.innerHTML =
                '<div class="tg-radar-controls">' +
                '<button type="button" class="tg-radar-btn" data-radar="back" title="Previous frame" aria-label="Previous frame">&#9664;&#9664;</button>' +
                '<button type="button" class="tg-radar-btn tg-radar-play" data-radar="play" title="Play / pause" aria-label="Play radar loop">&#9654;</button>' +
                '<button type="button" class="tg-radar-btn" data-radar="forward" title="Next frame" aria-label="Next frame">&#9654;&#9654;</button>' +
                '<input type="range" class="tg-radar-slider" min="0" step="1" aria-label="Radar time" />' +
                '<button type="button" class="tg-radar-btn" data-radar="now" title="Jump to the latest observed radar">NOW</button>' +
                '</div>' +
                '<div class="tg-radar-label"><span class="tg-radar-time"></span><span class="tg-radar-kind"></span></div>' +
                '<div class="tg-radar-scale" aria-hidden="true"><span>LIGHT</span><span class="tg-radar-gradient"></span><span>HEAVY</span></div>';
            bar.addEventListener('click', function (event) {
                const button = event.target.closest('[data-radar]');
                if (!button) return;
                const action = button.getAttribute('data-radar');
                if (action === 'play') {
                    toggleRadarPlayback(entry);
                    return;
                }
                stopRadarPlayback(entry.radar);
                if (action === 'back') showRadarFrame(entry, entry.radar.index - 1);
                else if (action === 'forward') showRadarFrame(entry, entry.radar.index + 1);
                else if (action === 'now') showRadarFrame(entry, entry.radar.nowIndex);
            });
            bar.querySelector('.tg-radar-slider').addEventListener('input', function (event) {
                stopRadarPlayback(entry.radar);
                showRadarFrame(entry, Number(event.target.value));
            });
            shellEl.appendChild(bar);
            radar.bar = bar;
        }
        radar.bar.style.display = 'block';
        updateRadarBarState(entry);
    }

    function updateRadarBarState(entry) {
        const radar = entry.radar;
        const bar = radar.bar;
        if (!bar || radar.index < 0 || !radar.frames[radar.index]) return;
        const frame = radar.frames[radar.index];
        const slider = bar.querySelector('.tg-radar-slider');
        slider.max = String(radar.frames.length - 1);
        slider.value = String(radar.index);
        // Marks where "now" sits on the slider so past and future read at a glance.
        const nowPercent = radar.frames.length > 1 ? (radar.nowIndex / (radar.frames.length - 1)) * 100 : 0;
        slider.style.setProperty('--tg-radar-now', nowPercent + '%');
        bar.querySelector('.tg-radar-time').textContent = formatRadarTime(frame.validUtc);
        const kind = bar.querySelector('.tg-radar-kind');
        if (frame.kind === 'Forecast') {
            const run = radar.modelRunUtc ? new Date(radar.modelRunUtc) : null;
            // The forecast model covers the US only; say so, since the past frames are worldwide.
            kind.textContent = 'FUTURE RADAR \u00b7 HRRR MODEL' + (run && !isNaN(run.getTime()) ? ' ' + String(run.getUTCHours()).padStart(2, '0') + 'Z' : '') + ' \u00b7 US ONLY';
            kind.className = 'tg-radar-kind tg-radar-kind-forecast';
        } else {
            kind.textContent = (radar.index === radar.nowIndex ? 'LATEST RADAR' : 'PAST RADAR') + (frame.globalTileUrlTemplate ? ' \u00b7 WORLDWIDE' : ' \u00b7 US');
            kind.className = 'tg-radar-kind';
        }
        const play = bar.querySelector('.tg-radar-play');
        play.innerHTML = radar.timer ? '&#10074;&#10074;' : '&#9654;';
        play.setAttribute('aria-label', radar.timer ? 'Pause radar loop' : 'Play radar loop');
    }

    // The weather panel's "at this time" line: the NWS hourly forecast for the hour the
    // scrubber is on, only for future frames (past/now are already the panel's main lines).
    function updateRadarForecastLine(entry) {
        if (!weatherPanel) return;
        let line = weatherPanel.querySelector('.tg-weather-at');
        if (!line) {
            line = document.createElement('div');
            line.className = 'tg-weather-meta tg-weather-at';
            weatherPanel.appendChild(line);
        }
        const radar = entry.radar;
        const frame = radar.visible && radar.index >= 0 ? radar.frames[radar.index] : null;
        const at = frame && frame.kind === 'Forecast' ? Date.parse(frame.validUtc) : NaN;
        const hour = isNaN(at) ? null : radar.hours.find(function (h) {
            return Date.parse(h.startUtc) <= at && at < Date.parse(h.endUtc);
        });
        if (!hour) {
            line.textContent = '';
            line.style.display = 'none';
            return;
        }
        const parts = [Math.round(hour.temperatureFahrenheit) + '\u00b0F'];
        if (hour.chanceOfPrecipitationPercent !== null && hour.chanceOfPrecipitationPercent !== undefined) {
            parts.push(hour.chanceOfPrecipitationPercent + '% precip');
        }
        if (hour.shortForecast) parts.push(hour.shortForecast);
        line.textContent = 'AT ' + formatRadarTime(frame.validUtc) + ': ' + parts.join(' \u00b7 ');
        line.style.display = 'block';
    }

    // alerts: [{ id, eventName, severity, areaDescription, rings: [[[lon,lat],...], ...] }] -
    // rings is an array per polygon ring (outer boundary first) since a MultiPolygon alert
    // becomes multiple independent Cesium polygon entities sharing one alert id prefix.
    function setWeatherAlerts(containerIdOrAlerts, maybeAlerts) {
        let containerId = 'tg-viewport';
        let alerts = containerIdOrAlerts;
        if (typeof containerIdOrAlerts === 'string') {
            containerId = containerIdOrAlerts;
            alerts = maybeAlerts;
        }
        const entry = viewers.get(containerId);
        if (!entry) return;

        clearWeatherAlertEntities(entry);

        (alerts || []).forEach(function (alert) {
            alert.rings.forEach(function (ring, ringIndex) {
                const flat = [];
                ring.forEach(function (point) { flat.push(point[0], point[1]); });
                const colour = severityColor(alert.severity);
                const entity = entry.viewer.entities.add({
                    polygon: {
                        hierarchy: Cesium.Cartesian3.fromDegreesArray(flat),
                        material: colour.withAlpha(0.16),
                        outline: true,
                        outlineColor: colour,
                        height: 0
                    }
                });
                entry.alertEntities.set(alert.id + ':' + ringIndex, entity);
                // Night Ops kit: a weather alert is a hatched area. Plain diagonal lines clipped to the
                // ring (no pattern material: WebKit can't be trusted with new material shaders).
                hatchLines(ring).forEach(function (segment, i) {
                    entry.alertEntities.set(alert.id + ':' + ringIndex + ':h' + i, entry.viewer.entities.add({
                        polyline: { positions: Cesium.Cartesian3.fromDegreesArray(segment), width: 1.2, arcType: Cesium.ArcType.RHUMB, material: colour.withAlpha(0.7) }
                    }));
                });
            });
        });
    }

    // Diagonal hatch segments inside a ring of [lon, lat] points: lines of constant lon + lat, at most
    // about 24 across the ring, each cut where it crosses the ring's edges.
    function hatchLines(ring) {
        if (!ring || ring.length < 3) return [];
        let min = Infinity, max = -Infinity;
        ring.forEach(function (p) { const u = Number(p[0]) + Number(p[1]); if (u < min) min = u; if (u > max) max = u; });
        if (!isFinite(min) || max - min <= 0) return [];
        const step = Math.max((max - min) / 24, 0.01);
        const segments = [];
        for (let u = min + step / 2; u < max; u += step) {
            const hits = [];
            for (let i = 0; i < ring.length; i++) {
                const a = ring[i], b = ring[(i + 1) % ring.length];
                const ua = Number(a[0]) + Number(a[1]), ub = Number(b[0]) + Number(b[1]);
                if ((ua - u) * (ub - u) >= 0 || ua === ub) continue;
                const t = (u - ua) / (ub - ua);
                hits.push(Number(a[0]) + t * (Number(b[0]) - Number(a[0])));
            }
            hits.sort(function (x, y) { return x - y; });
            for (let k = 0; k + 1 < hits.length && segments.length < 200; k += 2) {
                segments.push([hits[k], u - hits[k], hits[k + 1], u - hits[k + 1]]);
            }
        }
        return segments;
    }

    function clearWeatherAlerts(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        clearWeatherAlertEntities(entry);
        entry.cameraEntities.forEach(function (entity) { applyAlertHighlight(entity, null); });
    }

    // highlights: [{ cameraId, severity }] - cameras currently inside an active alert polygon, as
    // decided server-side (see OverwatchGrid.razor's PushAlertsAsync/GeoPolygon.Contains). Owns
    // point.color/pixelSize only - selection (restyleSelectedPin) owns outlineColor/outlineWidth,
    // so a pin can be selected and alert-highlighted at the same time without either clobbering
    // the other.
    function setCameraAlertHighlights(containerIdOrHighlights, maybeHighlights) {
        let containerId = 'tg-viewport';
        let highlights = containerIdOrHighlights;
        if (typeof containerIdOrHighlights === 'string') {
            containerId = containerIdOrHighlights;
            highlights = maybeHighlights;
        }
        const entry = viewers.get(containerId);
        if (!entry) return;

        entry.cameraEntities.forEach(function (entity) { applyAlertHighlight(entity, null); });
        (highlights || []).forEach(function (h) {
            const entity = entry.cameraEntities.get(h.cameraId);
            if (entity) applyAlertHighlight(entity, h.severity);
        });
    }

    function applyAlertHighlight(entity, severity) {
        if (!entity || !entity.billboard) return;
        entity.billboard.color = Cesium.Color.WHITE;
        entity.billboard.width = severity ? 30 : 24;
        entity.billboard.height = severity ? 30 : 24;
        entity._tacticalGlobeAlertSeverity = severity || null;
        // The kit's camera alert: a ring around the camera, so it isn't colour alone.
        const owner = entity._tacticalGlobeCamera;
        if (owner) {
            let selected = false;
            viewers.forEach(function (e) { if (e.selectedCameras && e.selectedCameras.has(owner.id)) selected = true; });
            entity.billboard.image = cameraPinImage(owner, selected, entity._tacticalGlobeAlertSeverity);
        }
    }

    // Read-only (26-11-26): where the pins of the 'tg-' layers are on screen right now, for the
    // visual check of every layer (it clicks a real pin) and for an admin debugging in devtools.
    // Returns at most `limit` of { source, x, y } in canvas pixels, pins inside the canvas only;
    // `sources` (optional) limits it to those layers ('tg-signs', 'entities', 'aircraftPrimitives'...).
    function visiblePins(containerId, limit, sources) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || entry.viewer.isDestroyed()) return [];
        const scene = entry.viewer.scene;
        const canvas = scene.canvas;
        const now = Cesium.JulianDate.now();
        const out = [];
        const max = limit || 20;
        // Only pins a click there would reach: not folded into a group, not behind the globe or another pin.
        const wanted = function (source) { return !sources || sources.indexOf(source) >= 0; };
        const consider = function (source, position, owner) {
            if (!position || out.length >= max || !wanted(source)) return;
            const at = Cesium.SceneTransforms.worldToWindowCoordinates(scene, position);
            if (!at || at.x < 8 || at.y < 8 || at.x > canvas.clientWidth - 8 || at.y > canvas.clientHeight - 8) return;
            // As the click handler does: a decorative glow on top doesn't stop the pin under it opening.
            const hits = scene.drillPick(at, 4) || [];
            const first = hits.find(function (hit) { return hit && (hit.id !== undefined || Array.isArray(hit.id)); });
            if (!first || (first.id !== owner && first.primitive !== owner && !(first.id && first.id === owner.id))) return;
            out.push({ source: source, x: Math.round(at.x), y: Math.round(at.y) });
        };
        for (let i = 0; i < entry.viewer.dataSources.length; i++) {
            const source = entry.viewer.dataSources.get(i);
            if (!(source.name || '').startsWith('tg-') || !source.show) continue;
            source.entities.values.forEach(function (e) {
                if (e.billboard && e.isShowing && !e._tgThermal) consider(source.name, e.position && e.position.getValue(now), e);
            });
        }
        entry.viewer.entities.values.forEach(function (e) {
            if (e.billboard && e.isShowing) consider('entities', e.position && e.position.getValue(now), e);
        });
        ['aircraftPrimitives', 'shipPrimitives'].forEach(function (key) {
            const billboards = entry[key] && entry[key].billboards;
            for (let i = 0; billboards && i < billboards.length; i++) consider(key, billboards.get(i).position, billboards.get(i));
        });
        return out;
    }

    // Read-only accessor for the alert-highlight state applied above - Cesium's entity styling
    // lives in WebGL, not the DOM, so this is what a test (or an admin debugging via devtools)
    // uses to confirm a specific camera pin's current highlight, rather than sampling canvas
    // pixels.
    function getCameraAlertSeverity(containerId, cameraId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return null;
        const entity = entry.cameraEntities.get(cameraId);
        return entity ? (entity._tacticalGlobeAlertSeverity || null) : null;
    }

    function clearWeatherAlertEntities(entry) {
        entry.alertEntities.forEach(function (entity) { entry.viewer.entities.remove(entity); });
        entry.alertEntities.clear();
    }

    function severityColor(severity) {
        switch (severity) {
            case 'Extreme': return Cesium.Color.fromCssColorString('#ff453a');
            case 'Severe': return Cesium.Color.fromCssColorString('#ff9d3b');
            case 'Moderate': return Cesium.Color.fromCssColorString('#ffd60a');
            default: return Cesium.Color.fromCssColorString(owAccent());
        }
    }

    // incidents: [{ id, roadwayName, description, eventType, severity, lat, lon, sourceName,
    // sourceAttributionUrl }]. Colored by eventType, not severity - most incident sources' own
    // severity field is coarse/unreliable ("minor" on nearly everything, per GDOT's real feed),
    // while eventType (accidentsAndIncidents/roadwork/closures/specialEvents) is the far more
    // useful at-a-glance distinction for "should I care about this."
    function setTrafficIncidents(containerIdOrIncidents, maybeIncidents) {
        let containerId = 'tg-viewport';
        let incidents = containerIdOrIncidents;
        if (typeof containerIdOrIncidents === 'string') {
            containerId = containerIdOrIncidents;
            incidents = maybeIncidents;
        }

        const entry = viewers.get(containerId);
        if (!entry) return;

        entry.incidentDataSource.entities.suspendEvents();
        entry.incidentDataSource.entities.removeAll();
        entry.incidentEntities.clear();

        (incidents || []).forEach(function (incident) {
            const entity = entry.incidentDataSource.entities.add({
                position: Cesium.Cartesian3.fromDegrees(incident.lon, incident.lat),
                billboard: Object.assign(macPin('setTrafficIncidents', incident), { disableDepthTestDistance: 0 })
            });
            entity._tacticalGlobeIncident = incident;
            entry.incidentEntities.set(incident.id, entity);
        });
        entry.incidentDataSource.entities.resumeEvents();
    }

    function clearTrafficIncidents(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.incidentDataSource.entities.removeAll();
        entry.incidentEntities.clear();
    }

    function setWorldNews(containerIdOrSignals, maybeSignals) {
        let containerId = 'tg-viewport';
        let signals = containerIdOrSignals;
        if (typeof containerIdOrSignals === 'string') {
            containerId = containerIdOrSignals;
            signals = maybeSignals;
        }
        const entry = viewers.get(containerId);
        if (!entry) return;
        entry.worldNewsSignals = signals || [];
        entry.worldNewsDataSource.entities.suspendEvents();
        entry.worldNewsDataSource.entities.removeAll();
        const reduced = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
        (signals || []).forEach(function (signal) {
            // The Mac's news disc, with its callout box when it's one of the three in view
            // (OverwatchCallouts); faded once a story goes quiet.
            const billboard = Object.assign(macPin('setWorldNews', signal), { disableDepthTestDistance: 0 });
            if (signal.active === false) billboard.color = Cesium.Color.WHITE.withAlpha(0.45);
            // A surging story pulses slowly (a web extra), so breaking news catches the eye without strobing.
            if (signal.surge && !reduced) {
                billboard.scale = new Cesium.CallbackProperty(function () {
                    return 1 + 0.3 * (0.5 + 0.5 * Math.sin(Date.now() / 350));
                }, false);
            }
            const entity = entry.worldNewsDataSource.entities.add({
                position: Cesium.Cartesian3.fromDegrees(signal.lon, signal.lat),
                billboard: billboard
            });
            entity._tacticalGlobeWorldNews = signal;
        });
        entry.worldNewsDataSource.entities.resumeEvents();
        setPulsing(entry, !reduced && (signals || []).some(function (signal) { return signal.surge; }));
    }

    function clearWorldNews(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.worldNewsSignals = null;
        entry.worldNewsDataSource.entities.removeAll();
        setPulsing(entry, false);
    }

    function placementLabel(precision) {
        if (precision === 'city') return 'CITY-LEVEL PLACEMENT';
        if (precision === 'corrected') return 'PLACED BY HAND';
        return 'COUNTRY-LEVEL PLACEMENT';
    }

    function openWorldNewsPanel(signal) {
        closeIncidentPanel();
        // English only (05-12-26): a source without an English headline isn't listed.
        const sources = (signal.sources || []).filter(function (source) {
            return source.englishTitle || String(source.language).toLowerCase() === 'english';
        }).map(function (source) {
            const headline = source.englishTitle || source.title;
            return '<li><a target="_blank" rel="noopener" href="' + escapeHtml(source.url) + '">' +
                escapeHtml(source.outlet + ': ' + headline) + '</a>' +
                (source.englishDescription ? '<p>' + escapeHtml(source.englishDescription) + '</p>' : '') +
                (source.englishSummary ? '<p><strong>ENGLISH SUMMARY:</strong> ' + escapeHtml(source.englishSummary) + '</p>' : '') +
                '</li>';
        }).join('');
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        panel.innerHTML =
            '<div class="tg-stream-panel-header"><span>REPORTED NEWS</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button></div>' +
            '<div class="tg-stream-panel-body">' +
            '<div class="tg-incident-type">' + escapeHtml(placementLabel(signal.precision)) + ' · NOT A CONFIRMED INCIDENT</div>' +
            (signal.surge ? '<div class="tg-world-news-surge">' + escapeHtml(signal.surge) + '</div>' : '') +
            (signal.status ? '<div class="tg-world-news-status">STATUS: ' + escapeHtml(signal.status.toUpperCase()) +
                (signal.statusMeaning ? ' · ' + escapeHtml(signal.statusMeaning) : '') + '</div>' : '') +
            '<h2>' + escapeHtml(signal.title) + '</h2>' +
            (signal.latest !== signal.title ? '<div><strong>LATEST:</strong> ' + escapeHtml(signal.latest) + '</div>' : '') +
            (signal.summary ? '<p>' + escapeHtml(signal.summary) + '</p>' : '') +
            '<div class="tg-stream-panel-meta">' + escapeHtml((signal.kindLabel ? signal.kindLabel.toUpperCase() + ' · ' : '') +
            (signal.subtype && signal.tagLabel ? signal.tagLabel.toUpperCase() + (signal.tagConfidence === 'model' ? ' (TAGGED BY SENTINELGPT)' : '') + ' · ' : '') +
            (signal.thinCoverage ? 'LOCAL REPORTING ONLY, NOT YET CONFIRMED ELSEWHERE · ' : '') +
            (signal.active === false ? 'QUIET · ' : '')) + escapeHtml(signal.place || signal.country) + ' · ' +
            escapeHtml(String(signal.eventCount)) + ' EVENTS · ' + escapeHtml(String(signal.outletCount)) + ' OUTLETS' +
            (signal.independentCount > 0 && signal.independentCount < signal.outletCount
                ? ' · ' + escapeHtml(String(signal.independentCount)) + ' INDEPENDENT' : '') +
            ' · UPDATED ' + escapeHtml(signal.lastSeen) + '</div>' +
            (sources ? '<ul class="tg-world-news-sources">' + sources + '</ul>' : '') +
            '<div class="tg-world-news-actions">' +
            // The latest event's story page: the claim, the outlets, what each leaves out and what
            // they agree on, by SentinelGPT, then every source (06-11-26).
            (signal.eventId ? '<a class="tg-incident-report tg-world-news-capture tg-world-news-document" href="/admin/world-news/events/' +
                encodeURIComponent(signal.eventId) + '">READ DOCUMENT</a>' : '') +
            '<button type="button" class="tg-incident-report tg-world-news-capture tg-world-news-coverage-button">WHO\'S REPORTING</button>' +
            '<button type="button" class="tg-incident-report tg-world-news-capture tg-world-news-play-button">PLAY STORY</button>' +
            '</div>' +
            '<div class="tg-world-news-coverage"></div>' +
            '<div class="tg-world-news-playback"></div>' +
            '<div class="tg-world-news-context" aria-live="polite"></div>' +
            '<a class="tg-incident-report" href="' + escapeHtml(signal.href) + '">OPEN IN WORLD NEWS</a>' +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        panel.querySelector('.tg-world-news-coverage-button').addEventListener('click', function (event) {
            showNewsCoverage(panel, signal, event.currentTarget);
        });
        panel.querySelector('.tg-world-news-play-button').addEventListener('click', function (event) {
            playNewsStory(panel, signal, event.currentTarget);
        });
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
        loadWorldNewsContext(panel, signal);
    }

    // ---- World News: coverage lines, playback and country shading ----

    // Lines and the playback marker belong to one open story; closing its panel clears them.
    let newsPlaybackTimer = null;

    function newsOverlay(entry) {
        if (!entry.newsOverlay) {
            entry.newsOverlay = new Cesium.CustomDataSource('tg-news-overlay');
            entry.viewer.dataSources.add(entry.newsOverlay);
        }
        return entry.newsOverlay;
    }

    // The globe has to show through for lines and playback to be seen; the panel can be dragged aside.
    function seeThrough(panel) {
        if (panel._tgBackdrop) panel._tgBackdrop.classList.add('tg-modal-backdrop-clear');
    }

    function clearNewsOverlay() {
        if (newsPlaybackTimer) {
            clearInterval(newsPlaybackTimer);
            newsPlaybackTimer = null;
        }
        const entry = viewers.get('tg-viewport');
        if (entry && entry.newsOverlay) entry.newsOverlay.entities.removeAll();
    }

    // "Who's reporting": a line from each edition country's centre to the story, thicker for more outlets.
    async function showNewsCoverage(panel, signal, button) {
        const entry = viewers.get('tg-viewport');
        if (!entry || !entry.dotNetRef) return;
        button.disabled = true;
        seeThrough(panel);
        let coverage = [];
        try {
            coverage = await entry.dotNetRef.invokeMethodAsync('WorldNewsCoverage', signal.id);
        } catch (err) {
            coverage = [];
        }
        const overlay = newsOverlay(entry);
        overlay.entities.values.filter(function (e) { return e._tgNewsLine; }).forEach(function (e) { overlay.entities.remove(e); });
        coverage.forEach(function (c) {
            const line = overlay.entities.add({
                polyline: {
                    positions: Cesium.Cartesian3.fromDegreesArray([c.lon, c.lat, signal.lon, signal.lat]),
                    width: Math.min(6, 1 + Math.log2(Math.max(1, c.outlets))),
                    arcType: Cesium.ArcType.GEODESIC,
                    material: Cesium.Color.fromCssColorString(owAccent()).withAlpha(0.7)
                }
            });
            line._tgNewsLine = true;
        });
        const slot = panel.querySelector('.tg-world-news-coverage');
        if (slot) {
            slot.innerHTML = coverage.length
                ? '<div class="tg-world-news-context-title">WHO\'S REPORTING</div><div>' +
                  coverage.map(function (c) { return escapeHtml(c.country + ' ' + c.outlets); }).join(' · ') + '</div>'
                : '<div class="tg-world-news-context-note">No reporting countries recorded.</div>';
        }
    }

    // Playback: step through the story's events in the order they broke, moving a marker to where
    // each one's headline puts it.
    async function playNewsStory(panel, signal, button) {
        const entry = viewers.get('tg-viewport');
        const slot = panel.querySelector('.tg-world-news-playback');
        if (!entry || !entry.dotNetRef || !slot) return;
        button.disabled = true;
        seeThrough(panel);
        let steps = null;
        try {
            steps = await entry.dotNetRef.invokeMethodAsync('WorldNewsTimeline', signal.id);
        } catch (err) {
            steps = null;
        }
        if (!steps || !steps.length) {
            slot.innerHTML = '<div class="tg-world-news-context-note">No events to play.</div>';
            return;
        }
        slot.innerHTML =
            '<div class="tg-world-news-context-title">HOW IT DEVELOPED</div>' +
            '<div class="tg-world-news-playback-row">' +
            '<button type="button" class="tg-world-news-play" aria-label="Play">PLAY</button>' +
            '<input type="range" min="0" max="' + (steps.length - 1) + '" value="0" aria-label="Event in the story" />' +
            '</div><div class="tg-world-news-step" aria-live="polite"></div>';
        const range = slot.querySelector('input[type=range]');
        const text = slot.querySelector('.tg-world-news-step');
        const play = slot.querySelector('.tg-world-news-play');
        const overlay = newsOverlay(entry);
        const marker = overlay.entities.add({
            position: Cesium.Cartesian3.fromDegrees(steps[0].lon, steps[0].lat),
            point: {
                pixelSize: 14,
                color: Cesium.Color.fromCssColorString('#dbe6f5'),
                outlineColor: Cesium.Color.fromCssColorString(owAccent()),
                outlineWidth: 3,
                disableDepthTestDistance: 0
            }
        });
        function show(index) {
            const step = steps[index];
            range.value = String(index);
            marker.position = Cesium.Cartesian3.fromDegrees(step.lon, step.lat);
            text.textContent = 'EVENT ' + (index + 1) + ' OF ' + steps.length + ' · ' + step.at + ' · ' + step.outlets +
                ' OUTLETS · ' + step.place + ' · ' + step.title;
        }
        range.addEventListener('input', function () { show(Number(range.value)); });
        play.addEventListener('click', function () {
            if (newsPlaybackTimer) {
                clearInterval(newsPlaybackTimer);
                newsPlaybackTimer = null;
                play.textContent = 'PLAY';
                return;
            }
            if (Number(range.value) >= steps.length - 1) show(0);
            play.textContent = 'PAUSE';
            newsPlaybackTimer = setInterval(function () {
                const next = Number(range.value) + 1;
                if (next >= steps.length) {
                    clearInterval(newsPlaybackTimer);
                    newsPlaybackTimer = null;
                    play.textContent = 'PLAY';
                    return;
                }
                show(next);
            }, 1500);
        });
        show(0);
    }

    let newsOutlines = null;

    // Fill strengths, shared by the web globe and the shapes sent to the Mac's map (12-12-26).
    const NEWS_SHADE_ALPHAS = [0.12, 0.2, 0.3, 0.42, 0.56];
    const PEOPLE_SHADE_ALPHAS = [0.14, 0.24, 0.36, 0.5];
    // Log scale, so one huge story doesn't wash every other country out to the palest step.
    function newsShadeStep(outlets, most) { return Math.min(4, Math.floor(5 * Math.log(1 + outlets) / Math.log(1 + Math.max(1, most)))); }
    function peopleShadeAlpha(step) { return PEOPLE_SHADE_ALPHAS[Math.max(1, Math.min(4, step)) - 1]; }

    // A shaded country: its fill and its edge in the same colour (12-12-26). Over satellite imagery a
    // pale fill alone reads as a warmer map, not a country picked out (the Mac tour over the US), so
    // the edge is drawn too, stronger than the fill as the Apple map's stroke is (alpha x 1.6).
    function shadeEdge(fill) { return fill.withAlpha(Math.min(0.9, fill.alpha * 1.6)); }
    function addShadedCountry(entities, rings, fill) {
        const toPositions = function (ring) { return Cesium.Cartesian3.fromDegreesArray(ring.flat()); };
        return entities.add({
            polygon: {
                hierarchy: new Cesium.PolygonHierarchy(toPositions(rings[0]),
                    rings.slice(1).map(function (hole) { return new Cesium.PolygonHierarchy(toPositions(hole)); })),
                material: fill
            },
            polyline: { positions: toPositions(rings[0]), width: 1.5, material: shadeEdge(fill), clampToGround: true }
        });
    }
    function recolourShade(shape, fill) {
        shape.polygon.material = fill;
        shape.polyline.material = shadeEdge(fill);
    }

    function loadNewsOutlines() {
        if (!newsOutlines) {
            newsOutlines = fetch('/admin/api/world-news/countries.geojson', { credentials: 'same-origin' })
                .then(function (response) {
                    if (!response.ok) throw new Error('outlines ' + response.status);
                    return response.json();
                })
                .catch(function (err) {
                    newsOutlines = null;
                    throw err;
                });
        }
        return newsOutlines;
    }

    async function setNewsShading(totals) {
        const entry = viewers.get('tg-viewport');
        if (!entry) return;
        let outlines;
        try {
            outlines = await loadNewsOutlines();
        } catch (err) {
            return;
        }
        if (!entry.newsShading) {
            entry.newsShading = new Cesium.CustomDataSource('tg-news-shading');
            await entry.viewer.dataSources.add(entry.newsShading);
        }
        const byCode = new Map((totals || []).map(function (t) { return [t.code, t]; }));
        const most = Math.max(1, ...(totals || []).map(function (t) { return t.outlets; }));
        // Build the palette only when drawing the layer. The rest of the page can start without Cesium.
        const baseShade = Cesium.Color.fromCssColorString(owAccent());
        const newsShades = NEWS_SHADE_ALPHAS.map(alpha => baseShade.withAlpha(alpha));
        // Each country's shapes are built once (draping them on the terrain is the expensive part)
        // and then only recoloured, shown or hidden as the news changes.
        if (!entry.newsShapes) entry.newsShapes = new Map();
        const entities = entry.newsShading.entities;
        entities.suspendEvents();
        outlines.features.forEach(function (feature) {
            const iso = feature.properties.iso;
            const total = byCode.get(iso);
            let shapes = entry.newsShapes.get(iso);
            if (!total) {
                if (shapes) shapes.forEach(function (shape) { shape.show = false; });
                return;
            }
            const step = newsShadeStep(total.outlets, most);
            if (!shapes) {
                const polygons = feature.geometry.type === 'MultiPolygon' ? feature.geometry.coordinates : [feature.geometry.coordinates];
                shapes = polygons.map(function (rings) { return addShadedCountry(entities, rings, newsShades[step]); });
                entry.newsShapes.set(iso, shapes);
            }
            shapes.forEach(function (shape) {
                if (shape._tgShade !== step) {
                    recolourShade(shape, newsShades[step]);
                    shape._tgShade = step;
                }
                shape._tacticalGlobeNewsCountry = total;
                shape.show = true;
            });
        });
        entities.resumeEvents();
    }

    // Hidden, not removed, so turning shading back on doesn't rebuild every country.
    function clearNewsShading() {
        const entry = viewers.get('tg-viewport');
        if (entry && entry.newsShapes) entry.newsShapes.forEach(function (shapes) { shapes.forEach(function (shape) { shape.show = false; }); });
    }

    function openNewsCountryPanel(total) {
        closeIncidentPanel();
        const entry = viewers.get('tg-viewport');
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        panel.innerHTML =
            '<div class="tg-stream-panel-header"><span>REPORTED NEWS · ' + escapeHtml(total.name.toUpperCase()) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button></div>' +
            '<div class="tg-stream-panel-body">' +
            '<div class="tg-stream-panel-meta">' + escapeHtml(String(total.outlets)) + ' OUTLETS ON ' +
            escapeHtml(String(total.stories.length)) + (total.stories.length === 5 ? '+' : '') + ' STORIES PLACED HERE</div>' +
            '<ul class="tg-world-news-sources">' + total.stories.map(function (story, i) {
                return '<li><button type="button" class="tg-world-news-camera" data-story-index="' + i + '">' + escapeHtml(story.title) + '</button></li>';
            }).join('') + '</ul></div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        panel.querySelectorAll('[data-story-index]').forEach(function (button) {
            button.addEventListener('click', function () {
                const story = total.stories[Number(button.getAttribute('data-story-index'))];
                closeIncidentPanel();
                if (entry && entry.dotNetRef) entry.dotNetRef.invokeMethodAsync('OpenWorldNewsStoryAsync', story.id);
            });
        });
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
    }

    // Overwatch's own data around the story, asked of the page once the panel is open: official
    // signals that back it, what's near it (city-level only) and a button to record the cameras.
    async function loadWorldNewsContext(panel, signal) {
        const entry = viewers.get('tg-viewport');
        const slot = panel.querySelector('.tg-world-news-context');
        if (!entry || !entry.dotNetRef || !slot) return;
        slot.textContent = 'CHECKING OVERWATCH DATA...';
        let context;
        try {
            context = await entry.dotNetRef.invokeMethodAsync('WorldNewsContextAsync', signal.id);
        } catch (err) {
            context = null;
        }
        slot.textContent = '';
        if (!context) return;
        const list = function (title, items) {
            if (!items || !items.length) return '';
            return '<div class="tg-world-news-context-title">' + escapeHtml(title) + '</div><ul class="tg-world-news-sources">' +
                items.map(function (item) { return '<li>' + item + '</li>'; }).join('') + '</ul>';
        };
        let html = list('BACKED BY', (context.backing || []).map(function (b) {
            const text = escapeHtml(b.source + ': ' + b.text);
            return b.url ? '<a target="_blank" rel="noopener" href="' + escapeHtml(b.url) + '">' + text + '</a>' : text;
        }));
        if (!context.precise) {
            html += '<div class="tg-world-news-context-note">Nearby cameras, alerts and capture need a city-level place. ' +
                'Use Wrong place? on World News to pin one.</div>';
        } else {
            html += '<div class="tg-world-news-context-note">Nearby live sensors are context only; they do not confirm the reported event.</div>';
            // Visual context (19-11-26): working cameras first, each with how it can be viewed and
            // when it was last seen working. A camera shows conditions there, not the event.
            html += list('VISUAL CONTEXT · NEARBY CAMERAS', (context.cameras || []).map(function (c, i) {
                const facts = [c.mode, c.stateLabel, c.source].filter(Boolean).join(' · ') +
                    (c.confirmed ? ' · SEEN WORKING ' + c.confirmed : '');
                return '<button type="button" class="tg-world-news-camera' + (c.state === 'Unavailable' ? ' is-unavailable' : '') +
                    '" data-camera-index="' + i + '"' + (c.reason ? ' title="' + escapeHtml(c.reason) + '"' : '') + '>' +
                    escapeHtml(c.name + ' · ' + c.miles + ' MI') +
                    (facts ? '<span class="tg-world-news-camera-facts">' + escapeHtml(facts.toUpperCase()) + '</span>' : '') + '</button>';
            }));
            if ((context.cameras || []).length) {
                html += '<div class="tg-world-news-context-note">Public cameras may show conditions near the place. They don\'t verify the report.</div>';
            }
            html += list('WEATHER ALERTS', (context.alerts || []).map(escapeHtml));
            html += list('HAZARDS NEARBY', (context.hazards || []).map(escapeHtml));
            html += list('POWER OUTAGES NEARBY', (context.outages || []).map(escapeHtml));
            html += list('AIRCRAFT NEARBY · OPENSKY', (context.aircraft || []).map(function (item) {
                const flight = 'Flight ' + item.callsign + (item.country ? ' · ' + item.country : '') + ' · ' + item.miles + ' MI' +
                    (item.altitudeFeet == null ? '' : ' · ' + Math.round(item.altitudeFeet) + ' FT') +
                    (item.speedKnots == null ? '' : ' · ' + Math.round(item.speedKnots) + ' KT');
                return escapeHtml(flight);
            }));
            html += list('VESSELS NEARBY · AIS', (context.ships || []).map(function (item) {
                const vessel = item.name + (item.type ? ' · ' + item.type : '') + ' · ' + item.miles + ' MI' +
                    (item.destination ? ' · TO ' + item.destination : '') +
                    (item.speedKnots == null ? '' : ' · ' + Math.round(item.speedKnots) + ' KT') +
                    (item.seenAt ? ' · SEEN ' + item.seenAt : '');
                return escapeHtml(vessel);
            }));
            if (context.aircraftNote) html += '<div class="tg-world-news-context-note">' + escapeHtml(context.aircraftNote) + '</div>';
            if (context.shipsNote) html += '<div class="tg-world-news-context-note">' + escapeHtml(context.shipsNote) + '</div>';
            if (!(context.cameras || []).length && !(context.alerts || []).length && !(context.hazards || []).length &&
                !(context.outages || []).length && !(context.aircraft || []).length && !(context.ships || []).length) {
                html += '<div class="tg-world-news-context-note">No nearby cameras, alerts, hazards, outages, aircraft or vessels were returned.</div>';
            }
            html += '<button type="button" class="tg-incident-report tg-world-news-capture">CAPTURE NEARBY CAMERAS</button>';
        }
        slot.innerHTML = html;
        slot.querySelectorAll('.tg-world-news-camera').forEach(function (button) {
            button.addEventListener('click', function () {
                const camera = context.cameras[Number(button.getAttribute('data-camera-index'))];
                closeIncidentPanel();
                openCamera(camera.pin);
            });
        });
        const capture = slot.querySelector('.tg-world-news-capture');
        if (capture) {
            capture.addEventListener('click', async function () {
                capture.disabled = true;
                capture.textContent = 'STARTING CAPTURE...';
                try {
                    capture.textContent = (await entry.dotNetRef.invokeMethodAsync('CaptureWorldNewsAsync', signal.id)).toUpperCase();
                } catch (err) {
                    capture.textContent = 'CAPTURE FAILED - TRY AGAIN';
                    capture.disabled = false;
                }
            });
        }
    }

    const hazardSizes = { major: 20, moderate: 15, minor: 11 };

    function setHazards(hazards, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.hazardDataSource, hazards);
    }

    function setInternetOutages(outages, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.internetDataSource, outages);
    }

    function clearInternetOutages(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.internetDataSource.entities.removeAll();
    }

    function setAirportStatus(airports, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.airportDataSource, airports);
    }

    // Chokepoints and ports (13-11-26): IMF PortWatch transits as pins (ChokepointService).
    function setChokepoints(points, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.chokepointDataSource, points);
    }

    // Severe-weather warnings worldwide (19-11-26): one pin per country (WmoWarningService).
    function setWeatherWarnings(countries, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.weatherWarningDataSource, countries);
    }

    function clearWeatherWarnings(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.weatherWarningDataSource.entities.removeAll();
    }

    function clearChokepoints(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.chokepointDataSource.entities.removeAll();
    }

    function clearAirportStatus(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.airportDataSource.entities.removeAll();
    }

    // Travel advice (07-11-26): a pin at each country's centre for levels 2-4, and the country shaded
    // by level from the same outlines as the news shading. levels: [{ code, level }].
    function setTravelAdvice(pins, levels, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return Promise.resolve();
        drawHazardPins(entry.travelDataSource, pins);
        return setTravelShading(entry, levels || []);
    }

    async function setTravelShading(entry, levels) {
        let outlines;
        try {
            outlines = await loadNewsOutlines();
        } catch (err) {
            return;
        }
        if (!entry.travelShading) {
            entry.travelShading = new Cesium.CustomDataSource('tg-travel-shading');
            await entry.viewer.dataSources.add(entry.travelShading);
        }
        if (!entry.travelShapes) entry.travelShapes = new Map();
        const travelShades = {
            2: Cesium.Color.fromCssColorString('#ffd166').withAlpha(0.22),
            3: Cesium.Color.fromCssColorString('#ff8c42').withAlpha(0.3),
            4: Cesium.Color.fromCssColorString('#ef233c').withAlpha(0.36)
        };
        const byCode = new Map(levels.map(function (l) { return [l.code, l.level]; }));
        const entities = entry.travelShading.entities;
        entities.suspendEvents();
        outlines.features.forEach(function (feature) {
            const iso = feature.properties.iso;
            const level = byCode.get(iso);
            let shapes = entry.travelShapes.get(iso);
            if (!travelShades[level]) {
                if (shapes) shapes.forEach(function (shape) { shape.show = false; });
                return;
            }
            if (!shapes) {
                const polygons = feature.geometry.type === 'MultiPolygon' ? feature.geometry.coordinates : [feature.geometry.coordinates];
                shapes = polygons.map(function (rings) { return addShadedCountry(entities, rings, travelShades[level]); });
                entry.travelShapes.set(iso, shapes);
            }
            shapes.forEach(function (shape) {
                recolourShade(shape, travelShades[level]);
                shape.show = true;
            });
        });
        entities.resumeEvents();
        entry.viewer.scene.requestRender();
    }

    function clearTravelAdvice(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.travelDataSource.entities.removeAll();
        if (entry.travelShapes) entry.travelShapes.forEach(function (shapes) { shapes.forEach(function (shape) { shape.show = false; }); });
        entry.viewer.scene.requestRender();
    }

    function setFireHotspots(cells, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.fireDataSource, cells);
    }

    function clearFireHotspots(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.fireDataSource.entities.removeAll();
    }

    // Railways (04-12-26): OpenRailwayMap's raster tiles (CC BY-SA, OpenStreetMap data) over the globe.
    function setRailways(containerId, on) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        if (entry.railwayLayer) entry.viewer.imageryLayers.remove(entry.railwayLayer, true);
        entry.railwayLayer = null;
        if (on) {
            entry.railwayLayer = entry.viewer.imageryLayers.addImageryProvider(new Cesium.UrlTemplateImageryProvider({
                url: 'https://{s}.tiles.openrailwaymap.org/standard/{z}/{x}/{y}.png', subdomains: ['a', 'b', 'c'], maximumLevel: 19,
                credit: 'Railways \u00a9 OpenRailwayMap, data \u00a9 OpenStreetMap contributors (CC BY-SA)'
            }));
        }
        entry.viewer.scene.requestRender();
    }

    // Submarine cables (04-12-26): TeleGeography's cable map, each cable in its own colour.
    // cables: [{ id, name, color, paths: [[[lon, lat], ...], ...] }] ("paths" so the Mac's Apple map
    // draws them too, 04-12-26). Clicking one names it.
    function setSubmarineCables(containerId, cables) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        const entities = entry.cableDataSource.entities;
        entities.suspendEvents();
        entities.removeAll();
        (cables || []).forEach(function (cable) {
            const colour = Cesium.Color.fromCssColorString(cable.color || owAccent()).withAlpha(0.85);
            (cable.paths || cable.lines || []).forEach(function (line) {
                if (!line || line.length < 2) return;
                const entity = entities.add({
                    polyline: {
                        positions: Cesium.Cartesian3.fromDegreesArray([].concat.apply([], line)),
                        width: 1.6, arcType: Cesium.ArcType.GEODESIC, material: colour
                    }
                });
                entity._tacticalGlobeCable = { id: cable.id, name: cable.name };
            });
        });
        entities.resumeEvents();
        if (!entry.cableCredit) {
            entry.cableCredit = new Cesium.Credit('Submarine cables \u00a9 TeleGeography (CC BY-NC-SA)');
            entry.viewer.creditDisplay.addStaticCredit(entry.cableCredit);
        }
        entry.viewer.scene.requestRender();
    }

    function clearSubmarineCables(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.cableDataSource.entities.removeAll();
        if (entry.cableCredit) {
            entry.viewer.creditDisplay.removeStaticCredit(entry.cableCredit);
            entry.cableCredit = null;
        }
        entry.viewer.scene.requestRender();
    }

    function openCablePanel(cable) {
        closeIncidentPanel();
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>' + escapeHtml(cable.name) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body">' +
            '<dl class="tg-incident-facts"><dt>TYPE</dt><dd>SUBMARINE CABLE</dd></dl>' +
            '<div class="tg-hazard-detail">Owners, length, landing points and ready-for-service year are on TeleGeography\u2019s page.</div>' +
            '<div class="tg-stream-panel-meta"><a href="https://www.submarinecablemap.com/submarine-cable/' + encodeURIComponent(cable.id) +
            '" target="_blank" rel="noopener noreferrer">CABLE DETAILS</a></div>' +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        openAsModal(panel, closeIncidentPanel);
    }

    // Mapped surveillance cameras and plate readers (04-12-26, OpenStreetMap).
    function setSurveillance(items, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.surveillanceDataSource, items);
    }

    function clearSurveillance(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.surveillanceDataSource.entities.removeAll();
    }

    // Infrastructure (04-12-26, OpenStreetMap via Overpass): items with a position are sites (pins
    // that open the hazard window); items with paths are power lines (slate) and pipelines (stone).
    function setInfrastructure(items, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        const list = items || [];
        drawHazardPins(entry.infraDataSource, list.filter(function (item) { return item && !item.paths; }));
        const entities = entry.infraDataSource.entities;
        entities.suspendEvents();
        list.filter(function (item) { return item && item.paths; }).forEach(function (line) {
            const colour = Cesium.Color.fromCssColorString(line.kind === 'pipeline' ? '#A8A29E' : '#9DB9E6').withAlpha(0.85);
            line.paths.forEach(function (path) {
                if (!path || path.length < 2) return;
                entities.add({ polyline: { positions: Cesium.Cartesian3.fromDegreesArray([].concat.apply([], path)), width: line.kind === 'pipeline' ? 2 : 1.6, material: colour } });
            });
        });
        entities.resumeEvents();
        if (!entry.infraCredit) {
            entry.infraCredit = new Cesium.Credit('Infrastructure \u00a9 OpenStreetMap contributors (ODbL)');
            entry.viewer.creditDisplay.addStaticCredit(entry.infraCredit);
        }
        entry.viewer.scene.requestRender();
    }

    function clearInfrastructure(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.infraDataSource.entities.removeAll();
        if (entry.infraCredit) { entry.viewer.creditDisplay.removeStaticCredit(entry.infraCredit); entry.infraCredit = null; }
        entry.viewer.scene.requestRender();
    }

    // Botnet C2 servers by country (04-12-26, abuse.ch Feodo Tracker).
    function setC2Servers(items, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.c2DataSource, items);
    }

    function clearC2Servers(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.c2DataSource.entities.removeAll();
    }

    function setCaseCountries(items, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.caseCountryDataSource, items);
    }

    function clearCaseCountries(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.caseCountryDataSource.entities.removeAll();
    }

    // People intelligence (unit F): one layer at a time. Pins go everywhere (the Mac's Apple map
    // draws only these); the web globe also shades each country by its step (1-4) in the layer's tone.
    async function setPeopleCountries(pins, shades, tone, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        drawHazardPins(entry.peopleCountryDataSource, pins || []);
        let outlines;
        try {
            outlines = await loadNewsOutlines();
        } catch (err) {
            return;
        }
        if (!entry.peopleShading) {
            entry.peopleShading = new Cesium.CustomDataSource('tg-people-shading');
            await entry.viewer.dataSources.add(entry.peopleShading);
        }
        if (!entry.peopleShapes) entry.peopleShapes = new Map();
        const base = Cesium.Color.fromCssColorString(tone || owAccent());
        const palette = PEOPLE_SHADE_ALPHAS.map(function (alpha) { return base.withAlpha(alpha); });
        const byCode = new Map((shades || []).map(function (s) { return [s.code, s.step]; }));
        const entities = entry.peopleShading.entities;
        entities.suspendEvents();
        outlines.features.forEach(function (feature) {
            const iso = feature.properties.iso;
            const step = byCode.get(iso);
            let shapes = entry.peopleShapes.get(iso);
            if (!step) {
                if (shapes) shapes.forEach(function (shape) { shape.show = false; });
                return;
            }
            if (!shapes) {
                const polygons = feature.geometry.type === 'MultiPolygon' ? feature.geometry.coordinates : [feature.geometry.coordinates];
                shapes = polygons.map(function (rings) { return addShadedCountry(entities, rings, palette[step - 1]); });
                entry.peopleShapes.set(iso, shapes);
            }
            shapes.forEach(function (shape) {
                recolourShade(shape, palette[Math.min(4, step) - 1]);
                shape.show = true;
            });
        });
        entities.resumeEvents();
    }

    function clearPeopleCountries(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.peopleCountryDataSource.entities.removeAll();
        if (entry.peopleShapes) entry.peopleShapes.forEach(function (shapes) { shapes.forEach(function (shape) { shape.show = false; }); });
    }

    function setConflict(events, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.conflictDataSource, events);
    }

    function clearConflict(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.conflictDataSource.entities.removeAll();
    }

    function setHumanitarian(items, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) drawHazardPins(entry.humanitarianDataSource, items);
    }

    function clearHumanitarian(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.humanitarianDataSource.entities.removeAll();
    }

    // aurora: { rows, columns, edge, north, south }. Each band is base64 of rows x columns bytes,
    // the chance (0-100) of seeing the aurora: north from 90° down to the edge latitude, south
    // from -edge down to -90°, each row from 180°W eastward. Painted as two imagery layers, so they
    // drape over the poles and the date line like any map tile.
    function setAurora(aurora, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || !aurora) return Promise.resolve();
        clearAurora(containerId);
        const bands = [
            { data: aurora.north, rectangle: Cesium.Rectangle.fromDegrees(-180, aurora.edge - 0.5, 180, 90) },
            { data: aurora.south, rectangle: Cesium.Rectangle.fromDegrees(-180, -90, 180, -aurora.edge + 0.5) }
        ];
        const token = entry.auroraToken = (entry.auroraToken || 0) + 1;
        return Promise.all(bands.map(function (band) {
            const url = auroraImage(band.data, aurora.rows, aurora.columns);
            return url ? Cesium.SingleTileImageryProvider.fromUrl(url, { rectangle: band.rectangle }) : null;
        })).then(function (providers) {
            // A newer draw (or a clear) since this one started wins.
            if (entry.auroraToken !== token || entry.viewer.isDestroyed()) return;
            providers.forEach(function (provider) {
                if (!provider) return;
                const layer = entry.viewer.imageryLayers.addImageryProvider(provider);
                layer.alpha = 0.85;
                entry.auroraLayers.push(layer);
            });
            entry.viewer.scene.requestRender();
        });
    }

    function auroraImage(base64, rows, columns) {
        const bytes = Uint8Array.from(atob(base64 || ''), function (c) { return c.charCodeAt(0); });
        if (bytes.length !== rows * columns || !bytes.some(function (b) { return b >= 3; })) return null;
        const canvas = document.createElement('canvas');
        canvas.width = columns;
        canvas.height = rows;
        const context = canvas.getContext('2d');
        const image = context.createImageData(columns, rows);
        for (let i = 0; i < bytes.length; i++) {
            const chance = bytes[i];
            if (chance < 3) continue;
            // Green, turning yellow-white where the chance is high.
            const strong = Math.min(1, chance / 50);
            image.data[i * 4] = Math.round(60 + 195 * strong);
            image.data[i * 4 + 1] = 255;
            image.data[i * 4 + 2] = Math.round(120 + 80 * strong);
            image.data[i * 4 + 3] = Math.min(230, 40 + chance * 6);
        }
        context.putImageData(image, 0, 0);
        return canvas.toDataURL('image/png');
    }

    function clearAurora(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.auroraToken = (entry.auroraToken || 0) + 1;
        entry.auroraLayers.forEach(function (layer) { entry.viewer.imageryLayers.remove(layer, true); });
        entry.auroraLayers = [];
        if (!entry.viewer.isDestroyed()) entry.viewer.scene.requestRender();
    }

    // satellites: [{ id, name, group, lat, lon, altitudeKm, periodMinutes, with: [..], path: [lon, lat, metres, ...],
    //   data: { operator, about, layer, tileMatrixSet, format, time, maxLevel, snapshot, snapshotCaption, crew: [..], link } }].
    // Since 07-11-26 only satellites with public data are sent (a dozen or so), coloured by the kind
    // of data and always named. Drawn at their real height; the ISS carries its next orbit as a line.
    // Holo Wireframe (19-11-26): every satellite is green; the label says what kind it is.
    const satelliteColors = {
        'space station': '#dbe6f5', 'whole-Earth imagery': owAccent(), 'land imagery': owAccent(), 'geostationary weather': owAccent()
    };

    function setSatellites(satellites, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        const entities = entry.satelliteDataSource.entities;
        entities.suspendEvents();
        entities.removeAll();
        (satellites || []).forEach(function (sat) {
            const station = sat.group === 'space station';
            const color = Cesium.Color.fromCssColorString(satelliteColors[sat.group] || '#d9e4ff');
            const dot = entities.add({
                position: Cesium.Cartesian3.fromDegrees(sat.lon, sat.lat, sat.altitudeKm * 1000),
                billboard: Object.assign(macPin('setSatellites', sat), { disableDepthTestDistance: 0 })
            });
            dot._tacticalGlobeSatellite = sat;
            if (station && sat.path && sat.path.length >= 6) {
                entities.add({
                    polyline: {
                        positions: Cesium.Cartesian3.fromDegreesArrayHeights(sat.path), width: 1.5, arcType: Cesium.ArcType.NONE,
                        material: new Cesium.PolylineDashMaterialProperty({ color: color.withAlpha(0.7), dashLength: 12 })
                    }
                });
            }
        });
        entities.resumeEvents();
        entry.viewer.scene.requestRender();
    }

    function clearSatellites(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.satelliteDataSource.entities.removeAll();
        hideSatelliteImagery(entry);
        entry.viewer.scene.requestRender();
    }

    // A satellite's imagery as NASA GIBS map tiles over the globe (07-11-26), one satellite's at a time.
    function showSatelliteImagery(entry, sat) {
        hideSatelliteImagery(entry);
        const data = sat.data;
        const extension = data.format === 'image/png' ? 'png' : 'jpg';
        const provider = new Cesium.WebMapTileServiceImageryProvider({
            url: 'https://gibs.earthdata.nasa.gov/wmts/epsg3857/best/' + data.layer + '/default/' + (data.time || 'default') + '/' +
                data.tileMatrixSet + '/{TileMatrix}/{TileRow}/{TileCol}.' + extension,
            layer: data.layer, style: 'default', format: data.format, tileMatrixSetID: data.tileMatrixSet,
            maximumLevel: data.maxLevel, tilingScheme: new Cesium.WebMercatorTilingScheme(), credit: 'NASA GIBS'
        });
        entry.satelliteImagery = { id: sat.id, layer: entry.viewer.imageryLayers.addImageryProvider(provider) };
        entry.viewer.scene.requestRender();
    }

    // Night lights (13-11-26): one GIBS night (or the Black Marble baseline) just above the base map,
    // so every other layer still draws on top. spec null removes it.
    function setNightLights(containerId, spec) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        if (entry.nightLights) {
            entry.viewer.imageryLayers.remove(entry.nightLights, true);
            entry.nightLights = null;
        }
        if (spec) {
            const provider = new Cesium.WebMapTileServiceImageryProvider({
                url: 'https://gibs.earthdata.nasa.gov/wmts/epsg3857/best/' + spec.layer + '/default/' + spec.time + '/' +
                    spec.tileMatrixSet + '/{TileMatrix}/{TileRow}/{TileCol}.png',
                layer: spec.layer, style: 'default', format: 'image/png', tileMatrixSetID: spec.tileMatrixSet,
                maximumLevel: spec.maxLevel, tilingScheme: new Cesium.WebMercatorTilingScheme(), credit: 'NASA GIBS (VIIRS)'
            });
            entry.nightLights = entry.viewer.imageryLayers.addImageryProvider(provider, 1);
        }
        entry.viewer.scene.requestRender();
    }

    // Satellite scenes (13-11-26): a Sentinel-2 scene ("after") over the globe, and optionally an
    // earlier one ("before") on the left of a split the slider moves (Cesium's splitDirection).
    function sceneLayer(entry, template, credit) {
        const provider = new Cesium.UrlTemplateImageryProvider({ url: template, maximumLevel: 18, credit: credit || 'Sentinel-2 (ESA Copernicus) via Microsoft Planetary Computer' });
        return entry.viewer.imageryLayers.addImageryProvider(provider);
    }

    function setSatelliteScene(containerId, spec) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        (entry.satelliteScenes || []).forEach(function (layer) { entry.viewer.imageryLayers.remove(layer, true); });
        entry.satelliteScenes = [];
        if (spec && spec.after) {
            const after = sceneLayer(entry, spec.after, spec.credit);
            entry.satelliteScenes.push(after);
            if (spec.before) {
                const before = sceneLayer(entry, spec.before, spec.credit);
                before.splitDirection = Cesium.SplitDirection.LEFT;
                after.splitDirection = Cesium.SplitDirection.RIGHT;
                entry.satelliteScenes.push(before);
                entry.viewer.scene.splitPosition = typeof spec.split === 'number' ? spec.split : 0.5;
            }
        }
        entry.viewer.scene.requestRender();
    }

    function clearSatelliteScene(containerId) { setSatelliteScene(containerId, null); }

    // Analyst tools (13-11-26): the measured path and range rings, already worked out by the server
    // as lines of [lat, lon] (AnalystGeometry), drawn as plain polylines.
    function setMeasure(containerId, spec) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        if (!entry.measureSource) {
            entry.measureSource = new Cesium.CustomDataSource('tg-measure');
            entry.viewer.dataSources.add(entry.measureSource);
        }
        const entities = entry.measureSource.entities;
        entities.removeAll();
        ((spec && spec.lines) || []).forEach(function (line, index) {
            if (!line || line.length < 2) return;
            entities.add({ polyline: {
                positions: Cesium.Cartesian3.fromDegreesArray([].concat.apply([], line.map(function (p) { return [p[1], p[0]]; }))),
                width: index === 0 ? 3 : 1.5, clampToGround: false,
                material: index === 0 ? Cesium.Color.fromCssColorString('#e8ff4d') : new Cesium.PolylineDashMaterialProperty({ color: Cesium.Color.fromCssColorString('#66e0c8'), dashLength: 14 })
            } });
        });
        ((spec && spec.points) || []).forEach(function (p) {
            entities.add({ position: Cesium.Cartesian3.fromDegrees(p[1], p[0]), billboard: { image: markerGlyph('dot'), width: 10, height: 10, color: Cesium.Color.fromCssColorString('#e8ff4d'), disableDepthTestDistance: Number.POSITIVE_INFINITY } });
        });
        entry.viewer.scene.requestRender();
    }

    function clearMeasure(containerId) { setMeasure(containerId, null); }

    // Moves the before/after split (0 = all after, 1 = all before).
    function splitSatelliteScene(containerId, position) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.viewer.scene.splitPosition = Math.min(1, Math.max(0, Number(position) || 0));
        entry.viewer.scene.requestRender();
    }

    function hideSatelliteImagery(entry) {
        if (!entry || !entry.satelliteImagery) return;
        entry.viewer.imageryLayers.remove(entry.satelliteImagery.layer, true);
        entry.satelliteImagery = null;
        entry.viewer.scene.requestRender();
    }

    function escapeAttribute(text) {
        return escapeHtml(text).replace(/"/g, '&quot;');
    }

    // "2026-11-06" as 06-11-26; a moment ("2026-11-07T20:10:00Z") as local dd-MM-yy HH:mm.
    function formatImageryTime(time) {
        const day = /^(\d{4})-(\d{2})-(\d{2})$/.exec(time);
        if (day) return day[3] + '-' + day[2] + '-' + day[1].slice(2);
        const at = new Date(time);
        if (isNaN(at.getTime())) return time;
        const pad = function (n) { return String(n).padStart(2, '0'); };
        return pad(at.getDate()) + '-' + pad(at.getMonth() + 1) + '-' + String(at.getFullYear()).slice(2) + ' ' + pad(at.getHours()) + ':' + pad(at.getMinutes());
    }

    // What the satellite is and its public data: a picture of what it sees now, who's aboard (the
    // ISS), and a button that lays its imagery over the globe.
    function openSatellitePanel(sat) {
        closeIncidentPanel();
        const entry = viewers.get('tg-viewport');
        const data = sat.data || null;
        const station = sat.group === 'space station';
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        const facts = [['KIND', sat.group]];
        if (data && data.operator) facts.push(['RUN BY', data.operator]);
        facts.push(['ALTITUDE', Math.round(sat.altitudeKm).toLocaleString('en-US') + ' KM'], ['ONE ORBIT', Math.round(sat.periodMinutes) + ' MIN'], ['NORAD ID', sat.id]);
        if (sat.with && sat.with.length) facts.push(['WITH', sat.with.join(', ')]);
        if (data && data.layer && data.time) facts.push(['IMAGERY FROM', formatImageryTime(data.time)]);
        const showing = !!(entry && entry.satelliteImagery && entry.satelliteImagery.id === sat.id);
        const imageryLabel = function (on) { return on ? 'HIDE ITS IMAGERY' : 'SHOW ITS IMAGERY ON THE GLOBE'; };
        panel.innerHTML =
            '<div class="tg-stream-panel-header"><span>' + escapeHtml(sat.name) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button></div>' +
            '<div class="tg-stream-panel-body">' +
            (data && data.about ? '<div class="tg-sat-about">' + escapeHtml(data.about) + '</div>' : '') +
            '<dl class="tg-incident-facts">' + facts.map(function (f) {
                return '<dt>' + f[0] + '</dt><dd>' + escapeHtml(String(f[1]).toUpperCase()) + '</dd>';
            }).join('') + '</dl>' +
            (data && data.snapshot
                ? '<figure class="tg-sat-snapshot"><img src="' + escapeAttribute(data.snapshot) + '" alt="' + escapeAttribute(data.snapshotCaption || ('What ' + sat.name + ' sees')) +
                  '" loading="lazy"><figcaption>' + escapeHtml(data.snapshotCaption || '') + '</figcaption></figure>'
                : '') +
            (data && data.crew && data.crew.length
                ? '<div class="tg-sat-crew"><span>ABOARD NOW (' + data.crew.length + ')</span> ' + escapeHtml(data.crew.join(', ')) + '</div>'
                : '') +
            (data && data.layer
                ? '<button type="button" class="tg-toggle tg-sat-imagery' + (showing ? ' tg-toggle-on' : '') + '" aria-pressed="' + (showing ? 'true' : 'false') + '">' +
                  imageryLabel(showing) + '</button>'
                : '') +
            '<button type="button" class="tg-toggle tg-sat-lock" data-sat-lock>TRACK ORBIT</button>' +
            (station ? '<div>The dashed line is where it goes over its next orbit.</div>' : '') +
            '<div class="tg-stream-panel-meta">' +
            (data && data.link ? '<a href="' + escapeAttribute(data.link) + '" target="_blank" rel="noopener noreferrer">ABOUT IT</a> · ' : '') +
            '<a href="https://celestrak.org/satcat/table-satcat.php?CATNR=' + encodeURIComponent(sat.id) +
            '" target="_blank" rel="noopener noreferrer">CELESTRAK CATALOG ENTRY</a></div>' +
            '</div>';
        const imagery = panel.querySelector('.tg-sat-imagery');
        if (imagery && entry) {
            imagery.addEventListener('click', function () {
                const on = !!(entry.satelliteImagery && entry.satelliteImagery.id === sat.id);
                if (on) hideSatelliteImagery(entry);
                else showSatelliteImagery(entry, sat);
                imagery.classList.toggle('tg-toggle-on', !on);
                imagery.setAttribute('aria-pressed', on ? 'false' : 'true');
                imagery.textContent = imageryLabel(!on);
            });
        }
        const satLockBtn = panel.querySelector('[data-sat-lock]');
        if (satLockBtn) {
            satLockBtn.addEventListener('click', function () { lockSatellite('tg-viewport', sat.id, sat); });
        }
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
    }

    // The Mac operation each hazard-style layer is drawn as (its disc in macMarker).
    const hazardOperations = {
        'tg-internet': 'setInternetOutages', 'tg-airports': 'setAirportStatus', 'tg-chokepoints': 'setChokepoints',
        'tg-weather-warnings': 'setWeatherWarnings', 'tg-travel': 'setTravelAdvice', 'tg-fires': 'setFireHotspots',
        'tg-conflict': 'setConflict', 'tg-humanitarian': 'setHumanitarian', 'tg-hazards': 'setHazards',
        'tg-surveillance': 'setSurveillance', 'tg-c2': 'setC2Servers', 'tg-infra': 'setInfrastructure', 'tg-case-countries': 'setCaseCountries',
        'tg-people-countries': 'setPeopleCountries'
    };

    function drawHazardPins(dataSource, hazards) {
        const layer = dataSource.name || '';
        const fire = layer === 'tg-fires';
        dataSource.entities.suspendEvents();
        dataSource.entities.removeAll();
        (hazards || []).forEach(function (hazard) {
            const size = (hazardSizes[hazard.severity] || 11) + 5;
            const position = Cesium.Cartesian3.fromDegrees(hazard.lon, hazard.lat);
            if (fire) addThermalHalo(dataSource, position, size);
            // The Mac's disc for the layer, with its callout box beside it when it's one of the three
            // in view (OverwatchCallouts).
            const entity = dataSource.entities.add({
                position: position,
                billboard: Object.assign(macPin(hazardOperations[layer] || 'setHazards', hazard), { disableDepthTestDistance: 0 })
            });
            entity._tacticalGlobeHazard = hazard;
        });
        dataSource.entities.resumeEvents();
    }

    // cells: [{ south, west, north, east, lat, lon, label, kinds: [..], score, severity,
    //           signals: [{ kind, title, url, countryWide }] }]
    const convergenceColors = { major: '#ff453a', moderate: '#ffd60a' };

    function setConvergence(cells, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        const entities = entry.convergenceDataSource.entities;
        entities.suspendEvents();
        entities.removeAll();
        (cells || []).forEach(function (cell) {
            if (cell.blackout) {
                addReportingBlackout(entities, cell);
                return;
            }
            const color = Cesium.Color.fromCssColorString(convergenceColors[cell.severity] || convergenceColors.moderate);
            const square = entities.add({
                rectangle: {
                    coordinates: Cesium.Rectangle.fromDegrees(cell.west, cell.south, cell.east, cell.north),
                    material: color.withAlpha(0.22)
                }
            });
            square._tacticalGlobeConvergence = cell;
            const marker = entities.add({
                position: Cesium.Cartesian3.fromDegrees(cell.lon, cell.lat),
                billboard: Object.assign(macPin('setConvergence', cell), { disableDepthTestDistance: 0 })
            });
            marker._tacticalGlobeConvergence = cell;
        });
        entities.resumeEvents();
    }

    // A reporting blackout: a dashed perimeter with no fill, because the point is what's missing.
    // cell: { blackout: true, south, west, north, east, lat, lon, label, kinds, reason, signals }
    function addReportingBlackout(entities, cell) {
        const color = Cesium.Color.fromCssColorString('#3f8f62');
        const perimeter = entities.add({
            polyline: {
                positions: Cesium.Cartesian3.fromDegreesArray([
                    cell.west, cell.south, cell.east, cell.south, cell.east, cell.north,
                    cell.west, cell.north, cell.west, cell.south
                ]),
                width: 2,
                clampToGround: false,
                material: new Cesium.PolylineDashMaterialProperty({ color: color, dashLength: 12 })
            }
        });
        perimeter._tacticalGlobeConvergence = cell;
        const marker = entities.add({
            position: Cesium.Cartesian3.fromDegrees(cell.lon, cell.lat),
            billboard: Object.assign(macPin('setConvergence', cell), { disableDepthTestDistance: 0 })
        });
        marker._tacticalGlobeConvergence = cell;
    }

    function clearConvergence(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.convergenceDataSource.entities.removeAll();
    }

    function clearHazards(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.hazardDataSource.entities.removeAll();
    }

    // signs: [{ id, name, lat, lon, road, direction, pages: [[line, ...], ...], sourceName,
    // sourceAttributionUrl }] - highway message signs currently showing a message.
    function setMessageSigns(signs, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.signDataSource.entities.suspendEvents();
        entry.signDataSource.entities.removeAll();
        (signs || []).forEach(function (sign) {
            const entity = entry.signDataSource.entities.add({
                position: Cesium.Cartesian3.fromDegrees(Number(sign.lon), Number(sign.lat)),
                billboard: Object.assign(macPin('setMessageSigns', sign), { disableDepthTestDistance: 0 })
            });
            entity._tacticalGlobeSign = sign;
        });
        entry.signDataSource.entities.resumeEvents();
    }

    function clearMessageSigns(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.signDataSource.entities.removeAll();
    }

    const roadRiskLabels = { 'ice-likely': 'ICE LIKELY', 'near-freezing': 'NEAR FREEZING', 'clear': 'NO ICE RISK' };

    // stations: [{ id, name, lat, lon, pavementF, airF, dewpointF, precipitation, observedAt, risk,
    // reason, sourceName, sourceAttributionUrl }] - roadside weather stations colored by ice risk.
    function setRoadWeather(stations, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.roadWeatherDataSource.entities.suspendEvents();
        entry.roadWeatherDataSource.entities.removeAll();
        (stations || []).forEach(function (station) {
            const entity = entry.roadWeatherDataSource.entities.add({
                position: Cesium.Cartesian3.fromDegrees(Number(station.lon), Number(station.lat)),
                billboard: Object.assign(macPin('setRoadWeather', station), { disableDepthTestDistance: 0 })
            });
            entity._tacticalGlobeRoadWeather = station;
        });
        entry.roadWeatherDataSource.entities.resumeEvents();
    }

    function clearRoadWeather(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) entry.roadWeatherDataSource.entities.removeAll();
    }

    function openRoadWeatherPanel(station) {
        closeIncidentPanel();
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        const degrees = function (value) { return value === null || value === undefined ? null : Math.round(value) + '\u00b0F'; };
        const facts = [
            ['ICE RISK', roadRiskLabels[station.risk] || station.risk],
            ['PAVEMENT', degrees(station.pavementF) || 'NOT MEASURED HERE'],
            ['AIR', degrees(station.airF)],
            ['DEW POINT', degrees(station.dewpointF)],
            ['PRECIP', station.precipitation],
            ['AS OF', station.observedAt]
        ].filter(function (f) { return f[1]; });
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>' + escapeHtml(station.name) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body">' +
            '<dl class="tg-incident-facts">' + facts.map(function (f) {
                return '<dt>' + f[0] + '</dt><dd>' + escapeHtml(String(f[1]).toUpperCase()) + '</dd>';
            }).join('') + '</dl>' +
            '<div>' + escapeHtml(station.reason || '') + '</div>' +
            '<div class="tg-stream-panel-meta">SOURCE: <a href="' + escapeHtml(station.sourceAttributionUrl) + '" target="_blank" rel="noopener noreferrer">' + escapeHtml(station.sourceName) + '</a></div>' +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
    }

    // Shows the sign's pages the way the sign itself does - amber, centered, line for line.
    function openSignPanel(sign) {
        closeIncidentPanel();
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        const where = [sign.road, sign.direction].filter(Boolean).join(' ');
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>' + escapeHtml(sign.name) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body">' +
            (sign.pages || []).map(function (page) {
                return '<div class="tg-sign-face">' + (page || []).map(function (line) {
                    return '<div>' + escapeHtml(line) + '</div>';
                }).join('') + '</div>';
            }).join('') +
            (where ? '<div class="tg-incident-type">' + escapeHtml(where.toUpperCase()) + '</div>' : '') +
            '<div class="tg-stream-panel-meta">SOURCE: <a href="' + escapeHtml(sign.sourceAttributionUrl) + '" target="_blank" rel="noopener noreferrer">' + escapeHtml(sign.sourceName) + '</a></div>' +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
    }

    const hazardKindLabels = {
        earthquake: 'EARTHQUAKE', wildfire: 'WILDFIRE', river: 'RIVER FLOODING',
        cyclone: 'TROPICAL CYCLONE', flood: 'FLOOD', volcano: 'VOLCANO', drought: 'DROUGHT', internet: 'INTERNET OUTAGE', airport: 'AIRPORT STATUS',
        landslide: 'LANDSLIDE', dust: 'DUST AND HAZE', ice: 'SEA AND LAKE ICE', travel: 'TRAVEL ADVICE', hotspot: 'FIRE HOTSPOTS',
        conflict: 'CONFLICT (REPORTED)', 'conflict-confirmed': 'CONFLICT (CONFIRMED)', humanitarian: 'HUMANITARIAN',
        c2: 'BOTNET C2 SERVERS', infrastructure: 'INFRASTRUCTURE', 'case-country': 'MY CASE COUNTRIES',
        'people-country': 'PEOPLE INTELLIGENCE'
    };

    // Reuses the incident window (same chrome, same single-instance handling).
    function openHazardPanel(hazard) {
        closeIncidentPanel();
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        const caseCountry = hazard.kind === 'case-country';
        // People intelligence (unit F): a count per country, with People search for that country.
        const peopleCountry = hazard.kind === 'people-country';
        const facts = [['TYPE', hazardKindLabels[hazard.kind] || hazard.kind]];
        if (!caseCountry && !peopleCountry) facts.push(['SEVERITY', hazard.severity]);
        if (hazard.observedAt) facts.push(['AS OF', hazard.observedAt]);
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>' + escapeHtml(hazard.title) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body">' +
            '<dl class="tg-incident-facts">' + facts.map(function (f) {
                return '<dt>' + f[0] + '</dt><dd>' + escapeHtml(String(f[1]).toUpperCase()) + '</dd>';
            }).join('') + '</dl>' +
            '<div class="tg-hazard-detail">' + escapeHtml(hazard.detail || '') + '</div>' +
            (peopleCountry ? '<button type="button" class="tg-incident-report tg-hazard-people-search">SEARCH PEOPLE IN THIS COUNTRY</button>' : '') +
            (caseCountry || peopleCountry ? '' :
                '<button type="button" class="tg-incident-report tg-hazard-world-news">OPEN IN WORLD NEWS</button>' +
                '<div class="tg-stream-panel-meta"><a href="' + escapeHtml(hazard.url) + '" target="_blank" rel="noopener noreferrer">OFFICIAL SOURCE</a></div>') +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        panel.querySelector('.tg-hazard-people-search')?.addEventListener('click', function () {
            window.location.assign(new URL(hazard.url, document.baseURI).toString());
        });
        // 19-11-26: the item's World News briefing: what it is, SentinelGPT's executive summary, the
        // report itself and what the news says about it (WorldNewsOverwatchBrief).
        panel.querySelector('.tg-hazard-world-news')?.addEventListener('click', function () {
            const params = new URLSearchParams({
                kind: hazard.kind || '', label: hazardKindLabels[hazard.kind] || hazard.kind || '', title: hazard.title || '',
                detail: hazard.detail || '', severity: hazard.severity || '', asof: hazard.observedAt || '',
                source: hazard.url || '', q: hazard.newsQuery || ''
            });
            window.location.assign('/admin/world-news/brief?' + params.toString());
        });
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
    }

    function openReportingBlackoutPanel(cell) {
        closeIncidentPanel();
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        const signal = (cell.signals || [])[0] || {};
        const title = escapeHtml(cell.label || signal.title || '');
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>REPORTING BLACKOUT - ' + title + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body">' +
            '<dl class="tg-incident-facts"><dt>KIND</dt><dd>' + escapeHtml(String((cell.kinds || [])[0] || '').toUpperCase()) + '</dd></dl>' +
            '<div>' + escapeHtml(cell.reason || '') + '. Silence can mean the place can\'t report, or that nobody has reported it yet. Worth a look, not proof of anything.</div>' +
            (signal.url ? '<ul class="tg-convergence-items"><li><a href="' + escapeHtml(signal.url) + '" target="_blank" rel="noopener noreferrer">Source</a></li></ul>' : '') +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
    }

    function openConvergencePanel(cell) {
        if (cell && cell.blackout) {
            openReportingBlackoutPanel(cell);
            return;
        }
        closeIncidentPanel();
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        const facts = [['KINDS', (cell.kinds || []).join(', ')], ['SCORE', cell.score + ' / 100']];
        const items = (cell.signals || []).map(function (signal) {
            const text = escapeHtml(String(signal.kind).toUpperCase()) + ' - ' + escapeHtml(signal.title || '') +
                (signal.countryWide ? ' (whole country)' : '');
            return '<li>' + (signal.url
                ? '<a href="' + escapeHtml(signal.url) + '" target="_blank" rel="noopener noreferrer">' + text + '</a>'
                : text) + '</li>';
        }).join('');
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>SIGNALS MEET - ' + escapeHtml(cell.label || '') + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body">' +
            '<dl class="tg-incident-facts">' + facts.map(function (f) {
                return '<dt>' + f[0] + '</dt><dd>' + escapeHtml(String(f[1]).toUpperCase()) + '</dd>';
            }).join('') + '</dl>' +
            '<div>Independent kinds of signal in this 1° square in the last day. Worth a look, not proof that they are linked.</div>' +
            '<ul class="tg-convergence-items">' + items + '</ul>' +
            '</div>';
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
    }

    function startPickPoint(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.pickPointMode = true;
        entry.viewer.container.classList.add('tg-picking-point');
    }

    function cancelPickPoint(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        entry.pickPointMode = false;
        entry.viewer.container.classList.remove('tg-picking-point');
    }

    // Route watch: draws the drive as a line, marks each stop (S = start, numbers, F = finish)
    // and frames it.
    function setRoute(path, containerId, stops) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || !path || path.length < 2) return;
        clearRoute(containerId);
        entry.routeStopEntities = (stops || []).map(function (stop, i, all) {
            const text = i === 0 ? 'S' : i === all.length - 1 ? 'F' : String(i);
            return entry.viewer.entities.add({
                position: Cesium.Cartesian3.fromDegrees(Number(stop.lon), Number(stop.lat)),
                billboard: { image: markerGlyph('dot'), width: 18, height: 18, color: Cesium.Color.fromCssColorString(owAccent()),
                    disableDepthTestDistance: 0 },
                label: { text: text, font: 'bold 11px monospace', fillColor: Cesium.Color.BLACK, disableDepthTestDistance: 0 }
            });
        });
        const flat = [];
        path.forEach(function (p) { flat.push(Number(p[0]), Number(p[1])); });
        entry.routeEntity = entry.viewer.entities.add({
            polyline: {
                positions: Cesium.Cartesian3.fromDegreesArray(flat),
                width: 4,
                material: Cesium.Color.fromCssColorString(owAccent()).withAlpha(0.85),
                clampToGround: true
            }
        });
        let west = 180, east = -180, south = 90, north = -90;
        path.forEach(function (p) {
            west = Math.min(west, p[0]); east = Math.max(east, p[0]);
            south = Math.min(south, p[1]); north = Math.max(north, p[1]);
        });
        const padLon = Math.max(0.1, (east - west) * 0.15);
        const padLat = Math.max(0.1, (north - south) * 0.15);
        entry.viewer.camera.flyTo({ destination: Cesium.Rectangle.fromDegrees(west - padLon, south - padLat, east + padLon, north + padLat) });
    }

    // highlights: [{ kind: 'SunGlare'|'Dark', path: [[lon, lat], ...] }] - stretches of the
    // current route drawn over its line (glare amber, dark violet); replaced on every call.
    function setRouteHighlights(containerId, highlights) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        clearRouteHighlights(entry);
        entry.routeHighlightEntities = (highlights || [])
            .filter(function (h) { return h && Array.isArray(h.path) && h.path.length >= 2; })
            .map(function (h) {
                const flat = [];
                h.path.forEach(function (p) { flat.push(Number(p[0]), Number(p[1])); });
                return entry.viewer.entities.add({
                    polyline: {
                        positions: Cesium.Cartesian3.fromDegreesArray(flat),
                        width: 8,
                        material: Cesium.Color.fromCssColorString(h.kind === 'Dark' ? '#66e0c8' : '#ffd60a').withAlpha(0.9),
                        clampToGround: true
                    }
                });
            });
    }

    // points: [{ lat, lon, level: 'bad'|'caution'|'ok'|'unknown' }] - "ask the cameras" results
    // as colored dots along the route; replaced on every call.
    const conditionColors = { bad: '#ff453a', caution: '#ffd60a', ok: '#59f07a', unknown: '#5f9a68' };
    function setRouteConditions(containerId, points) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        (entry.routeConditionEntities || []).forEach(function (e) { entry.viewer.entities.remove(e); });
        entry.routeConditionEntities = (points || []).map(function (point) {
            return entry.viewer.entities.add({
                position: Cesium.Cartesian3.fromDegrees(Number(point.lon), Number(point.lat)),
                billboard: { image: markerGlyph(point.level === 'bad' || point.level === 'caution' ? 'wedge' : 'dot'), width: 16, height: 16,
                    color: Cesium.Color.fromCssColorString(conditionColors[point.level] || '#5f9a68'), disableDepthTestDistance: 0 }
            });
        });
    }

    function clearRouteHighlights(entry) {
        (entry.routeHighlightEntities || []).forEach(function (e) { entry.viewer.entities.remove(e); });
        entry.routeHighlightEntities = [];
    }

    function clearRoute(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        clearRouteHighlights(entry);
        setRouteConditions(containerId, []);
        if (entry.routeEntity) entry.viewer.entities.remove(entry.routeEntity);
        (entry.routeStopEntities || []).forEach(function (e) { entry.viewer.entities.remove(e); });
        entry.routeEntity = null;
        entry.routeStopEntities = [];
    }

    // Time-lapse player for a favorited camera's saved frames. Single window, reusing the
    // incident window's modal handling so it closes the same way.
    function openTimelapse(name, frames) {
        closeIncidentPanel();
        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-timelapse-panel';
        const list = frames || [];
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>TIME-LAPSE // ' + escapeHtml(name) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body"></div>';
        const body = panel.querySelector('.tg-stream-panel-body');
        let timer = null;
        if (list.length === 0) {
            body.innerHTML = '<div class="tg-stream-panel-meta">No frames yet. Favorited cameras are captured every 10 minutes ' +
                '(only when the picture changes), so check back shortly.</div>';
        } else {
            body.innerHTML =
                '<img alt="' + escapeHtml(name) + '">' +
                '<div class="tg-timelapse-controls">' +
                '<button type="button" class="tg-timelapse-play" aria-label="Play">PLAY</button>' +
                '<input type="range" min="0" max="' + (list.length - 1) + '" value="' + (list.length - 1) + '" aria-label="Frame">' +
                '<span class="tg-timelapse-label" role="status"></span>' +
                '</div>';
            const img = body.querySelector('img');
            const range = body.querySelector('input');
            const label = body.querySelector('.tg-timelapse-label');
            const play = body.querySelector('.tg-timelapse-play');
            const show = function (i) {
                img.src = list[i].url;
                range.value = String(i);
                label.textContent = list[i].label + ' (' + (i + 1) + '/' + list.length + ')';
            };
            const stop = function () { if (timer) { clearInterval(timer); timer = null; } play.textContent = 'PLAY'; };
            range.addEventListener('input', function () { stop(); show(Number(range.value)); });
            play.addEventListener('click', function () {
                if (timer) { stop(); return; }
                play.textContent = 'PAUSE';
                let i = Number(range.value) >= list.length - 1 ? 0 : Number(range.value);
                show(i);
                timer = setInterval(function () {
                    i += 1;
                    if (i >= list.length) { stop(); return; }
                    show(i);
                }, 400);
            });
            list.forEach(function (f) { const pre = new Image(); pre.src = f.url; });
            show(list.length - 1);
        }
        const close = function () { if (timer) clearInterval(timer); closeIncidentPanel(); };
        panel.querySelector('.tg-stream-panel-close').addEventListener('click', close);
        if (!openAsModal(panel, close)) return;
        incidentPanel = panel;
    }

    // Coverage index as a map layer: one labeled marker per known coverage region, green when
    // its source has returned data this session, grey otherwise.
    function setCoverageMarkers(regions, containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        clearCoverageMarkers(containerId);
        entry.coverageEntities = (regions || []).map(function (region) {
            return entry.viewer.entities.add({
                position: Cesium.Cartesian3.fromDegrees(Number(region.lon), Number(region.lat)),
                billboard: macPin('setCoverageMarkers', region)
            });
        });
    }

    function clearCoverageMarkers(containerId) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry || !entry.coverageEntities) return;
        entry.coverageEntities.forEach(function (e) { entry.viewer.entities.remove(e); });
        entry.coverageEntities = [];
    }

    // Wraps a panel in a full-shell backdrop overlay and centers it as a modal - shared by
    // openStreamPanel/openIncidentPanel (single-item views only; the watch wall keeps its own
    // floating/draggable presentation, see its own comment). Clicking the backdrop itself (not
    // anything inside the panel) invokes onDismiss, matching standard modal-dismiss behavior.
    // Returns the backdrop, or null if the shell isn't in the DOM (shouldn't normally happen once
    // a viewer exists, mirrors every other "shell not found" guard in this file).
    //
    // event.detail >= 2 guard: a real, reported bug - the modal is centered on the shell, not at
    // wherever the user actually clicked to open it (a camera/incident pin is almost never
    // exactly at the shell's center), so the backdrop covers the pin's own screen position the
    // instant the modal appears. Double-clicking a pin (a natural, common gesture - not a
    // deliberate "dismiss" click) therefore opened the modal on the first click and immediately
    // dismissed it on the second, since that second click's mousedown landed on the backdrop, not
    // the panel - from the user's perspective, "double-clicking a node does nothing." event.detail
    // is the DOM's own multi-click counter (2 for the second click of a double-click, within the
    // browser's own double-click timing/distance thresholds); only dismissing on detail === 1
    // means a double/triple-click on the pin still opens and keeps the modal open, while a
    // single deliberate click elsewhere on the backdrop still closes it normally.
    function openAsModal(panel, onDismiss) {
        const viewport = document.getElementById('tg-viewport');
        const shell = viewport && viewport.closest('.tg-shell');
        if (!shell) return null;

        const backdrop = document.createElement('div');
        backdrop.className = 'tg-modal-backdrop';
        backdrop.appendChild(panel);
        backdrop.addEventListener('mousedown', function (event) {
            if (event.target === backdrop && event.detail <= 1) onDismiss();
        });
        shell.appendChild(backdrop);
        panel._tgBackdrop = backdrop;

        // The panel is position:absolute (needed for makeDraggableAndResizable's own left/top
        // math) rather than flex-centered by the backdrop, so it starts wherever an
        // absolutely-positioned element with no left/top naturally lands (the backdrop's
        // top-left corner) unless centered explicitly here, once, using its real rendered size.
        const backdropRect = backdrop.getBoundingClientRect();
        const panelRect = panel.getBoundingClientRect();
        panel.style.left = Math.max(0, (backdropRect.width - panelRect.width) / 2) + 'px';
        panel.style.top = Math.max(0, (backdropRect.height - panelRect.height) / 2) + 'px';

        const header = panel.querySelector('.tg-stream-panel-header');
        if (header) {
            makeDraggableAndResizable(panel, header);
            addStatusLine(panel, header);
        }

        return backdrop;
    }

    // Night Ops status line (phase 1, 20-11-26): under every panel's title, what it is, the time it
    // opened and its state, e.g. "CAMERA ▸ 14:05 · LIVE". The kind is the panel's data-ow-kind when a
    // builder sets one, else the title's first word.
    function addStatusLine(panel, header) {
        if (panel.querySelector('.tg-status-line')) return;
        const title = (header.textContent || '').trim();
        const kind = (panel.dataset.owKind || title.split(/[\s·:]+/)[0] || 'PANEL').toUpperCase().slice(0, 24);
        const now = new Date();
        const time = String(now.getHours()).padStart(2, '0') + ':' + String(now.getMinutes()).padStart(2, '0');
        const line = document.createElement('div');
        line.className = 'tg-status-line';
        line.setAttribute('aria-hidden', 'true');
        line.textContent = kind + ' ▸ ' + time + ' · ' + (panel.dataset.owState || 'LIVE');
        header.insertAdjacentElement('afterend', line);
    }

    function openIncidentPanel(incident) {
        closeIncidentPanel();

        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel tg-incident-panel';
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>' + escapeHtml(incident.roadwayName) + '</span>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-stream-panel-body">' +
            '<div class="tg-incident-type">' + escapeHtml(formatIncidentType(incident.eventType)) + '</div>' +
            incidentFactsHtml(incident) +
            '<div>' + escapeHtml(incident.description) + '</div>' +
            '<div class="tg-stream-panel-meta">SOURCE: ' + escapeHtml(incident.sourceName) + '</div>' +
            (incident.id && incident.sourceName
                ? '<a class="tg-incident-report" target="_blank" rel="noopener" href="' + escapeHtml(incidentReportUrl(incident)) + '">REPORT (PDF)</a>'
                : '') +
            '</div>';

        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
        if (!openAsModal(panel, closeIncidentPanel)) return;
        incidentPanel = panel;
    }

    function incidentReportUrl(incident) {
        return '/admin/api/overwatch/incident-report?source=' + encodeURIComponent(incident.sourceName) +
            '&id=' + encodeURIComponent(incident.id) + '&lat=' + encodeURIComponent(incident.lat) + '&lon=' + encodeURIComponent(incident.lon);
    }

    function closeIncidentPanel() {
        clearTargetBrackets();
        if (incidentPanel && incidentPanel._tgBackdrop && incidentPanel._tgBackdrop.parentNode) {
            incidentPanel._tgBackdrop.parentNode.removeChild(incidentPanel._tgBackdrop);
        }
        incidentPanel = null;
        clearNewsOverlay();
    }

    // Normalized fields from IncidentNormalizer - only the ones the source actually supplied.
    function incidentFactsHtml(incident) {
        const facts = [];
        if (incident.categoryLabel) facts.push(['TYPE', incident.categoryLabel]);
        if (incident.severityLevel && incident.severityLevel !== 'unknown') facts.push(['SEVERITY', incident.severityLevel]);
        if (incident.lanes) facts.push(['LANES', incident.lanes]);
        if (incident.endsAt) facts.push(['EXPECTED END', incident.endsAt]);
        if (facts.length === 0) return '';
        return '<dl class="tg-incident-facts">' + facts.map(function (f) {
            return '<dt>' + f[0] + '</dt><dd>' + escapeHtml(String(f[1]).toUpperCase()) + '</dd>';
        }).join('') + '</dl>';
    }

    function formatIncidentType(eventType) {
        switch (eventType) {
            case 'accidentsAndIncidents': return 'ACCIDENT / INCIDENT';
            case 'closures': return 'CLOSURE';
            case 'roadwork': return 'ROADWORK';
            case 'specialEvents': return 'SPECIAL EVENT';
            default: return (eventType || 'UNKNOWN').toUpperCase();
        }
    }

    // snapshot: { currentTemperatureFahrenheit, currentConditions, forecastTemperatureFahrenheit,
    // shortForecast, detailedForecast, windSpeed, windDirection, chanceOfPrecipitationPercent } or
    // null (e.g. the view center is over open ocean/outside NWS coverage). A fixed HUD panel, not
    // a draggable one like the stream/incident panels - there's only ever one, it always reflects
    // "wherever the view currently is," and it updates automatically on every settle rather than
    // being opened/closed per click.
    function setWeatherSnapshot(containerIdOrSnapshot, maybeSnapshot) {
        let containerId = 'tg-viewport';
        let snapshot = containerIdOrSnapshot;
        if (typeof containerIdOrSnapshot === 'string') {
            containerId = containerIdOrSnapshot;
            snapshot = maybeSnapshot;
        }

        const shell = document.getElementById(containerId);
        const shellEl = shell && shell.closest('.tg-shell');
        if (!shellEl) return;

        if (!snapshot) {
            if (weatherPanel) weatherPanel.style.display = 'none';
            return;
        }

        if (!weatherPanel) {
            weatherPanel = document.createElement('div');
            weatherPanel.className = 'tg-weather-panel';
            shellEl.appendChild(weatherPanel);
        }

        const currentTemp = snapshot.currentTemperatureFahrenheit;
        const tempLine = currentTemp !== null && currentTemp !== undefined
            ? Math.round(currentTemp) + '°F' + (snapshot.currentConditions ? ' — ' + escapeHtml(snapshot.currentConditions) : '')
            : Math.round(snapshot.forecastTemperatureFahrenheit) + '°F (forecast)';
        const precip = snapshot.chanceOfPrecipitationPercent !== null && snapshot.chanceOfPrecipitationPercent !== undefined
            ? snapshot.chanceOfPrecipitationPercent + '% precip'
            : null;
        const windLine = [snapshot.windDirection, snapshot.windSpeed].filter(Boolean).join(' ');

        weatherPanel.innerHTML =
            '<div class="tg-weather-temp">' + tempLine + '</div>' +
            '<div class="tg-weather-meta">' + escapeHtml(snapshot.shortForecast || '') + '</div>' +
            '<div class="tg-weather-meta">' + [windLine, precip].filter(Boolean).map(escapeHtml).join(' · ') + '</div>';
        weatherPanel.style.display = 'block';
        const radarEntry = viewers.get(containerId);
        if (radarEntry) updateRadarForecastLine(radarEntry);
    }

    // Shared by the camera-stream and incident-detail panels - drag via the header, resize via a
    // handle in the bottom-right corner. Move/resize listeners are added to the document only
    // for the duration of an active drag/resize gesture and removed on mouseup, rather than
    // staying attached for the panel's whole lifetime - this is what stops them from piling up
    // across repeated open/close cycles (a panel is destroyed and recreated on every click).
    function makeDraggableAndResizable(panel, dragHandle) {
        let dragOffsetX = 0;
        let dragOffsetY = 0;

        function onDragMove(event) {
            const shellRect = panel.parentElement.getBoundingClientRect();
            panel.style.left = (event.clientX - shellRect.left - dragOffsetX) + 'px';
            panel.style.top = (event.clientY - shellRect.top - dragOffsetY) + 'px';
            panel.style.right = 'auto';
        }
        function onDragEnd() {
            document.removeEventListener('mousemove', onDragMove);
            document.removeEventListener('mouseup', onDragEnd);
        }
        dragHandle.addEventListener('mousedown', function (event) {
            const rect = panel.getBoundingClientRect();
            const shellRect = panel.parentElement.getBoundingClientRect();
            // Pin the panel's current on-screen position as explicit left/top before dragging -
            // it starts out positioned via CSS (top/right), which a drag needs to override.
            panel.style.left = (rect.left - shellRect.left) + 'px';
            panel.style.top = (rect.top - shellRect.top) + 'px';
            panel.style.right = 'auto';
            dragOffsetX = event.clientX - rect.left;
            dragOffsetY = event.clientY - rect.top;
            document.addEventListener('mousemove', onDragMove);
            document.addEventListener('mouseup', onDragEnd);
            event.preventDefault();
        });

        const resizeHandle = document.createElement('div');
        resizeHandle.className = 'tg-panel-resize-handle';
        panel.appendChild(resizeHandle);

        let resizeStartX = 0;
        let resizeStartY = 0;
        let startWidth = 0;
        let startHeight = 0;
        function onResizeMove(event) {
            panel.style.width = Math.max(240, startWidth + (event.clientX - resizeStartX)) + 'px';
            panel.style.height = Math.max(160, startHeight + (event.clientY - resizeStartY)) + 'px';
        }
        function onResizeEnd() {
            document.removeEventListener('mousemove', onResizeMove);
            document.removeEventListener('mouseup', onResizeEnd);
        }
        resizeHandle.addEventListener('mousedown', function (event) {
            resizeStartX = event.clientX;
            resizeStartY = event.clientY;
            startWidth = panel.offsetWidth;
            startHeight = panel.offsetHeight;
            document.addEventListener('mousemove', onResizeMove);
            document.addEventListener('mouseup', onResizeEnd);
            event.preventDefault();
            event.stopPropagation();
        });
    }

    // dotNetRef is optional - openCamera()/the coverage/favorites panels can open a camera
    // outside the normal pick flow. When present, it wires the header's favorite-star button to
    // ToggleCameraFavoriteAsync; without it (shouldn't normally happen once a viewer exists) the
    // star is just disabled rather than throwing.
    function openStreamPanel(camera, dotNetRef) {
        closeStreamPanel();

        const panel = document.createElement('div');
        panel.className = 'tg-stream-panel';
        panel._tgCamera = camera;
        panel.innerHTML =
            '<div class="tg-stream-panel-header">' +
            '<span>' + escapeHtml(camera.name) + '</span>' +
            '<span class="tg-stream-panel-header-actions">' +
            '<button type="button" class="tg-stream-panel-favorite" aria-label="Toggle favorite" aria-pressed="' + (camera.isFavorite ? 'true' : 'false') + '">' + (camera.isFavorite ? '★' : '☆') + '</button>' +
            '<button type="button" class="tg-stream-panel-analyze" aria-label="Analyze snapshot">ANALYZE</button>' +
            '<button type="button" class="tg-stream-panel-report" aria-label="Save a report of this camera to Sentinel">SAVE REPORT</button>' +
            '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button>' +
            '</span>' +
            '</div>' +
            (camera.modeLabel ? '<div class="tg-stream-panel-availability">' + escapeHtml((camera.modeLabel + ' · ' + camera.stateLabel +
                ' · ' + (camera.sourceName || '')).toUpperCase()) + '</div>' : '') +
            '<div class="tg-stream-panel-body"></div>';
        addLineOfSightAction(panel, camera);

        const favoriteButton = panel.querySelector('.tg-stream-panel-favorite');
        if (dotNetRef) {
            favoriteButton.addEventListener('click', function () {
                dotNetRef.invokeMethodAsync('ToggleCameraFavoriteAsync',
                    camera.id, camera.name, camera.lat, camera.lon, camera.streamUrl, camera.streamKind,
                    camera.sourceName, camera.sourceAttributionUrl
                ).then(function (isFavorite) {
                    camera.isFavorite = isFavorite;
                    favoriteButton.textContent = isFavorite ? '★' : '☆';
                    favoriteButton.setAttribute('aria-pressed', isFavorite ? 'true' : 'false');
                });
            });
        } else {
            favoriteButton.disabled = true;
        }

        const analyzeButton = panel.querySelector('.tg-stream-panel-analyze');
        if (dotNetRef) {
            analyzeButton.addEventListener('click', function () {
                analyzeButton.disabled = true;
                analyzeButton.textContent = 'ANALYZING...';
                dotNetRef.invokeMethodAsync('AnalyzeCameraAsync',
                    camera.id, camera.name, camera.lat, camera.lon, camera.streamUrl, camera.streamKind,
                    camera.sourceName, camera.sourceAttributionUrl
                ).then(function (resultText) {
                    // A slow response can arrive after this exact panel was closed or replaced -
                    // streamPanel is reassigned to null/a different panel by closeStreamPanel/a
                    // later openStreamPanel call, so this identity check is enough to detect
                    // that and silently no-op rather than writing into a detached node.
                    if (streamPanel !== panel || !panel.isConnected) return;
                    analyzeButton.disabled = false;
                    analyzeButton.textContent = 'ANALYZE';
                    panel._tgLastAnalysis = resultText;
                    renderAnalysisResult(panel.querySelector('.tg-stream-panel-body'), resultText);
                }).catch(function () {
                    if (streamPanel !== panel || !panel.isConnected) return;
                    analyzeButton.disabled = false;
                    analyzeButton.textContent = 'ANALYZE';
                    renderAnalysisResult(panel.querySelector('.tg-stream-panel-body'), 'Analysis failed.');
                });
            });
        } else {
            analyzeButton.disabled = true;
        }

        const reportButton = panel.querySelector('.tg-stream-panel-report');
        if (dotNetRef) {
            reportButton.addEventListener('click', function () {
                reportButton.disabled = true;
                reportButton.textContent = 'SAVING...';
                dotNetRef.invokeMethodAsync('SaveCameraReportAsync',
                    camera.id, camera.name, camera.lat, camera.lon, camera.streamUrl, camera.streamKind,
                    camera.sourceName, camera.sourceAttributionUrl, panel._tgLastAnalysis || null
                ).then(function (result) {
                    if (streamPanel !== panel || !panel.isConnected) return;
                    reportButton.disabled = false;
                    reportButton.textContent = 'SAVE REPORT';
                    renderReportResult(panel.querySelector('.tg-stream-panel-body'), result);
                }).catch(function () {
                    if (streamPanel !== panel || !panel.isConnected) return;
                    reportButton.disabled = false;
                    reportButton.textContent = 'SAVE REPORT';
                    renderReportResult(panel.querySelector('.tg-stream-panel-body'), { saved: false, message: 'Saving the report failed.' });
                });
            });
        } else {
            reportButton.disabled = true;
        }

        panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeStreamPanel);
        if (!openAsModal(panel, closeStreamPanel)) return;
        streamPanel = panel;

        const body = panel.querySelector('.tg-stream-panel-body');
        panel._tgStreamDispose = renderStream(body, camera);

        // Camera health (frozen/stale/offline) is judged server-side - the page can't read a
        // cross-origin image's pixels. Checked on open, then every 5 minutes while it stays open.
        if (dotNetRef && camera.streamKind !== 'Hls') {
            const checkHealth = function () {
                dotNetRef.invokeMethodAsync('GetCameraHealthAsync',
                    camera.id, camera.name, camera.lat, camera.lon, camera.streamUrl, camera.streamKind,
                    camera.sourceName, camera.sourceAttributionUrl
                ).then(function (health) {
                    if (streamPanel !== panel || !panel.isConnected) return;
                    renderHealthBadge(panel.querySelector('.tg-stream-panel-body'), health);
                }).catch(function () { /* health is advisory; a failed check just shows nothing */ });
            };
            checkHealth();
            const healthTimer = setInterval(checkHealth, 300000);
            const disposeStream = panel._tgStreamDispose;
            panel._tgStreamDispose = function () {
                clearInterval(healthTimer);
                if (disposeStream) disposeStream();
            };
        }
    }

    const healthLabels = { Live: 'LIVE', Frozen: 'FROZEN', Stale: 'STALE', Offline: 'OFFLINE', Unknown: 'CHECKING' };

    function renderHealthBadge(body, health) {
        if (!body || !health) return;
        let badge = body.querySelector('.tg-stream-panel-health');
        if (!badge) {
            badge = document.createElement('div');
            badge.className = 'tg-stream-panel-health';
            badge.setAttribute('role', 'status');
            body.appendChild(badge);
        }
        const status = health.status || 'Unknown';
        badge.dataset.status = status.toLowerCase();
        badge.textContent = (healthLabels[status] || status.toUpperCase()) + ' \u2014 ' + (health.detail || '');
    }

    // Returns a dispose() handle instead of writing to a shared module-level timer/video
    // reference - the watch wall (multiple simultaneous renderStream calls) needs each stream's
    // refresh interval/HLS attachment to be torn down independently, not as one shared global.
    // Every dispose() is idempotent (safe to call more than once) since a watch-wall tile can be
    // closed individually before the whole wall is closed.
    function renderStream(body, camera) {
        let disposed = false;

        if (camera.streamKind === 'Hls') {
            const video = document.createElement('video');
            video.controls = true;
            video.muted = true;
            video.autoplay = true;
            body.appendChild(video);
            if (window.civicWatchVideo) {
                window.civicWatchVideo.attach(video, camera.streamUrl);
            } else if (window.Hls && window.Hls.isSupported()) {
                const hls = new window.Hls();
                hls.loadSource(camera.streamUrl);
                hls.attachMedia(video);
            } else {
                video.src = camera.streamUrl;
            }
            appendStreamMeta(body, camera);
            return function dispose() {
                if (disposed) return;
                disposed = true;
                if (window.civicWatchVideo) window.civicWatchVideo.detach(video);
            };
        }

        const img = document.createElement('img');
        img.alt = camera.name;
        body.appendChild(img);
        let refreshTimer = null;
        const refresh = function () {
            img.src = camera.streamUrl + (camera.streamUrl.indexOf('?') >= 0 ? '&' : '?') + '_t=' + Date.now();
        };
        img.addEventListener('error', function () {
            body.innerHTML = '<div class="tg-stream-panel-error">FEED UNAVAILABLE</div>';
            if (refreshTimer) clearInterval(refreshTimer);
        }, { once: true });
        refresh();
        refreshTimer = setInterval(refresh, 10000);
        appendStreamMeta(body, camera);
        return function dispose() {
            if (disposed) return;
            disposed = true;
            if (refreshTimer) clearInterval(refreshTimer);
        };
    }

    function appendStreamMeta(body, camera) {
        const meta = document.createElement('div');
        meta.className = 'tg-stream-panel-meta';
        meta.textContent = 'SOURCE: ' + camera.sourceName;
        body.appendChild(meta);
    }

    function renderReportResult(body, result) {
        if (!body || !result) return;
        let div = body.querySelector('.tg-stream-panel-report-result');
        if (!div) {
            div = document.createElement('div');
            div.className = 'tg-stream-panel-analysis tg-stream-panel-report-result';
            div.setAttribute('role', 'status');
            body.appendChild(div);
        }
        div.textContent = result.message || '';
        if (result.saved && result.url) {
            const link = document.createElement('a');
            link.href = result.url;
            link.target = '_blank';
            link.rel = 'noopener';
            link.textContent = ' OPEN IN SENTINEL';
            div.appendChild(link);
        }
    }

    // Replaces-in-place on repeat ANALYZE clicks rather than stacking a new div each time.
    function renderAnalysisResult(body, text) {
        let resultDiv = body.querySelector('.tg-stream-panel-analysis');
        if (!resultDiv) {
            resultDiv = document.createElement('div');
            resultDiv.className = 'tg-stream-panel-analysis';
            body.appendChild(resultDiv);
        }
        resultDiv.textContent = text;
    }

    function closeStreamPanel() {
        clearTargetBrackets();
        if (streamPanel) {
            if (streamPanel._tgStreamDispose) streamPanel._tgStreamDispose();
            if (streamPanel._tgBackdrop && streamPanel._tgBackdrop.parentNode) {
                streamPanel._tgBackdrop.parentNode.removeChild(streamPanel._tgBackdrop);
            }
        }
        streamPanel = null;
    }

    // Watch wall: view several selected cameras' streams at once instead of one at a time.
    // Reuses renderStream/makeDraggableAndResizable as-is - neither has any single-panel-specific
    // coupling. openWatchWall(containerId) opens whatever is currently selected (see
    // setSelectModeEnabled/toggleCameraSelection); openWatchWallWithCameras is the lower-level
    // entry point, also reused by shareable view links to reopen a shared multi-camera view.
    function openWatchWall(containerId) {
        const entry = entryFor(containerId);
        if (!entry) return;
        openWatchWallWithCameras(containerId, Array.from(entry.selectedCameras.values()));
    }

    function openWatchWallWithCameras(containerId, cameras) {
        closeStreamPanel();
        closeWatchWall(containerId);
        if (!cameras || cameras.length === 0) return;

        const shell = document.getElementById('tg-viewport') && document.getElementById('tg-viewport').closest('.tg-shell');
        if (!shell) return;

        const panel = document.createElement('div');
        panel.className = 'tg-watch-wall-panel';
        panel._tgCameras = cameras.slice();
        panel.innerHTML =
            '<div class="tg-watch-wall-header">' +
            '<span>WATCH WALL (' + cameras.length + ')</span>' +
            '<button type="button" class="tg-watch-wall-close" aria-label="Close">X</button>' +
            '</div>' +
            '<div class="tg-watch-wall-grid"></div>';

        const grid = panel.querySelector('.tg-watch-wall-grid');
        const columns = Math.max(1, Math.ceil(Math.sqrt(cameras.length)));
        grid.style.gridTemplateColumns = 'repeat(' + columns + ', 1fr)';

        cameras.forEach(function (camera) {
            const tile = document.createElement('div');
            tile.className = 'tg-watch-wall-tile';
            tile.innerHTML =
                '<div class="tg-watch-wall-tile-header">' +
                '<span>' + escapeHtml(camera.name) + '</span>' +
                '<button type="button" class="tg-watch-wall-tile-close" aria-label="Close">X</button>' +
                '</div>' +
                '<div class="tg-watch-wall-tile-body"></div>';
            const body = tile.querySelector('.tg-watch-wall-tile-body');
            const dispose = renderStream(body, camera);
            tile.querySelector('.tg-watch-wall-tile-close').addEventListener('click', function () {
                dispose();
                tile.remove();
                panel._tgCameras = panel._tgCameras.filter(function (c) { return c.id !== camera.id; });
            });
            grid.appendChild(tile);
        });

        panel.querySelector('.tg-watch-wall-close').addEventListener('click', function () { closeWatchWall(containerId); });
        shell.appendChild(panel);
        watchWallPanel = panel;
        makeDraggableAndResizable(panel, panel.querySelector('.tg-watch-wall-header'));

        const entry = viewers.get(containerId || 'tg-viewport');
        if (entry) {
            entry.selectedCameras.clear();
            updateSelectionIndicator(entry);
        }
    }

    function closeWatchWall() {
        if (watchWallPanel) {
            watchWallPanel.querySelectorAll('.tg-watch-wall-tile-close').forEach(function (button) { button.click(); });
            if (watchWallPanel.parentNode) watchWallPanel.parentNode.removeChild(watchWallPanel);
        }
        watchWallPanel = null;
    }

    // Select mode: while enabled, clicking a camera pin adds/removes it from the current
    // selection (and restyles the pin) instead of opening its stream panel directly - see the
    // click handler in init(). A floating indicator shows the running count and opens the wall.
    function setSelectModeEnabled(containerIdOrEnabled, maybeEnabled) {
        let containerId = 'tg-viewport';
        let enabled = containerIdOrEnabled;
        if (typeof containerIdOrEnabled === 'string') {
            containerId = containerIdOrEnabled;
            enabled = maybeEnabled;
        }
        const entry = viewers.get(containerId);
        if (!entry) return;
        entry.selectMode = !!enabled;
        if (!entry.selectMode) {
            entry.selectedCameras.forEach(function (camera, id) { restyleSelectedPin(entry, id, false); });
            entry.selectedCameras.clear();
            updateSelectionIndicator(entry);
        }
    }

    function toggleCameraSelection(entry, camera) {
        if (entry.selectedCameras.has(camera.id)) {
            entry.selectedCameras.delete(camera.id);
            restyleSelectedPin(entry, camera.id, false);
        } else {
            entry.selectedCameras.set(camera.id, camera);
            restyleSelectedPin(entry, camera.id, true);
        }
        updateSelectionIndicator(entry);
    }

    function restyleSelectedPin(entry, cameraId, selected) {
        const entity = entry.cameraEntities.get(cameraId);
        if (!entity || !entity.billboard) return;
        // Swapping the underlying image (rather than an outlineColor/outlineWidth property,
        // which billboards don't have) keeps this fully independent of billboard.color, which
        // stays reserved for alert-severity tinting (see applyAlertHighlight) - a pin can be
        // selected and alert-highlighted at the same time without either clobbering the other,
        // exactly as before.
        entity.billboard.image = cameraPinImage(entity._tacticalGlobeCamera, selected, entity._tacticalGlobeAlertSeverity);
    }

    function updateSelectionIndicator(entry) {
        const shell = document.getElementById('tg-viewport') && document.getElementById('tg-viewport').closest('.tg-shell');
        if (!shell) return;
        const count = entry.selectedCameras.size;
        let indicator = shell.querySelector('.tg-selection-indicator');
        if (count === 0) {
            if (indicator && indicator.parentNode) indicator.parentNode.removeChild(indicator);
            return;
        }
        if (!indicator) {
            indicator = document.createElement('button');
            indicator.type = 'button';
            indicator.className = 'tg-selection-indicator';
            indicator.addEventListener('click', function () { openWatchWall(entry.containerId); });
            shell.appendChild(indicator);
        }
        indicator.textContent = 'SELECTED: ' + count + ' - OPEN WATCH WALL';
    }

    // Opens a camera directly, bypassing the pick-a-rendered-pin flow - needed for a favorited
    // camera or a shared-link camera that may be well outside the globe's current bbox-queried
    // pin set, so no clickable entity for it necessarily exists.
    function openCamera(containerIdOrCamera, maybeCamera) {
        let containerId = 'tg-viewport';
        let camera = containerIdOrCamera;
        if (typeof containerIdOrCamera === 'string') {
            containerId = containerIdOrCamera;
            camera = maybeCamera;
        }
        const entry = viewers.get(containerId);
        openStreamPanel(camera, entry && entry.dotNetRef);
    }

    function escapeHtml(text) {
        const div = document.createElement('div');
        div.textContent = text || '';
        return div.innerHTML;
    }

    // Resolves true once the globe has drawn the tiles in view, so Overwatch's boot screen lifts
    // then instead of after a fixed wait (30-10-26); false if that took longer than maxMs. Before
    // the first frame no tiles are queued yet, so "loaded" only counts after some were loading.
    function whenDrawn(containerId, maxMs) {
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return Promise.resolve(false);
        const globe = entry.viewer.scene.globe;
        return new Promise(resolve => {
            let sawLoading = false;
            let removeListener = null;
            const timer = setTimeout(() => finish(false), maxMs);
            function finish(drawn) {
                clearTimeout(timer);
                if (removeListener) removeListener();
                resolve(drawn);
            }
            removeListener = globe.tileLoadProgressEvent.addEventListener(queued => {
                if (queued > 0) sawLoading = true;
                else if (sawLoading && globe.tilesLoaded) finish(true);
            });
            entry.viewer.scene.requestRender();
        });
    }

    function dispose(containerId) {
        closeStreamPanel();
        closeIncidentPanel();
        closeAircraftPanel();
        closeWatchWall();
        const entry = viewers.get(containerId || 'tg-viewport');
        if (!entry) return;
        stopDrive(containerId);
        clearLineOfSight(containerId || 'tg-viewport');
        entry.clickHandler.destroy();
        stopRadarPlayback(entry.radar);
        if (entry.radar.bar) entry.radar.bar.remove();
        if (entry.hoverIdentify) entry.hoverIdentify.dispose();
        if (entry.resizeObserver) entry.resizeObserver.disconnect();
        clearInterval(entry.renderTimer);
        entry.viewer.scene.renderError.removeEventListener(entry.onRenderError);
        setPulsing(entry, false);
        entry.viewer.dataSources.remove(entry.cameraDataSource, true);
        entry.viewer.destroy();
        viewers.delete(containerId || 'tg-viewport');
    }

    // The "no setup required" coverage banner (OverwatchGrid.razor) is permanently accurate for
    // an admin who never configures the optional WSDOT/Windy keys - it never clears itself, so
    // it needs an explicit per-admin dismiss. localStorage matches the one other per-viewer UI
    // preference already in this codebase (CivicWatchThemeToggle's own theme key) rather than
    // adding server-side persistence for a purely cosmetic banner.
    const COVERAGE_BANNER_KEY = 'overwatch-grid-coverage-banner-dismissed';

    function isCoverageBannerDismissed() {
        try {
            return window.localStorage.getItem(COVERAGE_BANNER_KEY) === 'true';
        } catch (e) {
            return false;
        }
    }

    function dismissCoverageBanner() {
        try {
            window.localStorage.setItem(COVERAGE_BANNER_KEY, 'true');
        } catch (e) {
        }
    }

    // ---- Gods-Eye-View Target Lock & Cockpit Ride-Along Camera (18-12-26) ----
    function updateLockHud(entry, title, telemetry, mode) {
        const shell = shellFor(entry);
        if (!shell) return;
        let hud = shell.querySelector('.tg-target-lock-hud');
        if (!hud) {
            hud = document.createElement('div');
            hud.className = 'tg-target-lock-hud';
            hud.setAttribute('role', 'status');
            shell.appendChild(hud);
        }
        const canCockpit = entry.targetLock && entry.targetLock.kind === 'aircraft';
        hud.innerHTML =
            '<span class="tg-lock-dot" aria-hidden="true"></span>' +
            '<span class="tg-lock-title">' + escapeHtml((mode || 'LOCK').toUpperCase() + ' · ' + title) + '</span>' +
            '<span class="tg-lock-telemetry">' + escapeHtml(telemetry) + '</span>' +
            (canCockpit
                ? '<button type="button" class="tg-lock-btn" data-lock-switch>' + (mode === 'cockpit' ? 'CHASE' : 'COCKPIT') + '</button>'
                : '') +
            '<button type="button" class="tg-lock-btn" data-lock-release>RELEASE (ESC)</button>';
        const sw = hud.querySelector('[data-lock-switch]');
        if (sw) sw.addEventListener('click', function () {
            if (!entry.targetLock) return;
            lockAircraft(entry.containerId, entry.targetLock.id, entry.targetLock.mode === 'cockpit' ? 'chase' : 'cockpit');
        });
        hud.querySelector('[data-lock-release]').addEventListener('click', function () { releaseTargetLock(entry.containerId); });
    }

    function applyAircraftLockCamera(entry, plane, mode) {
        if (!plane) return;
        const lat = Number(plane.lat);
        const lon = Number(plane.lon);
        const altM = Math.max(1200, aircraftAltitudeMetres(plane) || 9000);
        const hdgDeg = Number.isFinite(Number(plane.heading)) ? Number(plane.heading) : 0;
        const readings = formatAircraftReadings(plane);
        updateLockHud(entry, String(plane.callsign || plane.id || 'AIRCRAFT').toUpperCase(),
            'ALT ' + readings.alt + ' · SPD ' + readings.speed + ' · HDG ' + readings.heading, mode);
        if (entry.post) {
            entry.post('flyTo', [entry.containerId, lat, lon, mode === 'cockpit' ? Math.max(2500, altM * 1.4) : Math.max(25000, altM * 3)]);
            return;
        }
        if (!entry.viewer) return;
        if (mode === 'cockpit') {
            entry.viewer.camera.setView({
                destination: Cesium.Cartesian3.fromDegrees(lon, lat, altM + 450),
                orientation: {
                    heading: Cesium.Math.toRadians(hdgDeg),
                    pitch: Cesium.Math.toRadians(-10),
                    roll: 0
                }
            });
        } else {
            const backRad = Cesium.Math.toRadians((hdgDeg + 180) % 360);
            const offsetDeg = 0.08;
            const camLat = lat + Math.cos(backRad) * offsetDeg;
            const camLon = lon + Math.sin(backRad) * offsetDeg / Math.max(0.25, Math.cos(Cesium.Math.toRadians(lat)));
            entry.viewer.camera.flyTo({
                destination: Cesium.Cartesian3.fromDegrees(camLon, camLat, altM + 8500),
                orientation: {
                    heading: Cesium.Math.toRadians(hdgDeg),
                    pitch: Cesium.Math.toRadians(-35),
                    roll: 0
                },
                duration: 0.9
            });
        }
        if (entry.viewer.scene) entry.viewer.scene.requestRender();
    }

    function findAircraftByIdOrName(entry, idOrName) {
        const needle = String(idOrName || '').trim().toLowerCase();
        const billboards = entry && entry.aircraftPrimitives && entry.aircraftPrimitives.billboards;
        if (!billboards || !needle) return null;
        for (let i = 0; i < billboards.length; i++) {
            const b = billboards.get(i);
            const p = b && b.id && b.id._tacticalGlobeAircraft;
            if (!p) continue;
            if (String(p.id).toLowerCase() === needle || String(p.callsign || '').trim().toLowerCase().indexOf(needle) >= 0) return p;
        }
        return null;
    }

    function lockAircraft(containerId, id, mode) {
        const entry = entryFor(containerId || 'tg-viewport');
        if (!entry) return false;
        const m = mode === 'cockpit' ? 'cockpit' : 'chase';
        const plane = findAircraftByIdOrName(entry, id) || (entry.aircraftPath && String(entry.aircraftPath.id) === String(id)
            ? { id: id, callsign: String(id), lat: entry.aircraftPath.current[1], lon: entry.aircraftPath.current[0], altitudeFeet: entry.aircraftPath.altitudeMetres / 0.3048, heading: 0 }
            : null);
        if (!plane) return false;
        entry.targetLock = { kind: 'aircraft', id: plane.id, mode: m };
        installTargetLockEsc(entry);
        applyAircraftLockCamera(entry, plane, m);
        return true;
    }

    function lockSatellite(containerId, id, satObj) {
        const entry = entryFor(containerId || 'tg-viewport');
        if (!entry) return false;
        let sat = satObj || null;
        if (!sat && entry.satellites) {
            const needle = String(id || '').trim().toLowerCase();
            sat = entry.satellites.find(function (s) {
                return String(s.id).toLowerCase() === needle || String(s.name || '').toLowerCase().indexOf(needle) >= 0;
            }) || null;
        }
        if (!sat) return false;
        entry.targetLock = { kind: 'satellite', id: sat.id, mode: 'orbit' };
        installTargetLockEsc(entry);
        const lat = Number(sat.latitude ?? sat.lat);
        const lon = Number(sat.longitude ?? sat.lon);
        const altKm = Number(sat.altitudeKm) || 420;
        updateLockHud(entry, String(sat.name || ('SAT ' + sat.id)).toUpperCase(),
            'ALT ' + Math.round(altKm) + ' KM · NORAD ' + sat.id, 'orbit');
        if (Number.isFinite(lat) && Number.isFinite(lon)) {
            flyTo(entry.containerId, lat, lon, Math.max(900000, altKm * 3200), 1.0);
        }
        return true;
    }

    function lockByName(containerId, query) {
        const cid = containerId || 'tg-viewport';
        if (lockSatellite(cid, query, null)) return 'satellite';
        if (lockAircraft(cid, query, 'chase')) return 'aircraft';
        return '';
    }

    function releaseTargetLock(containerId) {
        const entry = entryFor(containerId || 'tg-viewport');
        if (!entry) return;
        entry.targetLock = null;
        const shell = shellFor(entry);
        const hud = shell && shell.querySelector('.tg-target-lock-hud');
        if (hud) hud.remove();
    }

    function installTargetLockEsc(entry) {
        if (entry._lockEscInstalled) return;
        entry._lockEscInstalled = true;
        document.addEventListener('keydown', function (ev) {
            if (ev.key === 'Escape' && entry.targetLock) releaseTargetLock(entry.containerId);
        });
    }

    const api = {
        init: init,
        flyTo: flyTo,
        lockAircraft: lockAircraft,
        lockSatellite: lockSatellite,
        lockByName: lockByName,
        releaseTargetLock: releaseTargetLock,
        zoom: zoom,
        home: home,
        shareText: shareText,
        setTimeMachine: setTimeMachine,
        startDrive: startDrive,
        setMapNotes: setMapNotes,
        setAircraft: setAircraft,
        closeAircraftPanel: closeAircraftPanel,
        setShips: setShips,
        setAirQuality: setAirQuality,
        setPowerOutages: setPowerOutages,
        setRoadTraffic: setRoadTraffic,
        setTrafficFlow: setTrafficFlow,
        setThreeD: setThreeD,
        setTerrainShading: setTerrainShading,
        setQuality: setQuality,
        setLook: setLook,
        getQuality: getQuality,
        runLineOfSight: runLineOfSight,
        clearLineOfSight: clearLineOfSight,
        markerGlyph: markerGlyph,
        macMarker: macMarker,
        macDisc: macDisc,
        macTag: macTag,
        macSilhouette: macSilhouette,
        macToneHex: macToneHex,
        nightOpsState: nightOpsState,
        lineOfSightMask: lineOfSightMask,
        flyToStreetLevel: flyToStreetLevel,
        stopDrive: stopDrive,
        setDriveFollow: setDriveFollow,
        speak: speak,
        clearTimeMachine: clearTimeMachine,
        setStreetViewMarker: setStreetViewMarker,
        clearStreetViewMarker: clearStreetViewMarker,
        enableStreetViewDrop: enableStreetViewDrop,
        flyToBounds: flyToBounds,
        setNightLights: setNightLights,
        setSatelliteScene: setSatelliteScene,
        clearSatelliteScene: clearSatelliteScene,
        splitSatelliteScene: splitSatelliteScene,
        setMeasure: setMeasure,
        clearMeasure: clearMeasure,
        setCameraPins: setCameraPins,
        focusLayer: focusLayer,
        updateCameraPins: updateCameraPins,
        resetCameraPins: resetCameraPins,
        setSelectModeEnabled: setSelectModeEnabled,
        openWatchWall: openWatchWall,
        openWatchWallWithCameras: openWatchWallWithCameras,
        closeWatchWall: closeWatchWall,
        openCamera: openCamera,
        buildShareLink: buildShareLink,
        setRadarVisible: setRadarVisible,
        setRadarTimeline: setRadarTimeline,
        setHourlyForecast: setHourlyForecast,
        setWeatherAlerts: setWeatherAlerts,
        clearWeatherAlerts: clearWeatherAlerts,
        setCameraAlertHighlights: setCameraAlertHighlights,
        getCameraAlertSeverity: getCameraAlertSeverity,
        visiblePins: visiblePins,
        setTrafficIncidents: setTrafficIncidents,
        clearTrafficIncidents: clearTrafficIncidents,
        setWorldNews: setWorldNews,
        clearWorldNews: clearWorldNews,
        openWorldNews: openWorldNewsPanel,
        setNewsShading: setNewsShading,
        clearNewsShading: clearNewsShading,
        setCoverageMarkers: setCoverageMarkers,
        setHazards: setHazards,
        setMessageSigns: setMessageSigns,
        setRoadWeather: setRoadWeather,
        clearRoadWeather: clearRoadWeather,
        clearMessageSigns: clearMessageSigns,
        setRoute: setRoute,
        setRouteHighlights: setRouteHighlights,
        setRouteConditions: setRouteConditions,
        startPickPoint: startPickPoint,
        cancelPickPoint: cancelPickPoint,
        openTimelapse: openTimelapse,
        clearRoute: clearRoute,
        clearHazards: clearHazards,
        setInternetOutages: setInternetOutages,
        clearInternetOutages: clearInternetOutages,
        setConvergence: setConvergence,
        clearConvergence: clearConvergence,
        setAirportStatus: setAirportStatus,
        clearAirportStatus: clearAirportStatus,
        setChokepoints: setChokepoints,
        clearChokepoints: clearChokepoints,
        setWeatherWarnings: setWeatherWarnings,
        clearWeatherWarnings: clearWeatherWarnings,
        setAurora: setAurora,
        clearAurora: clearAurora,
        readPhotoExif: readPhotoExif,
        setSatellites: setSatellites,
        clearSatellites: clearSatellites,
        setTravelAdvice: setTravelAdvice,
        clearTravelAdvice: clearTravelAdvice,
        setFireHotspots: setFireHotspots,
        clearFireHotspots: clearFireHotspots,
        setConflict: setConflict,
        clearConflict: clearConflict,
        setHumanitarian: setHumanitarian,
        clearHumanitarian: clearHumanitarian,
        placePhoto: placePhoto,
        setShadowBand: setShadowBand,
        setSurveillance: setSurveillance,
        setRailways: setRailways,
        setSubmarineCables: setSubmarineCables,
        setC2Servers: setC2Servers,
        setInfrastructure: setInfrastructure,
        clearInfrastructure: clearInfrastructure,
        clearC2Servers: clearC2Servers,
        setCaseCountries: setCaseCountries,
        clearCaseCountries: clearCaseCountries,
        setPeopleCountries: setPeopleCountries,
        clearPeopleCountries: clearPeopleCountries,
        clearSubmarineCables: clearSubmarineCables,
        clearSurveillance: clearSurveillance,
        clearShadowBand: clearShadowBand,
        clearCoverageMarkers: clearCoverageMarkers,
        setWeatherSnapshot: setWeatherSnapshot,
        reportRenderError: handleShaderFailure,
        dispose: dispose,
        whenDrawn: whenDrawn,
        isCoverageBannerDismissed: isCoverageBannerDismissed,
        dismissCoverageBanner: dismissCoverageBanner
    };

    // The Apple map fallback. Mac Catalyst's WKWebView could lose WebGL program compilation at the
    // OS level (10-11-26), so the Mac app supplies an MKMapView behind this transparent viewport.
    // Since 20-11-26 it's used only when WebKit can't link a WebGL shader (true of the Catalyst web
    // view on macOS 27) or the globe failed on this Mac in the last day (macUsesNativeMap);
    // otherwise the Mac runs the same globe as the web. Browser and PWA
    // sessions never enter this branch.
    if (window.__gwsMacCatalystWebView === true && macUsesNativeMap()) {
        let nativeDotNetRef = null;
        let nativeContainerId = 'tg-viewport';
        let nativeDriveWatch = null;
        let nativePickMode = false;
        let nativePointer = null;
        let nativeMoved = false;
        // Movement under this many pixels is still a click (a trackpad press jitters a pixel or two).
        const NATIVE_DRAG_THRESHOLD_PX = 5;
        // Pan and wheel input is summed and sent once per frame, not once per event.
        let nativePendingPan = null;
        let nativePendingZoom = null;
        let nativeFrame = 0;
        // The page reloads layers for a new view; while a drag is under way that waits for release.
        let nativeDeferredRegion = null;

        const nativeHandler = function () {
            return window.webkit && window.webkit.messageHandlers
                ? window.webkit.messageHandlers.gwsNativeOverwatch
                : null;
        };
        const postNative = function (operation, args) {
            const handler = nativeHandler();
            if (!handler) throw new Error('The native Overwatch renderer is not ready.');
            handler.postMessage({
                operation: operation,
                arguments: Array.from(args || [])
            });
        };

        const waitForNativeHandler = function () {
            if (nativeHandler()) return Promise.resolve();
            return new Promise(function (resolve, reject) {
                let attempts = 0;
                const timer = setInterval(function () {
                    if (nativeHandler()) {
                        clearInterval(timer);
                        resolve();
                        return;
                    }
                    attempts += 1;
                    if (attempts >= 40) {
                        clearInterval(timer);
                        reject(new Error('The native Overwatch renderer did not become ready.'));
                    }
                }, 50);
            });
        };

        // What a click on each layer's pin opens, matching the Cesium click handler. Layers not
        // listed (ships, air quality, coverage, alert highlights, routes...) aren't clickable there
        // either, so a click on one does nothing rather than opening the wrong window.
        // NativeOverwatchOperations.Selectable lists the same keys for the Mac's hit test.
        const nativeSelectionHandlers = {
            setCameraPins: function (camera) {
                if (nativeEntry && nativeEntry.selectMode) toggleCameraSelection(nativeEntry, camera);
                else openStreamPanel(camera, nativeDotNetRef);
            },
            setWorldNews: function (signal) { openWorldNewsPanel(signal); },
            setNewsShading: function (total) { openNewsCountryPanel(total); },
            setAircraft: function (plane) { openAircraftPanel(nativeContainerId, plane); },
            setRoadWeather: function (station) { openRoadWeatherPanel(station); },
            setMessageSigns: function (sign) { openSignPanel(sign); },
            setTrafficIncidents: function (incident) { openIncidentPanel(incident); },
            setConvergence: function (cell) { openConvergencePanel(cell); },
            setSatellites: function (sat) { openSatellitePanel(sat); },
            setHazards: function (hazard) { openHazardPanel(hazard); },
            setInternetOutages: function (outage) { openHazardPanel(outage); },
            setAirportStatus: function (airport) { openHazardPanel(airport); },
            setChokepoints: function (point) { openHazardPanel(point); },
            setWeatherWarnings: function (country) { openHazardPanel(country); },
            setTravelAdvice: function (pin) { openHazardPanel(pin); },
            setCaseCountries: function (pin) { openHazardPanel(pin); },
            setPeopleCountries: function (pin) { openHazardPanel(pin); },
            setFireHotspots: function (cell) { openHazardPanel(cell); },
            setConflict: function (event) { openHazardPanel(event); },
            setHumanitarian: function (item) { openHazardPanel(item); },
            // The page takes the note's id, as the globe sends it (it was the whole note before 20-11-26).
            setMapNotes: function (note) {
                if (nativeDotNetRef && note && typeof note.id === 'string' && note.id.indexOf('draft:') !== 0) nativeDotNetRef.invokeMethodAsync('OnMapNoteClicked', note.id);
            },
            setPhoto: function (photo) { if (typeof photo.latitude === 'number') openPhotoPanel(photo); }
        };

        const reportRegion = function (region) {
            // The view, as the globe's camera gives it, for SHARE and the hover card: the middle,
            // and the height the Mac map's flyTo would show this span from (span = height / 55,000).
            if (nativeEntry) {
                const north = region[0], south = region[1], east = region[2], west = region[3];
                let lon = (east + west) / 2;
                if (east < west) { lon += 180; if (lon > 180) lon -= 360; }
                nativeEntry.currentView = { lat: (north + south) / 2, lon: lon, height: Math.max(0, north - south) * 55000 };
            }
            if (nativeDotNetRef) nativeDotNetRef.invokeMethodAsync('OnGlobeViewChanged', region[0], region[1], region[2], region[3]).catch(function () { });
        };

        // Night Ops phase 6 (20-11-26): the Apple map reports its camera (MacNativeOverwatchBridge
        // ReportCamera, at most every 200 ms): { altitude (m), heading, pitch (degrees from straight
        // down), lat, lon } at the centre of the view. The stage chip, readout line and night mode
        // follow it as they follow the globe's camera; MapKit gives no ground height, so no GND. The
        // Mac map dims itself at night (OverwatchMapLook.Dim): the CSS filter can't reach it.
        const showNativeCamera = function (report) {
            if (!report || ![report.altitude, report.heading, report.pitch, report.lat, report.lon].every(Number.isFinite)) return;
            const out = document.getElementById('tg-readout');
            const container = document.getElementById(nativeContainerId);
            const shell = (out && out.closest('.tg-shell')) || (container && container.closest('.tg-shell'));
            const stage = zoomStage(report.altitude);
            if (shell && shell.dataset.owStage !== stage) {
                shell.dataset.owStage = stage;
                const stageName = document.getElementById('tg-stage-name');
                if (stageName) stageName.textContent = stage.toUpperCase();
            }
            if (out) writeReadout(out, Math.round((report.heading + 360) % 360) % 360, Math.round(report.pitch), report.altitude, null, report.lat, report.lon);
        };

        // Pins the native map can't split by zooming (news stories placed at one country or city
        // share a coordinate) arrive together; list them and open the one chosen.
        const nativeLayerNames = {
            setCameraPins: 'CAMERA', setWorldNews: 'NEWS', setNewsShading: 'NEWS', setAircraft: 'AIRCRAFT',
            setRoadWeather: 'ROAD WEATHER', setMessageSigns: 'SIGN', setTrafficIncidents: 'INCIDENT',
            setConvergence: 'SIGNALS', setSatellites: 'SATELLITE', setHazards: 'HAZARD', setInternetOutages: 'INTERNET',
            setAirportStatus: 'AIRPORT', setChokepoints: 'CHOKEPOINT', setWeatherWarnings: 'WARNINGS', setTravelAdvice: 'TRAVEL', setFireHotspots: 'FIRE', setConflict: 'CONFLICT',
            setHumanitarian: 'HUMANITARIAN', setMapNotes: 'NOTE', setPhoto: 'PHOTO', setCaseCountries: 'CASE COUNTRY',
            setPeopleCountries: 'PEOPLE'
        };
        const openNativeChoices = function (group) {
            const items = (group && group.items) || [];
            if (items.length === 0) return;
            if (items.length === 1) { window.gwsNativeOverwatch.selected(items[0]); return; }
            closeIncidentPanel();
            const panel = document.createElement('div');
            panel.className = 'tg-stream-panel tg-incident-panel tg-native-choices';
            const total = group.total || items.length;
            panel.innerHTML =
                '<div class="tg-stream-panel-header"><span>' + escapeHtml(String(total)) + ' HERE</span>' +
                '<button type="button" class="tg-stream-panel-close" aria-label="Close">X</button></div>' +
                '<div class="tg-stream-panel-body"><ul class="tg-convergence-items">' +
                items.map(function (item, index) {
                    const p = item.payload || {};
                    const title = p.title || p.name || p.label || p.callsign || p.code || p.id || 'Untitled';
                    const where = p.place || p.country || '';
                    // What each one is, before opening it (19-11-26): the first line of its summary.
                    const about = String(p.detail || p.latest || p.summary || '').split('\n')[0];
                    const line = about.length > 140 ? about.slice(0, 139) + '…' : about;
                    return '<li><button type="button" class="tg-native-choice" data-index="' + index + '">' +
                        '<strong>' + escapeHtml(nativeLayerNames[item.operation] || 'PIN') + '</strong> ' + escapeHtml(String(title)) +
                        (where ? ' <span class="tg-native-choice-place">' + escapeHtml(String(where)) + '</span>' : '') +
                        (line && line !== title ? '<span class="tg-native-choice-about">' + escapeHtml(line) + '</span>' : '') +
                        '</button></li>';
                }).join('') +
                '</ul>' + (total > items.length ? '<div class="tg-stream-panel-meta">SHOWING ' + items.length + ' OF ' + total + '. ZOOM IN FOR THE REST.</div>' : '') +
                '</div>';
            panel.querySelector('.tg-stream-panel-close').addEventListener('click', closeIncidentPanel);
            panel.querySelectorAll('.tg-native-choice').forEach(function (button) {
                button.addEventListener('click', function () {
                    const chosen = items[Number(button.dataset.index)];
                    closeIncidentPanel();
                    window.gwsNativeOverwatch.selected(chosen);
                });
            });
            if (!openAsModal(panel, closeIncidentPanel)) return;
            incidentPanel = panel;
        };

        window.gwsNativeOverwatch = {
            selectedMany: function (group) { openNativeChoices(group); },
            located: function (answer) {
                const done = answer && nativeLocates.get(answer.id);
                if (!done) return;
                nativeLocates.delete(answer.id);
                done(Number.isFinite(answer.lat) && Number.isFinite(answer.lon) ? answer : null);
            },
            // A click that hit no pin: a city-traffic line under it opens, as on the globe.
            missed: function (place) {
                if (!place || !nativeEntry) return;
                const hit = nearestTrafficLine(nativeEntry.roadTrafficData, place.lat, place.lon, place.metresPerPoint);
                if (!hit) return;
                if (hit.speed) openSpeedPanel(hit.speed);
                else openRoadPanel(nativeEntry, hit.road, [place.lat, place.lon]);
            },
            camera: function (report) { showNativeCamera(report); },
            regionChanged: function (north, south, east, west) {
                const region = [north, south, east, west];
                if (nativePointer && nativeMoved) { nativeDeferredRegion = region; return; }
                reportRegion(region);
            },
            selected: function (selection) {
                if (!selection) return;
                const payload = selection.payload || {};
                if (selection.operation === 'mapPoint' && !nativePickMode) return;
                if (nativePickMode && nativeDotNetRef && Number.isFinite(payload.lat) && Number.isFinite(payload.lon)) {
                    nativePickMode = false;
                    nativeDotNetRef.invokeMethodAsync('OnMapPointPicked', payload.lat, payload.lon);
                    return;
                }
                const open = nativeSelectionHandlers[selection.operation];
                if (open) open(payload);
            }
        };

        const nativeOperations = new Set([
            'flyTo', 'flyToBounds', 'flyToStreetLevel', 'zoom', 'home', 'dispose',
            'setTimeMachine', 'clearTimeMachine', 'setMapNotes', 'setThreeD', 'setTerrainShading', 'setQuality', 'setLook', 'setNightLights', 'setSatelliteScene', 'clearSatelliteScene', 'setMeasure', 'clearMeasure', 'setAircraft', 'setShips',
            'setAirQuality', 'setPowerOutages', 'setRoadTraffic', 'setTrafficFlow', 'setDriveFollow',
            'setStreetViewMarker', 'clearStreetViewMarker', 'setCameraPins', 'setSelectModeEnabled',
            'setRadarVisible', 'setRadarTimeline', 'setHourlyForecast', 'setWeatherAlerts',
            'clearWeatherAlerts', 'setCameraAlertHighlights', 'setTrafficIncidents',
            'clearTrafficIncidents', 'setWorldNews', 'clearWorldNews', 'setNewsShading',
            'clearNewsShading', 'setCoverageMarkers', 'clearCoverageMarkers', 'setHazards',
            'clearHazards', 'setMessageSigns', 'clearMessageSigns', 'setRoadWeather',
            'clearRoadWeather', 'setRoute', 'clearRoute', 'setRouteHighlights',
            'setRouteConditions', 'setInternetOutages', 'clearInternetOutages', 'setConvergence',
            'clearConvergence', 'setAirportStatus', 'clearAirportStatus', 'setChokepoints', 'clearChokepoints', 'setWeatherWarnings', 'clearWeatherWarnings', 'setAurora', 'clearAurora',
            'setSatellites', 'clearSatellites', 'setTravelAdvice', 'clearTravelAdvice',
            'setFireHotspots', 'clearFireHotspots', 'setConflict', 'clearConflict',
            'setHumanitarian', 'clearHumanitarian', 'setWeatherSnapshot', 'focusLayer', 'splitSatelliteScene',
            'setPhoto', 'clearPhoto', 'setSurveillance', 'clearSurveillance', 'setRailways', 'setShadowBand', 'clearShadowBand',
            'setSubmarineCables', 'clearSubmarineCables', 'setC2Servers', 'clearC2Servers', 'setInfrastructure', 'clearInfrastructure',
            'setCaseCountries', 'clearCaseCountries', 'setPeopleCountries', 'clearPeopleCountries'
        ]);

        // Ops that also draw page HTML (not the map) keep running on the page: the weather panel
        // never showed in the Mac app while setWeatherSnapshot only went to the native map (13-11-26).
        const pageAlso = new Set(['setWeatherSnapshot']);
        nativeOperations.forEach(function (name) {
            const original = api[name];
            api[name] = pageAlso.has(name) && typeof original === 'function'
                ? function () { postNative(name, arguments); return original.apply(this, arguments); }
                : function () { postNative(name, arguments); };
        });
        // Country shading on the Mac's map (12-12-26; it drew only pins before). The page holds the
        // outlines (a signed-in fetch), so it sends the shaded countries' shapes with their fill, as
        // setCountryShading [layer, countries, tone] (NativeShapes.CountryShading). A newer set or
        // clear for the layer wins over one still waiting for the outlines.
        const nativeShadingTurns = {};
        const shadeNative = function (layer, fills, tone) {
            const turn = (nativeShadingTurns[layer] || 0) + 1;
            nativeShadingTurns[layer] = turn;
            if (!fills.length) { postNative('clearCountryShading', [layer]); return; }
            loadNewsOutlines().then(function (outlines) {
                if (nativeShadingTurns[layer] !== turn) return;
                const alphaByCode = new Map(fills.map(function (fill) { return [fill.code, fill.alpha]; }));
                const countries = [];
                outlines.features.forEach(function (feature) {
                    const alpha = alphaByCode.get(feature.properties.iso);
                    if (!alpha) return;
                    const polygons = feature.geometry.type === 'MultiPolygon' ? feature.geometry.coordinates : [feature.geometry.coordinates];
                    countries.push({
                        code: feature.properties.iso, alpha: alpha,
                        polygons: polygons.map(function (rings) { return rings.map(function (ring) { return ring.flat(); }); })
                    });
                });
                postNative('setCountryShading', [layer, countries, tone]);
            }).catch(function () { /* no outlines: the pins still show */ });
        };
        const clearShadeNative = function (layer) {
            nativeShadingTurns[layer] = (nativeShadingTurns[layer] || 0) + 1;
            postNative('clearCountryShading', [layer]);
        };
        api.setPeopleCountries = function (pins, shades, tone) {
            postNative('setPeopleCountries', arguments);
            shadeNative('people', (Array.isArray(shades) ? shades : []).filter(function (s) { return s && s.code && s.step > 0; })
                .map(function (s) { return { code: s.code, alpha: peopleShadeAlpha(s.step) }; }), tone || owAccent());
        };
        api.clearPeopleCountries = function () {
            postNative('clearPeopleCountries', arguments);
            clearShadeNative('people');
        };
        api.setNewsShading = function (totals) {
            postNative('setNewsShading', arguments);
            const list = (Array.isArray(totals) ? totals : []).filter(function (t) { return t && t.code && t.outlets > 0; });
            const most = Math.max(1, ...list.map(function (t) { return t.outlets; }));
            shadeNative('news', list.map(function (t) { return { code: t.code, alpha: NEWS_SHADE_ALPHAS[newsShadeStep(t.outlets, most)] }; }), owAccent());
        };
        api.clearNewsShading = function () {
            postNative('clearNewsShading', arguments);
            clearShadeNative('news');
        };

        // Alert highlights name cameras by id; the Mac map needs each one's place (20-11-26: they drew
        // nothing there). The camera pins sent last give it.
        const nativeCameraPlaces = new Map();
        const forwardCameraPins = api.setCameraPins;
        api.setCameraPins = function () {
            const pins = Array.from(arguments).find(Array.isArray) || [];
            nativeCameraPlaces.clear();
            pins.forEach(function (pin) { if (pin && pin.id !== undefined) nativeCameraPlaces.set(String(pin.id), pin); });
            return forwardCameraPins.apply(this, arguments);
        };
        api.setCameraAlertHighlights = function () {
            const args = Array.from(arguments);
            const index = args.findIndex(Array.isArray);
            if (index >= 0) {
                args[index] = args[index].map(function (highlight) {
                    const camera = highlight && nativeCameraPlaces.get(String(highlight.cameraId));
                    return camera ? Object.assign({ id: 'alert:' + highlight.cameraId, title: camera.name, lat: camera.lat, lon: camera.lon }, highlight) : highlight;
                });
            }
            postNative('setCameraAlertHighlights', args);
        };

        // City traffic is also kept here, so a click on a road or speed line can open its panel.
        const forwardRoadTraffic = api.setRoadTraffic;
        api.setRoadTraffic = function (containerId, roads, speeds, options) {
            if (nativeEntry) {
                nativeEntry.roadTrafficData = { roads: roads || [], speeds: speeds || [] };
                nativeEntry.liveLookup = !!(options && options.liveLookup);
            }
            return forwardRoadTraffic.apply(this, arguments);
        };

        // Controls wired once per page call the page's current .NET reference, not the first one.
        const nativeDotNetProxy = {
            invokeMethodAsync: function () {
                return nativeDotNetRef ? nativeDotNetRef.invokeMethodAsync.apply(nativeDotNetRef, arguments) : Promise.resolve(null);
            }
        };

        // Where a point of the map is (20-11-26): asked of the native map, answered by located().
        let nativeLocateId = 0;
        const nativeLocates = new Map();
        nativeLocatePoint = function (x, y) {
            return new Promise(function (resolve) {
                const id = ++nativeLocateId;
                const timer = setTimeout(function () { nativeLocates.delete(id); resolve(null); }, 2000);
                nativeLocates.set(id, function (place) { clearTimeout(timer); resolve(place); });
                postNative('locatePoint', [id, x, y]);
            });
        };

        // The native map sits under the page at the container's rectangle. It was sent once, at
        // init (before 12-11-26), so when the container later moved or resized (sidebar, window,
        // the page settling) the map kept its old frame and clicks, measured against the new
        // rectangle, landed ~30 pt from the pin drawn there: pins "did nothing". Now any change
        // is sent as 'layout', and checked again right before each click.
        let nativeLayoutKey = '';
        let nativeLayoutStop = null;
        const syncNativeLayout = function () {
            const container = document.getElementById(nativeContainerId);
            if (!container) return;
            const rect = container.getBoundingClientRect();
            const values = [rect.x, rect.y, rect.width, rect.height, window.innerWidth, window.innerHeight];
            const key = values.map(function (value) { return Math.round(value * 2) / 2; }).join(',');
            if (key === nativeLayoutKey) return;
            nativeLayoutKey = key;
            postNative('layout', values);
        };
        const watchNativeLayout = function (container) {
            if (nativeLayoutStop) nativeLayoutStop();
            let pending = 0;
            const soon = function () { if (!pending) pending = requestAnimationFrame(function () { pending = 0; syncNativeLayout(); }); };
            const resize = typeof ResizeObserver === 'function' ? new ResizeObserver(soon) : null;
            if (resize) { resize.observe(container); resize.observe(document.documentElement); }
            window.addEventListener('resize', soon);
            document.addEventListener('transitionend', soon, true);
            // A move without a resize (the sidebar sliding) fires none of the above reliably.
            const timer = setInterval(syncNativeLayout, 1000);
            nativeLayoutStop = function () {
                if (resize) resize.disconnect();
                window.removeEventListener('resize', soon);
                document.removeEventListener('transitionend', soon, true);
                clearInterval(timer);
                if (pending) cancelAnimationFrame(pending);
                nativeLayoutStop = null;
            };
        };
        api.dispose = function () {
            if (nativeLayoutStop) nativeLayoutStop();
            nativeLayoutKey = '';
            postNative('dispose', arguments);
        };

        api.init = async function (containerId, dotNetRef) {
            nativeContainerId = containerId || 'tg-viewport';
            nativeDotNetRef = dotNetRef;
            nativeEntry = {
                containerId: nativeContainerId, viewer: null, dotNetRef: dotNetRef, selectMode: false,
                selectedCameras: new Map(), cameraEntities: new Map(), aircraftPath: null,
                post: function (operation, args) { postNative(operation, args); }
            };
            const container = document.getElementById(nativeContainerId);
            if (container) {
                container.replaceChildren();
                if (container.dataset.gwsNativeTap !== 'true') {
                    container.dataset.gwsNativeTap = 'true';
                    container.style.touchAction = 'none';
                    // An app build from before 12-11-26 injects its own navigation; leave it be.
                    if (container.dataset.gwsNativeAppNavigation !== 'true') {
                        const flush = function () {
                            nativeFrame = 0;
                            if (nativePendingPan) {
                                postNative('pan', [nativePendingPan.x, nativePendingPan.y]);
                                nativePendingPan = null;
                            }
                            if (nativePendingZoom) {
                                const factor = Math.min(4, Math.max(0.25, Math.exp(nativePendingZoom.amount)));
                                postNative('zoomBy', [factor, nativePendingZoom.x, nativePendingZoom.y]);
                                nativePendingZoom = null;
                            }
                        };
                        const schedule = function () {
                            if (!nativeFrame) nativeFrame = requestAnimationFrame(flush);
                        };
                        container.addEventListener('pointerdown', function (event) {
                            if (event.button !== 0) return;
                            nativePointer = { id: event.pointerId, startX: event.clientX, startY: event.clientY, x: event.clientX, y: event.clientY };
                            nativeMoved = false;
                            container.setPointerCapture(event.pointerId);
                        });
                        container.addEventListener('pointermove', function (event) {
                            if (!nativePointer || nativePointer.id !== event.pointerId) return;
                            if (!nativeMoved && Math.hypot(event.clientX - nativePointer.startX, event.clientY - nativePointer.startY) < NATIVE_DRAG_THRESHOLD_PX) return;
                            const bounds = container.getBoundingClientRect();
                            if (bounds.width <= 0 || bounds.height <= 0) return;
                            nativeMoved = true;
                            const pan = nativePendingPan || (nativePendingPan = { x: 0, y: 0 });
                            pan.x += (event.clientX - nativePointer.x) / bounds.width;
                            pan.y += (event.clientY - nativePointer.y) / bounds.height;
                            nativePointer.x = event.clientX;
                            nativePointer.y = event.clientY;
                            schedule();
                        });
                        const finishPan = function (event) {
                            if (!nativePointer || nativePointer.id !== event.pointerId) return;
                            nativePointer = null;
                            if (nativeFrame) { cancelAnimationFrame(nativeFrame); flush(); }
                            if (nativeDeferredRegion) {
                                const region = nativeDeferredRegion;
                                nativeDeferredRegion = null;
                                reportRegion(region);
                            }
                        };
                        container.addEventListener('pointerup', finishPan);
                        container.addEventListener('pointercancel', finishPan);
                        // Wheel and trackpad pinch (ctrlKey) zoom smoothly around the pointer. Each
                        // event used to be a separate animated 2x zoom, which queued up and lagged.
                        container.addEventListener('wheel', function (event) {
                            event.preventDefault();
                            const bounds = container.getBoundingClientRect();
                            if (bounds.width <= 0 || bounds.height <= 0) return;
                            const unit = event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? bounds.height : 1;
                            const zoom = nativePendingZoom || (nativePendingZoom = { amount: 0, x: 0.5, y: 0.5 });
                            zoom.amount += event.deltaY * unit * (event.ctrlKey ? 0.01 : 0.0025);
                            zoom.x = (event.clientX - bounds.left) / bounds.width;
                            zoom.y = (event.clientY - bounds.top) / bounds.height;
                            schedule();
                        }, { passive: false });
                    }
                    // Hover to identify (20-11-26), as on the globe: once zoomed in close, the address
                    // or business under a resting pointer.
                    const shell = container.closest('.tg-shell') || container;
                    const card = createHoverCard(shell, nativeDotNetProxy);
                    let hoverTimer = null;
                    container.addEventListener('pointermove', function (event) {
                        card.hide();
                        if (hoverTimer) clearTimeout(hoverTimer);
                        if (nativePointer || event.pointerType === 'touch') return;
                        const view = nativeEntry && nativeEntry.currentView;
                        if (!view || view.height > MIN_HOVER_HEIGHT_METERS) return;
                        const bounds = container.getBoundingClientRect(), shellBounds = shell.getBoundingClientRect();
                        if (bounds.width <= 0 || bounds.height <= 0) return;
                        const fx = (event.clientX - bounds.left) / bounds.width, fy = (event.clientY - bounds.top) / bounds.height;
                        const x = event.clientX - shellBounds.left, y = event.clientY - shellBounds.top;
                        hoverTimer = setTimeout(function () {
                            nativeLocatePoint(fx, fy).then(function (place) { if (place) card.identify(x, y, place.lat, place.lon); });
                        }, HOVER_DEBOUNCE_MS);
                    });
                    container.addEventListener('pointerleave', function () { if (hoverTimer) clearTimeout(hoverTimer); });
                    container.addEventListener('pointerdown', function () { if (hoverTimer) clearTimeout(hoverTimer); card.hide(); });
                    container.addEventListener('click', function (event) {
                        if (nativeMoved) { nativeMoved = false; return; }
                        const bounds = container.getBoundingClientRect();
                        if (bounds.width <= 0 || bounds.height <= 0) return;
                        // The map's frame first, so the click is measured against the same rectangle.
                        syncNativeLayout();
                        postNative('mapTap', [
                            (event.clientX - bounds.left) / bounds.width,
                            (event.clientY - bounds.top) / bounds.height
                        ]);
                    });
                }
                let transparentAncestor = container;
                while (transparentAncestor && transparentAncestor !== document.body) {
                    transparentAncestor.style.backgroundColor = 'transparent';
                    transparentAncestor = transparentAncestor.parentElement;
                }
            }
            document.documentElement.classList.add('gws-native-overwatch');
            document.body.classList.add('gws-native-overwatch');
            document.documentElement.style.setProperty('background-color', 'transparent', 'important');
            document.body.style.setProperty('background-color', 'transparent', 'important');
            const rect = container ? container.getBoundingClientRect() : { x: 0, y: 0, width: innerWidth, height: innerHeight };
            // The page's own controls, wired once per page as the globe's init does (20-11-26: on
            // the Apple map, search, the photo button, SHARE and the keyboard shortcuts did nothing).
            ensureKeyboardShortcutsRegistered();
            const searchInput = document.getElementById('tg-search-input');
            if (searchInput && searchInput.dataset.tgNativeWired !== 'true') {
                searchInput.dataset.tgNativeWired = 'true';
                setUpLocationSearch(function (lat, lon) { postNative('flyTo', [nativeContainerId, lat, lon, 150000]); }, nativeDotNetProxy);
            }
            const photoButton = document.getElementById('tg-photo-button');
            if (photoButton && photoButton.dataset.tgNativeWired !== 'true') {
                photoButton.dataset.tgNativeWired = 'true';
                setUpPhotoPlacement(nativeContainerId);
            }
            const shareButton = document.getElementById('tg-share-button');
            if (shareButton && shareButton.dataset.tgNativeWired !== 'true') {
                shareButton.dataset.tgNativeWired = 'true';
                setUpShareLink(nativeContainerId);
            }
            await waitForNativeHandler();
            postNative('init', [rect.x, rect.y, rect.width, rect.height, window.innerWidth, window.innerHeight]);
            nativeLayoutKey = '';
            if (container) watchNativeLayout(container);
        };
        api.whenDrawn = function () { return Promise.resolve(true); };
        // The Mac map shows Apple's satellite imagery for Satellite and the holo overlays otherwise
        // (MacNativeOverwatchBridge.SetLook); the page keeps the look it asked for.
        api.setLook = function (containerId, look) {
            postNative('setLook', arguments);
            return Promise.resolve(LOOKS.indexOf(look) >= 0 ? look : 'night-ops');
        };
        api.setThreeD = function (containerId, on) {
            postNative('setThreeD', arguments);
            // 'apple': 3D is on (Apple's realistic terrain), but contours and slope are web only,
            // so the page keeps their buttons hidden (OverwatchGrid.razor SetThreeDAsync).
            return Promise.resolve(on ? 'apple' : 'off');
        };
        api.setSelectModeEnabled = function (containerIdOrEnabled, maybeEnabled) {
            const enabled = typeof containerIdOrEnabled === 'string' ? maybeEnabled : containerIdOrEnabled;
            if (!nativeEntry) return;
            nativeEntry.selectMode = !!enabled;
            if (!nativeEntry.selectMode) {
                nativeEntry.selectedCameras.clear();
                updateSelectionIndicator(nativeEntry);
            }
        };
        api.startPickPoint = function () { nativePickMode = true; postNative('startPickPoint', arguments); };
        api.cancelPickPoint = function () { nativePickMode = false; postNative('cancelPickPoint', arguments); };
        api.startDrive = function () {
            if (!navigator.geolocation) return Promise.resolve('Location services are not available.');
            if (nativeDriveWatch !== null) return Promise.resolve('started');
            nativeDriveWatch = navigator.geolocation.watchPosition(function (position) {
                const c = position.coords;
                postNative('flyTo', [nativeContainerId, c.latitude, c.longitude, 1200]);
                if (nativeDotNetRef) nativeDotNetRef.invokeMethodAsync('OnDrivePosition', c.latitude, c.longitude,
                    c.heading == null ? null : c.heading, c.speed == null ? null : c.speed);
            }, function (error) {
                if (nativeDotNetRef) nativeDotNetRef.invokeMethodAsync('OnDriveError', error.message || 'Location failed.');
            }, { enableHighAccuracy: true, maximumAge: 1000 });
            return Promise.resolve('started');
        };
        api.stopDrive = function () {
            if (nativeDriveWatch !== null) navigator.geolocation.clearWatch(nativeDriveWatch);
            nativeDriveWatch = null;
            postNative('stopDrive', arguments);
        };
    }

    // Whatever the page changes through these is drawn on the next frame, including what an
    // async one changes before it settles (see renderOnChange).
    Object.keys(api).forEach(function (name) {
        const call = api[name];
        api[name] = function () {
            const result = call.apply(this, arguments);
            renderAll();
            if (result && typeof result.then === 'function') result.then(renderAll, renderAll);
            return result;
        };
    });
    return api;
})();
}
