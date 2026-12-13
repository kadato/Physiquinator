namespace Physiquinator.Core.Services;

/// <summary>
/// Lightweight event hub that repositories and services signal whenever user data
/// changes (plans, sessions, sets, bodyweight, schedules), allowing sync services
/// to schedule a debounced background sync.
/// </summary>
public sealed class SyncChangeNotifier
{
    public event Action? DataChanged;

    public void NotifyDataChanged() => DataChanged?.Invoke();
}
