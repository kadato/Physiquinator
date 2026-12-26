using Microsoft.JSInterop;
using Physiquinator.Core.Services;

namespace Physiquinator.UI.Services;

/// <summary>
/// Observes a sentinel element with an IntersectionObserver and invokes a
/// .NET method whenever it scrolls into view. The JS side re-arms itself
/// while the method reports that more items exist (infinite scroll).
/// </summary>
public static class InfiniteScrollInterop
{
    private const string ModulePath = "./_content/Physiquinator.UI/js/infiniteScroll.js";

    public static ValueTask ObserveAsync<T>(IJSRuntime js, string sentinelId, DotNetObjectReference<T> dotNetRef, string methodName)
        where T : class =>
        new(InvokeModuleAsync(js, "observe", sentinelId, dotNetRef, methodName));

    public static ValueTask DisposeAsync(IJSRuntime js, string sentinelId) =>
        new(InvokeModuleAsync(js, "dispose", sentinelId));

    private static async Task InvokeModuleAsync(IJSRuntime js, string identifier, params object?[] args)
    {
        try
        {
            var module = await js.InvokeAsync<IJSObjectReference>("import", ModulePath);
            await module.InvokeVoidAsync(identifier, args);
            await module.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
            // Circuit gone, ignore.
        }
        catch (OperationCanceledException)
        {
            // Operation canceled, ignore.
        }
        catch (Exception ex) when (JsInteropGuard.IsJSDisconnected(ex))
        {
            // JSDisconnected via reflection, ignore.
        }
    }
}
