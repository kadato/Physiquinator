const CACHE = "physiquinator-shell-v1";
const CACHE_PREFIX = "physiquinator-shell-";
const LEGACY_CACHES = ["physiquinator-v4"];
const OFFLINE_FALLBACK = "./index.html";
const BOOT_SCRIPT = "./_framework/dotnet.js";

// Shell files the first controlled load needs. Each is added on its own so a
// missing optional file cannot fail the whole install.
const SHELL_ASSETS = [
    OFFLINE_FALLBACK,
    "./_framework/dotnet.js",
    "./_framework/blazor.webassembly.js",
    "./_content/MudBlazor/MudBlazor.min.css",
    "./_content/MudBlazor/MudBlazor.min.js",
    "./_content/Physiquinator.UI/css/tokens.css",
    "./_content/Physiquinator.UI/css/app-overrides.css",
    "./_content/Physiquinator.UI/Physiquinator.UI.bundle.scp.css",
    "./_content/Physiquinator.UI/js/theme.js",
    "./_content/Physiquinator.UI/js/stepperDrag.js",
    "./_content/Physiquinator.UI/js/appHelpers.js",
    "./_content/Physiquinator.UI/js/pwaInstall.js",
    "./_content/Physiquinator.UI/js/aiChat.js",
    "./Physiquinator.Wasm.styles.css",
    "./_content/Physiquinator.UI/js/theme-init.js",
    "./_content/Physiquinator.UI/js/splash-hide.js",
    "./js/wasm-files.js",
    "./js/wasm-persist.js",
    "./js/sw-register.js",
    "./_content/Physiquinator.UI/fonts/DepartureMono-Regular.woff2",
    "./_content/Physiquinator.UI/fonts/jetbrains-mono-5.woff2"
];

// Scoped CSS is fingerprinted per build, and the wrapper stylesheet imports it
// by that hashed name. Read the import so a first offline load gets it too.
async function scopedCssImports(cache) {
    const response = (await cache.match("./Physiquinator.Wasm.styles.css"))
        || await fetch("./Physiquinator.Wasm.styles.css", { cache: "no-cache" });
    if (!response.ok)
        return [];

    const css = await response.text();
    return [...css.matchAll(/@import\s+['"]([^'"]+)['"]/g)]
        .map(match => `./${match[1]}`);
}

// .NET 11 embeds the boot manifest in dotnet.js between these markers instead
// of emitting blazor.boot.json. The manifest lists every assembly, runtime and
// native module the app loads, with hashed names.
async function frameworkAssets(cache) {
    const response = (await cache.match(BOOT_SCRIPT))
        || await fetch(BOOT_SCRIPT, { cache: "no-cache" });
    if (!response.ok)
        return [];

    const script = await response.text();
    const start = script.indexOf("/*json-start*/");
    const end = script.indexOf("/*json-end*/");
    if (start < 0 || end < 0)
        return [];

    const boot = JSON.parse(script.slice(start + "/*json-start*/".length, end));
    const names = new Set();

    const collect = value => {
        if (Array.isArray(value)) {
            value.forEach(collect);
        } else if (value && typeof value === "object") {
            if (typeof value.name === "string")
                names.add(value.name);
            else
                Object.values(value).forEach(collect);
        }
    };
    collect(boot.resources);

    return [...names]
        .filter(name => name.endsWith(".wasm") || name.endsWith(".js"))
        .map(name => `./_framework/${name}`);
}

self.addEventListener("install", e => {
    e.waitUntil((async () => {
        self.skipWaiting();
        const cache = await caches.open(CACHE);
        await Promise.allSettled(SHELL_ASSETS.map(url => cache.add(url)));
        try {
            const assets = [...await frameworkAssets(cache), ...await scopedCssImports(cache)];
            await Promise.allSettled(assets.map(url => cache.add(url)));
        } catch {
            // Offline first install. Runtime caching still fills the gaps.
        }
    })());
});

self.addEventListener("activate", e => {
    e.waitUntil(
        caches.keys().then(keys =>
            Promise.all(keys
                .filter(k => (k.startsWith(CACHE_PREFIX) && k !== CACHE) || LEGACY_CACHES.includes(k))
                .map(k => caches.delete(k)))
        ).then(() => self.clients.claim())
    );
});

self.addEventListener("fetch", e => {
    const { request } = e;
    if (request.method !== "GET")
        return;

    const url = new URL(request.url);
    if (url.origin !== self.location.origin || url.pathname.startsWith("/api/"))
        return;

    if (request.mode === "navigate") {
        // SPA shell: network first so deploys reach visitors immediately,
        // cached index.html when offline. The cached copy is refreshed on
        // every successful navigation.
        e.respondWith(
            fetch(request)
                .then(response => {
                    if (response.ok) {
                        const copy = response.clone();
                        caches.open(CACHE)
                            .then(c => c.put(OFFLINE_FALLBACK, copy))
                            .catch(() => {});
                    }
                    return response;
                })
                .catch(() => caches.match(OFFLINE_FALLBACK).then(r => r || Response.error()))
        );
        return;
    }

    // Boot scripts are the only stable-name framework entry points. Fetch them
    // from the network first so a deploy swaps in the new hashed assets, and
    // fall back to the cache offline. Everything they reference has a hashed
    // name, so cache-first is safe for the rest.
    if (url.pathname.endsWith("/_framework/dotnet.js")
        || url.pathname.endsWith("/_framework/blazor.webassembly.js")) {
        e.respondWith(
            fetch(request)
                .then(response => {
                    if (response.ok) {
                        const copy = response.clone();
                        caches.open(CACHE)
                            .then(c => c.put(request, copy))
                            .catch(() => {});
                    }
                    return response;
                })
                .catch(() => caches.match(request).then(r => r || Response.error()))
        );
        return;
    }

    e.respondWith(
        caches.match(request, { ignoreSearch: true })
            .then(cached => cached || fetch(request).then(response => {
                if (response.ok) {
                    const copy = response.clone();
                    caches.open(CACHE)
                        .then(c => c.put(request, copy))
                        .catch(() => {});
                }
                return response;
            }))
            // A rejected fetch must never surface as an unhandled rejection:
            // report a plain network error so the page can handle it.
            .catch(() => Response.error())
    );
});
