using Microsoft.JSInterop;
using Physiquinator.Core.Services;

namespace Physiquinator.UI.Services;

/// <summary>What the current page can do about installing this app.</summary>
public enum PwaInstallState
{
    /// <summary>Not checked yet.</summary>
    Unknown,

    /// <summary>An install prompt can be shown from the page.</summary>
    Available,

    /// <summary>The app is already installed on this device.</summary>
    Installed,

    /// <summary>
    /// The page has a manifest but this browser has no install API.
    /// The user installs from the browser menu.
    /// </summary>
    Manual,

    /// <summary>
    /// The app cannot install from this page. The native shell has no
    /// linked manifest. The server host has no linked manifest. A framed
    /// page cannot install. Hide the install panel.
    /// </summary>
    Unavailable,
}

/// <summary>Result of one install attempt.</summary>
public enum PwaInstallOutcome
{
    Installed,
    Dismissed,
    Unavailable,
    Error,
}

/// <summary>
/// Reads PWA install state and runs an install prompt through the
/// physiquinatorPwa helpers. pwaInstall.js is loaded by every host
/// shell. pwaInstall.js prefers navigator.install() and falls back to
/// the captured beforeinstallprompt event. Every call goes through
/// <see cref="JsInteropGuard"/>. Prerendering and a closed circuit return
/// a safe default instead of throwing.
/// </summary>
public sealed class PwaInstallInterop(IJSRuntime js)
{
    public async Task<PwaInstallState> GetStateAsync()
    {
        var state = await JsInteropGuard.InvokeSafeAsync<string>(js, "physiquinatorPwa.getState");
        return ParseState(state);
    }

    public async Task<PwaInstallOutcome> InstallAsync()
    {
        var outcome = await JsInteropGuard.InvokeSafeAsync<string>(js, "physiquinatorPwa.install");
        return ParseOutcome(outcome);
    }

    /// <summary>
    /// Registers a .NET target for availability changes. The browser fires
    /// beforeinstallprompt and appinstalled outside the control of the page.
    /// The target needs a JSInvokable method named OnPwaInstallabilityChanged.
    /// That method takes one string argument.
    /// </summary>
    public Task WatchAsync<T>(DotNetObjectReference<T> dotNetRef)
        where T : class =>
        JsInteropGuard.InvokeVoidSafeAsync(js, "physiquinatorPwa.watch", dotNetRef);

    public Task UnwatchAsync<T>(DotNetObjectReference<T> dotNetRef)
        where T : class =>
        JsInteropGuard.InvokeVoidSafeAsync(js, "physiquinatorPwa.unwatch", dotNetRef);

    public static PwaInstallState ParseState(string? value) => value switch
    {
        "available" => PwaInstallState.Available,
        "installed" => PwaInstallState.Installed,
        "manual" => PwaInstallState.Manual,
        _ => PwaInstallState.Unavailable,
    };

    public static PwaInstallOutcome ParseOutcome(string? value) => value switch
    {
        "installed" => PwaInstallOutcome.Installed,
        "dismissed" => PwaInstallOutcome.Dismissed,
        "unavailable" => PwaInstallOutcome.Unavailable,
        _ => PwaInstallOutcome.Error,
    };
}
