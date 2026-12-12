using Physiquinator.Core.Services;

namespace Physiquinator;

public partial class App : Application
{
    private readonly WorkoutSessionService _sessionService;
    private readonly LocalAutoBackupService _autoBackup;

    public App(WorkoutSessionService sessionService, RestTimerCoordinator restTimer, LocalAutoBackupService autoBackup)
    {
        InitializeComponent();
        _sessionService = sessionService;
        _autoBackup = autoBackup;
        restTimer.EnsureInitialState();
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new MainPage());

        window.Activated += (_, _) =>
        {
            _sessionService.NotifyAppActivated();
            _ = _autoBackup.SyncFromDestinationIfNewerAsync();
        };
        window.Deactivated += (_, _) => _ = _autoBackup.BackupIfEnabledAsync();
        window.Stopped += (_, _) => _ = _autoBackup.BackupIfEnabledAsync();

        return window;
    }
}
