// boot.js — page-wide helpers that must exist before Blazor and the deferred scripts start.
// Moved out of an inline <script> in index.html so the CSP needs no 'unsafe-inline' for scripts.
// Read once by AnimatedNumber so a count-up tween can skip straight to its target instead
// of animating, for the same OS preference app.css's reduced-motion block already honours
// for every CSS animation.
function prefersReducedMotion() {
    return window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
}

// ── Install prompt ──────────────────────────────────────────────────────────
//
// Captured HERE, in the boot script, rather than in a module the app imports
// later. `beforeinstallprompt` fires once and does not replay: on a warm load
// Chromium can raise it before the WASM runtime has finished starting, and a
// listener attached after that point never hears about it — the install button
// then never appears for exactly the returning users most likely to want it.
//
// The event is also the ONLY way to know the browser considers the app
// installable. There is no queryable "is installable" state, which is why the
// button is driven by a listener instead of a poll.
var deferredInstallPrompt = null;
var installListener = null;

function notifyInstallAvailability(available) {
    // Fire-and-forget: the .NET side may already be gone (navigation, teardown),
    // and a rejected interop call must not take out the page.
    if (installListener) {
        installListener.invokeMethodAsync('OnInstallAvailabilityChanged', available)
            .catch(function () { installListener = null; });
    }
}

window.addEventListener('beforeinstallprompt', function (e) {
    // Suppressing the browser's own mini-infobar is what earns the right to
    // show the prompt later from our own button.
    e.preventDefault();
    deferredInstallPrompt = e;
    notifyInstallAvailability(true);
});

window.addEventListener('appinstalled', function () {
    deferredInstallPrompt = null;
    notifyInstallAvailability(false);
});

// Returns the state as of NOW, so a component that mounts after the event has
// already fired gets the right answer without waiting for a second one that
// will never come.
function registerInstallListener(dotNetRef) {
    installListener = dotNetRef;
    return deferredInstallPrompt !== null;
}

function unregisterInstallListener() {
    installListener = null;
}

async function promptInstall() {
    if (!deferredInstallPrompt) return false;

    deferredInstallPrompt.prompt();
    var choice = await deferredInstallPrompt.userChoice;

    // Spent either way: the captured event cannot be prompted twice, so a
    // dismissed prompt has to retire the button until the browser offers a new
    // one.
    deferredInstallPrompt = null;
    notifyInstallAvailability(false);
    return choice.outcome === 'accepted';
}

// ── Sound switch ────────────────────────────────────────────────────────────
//
// Off unless the Settings switch has stored 'sound' = 'on':
// setSound records the choice, and every cue in js/fx.js reads it, so the page that raises
// a cue needs to know nothing about the toggle. Here rather than in fx.js because
// MainLayout reads it on first render, and a switch must not depend on the decoration.
function soundOn() {
    try { return localStorage.getItem('porepolinetracker:sound') === 'on'; } catch (e) { return false; }
}

var _loadedScripts = {};
function loadOptionalScript(src, onLoad) {
    if (_loadedScripts[src]) {
        if (onLoad) onLoad();
        return;
    }
    var script = document.createElement('script');
    script.src = src;
    script.defer = true;
    script.onload = function () {
        _loadedScripts[src] = true;
        if (onLoad) onLoad();
    };
    document.head.appendChild(script);
}

function setSound(on) {
    try { localStorage.setItem('porepolinetracker:sound', on ? 'on' : 'off'); } catch (e) { }
    // Called from the toggle's click: load fx.js on demand if it was skipped on cold load.
    if (on) {
        if (window.playCue) playCue('done');
        else loadOptionalScript('js/fx.js', function () { if (window.playCue) playCue('done'); });
    }
}

// Holds the scroll position across one query-only navigation (AppRoutes.ReplaceQueryAsync).
// The page scrolls inside Radzen's .rz-body, not the window, and RadzenBody resets it to
// the top on every location change. That happens after this call returns and the page
// re-renders after that, so the position is put back on each of the next few frames.
function keepScroll() {
    var body = document.querySelector('.rz-body');
    if (!body) return;
    var top = body.scrollTop, frames = 6;
    (function restore() {
        body.scrollTop = top;
        if (--frames > 0) requestAnimationFrame(restore);
    })();
}

// Visual effects (particles, the animated background). Off unless Settings turned them on. Both
// scripts read their key once at load, so a change applies on the next page load. Settings owns the switch.
function effectsOn() {
    try { return localStorage.getItem('porepolinetracker:fx') === 'on' && localStorage.getItem('porepolinetracker:backdrop') === 'on'; } catch (e) { return false; }
}

function setEffects(on) {
    try {
        localStorage.setItem('porepolinetracker:fx', on ? 'on' : 'off');
        localStorage.setItem('porepolinetracker:backdrop', on ? 'on' : 'off');
    } catch (e) { }
}

// Network status detection for offline read mode.
//
// One pair of window listeners for the life of the page, forwarding to whichever
// component is currently registered — the same shape as the install listener above. They
// used to be added per registration with no way to remove them, so each closed over a
// .NET reference that OfflineIndicator had since disposed and threw on the next event.
var networkListener = null;

function notifyNetworkStatus(online) {
    if (networkListener) {
        networkListener.invokeMethodAsync('SetOnlineStatus', online)
            .catch(function () { networkListener = null; });
    }
}

window.addEventListener('online', function () { notifyNetworkStatus(true); });
window.addEventListener('offline', function () { notifyNetworkStatus(false); });

function registerNetworkStatusListener(dotNetRef) {
    networkListener = dotNetRef;
    return navigator.onLine !== false;
}

function unregisterNetworkStatusListener() {
    networkListener = null;
}

// ── Year in Review helpers ──────────────────────────────────────────────────
//
// Local minus UTC, in minutes (the opposite sign of getTimezoneOffset). Read here because
// the trimmed WASM runtime may not carry time-zone data, so TimeZoneInfo.Local can be UTC.
function utcOffsetMinutes() {
    return -new Date().getTimezoneOffset();
}

// Rasterises an inline <svg> to a PNG download, with no library: serialise it, load it
// as an image, draw it on a canvas at 2x, save. A data: URL rather than a blob: one,
// because img-src in the CSP allows data: and not blob:. The SVG must be self-contained
// (literal colours, system fonts): page CSS does not reach an SVG loaded as an image.
function downloadSvgAsPng(svg, fileName) {
    return new Promise(function (resolve, reject) {
        var box = svg.viewBox.baseVal;
        var clone = svg.cloneNode(true);
        clone.setAttribute('width', box.width);
        clone.setAttribute('height', box.height);
        var source = new XMLSerializer().serializeToString(clone);
        var image = new Image();
        image.onload = function () {
            try {
                var canvas = document.createElement('canvas');
                canvas.width = box.width * 2;
                canvas.height = box.height * 2;
                var context = canvas.getContext('2d');
                context.scale(2, 2);
                context.drawImage(image, 0, 0, box.width, box.height);
                var link = document.createElement('a');
                link.download = fileName;
                link.href = canvas.toDataURL('image/png');
                link.click();
                resolve();
            } catch (e) { reject(e); }
        };
        image.onerror = function () { reject(new Error('The card could not be drawn.')); };
        image.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(source);
    });
}

// Already installed and launched from the home screen — there is nothing left to
// offer, and `navigator.standalone` covers iOS, which does not implement
// display-mode.
function isStandalone() {
    return (window.matchMedia && window.matchMedia('(display-mode: standalone)').matches)
        || window.navigator.standalone === true;
}

// Load opt-in effects scripts only when the user has enabled them (both default to OFF).
function bootOptionalEffects() {
    try {
        if (localStorage.getItem('porepolinetracker:backdrop') === 'on') loadOptionalScript('js/backdrop.js');
        if (localStorage.getItem('porepolinetracker:fx') === 'on' || soundOn()) loadOptionalScript('js/fx.js');
    } catch (e) { }
}
if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', bootOptionalEffects);
else bootOptionalEffects();

// Registered on load rather than immediately: installing a worker competes with
// the framework download for connections, and the shell it caches is the one
// that just finished loading anyway.
if ('serviceWorker' in navigator) {
    window.addEventListener('load', function () {
        navigator.serviceWorker.register('service-worker.js').catch(function (err) {
            // A blocked or unsupported worker costs the install prompt and offline
            // load, not the app. Logged, not surfaced.
            console.warn('Service worker registration failed', err);
        });
    });
}
