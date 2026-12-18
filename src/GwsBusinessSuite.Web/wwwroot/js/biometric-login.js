// The sign-in page's Touch ID / Face ID button (back 18-12-26). Shown only where it can work:
//   - In the GWS Mac app's own web view: the app's Touch ID (gws-native://signin, MainPage handles it).
//   - In a browser or the installed PWA with a platform authenticator: a passkey on this device
//     (/auth/passkey/options, then /auth/passkey/login), so it's Face ID, Touch ID, Windows Hello or
//     a fingerprint, whatever the device has.
// The password form stays underneath as the fallback. The server decides who may sign in this way.
import { get, isAvailable, isEmbeddedWebKit, unlockName } from './sentinel-passkey.js?v=3';

const panel = document.getElementById('gws-biometric');
const button = document.getElementById('gws-biometric-here');
const appLink = document.getElementById('gws-biometric-app');
const label = document.getElementById('gws-biometric-label');
const status = document.getElementById('gws-biometric-status');
const divider = document.getElementById('gws-biometric-divider');
const returnUrl = (panel && panel.dataset.returnUrl) || '/admin';
const unlock = unlockName();

function setState(state, text) {
    panel.dataset.state = state;
    status.textContent = text || '';
    if (button) button.disabled = state === 'scanning' || state === 'done';
}

async function signInHere() {
    setState('scanning', `Use ${unlock.long} on ${unlock.device}.`);
    try {
        const optionsResponse = await fetch('auth/passkey/options', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' });
        const begun = await optionsResponse.json().catch(() => ({}));
        if (!optionsResponse.ok) throw new Error(optionsResponse.status === 429 ? 'Too many sign-in attempts - wait a few minutes.' : begun.error || `${unlock.short} sign-in is unavailable.`);
        const assertion = await get(begun.options);
        const loginResponse = await fetch('auth/passkey/login', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ ceremonyId: begun.ceremonyId, assertion, returnUrl })
        });
        const done = await loginResponse.json().catch(() => ({}));
        if (!loginResponse.ok) throw new Error(done.error || `${unlock.short} sign-in didn't work - use your password instead.`);
        setState('done', 'Signed in. Opening your workspace…');
        window.location.assign(done.redirect || '/admin');
    } catch (e) {
        const cancelled = e && e.name === 'NotAllowedError';
        setState('error', cancelled ? `${unlock.short} was cancelled. Try again, or use your password.`
            : (e && e.message) || `${unlock.short} sign-in didn't work - use your password instead.`);
    }
}

if (panel) {
    let shown = false;
    if (isEmbeddedWebKit()) {
        appLink.hidden = false;
        shown = true;
    } else if (await isAvailable()) {
        label.textContent = `Sign in with ${unlock.short}`;
        button.hidden = false;
        button.addEventListener('click', signInHere);
        shown = true;
    }
    if (shown) {
        setState('idle', '');
        panel.hidden = false;
        divider.hidden = false;
    }
}
