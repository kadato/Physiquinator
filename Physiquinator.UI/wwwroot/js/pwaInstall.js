// PWA install state and prompt, shared by every host shell.
//
// Primary path is the Web Install API. navigator.install() with no
// arguments installs the current document. The install uses the
// manifest linked by <link rel="manifest">. The browser
// shows its own confirmation dialog. This script only reports the
// outcome back to Blazor.
//
// Browsers without navigator.install() fall back to the older
// beforeinstallprompt event. This script captures the event as soon
// as it fires. A later click in Settings calls prompt() on the event.
// The browser allows one prompt call per event.
//
// States returned to .NET:
//   installed    already running as an installed app. This state also
//                covers an app that was just installed.
//   available    an install prompt can be shown from the page
//   manual       the page is a PWA but this browser has no install API.
//                For example, iOS Safari has no install API. Use the
//                browser menu instead.
//   unavailable  not an installable page here. The native shell and the
//                server host have no linked manifest. A framed page is
//                also unavailable.
(function () {
    'use strict';

    var deferredPrompt = null;
    var dotNetRef = null;

    function isStandalone() {
        try {
            if (window.matchMedia && window.matchMedia('(display-mode: standalone)').matches) return true;
        } catch { /* ignore */ }
        // iOS Safari sets this non-standard flag for home-screen apps.
        return window.navigator.standalone === true;
    }

    function hasManifest() {
        var link = document.querySelector('link[rel~="manifest"]');
        return !!link && !!link.getAttribute('href');
    }

    function isFramed() {
        try {
            return window.self !== window.top;
        } catch {
            return true;
        }
    }

    function getState() {
        if (isStandalone()) return 'installed';
        if (!hasManifest() || isFramed()) return 'unavailable';
        if (typeof navigator.install === 'function' || deferredPrompt) return 'available';
        return 'manual';
    }

    function notify() {
        if (!dotNetRef) return;
        try {
            var pending = dotNetRef.invokeMethodAsync('OnPwaInstallabilityChanged', getState());
            if (pending && typeof pending.catch === 'function') pending.catch(function () { /* teardown */ });
        } catch { /* teardown */ }
    }

    window.addEventListener('beforeinstallprompt', function (event) {
        // Keep the browser mini-infobar out of the way. Our own button
        // in Settings calls prompt() on this event when clicked.
        event.preventDefault();
        deferredPrompt = event;
        notify();
    });

    window.addEventListener('appinstalled', function () {
        deferredPrompt = null;
        notify();
    });

    window.physiquinatorPwa = {
        getState: function () {
            return getState();
        },

        watch: function (ref) {
            dotNetRef = ref;
        },

        unwatch: function (ref) {
            if (dotNetRef === ref) dotNetRef = null;
        },

        // Returns installed, dismissed, unavailable, or error.
        install: async function () {
            if (isStandalone()) return 'installed';
            var state = getState();
            if (state === 'unavailable' || state === 'manual') return 'unavailable';

            if (typeof navigator.install === 'function') {
                try {
                    await navigator.install();
                    deferredPrompt = null;
                    return 'installed';
                } catch (e) {
                    // AbortError means the user dismissed the install dialog.
                    // DataError and other errors mean the install could not
                    // be offered. Causes include no activation, a policy
                    // block, and a framed page.
                    return e && e.name === 'AbortError' ? 'dismissed' : 'error';
                }
            }

            if (deferredPrompt) {
                try {
                    var prompt = deferredPrompt;
                    deferredPrompt = null;
                    var result = await prompt.prompt();
                    if (result && typeof result.outcome === 'string') {
                        return result.outcome === 'accepted' ? 'installed' : 'dismissed';
                    }
                    var choice = await prompt.userChoice;
                    return choice && choice.outcome === 'accepted' ? 'installed' : 'dismissed';
                } catch {
                    return 'error';
                }
            }

            return 'unavailable';
        }
    };
})();
