using Microsoft.JSInterop;

namespace Physiquinator.UI.Services;

/// <summary>
/// Clipboard and AI scroll helpers that go through the shared core invoker.
/// Disconnect handling lives in Core so the two cannot drift.
/// </summary>
public static class JsSafeInvoker
{
    public static async Task<bool> TryCopyTextAsync(IJSRuntime js, string text, string helper = "physiquinatorHelpers.copyText")
    {
        var result = await Core.Services.JsInteropGuard.InvokeSafeAsync<bool>(js, helper, text);
        return result;
    }

    public sealed class ClipboardReadResult
    {
        public bool Ok { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    public static async Task<(bool Ok, string Text)> TryReadClipboardTextAsync(IJSRuntime js)
    {
        ClipboardReadResult? result = await Core.Services.JsInteropGuard.InvokeSafeAsync<ClipboardReadResult>(js, "physiquinatorHelpers.readText");
        return result is { Ok: true } ? (true, result.Text ?? string.Empty) : (false, string.Empty);
    }

    public static async Task ScrollAiToBottomAsync(IJSRuntime js) =>
        await Core.Services.JsInteropGuard.InvokeVoidSafeAsync(js, "physiquinatorAiChat.scrollToBottom");

    public static async Task ScrollAiIfNearAsync(IJSRuntime js) =>
        await Core.Services.JsInteropGuard.InvokeVoidSafeAsync(js, "physiquinatorAiChat.scrollIfNear");

    public static async Task InitAiScrollAreaAsync(IJSRuntime js) =>
        await Core.Services.JsInteropGuard.InvokeVoidSafeAsync(js, "physiquinatorAiChat.initScrollArea");
}
