using Microsoft.JSInterop;

namespace Physiquinator.Core.Services;

/// <summary>
/// Wraps IJSRuntime calls that may fail when the circuit or WebView disconnects.
/// Shared core implementation so UI and Core services do not drift.
/// </summary>
public static class JsInteropGuard
{
    public static Task InvokeVoidSafeAsync(IJSRuntime js, string identifier, params object?[] args) =>
        RunSafeAsync(() => js.InvokeVoidAsync(identifier, args).AsTask());

    public static Task<T?> InvokeSafeAsync<T>(IJSRuntime js, string identifier, params object?[] args) =>
        RunSafeAsync<T>(() => js.InvokeAsync<T>(identifier, args).AsTask());

    public static async Task RunSafeAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (IsIgnorableTeardownException(ex))
        {
            // Teardown and disconnect failures are expected; ignore them.
        }
    }

    public static async Task<T?> RunSafeAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (IsIgnorableTeardownException(ex))
        {
            return default;
        }
    }

    public static ValueTask RunSafeAsync(Func<ValueTask> action) =>
        new(RunSafeAsync(() => action().AsTask()));

    public static bool IsJSDisconnected(Exception ex) =>
        ex.GetType().Name.Contains("JSDisconnected", StringComparison.Ordinal);

    private static bool IsIgnorableTeardownException(Exception ex) =>
        ex is JSDisconnectedException
            or OperationCanceledException
            or ObjectDisposedException
            or InvalidOperationException;
}
