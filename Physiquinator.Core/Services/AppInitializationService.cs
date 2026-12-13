using Physiquinator.Core.Services.Sync;

namespace Physiquinator.Core.Services;

/// <summary>
/// Coordinates first-launch theme setup and one-time demo data seeding before pages load.
/// </summary>
public sealed class AppInitializationService(
    IThemeInitialization theme,
    DemoDataSeeder demoSeeder,
    IDemoSeedPreferences preferences,
    WorkoutScheduleService scheduleService,
    LocalAutoBackupService? autoBackup = null,
    CloudSyncService? cloudSync = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Task? _initializationTask;

    public bool IsReady { get; private set; }

    public bool ShowSetupOverlay { get; private set; }

    /// <summary>Status line shown on the splash screen while seeding runs. Null otherwise.</summary>
    public string? StatusMessage { get; private set; }

    public event Action? ProgressChanged;

    public Task EnsureInitializedAsync() =>
        _initializationTask ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsReady)
            {
                return;
            }

            await Task.WhenAll(
                theme.EnsureInitializedAsync(),
                scheduleService.EnsureLoadedAsync()
            ).ConfigureAwait(false);

            if (preferences.IsDefaultProfile)
            {
                // Seeding writes run one at a time. The shared SQLite
                // connection cannot hold two write transactions at once, so
                // overlapping the seeders fails with "already in a
                // transaction". History needs the plan rows, so it still runs
                // after plans finish.
                var didSeedPlans = await demoSeeder.SeedDemoDataIfNeededAsync().ConfigureAwait(false);

                if (didSeedPlans)
                {
                    ShowSetupOverlay = true;
                    StatusMessage = "Preparing demo data...";
                    NotifyProgress();
                }

                var (didSeedHistory, didSeedExtras) = await demoSeeder.SeedDemoHistoryAndExtrasIfNeededAsync().ConfigureAwait(false);

                if (didSeedPlans || didSeedHistory || didSeedExtras)
                {
                    // Set flag to show onboarding modal explaining that demo data was seeded
                    preferences.Set(PreferenceKeys.ShowFirstTimeSeedModal, true);

                    ShowSetupOverlay = false;
                    StatusMessage = null;
                    NotifyProgress();
                }
            }

            if (autoBackup is not null)
            {
                await autoBackup.SyncFromDestinationIfNewerAsync().ConfigureAwait(false);
            }

            IsReady = true;
            NotifyProgress();

            // Run cloud sync in the background after the UI is ready so offline
            // launches are never delayed waiting on the network.
            if (cloudSync is not null)
            {
                _ = cloudSync.SyncIfConnectedAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReinitializeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            IsReady = false;
            StatusMessage = null;
            _initializationTask = null;
        }
        finally
        {
            _gate.Release();
        }
        await EnsureInitializedAsync().ConfigureAwait(false);
    }

    private void NotifyProgress() => ProgressChanged?.Invoke();
}
