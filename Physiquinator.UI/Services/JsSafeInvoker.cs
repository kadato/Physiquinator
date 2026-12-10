using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Physiquinator.UI.Services;

/// <summary>
/// UI facade over the shared core invoker. Extra helpers live here,
/// disconnect handling lives in Core so the two cannot drift.
/// </summary>
public static class JsSafeInvoker
{
    public static Task InvokeVoidSafeAsync(IJSRuntime js, string identifier, params object?[] args) =>
        Core.Services.JsInteropGuard.InvokeVoidSafeAsync(js, identifier, args);

    public static Task<T?> InvokeSafeAsync<T>(IJSRuntime js, string identifier, params object?[] args) =>
        Core.Services.JsInteropGuard.InvokeSafeAsync<T>(js, identifier, args);

    public static async Task<bool> TryCopyTextAsync(IJSRuntime js, string text, string helper = "physiquinatorHelpers.copyText")
    {
        var result = await InvokeSafeAsync<bool>(js, helper, text);
        return result;
    }

    public sealed class ClipboardReadResult
    {
        public bool Ok { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    public static async Task<(bool Ok, string Text)> TryReadClipboardTextAsync(IJSRuntime js)
    {
        ClipboardReadResult? result = await InvokeSafeAsync<ClipboardReadResult>(js, "physiquinatorHelpers.readText");
        return result is { Ok: true } ? (true, result.Text ?? string.Empty) : (false, string.Empty);
    }

    public static async Task ScrollToBottomAsync(IJSRuntime js, ElementReference element, string helper = "physiquinatorHelpers.scrollToBottom") => await InvokeVoidSafeAsync(js, helper, element);

    public static async Task ScrollAiToBottomAsync(IJSRuntime js) =>
        await InvokeVoidSafeAsync(js, "physiquinatorAiChat.scrollToBottom");

    public static async Task ScrollAiIfNearAsync(IJSRuntime js) =>
        await InvokeVoidSafeAsync(js, "physiquinatorAiChat.scrollIfNear");

    public static async Task InitAiScrollAreaAsync(IJSRuntime js) =>
        await InvokeVoidSafeAsync(js, "physiquinatorAiChat.initScrollArea");

    public static Task RunSafeAsync(Func<Task> action) =>
        Core.Services.JsInteropGuard.RunSafeAsync(action);

    public static ValueTask RunSafeAsync(Func<ValueTask> action) =>
        Core.Services.JsInteropGuard.RunSafeAsync(action);

    public static bool IsJSDisconnected(Exception ex) =>
        Core.Services.JsInteropGuard.IsJSDisconnected(ex);
}
