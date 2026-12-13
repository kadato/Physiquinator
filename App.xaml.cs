using Physiquinator.Core.Services;
using Physiquinator.Core.Services.Sync;

namespace Physiquinator;

public partial class App : Application
{
    private readonly WorkoutSessionService _sessionService;
    private readonly LocalAutoBackupService _autoBackup;
    private readonly CloudSyncService _cloudSync;

    public App(
        WorkoutSessionService sessionService,
        RestTimerCoordinator restTimer,
        LocalAutoBackupService autoBackup,
        CloudSyncService cloudSync)
    {
        InitializeComponent();
        _sessionService = sessionService;
        _autoBackup = autoBackup;
        _cloudSync = cloudSync;
        restTimer.EnsureInitialState();
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new MainPage());

        window.Activated += (_, _) =>
        {
            _sessionService.NotifyAppActivated();
            _ = _autoBackup.SyncFromDestinationIfNewerAsync();
            _ = _cloudSync.SyncIfConnectedAsync();
        };
        window.Deactivated += (_, _) => _ = _autoBackup.BackupIfEnabledAsync();
        window.Stopped += (_, _) => _ = _autoBackup.BackupIfEnabledAsync();

        return window;
    }
}
