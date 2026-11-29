// UI helpers that are not decoration (those are backdrop.js / fx.js): the Ctrl+K shortcut that opens
// the quick switcher, and View Transitions between routes. Like the effects, nothing here is on a
// data path: every entry point is wrapped, and a page behaves the same if this file never loads.
(function () {
    'use strict';

    function reducedMotion() {
        try { return window.matchMedia('(prefers-reduced-motion: reduce)').matches; } catch (e) { return true; }
    }

    // ── Ctrl/Cmd+K ───────────────────────────────────────────────────────────────────────────
    var shortcutTarget = null;
    document.addEventListener('keydown', function (e) {
        if (!shortcutTarget || e.repeat) return;
        if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && (e.key === 'k' || e.key === 'K')) {
            e.preventDefault();
            shortcutTarget.invokeMethodAsync('OpenQuickSwitcher').catch(function () { });
        }
    });

    // ── View Transitions ─────────────────────────────────────────────────────────────────────
    //
    // MainLayout's LocationChanging handler awaits begin(): it resolves once the browser has taken
    // the "old" snapshot, so Blazor only starts rendering the next page after that. MainLayout
    // calls end() after the new route's first render, which lets the browser cross-fade to it.
    // A navigation that is cancelled, or a page slow to render, is covered by the timeout: the
    // transition never holds the screen frozen for longer than SAFETY_MS.
    //
    // repoId: when the target is a repository, the clicked row's name gets the shared name
    // "repo-title", so it morphs into the detail page's <h1> (which always carries it).
    var SAFETY_MS = 450;
    var finish = null;

    function release() {
        if (finish) { var f = finish; finish = null; f(); }
    }

    function begin(repoId) {
        try {
            if (!document.startViewTransition || reducedMotion() || document.hidden) return Promise.resolve();
            release();

            if (repoId) {
                var row = document.querySelector('[data-repo="' + CSS.escape(repoId) + '"]');
                var name = row && row.querySelector('.rp-repo-name, .rp-repo-card__link');
                if (name) name.style.viewTransitionName = 'repo-title';
            }

            return new Promise(function (captured) {
                var transition = document.startViewTransition(function () {
                    captured();
                    return new Promise(function (done) {
                        finish = done;
                        setTimeout(release, SAFETY_MS);
                    });
                });
                // A browser that skips the transition (hidden tab, another one started) never runs
                // the callback; don't leave Blazor waiting on it.
                transition.ready.catch(function () { captured(); });
                setTimeout(captured, SAFETY_MS);
            });
        } catch (e) {
            return Promise.resolve();
        }
    }

    function end() {
        // One frame so the new route's layout is in place when the "new" snapshot is taken.
        try { requestAnimationFrame(release); } catch (e) { release(); }
    }

    window.ui = {
        shortcuts: function (dotnetRef) { shortcutTarget = dotnetRef; },
        unshortcuts: function () { shortcutTarget = null; },
        begin: begin,
        end: end
    };
})();
