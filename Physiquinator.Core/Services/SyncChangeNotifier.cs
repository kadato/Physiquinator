namespace Physiquinator.Core.Services;

/// <summary>
/// Lightweight event hub that repositories and services signal whenever user data
/// changes (plans, sessions, sets, bodyweight, schedules), allowing sync services
/// to schedule a debounced background sync. Active UI views can also refresh
/// when a background sync merges remote changes.
/// </summary>
public sealed class SyncChangeNotifier
{
    public event Action? DataChanged;

    /// <summary>
    /// Fired after a cloud sync or a local folder sync merges remote changes into
    /// the local database. Active UI views then re-read the fresh data.
    /// </summary>
    public event Action? RemoteDataMerged;

    public void NotifyDataChanged() => DataChanged?.Invoke();

    public void NotifyRemoteDataMerged() => RemoteDataMerged?.Invoke();
}
