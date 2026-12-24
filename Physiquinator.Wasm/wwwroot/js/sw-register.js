// Offline support: register after load so SW precaching does not compete
// with the initial Blazor WebAssembly download.
if ('serviceWorker' in navigator) {
    window.addEventListener('load', () => {
        const register = () => navigator.serviceWorker.register('service-worker.js');
        if ('requestIdleCallback' in window) {
            requestIdleCallback(register, { timeout: 2000 });
        } else {
            register();
        }
    });
}
