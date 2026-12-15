using Microsoft.JSInterop;
using Physiquinator.Core.Services.Sync;

namespace Physiquinator.Wasm.Services;

/// <summary>
/// Watches browser <c>window.online</c> and <c>window.offline</c> events so
/// <see cref="CloudSyncService"/> retries pending offline changes on reconnect.
/// </summary>
public sealed class WasmSyncConnectivityMonitor : ISyncConnectivityMonitor
{
    private DotNetObjectReference<WasmSyncConnectivityMonitor>? _dotNetRef;
    private IJSRuntime? _jsRuntime;
    private volatile bool _isOnline = true;
    private bool _disposed;

    public bool IsOnline => _isOnline;

    public event Action? ConnectivityRestored;

    public async Task InitializeAsync(IJSRuntime jsRuntime)
    {
        if (_disposed) return;
        _jsRuntime = jsRuntime;
        _dotNetRef = DotNetObjectReference.Create(this);
        try
        {
            _isOnline = await jsRuntime.InvokeAsync<bool>("physiquinatorConnectivity.register", _dotNetRef).ConfigureAwait(false);
        }
        catch
        {
            _isOnline = true;
        }
    }

    [JSInvokable]
    public void OnOnlineStatusChanged(bool online)
    {
        var wasOnline = _isOnline;
        _isOnline = online;
        if (!wasOnline && online)
            ConnectivityRestored?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_jsRuntime is not null)
        {
            try { _ = _jsRuntime.InvokeVoidAsync("physiquinatorConnectivity.unregister"); } catch { /* ignore */ }
        }
        _dotNetRef?.Dispose();
        _dotNetRef = null;
    }
}
