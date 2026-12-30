using Microsoft.JSInterop;

namespace Physiquinator.Core.Services;

/// <summary>
/// Shared initialization and destruction plumbing for the drag-sort JS modules (home plan list and plan exercise list).
/// Both modules follow the same contract: destroy first, then init(listId, dotNetRef), returning success.
/// </summary>
public static class SortableJsInterop
{
    public static async ValueTask<bool> TryInitAsync<T>(
        IJSRuntime js,
        string listId,
        DotNetObjectReference<T> dotNetRef,
        string initFunction,
        string destroyFunction)
        where T : class
    {
        try
        {
            await DestroyAsync(js, destroyFunction);
            // Ensure Sortable.js is loaded before calling the init function.
            // The script is lazy-loaded on demand to avoid blocking initial page load.
            var sortableReady = await js.InvokeAsync<bool>(
                "physiquinatorHelpers.isSortableLoaded");
            if (!sortableReady)
            {
                await js.InvokeVoidAsync("physiquinatorHelpers.loadScript",
                    "_content/Physiquinator.UI/js/sortable.min.js");
            }
            return await js.InvokeAsync<bool>(initFunction, listId, dotNetRef);
        }
        catch (Exception ex) when (IsIgnorableJsException(ex))
        {
            // Teardown and disconnect failures (JSDisconnectedException derives
            // from InvalidOperationException) surface here when the circuit or
            // WebView goes away mid-init. Report "not ready" like a missing
            // script instead of faulting the render.
            return false;
        }
    }

    public static async ValueTask DestroyAsync(IJSRuntime js, string destroyFunction)
    {
        try
        {
            await js.InvokeVoidAsync(destroyFunction);
        }
        catch (Exception ex) when (IsIgnorableJsException(ex))
        {
            // Scripts not ready yet, or the runtime is already gone.
        }
    }

    private static bool IsIgnorableJsException(Exception ex) =>
        ex is JSException
            or JSDisconnectedException
            or InvalidOperationException
            or OperationCanceledException
            or ObjectDisposedException;
}
