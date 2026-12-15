namespace Physiquinator.Core.Services.Sync;

/// <summary>
/// Observes network connectivity transitions so <see cref="CloudSyncService"/> can
/// automatically retry pending offline changes as soon as the device reconnects.
/// </summary>
public interface ISyncConnectivityMonitor : IDisposable
{
    /// <summary>True when the host currently reports network access.</summary>
    bool IsOnline { get; }

    /// <summary>Fired when the device transitions from offline to online.</summary>
    event Action? ConnectivityRestored;
}

/// <summary>Default no-op monitor for tests and hosts without connectivity events.</summary>
public sealed class NoopSyncConnectivityMonitor : ISyncConnectivityMonitor
{
    public bool IsOnline => true;

    public event Action? ConnectivityRestored
    {
        add { /* No-op: connectivity events are not observed on this host. */ }
        remove { /* No-op: connectivity events are not observed on this host. */ }
    }

    public void Dispose() { }
}
