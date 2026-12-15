window.physiquinatorGoogleAuth = (() => {
    const GSI_SRC = "https://accounts.google.com/gsi/client";
    const SCOPE = "https://www.googleapis.com/auth/drive.appdata";
    let gsiLoadPromise = null;

    function loadGsi() {
        if (window.google && window.google.accounts && window.google.accounts.oauth2) {
            return Promise.resolve();
        }
        if (gsiLoadPromise) {
            return gsiLoadPromise;
        }
        gsiLoadPromise = new Promise((resolve, reject) => {
            const script = document.createElement("script");
            script.src = GSI_SRC;
            script.async = true;
            script.defer = true;
            script.onload = () => resolve();
            script.onerror = () => {
                gsiLoadPromise = null;
                reject(new Error("Could not load Google Sign-In script. Check your internet connection."));
            };
            document.head.appendChild(script);
        });
        return gsiLoadPromise;
    }

    async function requestAccessToken(clientId, promptMode) {
        await loadGsi();
        return new Promise((resolve, reject) => {
            try {
                const tokenClient = window.google.accounts.oauth2.initTokenClient({
                    client_id: clientId,
                    scope: SCOPE,
                    callback: (resp) => {
                        if (resp && resp.error) {
                            if (resp.error === "popup_closed_by_user" || resp.error === "access_denied") {
                                resolve(null);
                                return;
                            }
                            reject(new Error(resp.error_description || resp.error));
                            return;
                        }
                        if (!resp || !resp.access_token) {
                            resolve(null);
                            return;
                        }
                        resolve({
                            accessToken: resp.access_token,
                            expiresIn: Number(resp.expires_in) || 3600
                        });
                    },
                    error_callback: (err) => {
                        if (err && (err.type === "popup_closed" || err.type === "popup_failed_to_open")) {
                            resolve(null);
                            return;
                        }
                        reject(new Error((err && err.message) || "Google sign-in failed."));
                    }
                });

                tokenClient.requestAccessToken({ prompt: promptMode ?? "consent" });
            } catch (e) {
                reject(e);
            }
        });
    }

    function revokeToken(accessToken) {
        if (!accessToken || !window.google?.accounts?.oauth2) {
            return;
        }
        try {
            window.google.accounts.oauth2.revoke(accessToken, () => {});
        } catch {
            // Ignore revoke errors on sign-out.
        }
    }

    return {
        requestAccessToken,
        revokeToken
    };
})();

window.physiquinatorConnectivity = (() => {
    let listenerRef = null;
    let onOnline = null;
    let onOffline = null;

    function register(dotNetRef) {
        unregister();
        listenerRef = dotNetRef;
        onOnline = () => listenerRef && listenerRef.invokeMethodAsync("OnOnlineStatusChanged", true);
        onOffline = () => listenerRef && listenerRef.invokeMethodAsync("OnOnlineStatusChanged", false);
        window.addEventListener("online", onOnline);
        window.addEventListener("offline", onOffline);
        return typeof navigator !== "undefined" ? navigator.onLine !== false : true;
    }

    function unregister() {
        if (onOnline) window.removeEventListener("online", onOnline);
        if (onOffline) window.removeEventListener("offline", onOffline);
        onOnline = null;
        onOffline = null;
        listenerRef = null;
    }

    return { register, unregister };
})();
