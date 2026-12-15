using Physiquinator.Core.Services.Sync;

namespace Physiquinator.Services;

/// <summary>
/// Watches MAUI <see cref="Connectivity"/> transitions so <see cref="CloudSyncService"/>
/// automatically flushes pending offline changes as soon as internet access returns.
/// </summary>
public sealed class MauiSyncConnectivityMonitor : ISyncConnectivityMonitor
{
    private bool _wasOnline;
    private bool _disposed;

    public MauiSyncConnectivityMonitor()
    {
        _wasOnline = IsOnline;
        Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
    }

    public bool IsOnline => Connectivity.Current.NetworkAccess == NetworkAccess.Internet;

    public event Action? ConnectivityRestored;

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
    {
        var nowOnline = e.NetworkAccess == NetworkAccess.Internet;
        var restored = !_wasOnline && nowOnline;
        _wasOnline = nowOnline;

        if (restored)
            ConnectivityRestored?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged;
    }
}
